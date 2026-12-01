using System.ComponentModel;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ReallyGoodRobocopy.Core;

internal static class WindowsPaths
{
    private const uint AttributesAccess = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x10000;
    private const uint OpenExisting = 3;
    private const uint CreateNew = 1;
    private const uint DirectoryAccess = 0x02000000;
    private const uint NoFollow = 0x00200000;
    internal const uint JunctionTag = 0xA0000003;
    internal readonly record struct Identity(uint Volume, ulong File);
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    internal static string ValidateInput(string input)
    {
        if (input.Length < 3 || !char.IsAsciiLetter(input[0]) ||
            input[1] != ':' || input[2] != '\\' || input[3..].Contains(':') ||
            input.IndexOfAny(['<', '>', '"', '|', '?', '*', '/']) >= 0 ||
            input[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.EndsWith(' ') || part.EndsWith('.')))
            throw new ArgumentException($"Use a fully qualified local drive path: {input}");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
    }

    internal static bool Within(string path, string parent) =>
        string.Equals(path.TrimEnd('\\'), parent.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    internal static bool Overlap(string first, string second) => Within(first, second) || Within(second, first);

    internal static bool IsUnavailableDrive(string path, IOException error) =>
        (error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003) or unchecked((int)0x8007000F) or unchecked((int)0x80070015)) &&
        new DriveInfo(path[..3]).DriveType == DriveType.NoRootDirectory;

    internal static string Resolve(string path, List<SafeFileHandle> pins, bool create = false)
    {
        path = ValidateInput(path);
        using var rootHandle = OpenDirectory(path[..3]);
        var root = FinalPath(rootHandle);
        // A SUBST root can live below a physical volume root. Pin its physical ancestors too.
        return ResolvePhysical(Path.Combine(root, path[3..]), pins, create);
    }

    internal static string ResolvePhysical(string path, List<SafeFileHandle> pins, bool create = false)
    {
        var volumeEnd = path.IndexOf('}');
        if (!path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
            volumeEnd < 0 || path.Length <= volumeEnd + 1 || path[volumeEnd + 1] != '\\')
            throw new IOException($"A local volume identity is required: {path}");
        var current = path[..(volumeEnd + 2)];
        pins.Add(OpenDirectory(current));
        var parts = path[(volumeEnd + 2)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            var next = Path.Combine(current, parts[index]);
            var handle = TryOpenDirectory(next);
            if (handle is null)
            {
                if (!create)
                    return Path.Combine(current, Path.Combine(parts[index..]));
                Directory.CreateDirectory(next);
                handle = OpenDirectory(next);
            }
            pins.Add(handle);
            current = FinalPath(handle);
            if (create && !string.Equals(current, next, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"A destination component changed identity: {next}");
        }
        return current;
    }

    internal static SafeFileHandle OpenDirectory(string path) =>
        TryOpenDirectory(path) ?? throw new DirectoryNotFoundException($"Folder unavailable: {path}");

    private static SafeFileHandle? TryOpenDirectory(string path)
    {
        var handle = CreateFile(path, AttributesAccess, FileShare.Read, IntPtr.Zero, OpenExisting,
            DirectoryAccess | NoFollow, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is ErrorFileNotFound or ErrorPathNotFound)
                return null;
            throw Failure(path, error);
        }

        try
        {
            var info = Inspect(handle);
            if (!info.Attributes.HasFlag(FileAttributes.Directory) || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Expected a real folder, found a file or reparse point: {path}");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static (FileAttributes Attributes, uint Tag, Identity Id) Entry(string path)
    {
        using var handle = Open(path, AttributesAccess, FileShare.ReadWrite | FileShare.Delete, OpenExisting,
            DirectoryAccess | NoFollow);
        var info = Inspect(handle);
        return (info.Attributes, info.Tag, FileIdentity(handle));
    }

    internal static FileAttributes? AttributesIfPresent(string path)
    {
        try { return Entry(path).Attributes; }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070002) or unchecked((int)0x80070003))
        {
            return null;
        }
    }

    internal static void RequireSingleLink(string path, Identity? expected = null)
    {
        using var handle = Open(path, AttributesAccess, FileShare.ReadWrite | FileShare.Delete, OpenExisting, NoFollow);
        if (!GetFileInformationByHandle(handle, out var info))
            throw Failure(path, Marshal.GetLastWin32Error());
        if (expected is not null && ToIdentity(info) != expected)
            throw new IOException($"The backup file changed identity: {path}");
        if (info.Links != 1)
            throw new IOException($"Backup left a hard-linked file untouched: {path}");
    }

    internal static void RemoveBackupEntry(string path, bool directory, Identity? expected = null)
    {
        using var handle = Open(path, AttributesAccess | DeleteAccess, FileShare.Read, OpenExisting, DirectoryAccess | NoFollow);
        var info = Inspect(handle);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
            (expected is not null && FileIdentity(handle) != expected))
            throw new IOException($"The backup entry changed before it could be removed: {path}");
        if (!directory)
        {
            if (!GetFileInformationByHandle(handle, out var file))
                throw Failure(path, Marshal.GetLastWin32Error());
            if (file.Links != 1)
                throw new IOException($"Backup left a hard-linked file untouched: {path}");
        }
        byte deleteDisposition = 1;
        if (!SetFileInformationByHandle(handle, 4, ref deleteDisposition, 1))
            throw Failure(path, Marshal.GetLastWin32Error());
    }

