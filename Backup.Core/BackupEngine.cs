using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace ReallyGoodRobocopy.Core;

public sealed class BackupEngine
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const string OwnerFile = ".really-good-robocopy.json";
    private const string VersionsFolder = ".really-good-robocopy-versions";
    private const int MetadataCacheLimit = 8192;
    private const int MaxOwnershipBytes = 16 * 1024 * 1024;
    private sealed record SourceEntry(string Path, bool Directory, WindowsPaths.Identity Id, bool Excluded = false);
    private sealed record Ownership(Guid Job, string Source, WindowsPaths.Identity SourceId, string Destination,
        WindowsPaths.Identity DestinationId, string[]? ProtectedExtras = null, Guid? ProtectedMirrorJob = null);
    private sealed record Extra(string Path, string Relative, bool Directory, WindowsPaths.Identity Id);
    private sealed record FileStamp(WindowsPaths.Identity Source, DateTime SourceTime,
        WindowsPaths.Identity Target, DateTime TargetTime, long Size);
    private sealed class UnsafeLayoutException(string message) : IOException(message);
    private readonly SemaphoreSlim runLock = new(1, 1);
    private readonly Dictionary<string, FileStamp> matchingContent = new(Names);
    internal static bool IsInternalDestinationPath(string relative)
    {
        var name = Path.GetFileName(relative);
        return Names.Equals(relative, OwnerFile) || WindowsPaths.Within(relative, VersionsFolder) ||
            (name.Length == 45 && name.StartsWith(".rgr-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name.AsSpan(5, 32), "N", out _));
    }

    public BackupReport Run(BackupSettings settings, Guid jobId, bool verify = true,
        IReadOnlyCollection<string>? changedPaths = null, CancellationToken cancellation = default,
        Action<string>? progress = null, Action<string>? status = null, bool targeted = false)
    {
        runLock.Wait(cancellation);
        try
        {
            return RunLocked(settings, jobId, verify, changedPaths ?? [], cancellation, progress, status, targeted);
        }
        finally { runLock.Release(); }
    }

    private BackupReport RunLocked(BackupSettings settings, Guid jobId, bool verify,
        IReadOnlyCollection<string> changedPaths, CancellationToken cancellation, Action<string>? progress, Action<string>? status, bool targeted)
    {
        var pins = new List<SafeFileHandle>();
        var errors = new List<string>();
        var changes = new List<BackupChange>();
        var copied = 0;
        var removed = 0;
        try
        {
            settings.Validate();
            var job = settings.Jobs.Single(item => item.Id == jobId);
            if (!job.Enabled)
                return Result(jobId, "Inactive", "Enable this job before running a backup.", 0, 0, false);
            var sources = new Dictionary<Guid, string>();
            var destinations = new Dictionary<Guid, string>();
            foreach (var item in settings.Jobs)
            {
                cancellation.ThrowIfCancellationRequested();
                try { sources[item.Id] = WindowsPaths.Resolve(item.Source, pins); }
                catch (IOException error) when (item.Id != jobId &&
                    WindowsPaths.IsUnavailableDrive(item.Source, error)) { }
                catch (IOException error) { throw new IOException($"Source for {item.Label}: {error.Message}", error); }
                try { destinations[item.Id] = WindowsPaths.Resolve(item.Destination, pins); }
                catch (IOException) when (item.Id != jobId) { }
            }

            var source = sources[jobId];
            var destination = destinations[jobId];
            if (sources.Values.Any(path => WindowsPaths.Overlap(destination, path)) ||
                destinations.Any(pair => pair.Key != jobId && WindowsPaths.Overlap(destination, pair.Value)))
                throw new IOException("The destination overlaps a configured source or another backup destination.");

            var filters = new HashSet<string>(job.Filters, Names) { "$Recycle.Bin", "System Volume Information" };
            var protectedDestinations = destinations.Values.ToArray();
            foreach (var other in settings.Jobs.Where(item => item.Id != jobId && item.Junctions && sources.ContainsKey(item.Id)))
            {
                var issues = new List<string>();
                var otherFilters = new HashSet<string>(other.Filters, Names) { "$Recycle.Bin", "System Volume Information" };
                ScanSource(sources[other.Id], "", other, otherFilters, protectedDestinations, new HashSet<string>(Names),
                    null, issues, cancellation, null);
                if (issues.Count > 0)
                    throw new UnsafeLayoutException($"Could not verify junctions in {other.Label}: {ErrorSummary(issues)}");
            }
            var manifest = new Dictionary<string, SourceEntry>(Names);
            targeted = targeted && !verify && !job.Mirror && !job.Junctions && changedPaths.Count > 0 &&
                TryScanChangedFiles(source, changedPaths, filters, manifest, pins);
            if (!targeted)
            {
                manifest.Clear();
                ScanSource(source, "", job, filters, protectedDestinations, new HashSet<string>(Names),
                    manifest, errors, cancellation, progress);
            }
            if (errors.Count > 0 && (manifest.Count == 0 || job.Junctions))
                return Result(jobId, "Needs attention", ErrorSummary(errors), copied, removed, false);
            if (manifest.ContainsKey(OwnerFile) || manifest.ContainsKey(VersionsFolder))
                throw new IOException("The source root contains a name reserved for backup ownership or previous versions.");
            cancellation.ThrowIfCancellationRequested();

            // Nothing below this point writes outside the physically resolved destination.
            destination = WindowsPaths.ResolvePhysical(destination, pins, create: true);
            if (sources.Values.Any(path => WindowsPaths.Overlap(destination, path)) ||
                destinations.Any(pair => pair.Key != jobId && WindowsPaths.Overlap(destination, pair.Value)))
                throw new IOException("The destination changed during validation.");
            using var sourceRoot = WindowsPaths.OpenDirectory(source);
            using var destinationRoot = WindowsPaths.OpenDirectory(destination);
            string[] ProtectExistingExtras()
            {
                if (errors.Count != 0)
                    throw new IOException("A complete source scan is required to adopt an existing mirror.");
                var existingExtras = new List<Extra>();
                ScanExtras(destination, "", filters, manifest, existingExtras, cancellation, inspectOnly: true);
                return existingExtras.Select(extra => extra.Relative).ToArray();
            }
            using var ownership = BindDestination(destination, new(job.Id, source, WindowsPaths.FileIdentity(sourceRoot),
                destination, WindowsPaths.FileIdentity(destinationRoot)), targeted,
                job.Mirror ? ProtectExistingExtras : null, out var adoptedExisting, out var protectedExtras);
            verify |= adoptedExisting && !job.FastComparison;
            var comparison = verify ? "Full SHA-256 verification" : job.FastComparison ? "Fast comparison" : "Routine check";
            Action<string>? fileStatus = status is null ? null : message => status($"{comparison} · {copied} transferred · {message}");
            var dirty = new HashSet<string>(changedPaths, Names);
            using var sourceDirectory = new DirectoryLease();
            using var destinationDirectory = new DirectoryLease();
            foreach (var (relative, entry) in manifest)
            {
                cancellation.ThrowIfCancellationRequested();
                if (entry.Excluded)
                    continue;
                try
                {
                    var target = Path.Combine(destination, relative);
                    if (entry.Directory)
                    {
                        destinationDirectory.Hold(target, create: true);
                        continue;
                    }
                    sourceDirectory.Hold(Path.GetDirectoryName(entry.Path)!);
                    destinationDirectory.Hold(Path.GetDirectoryName(target)!, create: true);
                    var change = CopyFile(entry, target, relative, verify || WasChanged(relative, dirty), cancellation, fileStatus);
                    if (change is { } kind)
                    {
                        copied++;
                        changes.Add(new(kind, relative));
                        progress?.Invoke($"Copied {relative}");
                    }
                }
                catch (Exception error) when (IsFileError(error))
                {
                    errors.Add($"{relative}: {error.Message}");
                }
            }
            sourceDirectory.Dispose();
            destinationDirectory.Dispose();

            if (job.Mirror && errors.Count == 0 && !adoptedExisting)
            {
                var extras = new List<Extra>();
                ScanExtras(destination, "", filters, manifest, extras, cancellation, protectedExtras);
                foreach (var extra in extras)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (SourceNowContains(source, extra.Relative, manifest))
                        throw new IOException($"The source changed during mirror cleanup near {extra.Relative}. It will be checked again.");
                }
                foreach (var extra in extras)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (SourceNowContains(source, extra.Relative, manifest))
                        throw new IOException($"The source changed during mirror cleanup near {extra.Relative}. It will be checked again.");
                    if (RemoveExtra(extra))
                    {
                        removed++;
                        changes.Add(new(BackupChangeKind.Removed, extra.Relative));
                        progress?.Invoke($"Removed backup-only entry {extra.Relative}");
                    }
                }
            }
            if (errors.Count > 0)
                return Result(jobId, "Needs attention", ErrorSummary(errors), copied, removed, false) with { Changes = changes };
            var summary = $"{copied} transferred, {removed} removed.";
            if (job.Mirror && protectedExtras.Count > 0)
                summary += " Destination-only entries present at adoption are protected.";
            return Result(jobId, "Up to date", summary, copied, removed, verify) with { Changes = changes };
        }
        catch (Exception error) when (IsFileError(error) || error is ArgumentException or InvalidOperationException)
        {
            errors.Add(error.Message);
            return Result(jobId, "Needs attention", ErrorSummary(errors), copied, removed, false) with { Changes = changes };
        }
        finally { DisposePins(pins); }
    }

    private static bool TryScanChangedFiles(string source, IReadOnlyCollection<string> paths,
        HashSet<string> filters, Dictionary<string, SourceEntry> manifest, List<SafeFileHandle> pins)
    {
        foreach (var relative in paths)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
                return false;
            var parts = relative.Split('\\');
            if (parts.Any(part => part.Length == 0 || part is "." or ".." || filters.Contains(part)))
                return false;
            var path = Path.Combine(source, relative);
            try
            {
                var parent = WindowsPaths.ResolvePhysical(Path.GetDirectoryName(path)!, pins);
                pins.Add(WindowsPaths.OpenDirectory(parent));
                var info = WindowsPaths.Entry(path);
                if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    return false;
                AddSource(manifest, relative, new(path, false, info.Id));
            }
            catch (Exception error) when (IsFileError(error))
            {
                return false;
            }
        }
        return true;
    }

    private static FileStream BindDestination(string destination, Ownership expected, bool targeted,
        Func<string[]>? protectExistingExtras, out bool adoptedExisting, out HashSet<string> protectedExtras)
    {
        var marker = Path.Combine(destination, OwnerFile);
        adoptedExisting = false;
        protectedExtras = new(Names);
        if (WindowsPaths.AttributesIfPresent(marker) is null)
        {
            if (targeted)
                throw new IOException("The backup registration changed. A full check is required.");
            adoptedExisting = Directory.EnumerateFileSystemEntries(destination).Any();
            if (adoptedExisting && protectExistingExtras is not null)
            {
                var extras = protectExistingExtras();
                protectedExtras.UnionWith(extras);
                if (extras.Length > 0)
                {
                    // Older versions must refuse this marker rather than ignore its protections.
                    expected = expected with { Job = Guid.Empty, ProtectedMirrorJob = expected.Job, ProtectedExtras = extras };
                }
            }
            var data = JsonSerializer.SerializeToUtf8Bytes(expected);
            if (data.Length > MaxOwnershipBytes)
                throw new IOException("The list of existing mirror entries is too large to register safely.");
            var output = WindowsPaths.NewStream(marker);
            try
            {
                output.Write(data);
                output.Flush(flushToDisk: true);
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        var input = WindowsPaths.ReadFile(marker, exclusive: true);
        try
        {
            var stored = input.Length <= MaxOwnershipBytes ? JsonSerializer.Deserialize<Ownership>(input) : null;
            if (stored is null ||
                (stored.ProtectedMirrorJob is not null && (stored.Job != Guid.Empty || stored.ProtectedExtras is not { Length: > 0 })) ||
                (stored with { Job = stored.ProtectedMirrorJob ?? stored.Job, ProtectedExtras = null, ProtectedMirrorJob = null }) != expected)
                throw new IOException("This destination belongs to a different job or folder identity. Choose a new empty destination.");
            if (stored.ProtectedExtras is not null) protectedExtras.UnionWith(stored.ProtectedExtras);
            return input;
        }
        catch (JsonException error)
        {
            input.Dispose();
            throw new IOException("The destination ownership marker is invalid. Choose a new empty destination.", error);
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private static void ScanSource(string folder, string relative, BackupJob job, HashSet<string> filters,
        IEnumerable<string> destinations, HashSet<string> ancestors, Dictionary<string, SourceEntry>? manifest,
        List<string> errors, CancellationToken cancellation, Action<string>? progress, bool parentPinned = false)
    {
        var pins = new List<SafeFileHandle>();
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!parentPinned)
                folder = WindowsPaths.ResolvePhysical(folder, pins);
            pins.Add(WindowsPaths.OpenDirectory(folder));
            if (!ancestors.Add(folder))
                throw new IOException($"A junction loops back to an ancestor: {folder}");
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path);
                    var child = Path.Combine(relative, name);
                    try
                    {
                        var (attributes, tag, id) = WindowsPaths.Entry(path);
                        var directory = attributes.HasFlag(FileAttributes.Directory);
                        var reparse = attributes.HasFlag(FileAttributes.ReparsePoint);
                        if ((directory && filters.Contains(name)) ||
                            (reparse && (!job.Junctions || !directory || tag != WindowsPaths.JunctionTag)))
                        {
                            AddSource(manifest, child, new(path, directory, id, Excluded: true));
                            if (reparse && (!directory || (job.Junctions && tag != WindowsPaths.JunctionTag)))
                                errors.Add($"{child}: Unsupported source reparse point. Its backup was left untouched.");
                            if (!reparse || (directory && !job.Junctions))
                                progress?.Invoke($"Skipped {child}");
                            continue;
                        }
                        var actual = reparse ? WindowsPaths.JunctionTarget(path) : path;
                        if (reparse && destinations.Any(destination => WindowsPaths.Overlap(actual, destination)))
                            throw new UnsafeLayoutException($"A source junction overlaps a backup destination: {child}");
                        if (reparse)
                            id = WindowsPaths.Entry(actual).Id;
                        AddSource(manifest, child, new(actual, directory, id));
                        if (directory)
                            ScanSource(actual, child, job, filters, destinations, ancestors, manifest, errors, cancellation,
                                progress, parentPinned: !reparse);
                    }
                    catch (Exception error) when (IsFileError(error) && error is not UnsafeLayoutException)
                    {
                        errors.Add($"{child}: {error.Message}");
                    }
                }
            }
            finally { ancestors.Remove(folder); }
        }
        catch (Exception error) when (IsFileError(error) && error is not UnsafeLayoutException)
        {
            errors.Add($"{relative}: {error.Message}");
        }
        finally { DisposePins(pins); }
    }

    private static void AddSource(Dictionary<string, SourceEntry>? manifest, string path, SourceEntry entry)
    {
        if (manifest is not null && !manifest.TryAdd(path, entry))
            throw new IOException($"Names differing only by case cannot be backed up safely: {path}");
    }

    private static bool WasChanged(string path, HashSet<string> dirty)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (dirty.Contains(current))
                return true;
        }
        return false;
    }

    private BackupChangeKind? CopyFile(SourceEntry entry, string target, string relative, bool verify,
        CancellationToken cancellation, Action<string>? status)
    {
        var source = entry.Path;
        using var original = WindowsPaths.ReadFile(source, entry.Id);
        var writeTime = File.GetLastWriteTimeUtc(original.SafeFileHandle);
        var targetAttributes = WindowsPaths.AttributesIfPresent(target);
        WindowsPaths.Identity? targetId = null;
        if (targetAttributes is { } attributes)
        {
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"The backup path is occupied by a directory or reparse point: {target}");
            using var existing = WindowsPaths.ReadFile(target, requireExactPath: true);
            targetId = WindowsPaths.FileIdentity(existing.SafeFileHandle);
            var targetTime = File.GetLastWriteTimeUtc(existing.SafeFileHandle);
            if (original.Length == existing.Length)
            {
                if (!verify && writeTime == targetTime)
                    return null;
                var stamp = new FileStamp(entry.Id, writeTime, targetId.Value, targetTime, original.Length);
                if (!verify && matchingContent.TryGetValue(target, out var checkedStamp) && stamp == checkedStamp)
                    return null;
                status?.Invoke($"Checking SHA-256: {relative}");
                if (StreamsMatch(source, original, target, existing, cancellation))
                {
                    if (writeTime != targetTime)
                    {
                        if (matchingContent.Count >= MetadataCacheLimit)
                            matchingContent.Clear();
                        matchingContent[target] = stamp;
                    }
                    return null;
                }
            }
        }

        status?.Invoke($"Copying and verifying: {relative}");
        WriteVerifiedFile(source, original, target, targetId, cancellation);
        matchingContent.Remove(target);
        return targetId is null ? BackupChangeKind.Copied : BackupChangeKind.Updated;
    }

    private static void WriteVerifiedFile(string source, FileStream original, string target,
        WindowsPaths.Identity? targetId, CancellationToken cancellation)
    {
        var stage = Path.Combine(Path.GetDirectoryName(target)!, $".rgr-{Guid.NewGuid():N}.partial");
        WindowsPaths.Identity? stageId = null;
        var published = false;
        try
        {
            using (var staged = WindowsPaths.NewStream(stage))
            {
                stageId = WindowsPaths.FileIdentity(staged.SafeFileHandle);
                CopyAndVerify(original, staged, cancellation);
                foreach (var stream in WindowsPaths.NamedStreams(source))
                {
                    using var input = WindowsPaths.ReadFile(source + stream);
                    using var output = WindowsPaths.NewStream(stage + stream);
                    CopyAndVerify(input, output, cancellation);
                }
                File.SetCreationTimeUtc(staged.SafeFileHandle, File.GetCreationTimeUtc(original.SafeFileHandle));
                File.SetLastWriteTimeUtc(staged.SafeFileHandle, File.GetLastWriteTimeUtc(original.SafeFileHandle));
            }
            cancellation.ThrowIfCancellationRequested();
            if (WindowsPaths.AttributesIfPresent(target) is { } current)
            {
                if (targetId is null)
                    throw new IOException($"A new backup entry appeared during copy: {target}");
                if ((current & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException($"The backup path changed during copy: {target}");
                WindowsPaths.RequireSingleLink(target, targetId);
            }
            WindowsPaths.PublishStage(stage, stageId!.Value, target, replace: targetId is not null);
            published = true;
        }
        finally
        {
            if (!published && stageId is not null && WindowsPaths.AttributesIfPresent(stage) is not null)
                WindowsPaths.RemoveBackupEntry(stage, directory: false, stageId);
        }
    }

    private static bool StreamsMatch(string sourcePath, FileStream source, string targetPath, FileStream target,
        CancellationToken cancellation)
    {
        if (!Digest(source, cancellation).AsSpan().SequenceEqual(Digest(target, cancellation)))
            return false;
        var expected = new HashSet<string>(WindowsPaths.NamedStreams(sourcePath), Names);
        if (!expected.SetEquals(WindowsPaths.NamedStreams(targetPath)))
            return false;
        foreach (var stream in expected)
        {
            using var left = WindowsPaths.ReadFile(sourcePath + stream);
            using var right = WindowsPaths.ReadFile(targetPath + stream);
            if (!Digest(left, cancellation).AsSpan().SequenceEqual(Digest(right, cancellation)))
                return false;
        }
        return true;
    }

    private static byte[] Digest(Stream stream, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Transfer(stream, null, hash, cancellation);
        return hash.GetHashAndReset();
    }

    private static void CopyAndVerify(FileStream input, FileStream output, CancellationToken cancellation)
    {
        input.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Transfer(input, output, hash, cancellation);
        output.Flush(flushToDisk: true);
        output.Position = 0;
        if (!hash.GetHashAndReset().AsSpan().SequenceEqual(Digest(output, cancellation)))
            throw new IOException("Staged backup failed SHA-256 verification.");
    }

    private static void Transfer(Stream input, Stream? output, IncrementalHash hash, CancellationToken cancellation)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                var count = input.Read(buffer);
                if (count == 0)
                    return;
                hash.AppendData(buffer, 0, count);
                output?.Write(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool ScanExtras(string folder, string relative, HashSet<string> filters,
        Dictionary<string, SourceEntry> manifest, List<Extra> extras, CancellationToken cancellation,
        IReadOnlySet<string>? protectedExtras = null, bool inspectOnly = false)
    {
        using var pin = WindowsPaths.OpenDirectory(folder);
        var allExtra = true;
        foreach (var path in Directory.EnumerateFileSystemEntries(folder))
        {
            cancellation.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            var child = Path.Combine(relative, name);
            if (relative.Length == 0 && (Names.Equals(name, OwnerFile) || Names.Equals(name, VersionsFolder)))
                continue;
            if (protectedExtras?.Contains(child) == true)
            {
                allExtra = false;
                continue;
            }
            var info = WindowsPaths.Entry(path);
            var directory = info.Attributes.HasFlag(FileAttributes.Directory);
            manifest.TryGetValue(child, out var source);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Mirror cleanup paused at a destination reparse point: {child}");
            if (source?.Excluded == true || (directory && filters.Contains(name)))
            {
                allExtra = false;
                continue;
            }
            if (source is not null && source.Directory != directory)
                throw new IOException($"The source and backup have different entry types: {child}");
            var canRemove = !directory || ScanExtras(path, child, filters, manifest, extras, cancellation, protectedExtras, inspectOnly);
            if (source is null && canRemove)
            {
                if (!directory && !inspectOnly)
                    WindowsPaths.RequireSingleLink(path);
                extras.Add(new(path, child, directory, info.Id));
            }
            else
                allExtra = false;
        }
        return allExtra;
    }

    private static bool SourceNowContains(string source, string relative, Dictionary<string, SourceEntry> manifest)
    {
        // Resolve against the last known real source directory, including a followed junction.
        var firstMissing = relative;
        for (var parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (manifest.TryGetValue(parent, out var entry))
            {
                var pins = new List<SafeFileHandle>();
                try
                {
                    var realParent = WindowsPaths.ResolvePhysical(entry.Path, pins);
                    using var pin = WindowsPaths.OpenDirectory(realParent);
                    if (WindowsPaths.FileIdentity(pin) != entry.Id)
                        throw new IOException($"The source directory changed during mirror cleanup: {parent}");
                    return WindowsPaths.AttributesIfPresent(Path.Combine(realParent, Path.GetFileName(firstMissing))) is not null;
                }
                finally { DisposePins(pins); }
            }
            firstMissing = parent;
        }
        return WindowsPaths.AttributesIfPresent(Path.Combine(source, Path.GetFileName(firstMissing))) is not null;
    }

    private static bool RemoveExtra(Extra extra)
    {
        var pins = new List<SafeFileHandle>();
        try
        {
            WindowsPaths.ResolvePhysical(Path.GetDirectoryName(extra.Path)!, pins);
            var attributes = WindowsPaths.AttributesIfPresent(extra.Path);
            if (attributes is null)
                return false;
            if (attributes.Value.HasFlag(FileAttributes.ReparsePoint) ||
                attributes.Value.HasFlag(FileAttributes.Directory) != extra.Directory)
                throw new IOException($"The backup entry changed during mirror cleanup: {extra.Relative}");
            WindowsPaths.RemoveBackupEntry(extra.Path, extra.Directory, extra.Id);
            return true;
        }
        finally { DisposePins(pins); }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or System.Security.SecurityException;

    private static string ErrorSummary(List<string> errors) =>
        string.Join(Environment.NewLine, errors.Take(12)) +
        (errors.Count > 12 ? $"{Environment.NewLine}… and {errors.Count - 12} more." : "");

    private static BackupReport Result(Guid job, string state, string message, int copied, int removed, bool verified) =>
        new(job, DateTimeOffset.Now, state, message, copied, removed, verified);

    private static void DisposePins(List<SafeFileHandle> pins)
    {
        for (var index = pins.Count - 1; index >= 0; index--)
            pins[index].Dispose();
    }

    private sealed class DirectoryLease : IDisposable
    {
        private readonly List<SafeFileHandle> pins = [];
        private string? path;

        public void Hold(string folder, bool create = false)
        {
            if (Names.Equals(path, folder))
                return;
            Dispose();
            var actual = WindowsPaths.ResolvePhysical(folder, pins, create);
            if (!Names.Equals(folder, actual))
                throw new IOException($"The folder changed identity: {folder}");
            pins.Add(WindowsPaths.OpenDirectory(actual));
            path = folder;
        }

        public void Dispose()
        {
            DisposePins(pins);
            pins.Clear();
            path = null;
        }
    }
}