    internal static void PublishStage(string stage, Identity expected, string target, bool replace)
    {
        using var handle = Open(stage, AttributesAccess | DeleteAccess, FileShare.Read, OpenExisting, NoFollow);
        var info = Inspect(handle);
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            FileIdentity(handle) != expected)
            throw new IOException($"The staged backup changed identity: {stage}");

        // FILE_RENAME_INFO uses a pointer-aligned RootDirectory followed by the UTF-16 path.
        var name = Encoding.Unicode.GetBytes(target);
        var nameLengthOffset = IntPtr.Size * 2;
        var rename = new byte[nameLengthOffset + sizeof(int) + name.Length + sizeof(char)];
        rename[0] = replace ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(rename.AsSpan(nameLengthOffset), name.Length);
        name.CopyTo(rename.AsSpan(nameLengthOffset + sizeof(int)));
        if (!SetFileInformationByHandle(handle, 3, rename, (uint)rename.Length))
            throw Failure(target, Marshal.GetLastWin32Error());
    }

    internal static Identity FileIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw Failure("Could not prove the file identity", Marshal.GetLastWin32Error());
        return ToIdentity(info);
    }

    private static Identity ToIdentity(FileInformation info) => new(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);

    internal static FileStream ReadFile(string path, Identity? expected = null, bool exclusive = false,
        bool requireExactPath = false)
    {
        var handle = Open(path, GenericRead, exclusive ? FileShare.None : FileShare.Read, OpenExisting, NoFollow);
        try
        {
            var info = Inspect(handle);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Expected a regular file: {path}");
            if (info.Attributes.HasFlag(FileAttributes.Encrypted))
                throw new IOException($"Encrypted files require an EFS-aware backup: {path}");
            if (expected is not null && FileIdentity(handle) != expected)
                throw new IOException($"The source entry changed identity during the scan: {path}");
            if (requireExactPath && !string.Equals(FinalPath(handle), path, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The backup file name aliases another entry: {path}");
            return new FileStream(handle, FileAccess.Read, 128 * 1024);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static FileStream NewStream(string path)
    {
        var handle = Open(path, GenericRead | GenericWrite, FileShare.Read, CreateNew, NoFollow);
        return new FileStream(handle, FileAccess.ReadWrite, 128 * 1024);
    }

    internal static string JunctionTarget(string path)
    {
        using var link = Open(path, AttributesAccess, FileShare.Read, OpenExisting, DirectoryAccess | NoFollow);
        if (Inspect(link).Tag != JunctionTag)
            throw new IOException($"Expected a directory junction: {path}");
        using var target = Open(path, AttributesAccess, FileShare.Read, OpenExisting, DirectoryAccess);
        return FinalPath(target);
    }

    private static SafeFileHandle Open(string path, uint access, FileShare sharing, uint disposition, uint flags)
    {
        var handle = CreateFile(path, access, sharing, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw Failure(path, error);
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var output = new StringBuilder(512);
        var count = GetFinalPathNameByHandle(handle, output, (uint)output.Capacity, 1);
        if (count >= output.Capacity)
        {
            output.EnsureCapacity(checked((int)count + 1));
            count = GetFinalPathNameByHandle(handle, output, (uint)output.Capacity, 1);
        }
        if (count == 0 || count >= output.Capacity)
            throw Failure("Could not prove the folder is on a local Windows volume", Marshal.GetLastWin32Error());
        var result = output.ToString();
        if (result.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) &&
            result.IndexOf('}') == result.Length - 1)
            result += "\\";
        return result;
    }

    internal static IEnumerable<string> NamedStreams(string path)
    {
        var search = FindFirstStream(path, 0, out var info, 0);
        if (search == new IntPtr(-1))
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 38 or 87 or 50 or 1)
                yield break;
            throw Failure(path, error);
        }
        try
        {
            do
            {
                if (info.Name != "::$DATA")
                {
                    if (info.Name.Length <= 7 || info.Name[0] != ':' ||
                        !info.Name.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase) ||
                        info.Name.AsSpan(1, info.Name.Length - 7).IndexOfAny(':', '\\', '/') >= 0)
                        throw new IOException($"Unsupported alternate stream name on: {path}");
                    yield return info.Name;
                }
            }
            while (FindNextStream(search, out info));
            var error = Marshal.GetLastWin32Error();
            if (error != 38)
                throw Failure(path, error);
        }
        finally
        {
            FindClose(search);
        }
    }

    private static AttributeTag Inspect(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
            throw Failure("Could not inspect file attributes", Marshal.GetLastWin32Error());
        return info;
    }

    private static IOException Failure(string path, int code) =>
        new($"{new Win32Exception(code).Message} ({path})", unchecked((int)0x80070000 | code));

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public FileAttributes Attributes; public uint Tag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public int Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder output, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, byte[] info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStream(string path, int level, out StreamData info, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "FindNextStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStream(IntPtr search, out StreamData info);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr search);
}
