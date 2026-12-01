using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ReallyGoodRobocopy.Core;

var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
Console.WriteLine($"Fixture root: {fixture}");
var engine = new BackupEngine();
var passed = 0;
var failed = 0;

Check("Initial copy, exact case-insensitive filters, nested folders, binary, ZIP, empty files and Unicode", () =>
{
    var job = Job("initial") with { Filters = ["cache", "Some Games"] };
    Put(job.Source, "nested/文字 & [%].txt", "plain UTF-8 🎵");
    Put(job.Source, "Cache/ignored.txt", "skip");
    Put(job.Source, "nested/SOME GAMES/ignored.txt", "skip");
    Put(job.Source, "Cacheable/present.txt", "keep");
    Directory.CreateDirectory(Path.Combine(job.Source, "empty"));
    File.WriteAllBytes(Path.Combine(job.Source, "random.bin"), RandomNumberGenerator.GetBytes(2_500_003));
    File.WriteAllBytes(Path.Combine(job.Source, "empty.dat"), []);
    using (var zip = ZipFile.Open(Path.Combine(job.Source, "data.zip"), ZipArchiveMode.Create))
        zip.CreateEntryFromFile(Path.Combine(job.Source, "random.bin"), "random.bin");
    var before = HashTree(job.Source);
    var result = Ok(engine.Run(Settings(job), job.Id));
    Assert(result.Copied == 5, result.Message);
    Assert(Directory.Exists(Path.Combine(job.Destination, "empty")), "Empty folder missing");
    Assert(!Directory.Exists(Path.Combine(job.Destination, "Cache")), "Excluded folder was copied");
    Assert(!Directory.Exists(Path.Combine(job.Destination, "nested", "SOME GAMES")), "Nested excluded folder was copied");
    foreach (var entry in HashTree(job.Destination).Where(entry => entry.Key != ".really-good-robocopy.json"))
        Assert(before[entry.Key] == entry.Value, $"Hash mismatch for {entry.Key}");
    Assert(before.OrderBy(item => item.Key).SequenceEqual(HashTree(job.Source).OrderBy(item => item.Key)), "Source changed");
    Assert(Ok(engine.Run(Settings(job), job.Id)).Copied == 0, "Unchanged files were copied again");
});

Check("Same size and timestamp, backward timestamp and destination corruption", () =>
{
    var job = Job("hashes");
    Put(job.Source, "same.txt", "aaaa");
    var source = Path.Combine(job.Source, "same.txt");
    var target = Path.Combine(job.Destination, "same.txt");
    var timestamp = File.GetLastWriteTimeUtc(source);
    Ok(engine.Run(Settings(job), job.Id));
    File.WriteAllText(source, "bbbb");
    File.SetLastWriteTimeUtc(source, timestamp);
    Assert(Ok(engine.Run(Settings(job), job.Id, verify: false, changedPaths: ["same.txt"])).Copied == 1, "Same metadata update missed");
    File.WriteAllText(target, "cccc");
    File.SetLastWriteTimeUtc(target, timestamp);
    Assert(Ok(engine.Run(Settings(job), job.Id)).Copied == 1, "Destination corruption missed");
    File.WriteAllText(source, "dddd");
    File.SetLastWriteTimeUtc(source, timestamp.AddHours(-2));
    Assert(Ok(engine.Run(Settings(job), job.Id, verify: false)).Copied == 1, "Older update was ignored");
    Assert(Hash(source) == Hash(target), "Final content differs");
    File.SetLastWriteTimeUtc(source, timestamp);
    Assert(Ok(engine.Run(Settings(job), job.Id, verify: false)).Copied == 0, "Unchanged content was rewritten on timestamp-only change");
    Assert(Ok(engine.Run(Settings(job), job.Id, verify: false)).Copied == 0, "Unchanged content was rewritten on the next scan");
});

Check("Hash checks and completed copies report the file being processed", () =>
{
    var job = Job("activity-progress");
    Put(job.Source, "report.txt", "first");
    var details = new List<string>();
    var status = new List<string>();
    Ok(engine.Run(Settings(job), job.Id, progress: details.Add, status: status.Add));
    Assert(status.Any(message => message == "Full SHA-256 verification · 0 transferred · Copying and verifying: report.txt"), "Copy progress missing");
    Assert(!details.Any(message => message.StartsWith("Copying ")), "An attempted copy entered completed activity");
    Assert(details.Any(message => message == "Copied report.txt"), "Completed copy detail missing");
    status.Clear();
    Ok(engine.Run(Settings(job), job.Id, status: status.Add));
    Assert(status.Any(message => message == "Full SHA-256 verification · 0 transferred · Checking SHA-256: report.txt"), "Full hash progress missing");

    var fast = job with { FastComparison = true };
    var destination = Path.Combine(job.Destination, "report.txt");
    File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(destination).AddHours(-1));
    status.Clear();
    Assert(Ok(engine.Run(Settings(fast), fast.Id, verify: false, status: status.Add)).Copied == 0,
        "Fast comparison recopied a file after its contents matched");
    Assert(status.Any(message => message == "Fast comparison · 0 transferred · Checking SHA-256: report.txt"), "Fast file hash progress missing");
});

Check("GUID-suffixed folders remain ordinary paths and reports list actual file changes", () =>
{
    const string folder = "GodMode.{ED7BA470-8E54-465E-825C-99712043E01C}";
    var job = Job("guid-suffix") with { Mirror = true };
    var nested = Path.Combine(folder, "changed.txt");
    Put(job.Source, nested, "old");
    Put(job.Source, "removed.txt", "remove");
    var first = Ok(engine.Run(Settings(job), job.Id));
    Assert(first.Changes.Contains(new BackupChange(BackupChangeKind.Copied, nested)), "New copy was not reported");
    Put(job.Source, nested, "new");
    File.Delete(Path.Combine(job.Source, "removed.txt"));
    var second = Ok(engine.Run(Settings(job), job.Id));
    Assert(second.Changes.Count == 2 && second.Changes.Contains(new BackupChange(BackupChangeKind.Updated, nested)) &&
        second.Changes.Contains(new BackupChange(BackupChangeKind.Removed, "removed.txt")), "Run report missed an update or removal");
    Assert(File.ReadAllText(Path.Combine(job.Destination, nested)) == "new", "GUID-suffixed folder did not sync");
    Assert(Ok(engine.Run(Settings(job), job.Id)).Changes.Count == 0, "An unchanged file entered the report");
});

Check("Targeted checks update only notified files and fall back safely for directory changes", () =>
{
    var job = Job("targeted");
    Put(job.Source, "changed.txt", "initial");
    Put(job.Source, "unrelated.txt", "locked");
    Ok(engine.Run(Settings(job), job.Id));
    Put(job.Source, "changed.txt", "updated");
    using (File.Open(Path.Combine(job.Source, "unrelated.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var result = engine.Run(Settings(job), job.Id, verify: false, changedPaths: ["changed.txt"], targeted: true);
        Assert(result.State == "Up to date" && result.Copied == 1, result.Message);
    }
    Assert(File.ReadAllText(Path.Combine(job.Destination, "changed.txt")) == "updated", "Targeted update missed");
    Put(job.Source, "new-folder/nested.txt", "nested");
    Ok(engine.Run(Settings(job), job.Id, verify: false, changedPaths: ["new-folder"], targeted: true));
    Assert(File.Exists(Path.Combine(job.Destination, "new-folder", "nested.txt")), "Directory event did not trigger a full scan");
});

Check("NTFS alternate data streams copy and repair", () =>
{
    var job = Job("streams");
    Put(job.Source, "note.txt", "base");
    var source = Path.Combine(job.Source, "note.txt");
    var target = Path.Combine(job.Destination, "note.txt");
    File.WriteAllText(source + ":meta", "stream content");
    var before = Hash(source + ":meta");
    Ok(engine.Run(Settings(job), job.Id));
    Assert(Hash(target + ":meta") == before, "Stream was lost");
    File.WriteAllText(target + ":meta", "corrupted");
    Assert(Ok(engine.Run(Settings(job), job.Id)).Copied == 1, "Stream corruption missed");
    Assert(Hash(target + ":meta") == before && Hash(source + ":meta") == before, "Stream was not repaired or source changed");
});

Check("Additive retains deleted files, mirror prunes backup-only files and keeps filter subtrees", () =>
{
    var job = Job("mirror") with { Filters = ["Cache"] };
    Put(job.Source, "gone/old.txt", "preserve until mirror");
    Put(job.Source, "stay.txt", "source");
    Ok(engine.Run(Settings(job), job.Id));
    File.Delete(Path.Combine(job.Source, "gone", "old.txt"));
    Directory.Delete(Path.Combine(job.Source, "gone"));
    Ok(engine.Run(Settings(job), job.Id));
    Assert(File.Exists(Path.Combine(job.Destination, "gone", "old.txt")), "Additive pruned backup");
    Put(job.Destination, "old/Cache/leave.txt", "excluded");
    Put(job.Destination, "old/discard.txt", "extra");
    job = job with { Mirror = true };
    Assert(Ok(engine.Run(Settings(job), job.Id)).Removed == 3, "Unexpected mirror count");
    Assert(!Directory.Exists(Path.Combine(job.Destination, "gone")), "Nested backup-only directory survived");
    Assert(File.Exists(Path.Combine(job.Destination, "old", "Cache", "leave.txt")), "Mirror deleted excluded backup");
    Assert(File.ReadAllText(Path.Combine(job.Source, "stay.txt")) == "source", "Source changed");
});

Check("An unavailable source cannot prune an existing mirror", () =>
{
    var job = Job("offline") with { Mirror = true };
    Put(job.Source, "important.txt", "unique");
    Ok(engine.Run(Settings(job), job.Id));
    Directory.Move(job.Source, job.Source + "-offline");
    Bad(engine.Run(Settings(job), job.Id));
    Assert(File.Exists(Path.Combine(job.Destination, "important.txt")), "Mirror pruned offline source backup");
    Directory.Move(job.Source + "-offline", job.Source);
    Ok(engine.Run(Settings(job), job.Id));
});

Check("An unmounted unrelated source does not block a healthy job", () =>
{
    var online = Job("available-source");
    Put(online.Source, "online.txt", "available");
    var drive = "ZYXWVUTSRQPONMLKJIHGFED".First(letter =>
        new DriveInfo($@"{letter}:\").DriveType == DriveType.NoRootDirectory);
    var offline = Job("unmounted-source") with { Source = $@"{drive}:\AuditMissing", Enabled = false };
    var settings = Settings(online, offline);
    Assert(Ok(engine.Run(settings, online.Id)).Copied == 1, "Unrelated offline source blocked the job");
    offline = offline with { Enabled = true };
    Ok(engine.Run(Settings(online, offline), online.Id));
    Bad(engine.Run(Settings(online, offline), offline.Id));
    Assert(!Directory.Exists(offline.Destination), "An offline job created a destination");
});

Check("Locked or conflicted items are reported, preserve prior copies and suppress mirror pruning", () =>
{
    var job = Job("locked") with { Mirror = true };
    Put(job.Source, "locked.txt", "old content");
    Ok(engine.Run(Settings(job), job.Id));
    Put(job.Source, "locked.txt", "new content");
    Put(job.Destination, "keep.txt", "mirror can remove only after a good pass");
    using (File.Open(Path.Combine(job.Source, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Bad(engine.Run(Settings(job), job.Id));
    Assert(File.ReadAllText(Path.Combine(job.Destination, "locked.txt")) == "old content", "Good backup was lost");
    Assert(File.Exists(Path.Combine(job.Destination, "keep.txt")), "Pruned after copy failure");
    Ok(engine.Run(Settings(job), job.Id));
    Assert(File.ReadAllText(Path.Combine(job.Destination, "locked.txt")) == "new content", "Failed file did not recover");
    Assert(!File.Exists(Path.Combine(job.Destination, "keep.txt")), "Successful retry did not prune");
    Directory.CreateDirectory(Path.Combine(job.Destination, "conflict.txt"));
    Put(job.Source, "conflict.txt", "real file");
    Bad(engine.Run(Settings(job), job.Id));
    Assert(File.Exists(Path.Combine(job.Source, "conflict.txt")), "Type conflict modified source");
});

Check("Equal, nested, ancestor and cross-job overlaps are rejected before writes", () =>
{
    var job = Job("overlap") with { Mirror = true };
    Put(job.Source, "original.txt", "unchanged");
    var before = Hash(Path.Combine(job.Source, "original.txt"));
    foreach (var bad in new[] { job.Source, Path.Combine(job.Source, "inner"), Path.GetDirectoryName(job.Source)! })
    {
        var configuration = job with { Destination = bad };
        Bad(engine.Run(Settings(configuration), configuration.Id));
    }
    Assert(!Directory.Exists(Path.Combine(job.Source, "inner")), "Created a destination in a source");
    var other = Job("other") with { Source = job.Destination };
    Put(other.Source, "also-original.txt", "untouched");
    Bad(engine.Run(Settings(job, other), job.Id));
    Assert(File.Exists(Path.Combine(other.Source, "also-original.txt")), "Cross-job mirror removed another source");
    Assert(Hash(Path.Combine(job.Source, "original.txt")) == before, "Overlap changed source");
    var adjacent = Job("overlap-destination") with { Destination = Path.Combine(job.Destination, "sub") };
    Bad(engine.Run(Settings(job, adjacent), job.Id));
    var unrelated = Job("shared-source") with { Source = job.Source };
    Ok(engine.Run(Settings(job with { Mirror = false }, unrelated), unrelated.Id));
});

Check("Destination junctions and junction ancestors cannot lead writes or pruning to originals", () =>
{
    var job = Job("dest-junction") with { Mirror = true };
    Put(job.Source, "outside.txt", "source sentinel");
    var protectedFolder = Path.Combine(job.Source, "nested");
    Dir(protectedFolder);
    Put(protectedFolder, "victim.txt", "source victim");
    Ok(engine.Run(Settings(job), job.Id));
    Directory.Delete(Path.Combine(job.Destination, "nested"), recursive: true);
    Junction(Path.Combine(job.Destination, "nested"), protectedFolder);
    var before = Hash(Path.Combine(protectedFolder, "victim.txt"));
    Bad(engine.Run(Settings(job), job.Id));
    Assert(Hash(Path.Combine(protectedFolder, "victim.txt")) == before, "Destination junction modified source");
    var redirected = job with { Destination = Path.Combine(job.Destination, "nested", "child") };
    Bad(engine.Run(Settings(redirected), job.Id));
    Assert(!Directory.Exists(Path.Combine(protectedFolder, "child")), "Created through junction");
});

Check("Source junction opt-in, filters, external contents, loops and cross-job overlap", () =>
{
    var job = Job("source-junction");
    var linked = Dir(job.Source + "-linked");
    Put(linked, "linked.txt", "physical source");
    Junction(Path.Combine(job.Source, "Imported"), linked);
    Ok(engine.Run(Settings(job), job.Id));
    Assert(!Directory.Exists(Path.Combine(job.Destination, "Imported")), "Junction copied when disabled");
    job = job with { Junctions = true };
    Ok(engine.Run(Settings(job), job.Id));
    Assert(File.ReadAllText(Path.Combine(job.Destination, "Imported", "linked.txt")) == "physical source", "Junction content missing");
    Junction(Path.Combine(linked, "Loop"), job.Source);
    Bad(engine.Run(Settings(job), job.Id));
    Assert(!Directory.Exists(Path.Combine(job.Destination, "Imported", "Loop")), "Loop written");
    var other = Job("junction-other") with { Destination = linked, Mirror = true };
    Bad(engine.Run(Settings(job, other), other.Id));
    Assert(File.Exists(Path.Combine(linked, "linked.txt")), "Cross-job junction allowed deletion");
});

Check("Hard links to source files are left untouched during copy and mirror", () =>
{
    var job = Job("hardlink") with { Mirror = true };
    Put(job.Source, "original.txt", "immutable");
    Put(job.Source, "overwrite.txt", "different");
    var original = Path.Combine(job.Source, "original.txt");
    var before = Hash(original);
    Ok(engine.Run(Settings(job), job.Id));
    File.Delete(Path.Combine(job.Destination, "overwrite.txt"));
    Link(Path.Combine(job.Destination, "overwrite.txt"), original);
    Link(Path.Combine(job.Destination, "backup-only.txt"), original);
    Bad(engine.Run(Settings(job), job.Id));
    Assert(Hash(original) == before, "Overwrite hard link altered original bytes");
    Assert(Hash(Path.Combine(job.Destination, "overwrite.txt")) == before, "Overwrite hard link was replaced");
    File.Delete(Path.Combine(job.Destination, "overwrite.txt"));
    Bad(engine.Run(Settings(job), job.Id));
    Assert(Hash(original) == before, "Mirror altered source hard link");
    Assert(File.Exists(Path.Combine(job.Destination, "backup-only.txt")), "Mirror altered link count");
});

Check("Mirror adopts a populated backup and preserves legacy extras across restarts", () =>
{
    var job = Job("unowned") with { Mirror = true };
    Put(job.Source, "common.txt", "current source");
    Put(job.Source, "nested/later.txt", "tracked source");
    Put(job.Source, "match.txt", "same");
    Put(job.Destination, "common.txt", "old copy");
    Put(job.Destination, "nested/legacy.txt", "keep existing extra");
    Put(job.Destination, "legacy-tree/only.txt", "keep existing subtree");
    Put(job.Destination, "match.txt", "same");
    var originals = HashTree(job.Source);
    var first = Ok(engine.Run(Settings(job), job.Id, verify: false));
    Assert(first.Verified && first.Copied == 2 && first.Removed == 0, first.Message);
    Assert(originals.OrderBy(pair => pair.Key).SequenceEqual(HashTree(job.Source).OrderBy(pair => pair.Key)), "Adoption changed the original files");
    var reversed = job with { Source = job.Destination, Destination = job.Source };
    Bad(engine.Run(Settings(reversed), reversed.Id));
    var another = job with { Id = Guid.NewGuid() };
    Bad(engine.Run(Settings(another), another.Id));
    File.Delete(Path.Combine(job.Source, "nested", "later.txt"));
    var next = Ok(new BackupEngine().Run(Settings(job), job.Id));
    Assert(next.Removed == 1 && !File.Exists(Path.Combine(job.Destination, "nested", "later.txt")), next.Message);
    Assert(File.Exists(Path.Combine(job.Destination, "nested", "legacy.txt")) &&
           File.Exists(Path.Combine(job.Destination, "legacy-tree", "only.txt")), "Mirror removed entries protected at adoption");
});

Check("Ownership prevents a recreated source or copied destination from being mistaken for the original", () =>
{
    var job = Job("ownership") with { Mirror = true };
    Put(job.Source, "live.txt", "original");
    Ok(engine.Run(Settings(job), job.Id));
    Directory.Move(job.Source, job.Source + "-saved");
    Dir(job.Source);
    Bad(engine.Run(Settings(job), job.Id));
    Assert(File.Exists(Path.Combine(job.Destination, "live.txt")), "New source directory pruned prior backups");
    var otherJob = job with { Source = job.Source + "-saved" };
    Bad(engine.Run(Settings(otherJob), otherJob.Id));
    Assert(File.Exists(Path.Combine(job.Destination, "live.txt")), "Changing the saved source bypassed ownership");
    Directory.Delete(job.Source);
    Directory.Move(job.Source + "-saved", job.Source);
    var clonedDestination = Dir(job.Destination + "-copy");
    File.Copy(Path.Combine(job.Destination, ".really-good-robocopy.json"),
        Path.Combine(clonedDestination, ".really-good-robocopy.json"));
    Put(clonedDestination, "unique.txt", "unrelated original");
    var clonedJob = job with { Destination = clonedDestination };
    Bad(engine.Run(Settings(clonedJob), clonedJob.Id));
    Assert(File.Exists(Path.Combine(clonedDestination, "unique.txt")), "A copied marker let mirror prune a different destination");
});

Check("Additive mode automatically adopts an existing backup, skips matches, updates changed files and keeps extras", () =>
{
    var job = Job("resume-existing") with { Filters = ["Cache"] };
    Put(job.Source, "match.txt", "same");
    Put(job.Source, "nested/changed.txt", "new");
    Put(job.Source, "missing.txt", "missing");
    Put(job.Source, "Cache/ignored.txt", "filter");
    Put(job.Destination, "match.txt", "same");
    Put(job.Destination, "nested/changed.txt", "old");
    Put(job.Destination, "only-in-backup.txt", "keep");
    Put(job.Destination, "Cache/ignored.txt", "previous filtered content");
    var matching = Path.Combine(job.Destination, "match.txt");
    var changed = Path.Combine(job.Destination, "nested", "changed.txt");
    var master = Path.Combine(job.Source, "nested", "changed.txt");
    File.SetLastWriteTimeUtc(matching, File.GetLastWriteTimeUtc(matching).AddDays(-10));
    var matchingTime = File.GetLastWriteTimeUtc(matching);
    File.SetLastWriteTimeUtc(changed, File.GetLastWriteTimeUtc(master));
    var result = Ok(engine.Run(Settings(job), job.Id, verify: false));
    Assert(result.Verified && result.Copied == 2 && result.Removed == 0, result.Message);
    Assert(File.GetLastWriteTimeUtc(matching) == matchingTime, "Matching file was overwritten");
    Assert(Hash(changed) == Hash(master), "Changed file was missed despite matching metadata");
    Assert(File.ReadAllText(Path.Combine(job.Destination, "only-in-backup.txt")) == "keep", "Destination-only file was removed");
    Assert(File.ReadAllText(Path.Combine(job.Destination, "Cache", "ignored.txt")) == "previous filtered content", "Excluded backup was altered");
    Assert(Ok(engine.Run(Settings(job), job.Id)).Copied == 0, "An unchanged backup was recopied");
    Assert(File.Exists(Path.Combine(job.Destination, "only-in-backup.txt")), "Another additive run removed files");
});

Check("Fast comparison skips matching metadata, then full verification repairs hidden changes safely", () =>
{
    var job = Job("fast-resume") with { FastComparison = true };
    Put(job.Source, "same-metadata.txt", "good");
    Put(job.Destination, "same-metadata.txt", "bad!");
    var source = Path.Combine(job.Source, "same-metadata.txt");
    var destination = Path.Combine(job.Destination, "same-metadata.txt");
    File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
    var fast = Ok(engine.Run(Settings(job), job.Id, verify: false));
    Assert(fast.Copied == 0 && !fast.Verified && File.ReadAllText(destination) == "bad!", "Fast comparison did not use metadata");
    var verified = Ok(engine.Run(Settings(job), job.Id, verify: true));
    Assert(verified.Copied == 1 && verified.Verified && File.ReadAllText(destination) == "good", "Full verification missed hidden difference");
    Assert(File.ReadAllText(source) == "good", "The original was changed");
});

Check("A failed replacement keeps the current backup and a retry publishes the latest source", () =>
{
    var job = Job("replace-retry");
    Put(job.Source, "data.txt", "old1");
    Ok(engine.Run(Settings(job), job.Id));
    var backup = Path.Combine(job.Destination, "data.txt");
    File.SetAttributes(backup, FileAttributes.ReadOnly);
    Put(job.Source, "data.txt", "new1");
    try
    {
        Bad(engine.Run(Settings(job), job.Id));
        Assert(File.ReadAllText(backup) == "old1", "Failed replacement changed the backup");
    }
    finally { File.SetAttributes(backup, FileAttributes.Normal); }

    var restarted = new BackupEngine();
    Assert(Ok(restarted.Run(Settings(job), job.Id)).Copied == 1, "Retry did not publish a replacement");
    Assert(File.ReadAllText(backup) == "new1", "Retry did not use the latest source");
});

Check("A drive-letter alias cannot hide an overlap, and an aliased source root can be backed up", () =>
{
    var job = Job("drive-alias") with { Mirror = true };
    Put(job.Source, "original.txt", "fixture");
    var drive = Enumerable.Range('P', 11).Last(letter => (Native.GetLogicalDrives() & (1u << (letter - 'A'))) == 0);
    var alias = $"{(char)drive}:";
    var physical = @"\??\" + job.Source;
    Assert(Native.DefineDosDevice(1 | 8, alias, physical), $"Could not create fixture-only drive alias: {Marshal.GetLastWin32Error()}");
    try
    {
        Assert(File.Exists(alias + @"\original.txt"), "Alias does not point to this fixture");
        var invalid = job with { Destination = alias + @"\overlap" };
        var rejected = engine.Run(Settings(invalid), invalid.Id);
        Bad(rejected);
        Assert(rejected.Message.Contains("overlap", StringComparison.OrdinalIgnoreCase), rejected.Message);
        Assert(!Directory.Exists(Path.Combine(job.Source, "overlap")), "Alias allowed a source write");
        var valid = job with { Source = alias + @"\" };
        Ok(engine.Run(Settings(valid), valid.Id));
        Assert(Hash(Path.Combine(job.Source, "original.txt")) == Hash(Path.Combine(job.Destination, "original.txt")),
            "Aliased source copy differs");
    }
    finally
    {
        Assert(Native.DefineDosDevice(1 | 2 | 4 | 8, alias, physical), "Could not release fixture-only drive alias");
    }
});

Check("Extended Windows paths copy without truncating or rewriting content", () =>
{
    var job = Job("long-path");
    var name = Path.Combine(new string('a', 90), new string('b', 90), new string('c', 45) + ".txt");
    Put(job.Source, name, "long path backup");
    Assert(Path.Combine(job.Source, name).Length > 260, "Fixture must exceed MAX_PATH");
    Assert(Ok(engine.Run(Settings(job), job.Id)).Copied == 1, "Long file path was not copied");
    Assert(Hash(Path.Combine(job.Source, name)) == Hash(Path.Combine(job.Destination, name)), "Long file path hash differs");
    Assert(Ok(engine.Run(Settings(job), job.Id, verify: false)).Copied == 0, "Long file path was recopied");
});

Check("Mirror rechecks source absence after the copy stage", () =>
{
    var job = Job("source-churn") with { Mirror = true };
    Put(job.Source, "returning.txt", "original version");
    Ok(engine.Run(Settings(job), job.Id));
    File.Delete(Path.Combine(job.Source, "returning.txt"));
    Put(job.Source, "trigger.txt", "unrelated change");
    var report = engine.Run(Settings(job), job.Id, progress: message =>
    {
        if (message == "Copied trigger.txt")
            Put(job.Source, "returning.txt", "new version");
    });
    Bad(report);
    Assert(report.Removed == 0, "Mirror pruned a file that reappeared during the pass");
    Assert(File.ReadAllText(Path.Combine(job.Destination, "returning.txt")) == "original version", "Prior copy was lost");
    Ok(engine.Run(Settings(job), job.Id));
    Assert(File.ReadAllText(Path.Combine(job.Destination, "returning.txt")) == "new version", "Reappearing file was missed");
});

Check("Cancellation leaves the source and prior backup intact", () =>
{
    var job = Job("cancel") with { Mirror = true };
    Put(job.Source, "current.txt", "original data");
    Put(job.Destination, "old.txt", "prior backup");
    using var stop = new CancellationTokenSource();
    stop.Cancel();
    try
    {
        engine.Run(Settings(job), job.Id, cancellation: stop.Token);
        throw new Exception("Expected cancellation");
    }
    catch (OperationCanceledException) { }
    Assert(File.ReadAllText(Path.Combine(job.Source, "current.txt")) == "original data", "Cancelled run changed source");
    Assert(File.Exists(Path.Combine(job.Destination, "old.txt")), "Cancelled run removed backup");
});

await CheckAsync("Startup, burst changes, rename, both watchers and manual mode", async () =>
{
    var job = Job("monitor");
    Put(job.Source, "existing.txt", "preexisting");
    var reports = new ConcurrentQueue<BackupReport>();
    var settings = Settings(job) with { DebounceSeconds = 1, ScanSeconds = 5, VerifyMinutes = 1 };
    await using (var monitor = new BackupMonitor(settings, reports.Enqueue))
    {
        await Eventually(() => Exists("existing.txt"), "Initial reconcile");
        for (var n = 0; n < 20; n++)
            Put(job.Source, $"burst{n}.txt", $"event {n}");
        await Eventually(() => Enumerable.Range(0, 20).All(n => Exists($"burst{n}.txt")), "Burst reconcile");
        File.Move(Path.Combine(job.Source, "burst0.txt"), Path.Combine(job.Source, "renamed.txt"));
        await Eventually(() => Exists("renamed.txt"), "Rename reconcile");
        File.Delete(Path.Combine(job.Destination, "existing.txt"));
        await Eventually(() => Exists("existing.txt"), "Destination deletion repair");
        var locked = Path.Combine(job.Source, "new.txt");
        using (var stream = File.Open(locked, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(42);
            await Eventually(() => reports.Any(report => report.State == "Needs attention" && report.Message.Contains("new.txt")),
                "Report a sharing violation");
        }
        await Eventually(() => Exists("new.txt"), "Retry a locked file");
    }
    Put(job.Source, "manual.txt", "manual");
    await using (var paused = new BackupMonitor(settings with { Monitor = false }, reports.Enqueue))
    {
        await Task.Delay(1000);
        Assert(!Exists("manual.txt"), "Paused monitor ran automatically");
        paused.RequestBackup(job.Id);
        await Eventually(() => Exists("manual.txt"), "Manual run while paused");
    }

    bool Exists(string name) => File.Exists(Path.Combine(job.Destination, name));
});

await CheckAsync("Per-job watches isolate automatic work and stay idle between bursts", async () =>
{
    var watched = Job("per-job-watch") with { WatchChanges = true, FastComparison = true };
    var manual = Job("per-job-manual") with { WatchChanges = false };
    Put(watched.Source, "data.txt", "initial");
    Put(manual.Source, "manual.txt", "manual");
    var reports = new ConcurrentQueue<BackupReport>();
    var settings = Settings(watched, manual) with { Monitor = false, DebounceSeconds = 1, ScanSeconds = 5, VerifyMinutes = 1 };
    await using var monitor = new BackupMonitor(settings, reports.Enqueue);
    var target = Path.Combine(watched.Destination, "data.txt");
    await Eventually(() => File.Exists(target), "Explicit watch starts with legacy default off");
    for (var burst = 1; burst <= 4; burst++)
    {
        var content = new string('x', burst * 100);
        for (var change = 0; change < 25; change++) Put(watched.Source, "data.txt", content + change);
        await Eventually(() => File.Exists(target) && File.ReadAllText(target) == content + "24", "Latest burst reaches the destination");
    }
    await Task.Delay(2500);
    var before = reports.Count(report => report.JobId == watched.Id && report.State == "Checking");
    await Task.Delay(5500);
    Assert(reports.Count(report => report.JobId == watched.Id && report.State == "Checking") == before, "Healthy watchers caused repetitive scans while idle");
    Assert(!reports.Any(report => report.JobId == manual.Id), "Manual-only job ran automatically");
    monitor.RequestBackup(manual.Id);
    await Eventually(() => File.Exists(Path.Combine(manual.Destination, "manual.txt")), "Manual-only job remains runnable");
});

await CheckAsync("Destination watching repairs same-size, same-timestamp corruption before the next periodic check", async () =>
{
    var job = Job("destination-watch");
    Put(job.Source, "repair.txt", "good");
    var source = Path.Combine(job.Source, "repair.txt");
    var target = Path.Combine(job.Destination, "repair.txt");
    var reports = new ConcurrentQueue<BackupReport>();
    await using var monitor = new BackupMonitor(Settings(job) with { DebounceSeconds = 1, ScanSeconds = 60 }, reports.Enqueue);
    await Eventually(() => reports.Any(report => report.State == "Up to date"), "Initial reconcile");
    await Task.Delay(500);
    File.WriteAllText(target, "oops");
    File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    await Eventually(() => File.Exists(target) && Hash(target) == Hash(source), "Destination watcher content repair");
    await Task.Delay(2500);
    Assert(reports.Count(report => report.Copied > 0) == 2, "Unchanged files were rewritten");
    Assert(reports.Count(report => report.State == "Checking") <= 4, "Watcher triggered a backup loop");
});

await CheckAsync("Fast manual run and explicit full verification use the requested comparison", async () =>
{
    var job = Job("fast-monitor") with { FastComparison = true };
    Put(job.Source, "data.txt", "good");
    Ok(engine.Run(Settings(job), job.Id));
    var target = Path.Combine(job.Destination, "data.txt");
    var source = Path.Combine(job.Source, "data.txt");
    File.WriteAllText(target, "bad!");
    File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    var reports = new ConcurrentQueue<BackupReport>();
    await using var monitor = new BackupMonitor(Settings(job) with { Monitor = false }, reports.Enqueue);
    monitor.RequestBackup(job.Id);
    await Eventually(() => reports.Any(report => report.State == "Up to date"), "Fast manual check");
    Assert(File.ReadAllText(target) == "bad!", "Fast check unexpectedly performed full verification");
    monitor.RequestBackup(job.Id, verify: true);
    await Eventually(() => reports.Any(report => report.State == "Up to date" && report.Verified), "Explicit SHA-256 check");
    Assert(File.ReadAllText(target) == "good", "Explicit SHA-256 check failed to repair the destination");
});

await CheckAsync("A failed explicit SHA-256 request retries at full verification with monitoring off", async () =>
{
    var job = Job("full-retry") with { FastComparison = true };
    Put(job.Source, "data.txt", "good");
    Ok(engine.Run(Settings(job), job.Id));
    var source = Path.Combine(job.Source, "data.txt");
    var destination = Path.Combine(job.Destination, "data.txt");
    File.WriteAllText(destination, "bad!");
    File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
    var reports = new ConcurrentQueue<BackupReport>();
    await using var monitor = new BackupMonitor(Settings(job) with { Monitor = false, ScanSeconds = 5 }, reports.Enqueue);
    using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        monitor.RequestBackup(job.Id, verify: true);
        await Eventually(() => reports.Any(report => report.State == "Needs attention"), "Locked file verification");
    }
    await Eventually(() => reports.Any(report => report.State == "Up to date" && report.Verified), "Full SHA-256 retry");
    Assert(File.ReadAllText(destination) == "good", "Retry skipped a same-metadata difference");
});

await CheckAsync("Detailed activity can change during a manual backup without losing its completion", async () =>
{
    var job = Job("live-detail");
    Put(job.Source, "data.txt", "payload");
    var reports = new ConcurrentQueue<BackupReport>();
    using var copyStarting = new ManualResetEventSlim();
    using var resume = new ManualResetEventSlim();
    await using var monitor = new BackupMonitor(Settings(job) with { Monitor = false }, report =>
    {
        reports.Enqueue(report);
        if (report.State == "Progress" && report.Message == "Full SHA-256 verification · 0 transferred · Copying and verifying: data.txt")
        {
            copyStarting.Set();
            resume.Wait(TimeSpan.FromSeconds(5));
        }
    });
    monitor.RequestBackup(job.Id);
    try
    {
        Assert(copyStarting.Wait(TimeSpan.FromSeconds(5)), "Manual copy never started");
        monitor.SetVerbose(true);
    }
    finally { resume.Set(); }
    await Eventually(() => reports.Any(report => report.State == "Up to date"), "Manual job completion");
    Assert(!reports.Any(report => report.State == "Detail" && report.Message == "Copying data.txt"), "An attempted copy entered completed activity");
    Assert(reports.Any(report => report.State == "Detail" && report.Message == "Copied data.txt"), "Copy completion was not reported");
});

await CheckAsync("A persistent manual failure stops after one automatic retry", async () =>
{
    var job = Job("bounded-retry");
    Put(job.Source, "locked.txt", "dummy");
    var reports = new ConcurrentQueue<BackupReport>();
    using var locked = File.Open(Path.Combine(job.Source, "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
    await using var monitor = new BackupMonitor(Settings(job) with { Monitor = false, ScanSeconds = 5 }, reports.Enqueue);
    monitor.RequestBackup(job.Id);
    await Eventually(() => reports.Count(report => report.State == "Needs attention") == 2, "Initial failure and one retry");
    await Task.Delay(TimeSpan.FromSeconds(6));
    Assert(reports.Count(report => report.State == "Checking") == 2, "A persistent failure restarted the job again");
});

await CheckAsync("Periodic comparison catches changes below an external source junction", async () =>
{
    var job = Job("check-fallback") with { Junctions = true };
    var external = Dir(job.Source + "-external");
    Put(external, "file.txt", "initial");
    Junction(Path.Combine(job.Source, "Link"), external);
    var reports = new ConcurrentQueue<BackupReport>();
    await using var monitor = new BackupMonitor(Settings(job) with { DebounceSeconds = 60, ScanSeconds = 5 }, reports.Enqueue);
    await Eventually(() => reports.Any(report => report.State == "Up to date"), "Initial reconcile");
    Put(external, "file.txt", "changed");
    await Eventually(() => File.ReadAllText(Path.Combine(job.Destination, "Link", "file.txt")) == "changed",
        "Periodic reconcile without waiting for the watcher deadline");
});

await CheckAsync("Inactive jobs skip startup, both kinds of manual requests and direct engine calls", async () =>
{
    var active = Job("enabled-control");
    var inactive = Job("inactive") with { Enabled = false };
    Put(active.Source, "active.txt", "enabled fixture");
    Put(inactive.Source, "inactive.txt", "inactive fixture");
    var settings = Settings(active, inactive);
    var reports = new ConcurrentQueue<BackupReport>();
    var direct = engine.Run(settings, inactive.Id);
    Assert(direct.State == "Inactive" && !Directory.Exists(inactive.Destination), "Direct call ran an inactive job");
    await using var monitor = new BackupMonitor(settings, reports.Enqueue);
    await Eventually(() => reports.Any(report => report.JobId == active.Id && report.State == "Up to date"), "Enabled startup");
    monitor.RequestBackup(inactive.Id);
    monitor.RequestBackup();
    await Eventually(() => reports.Count(report => report.JobId == active.Id && report.State == "Up to date") >= 2, "Enabled manual run");
    Assert(!reports.Any(report => report.JobId == inactive.Id) && !Directory.Exists(inactive.Destination),
        "Monitoring or a manual request ran an inactive job");
    var overlapping = active with { Destination = Path.Combine(inactive.Source, "nested") };
    Bad(engine.Run(Settings(overlapping, inactive), overlapping.Id));
    Assert(!Directory.Exists(overlapping.Destination), "An inactive source lost overlap protection");
});

Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

BackupJob Job(string name)
{
    var scope = Dir(Path.Combine(fixture, name));
    return new BackupJob { Name = name, Source = Dir(Path.Combine(scope, "source")), Destination = Path.Combine(scope, "destination") };
}

static string Dir(string path) => Directory.CreateDirectory(path).FullName;

static BackupSettings Settings(params BackupJob[] jobs) => new() { Jobs = jobs };

static string Hash(string file)
{
    using var input = File.OpenRead(file);
    return Convert.ToHexString(SHA256.HashData(input));
}

static Dictionary<string, string> HashTree(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
    .ToDictionary(file => Path.GetRelativePath(folder, file), Hash);

static BackupReport Ok(BackupReport report)
{
    Assert(report.State == "Up to date", report.Message);
    return report;
}

static void Bad(BackupReport report) => Assert(report.State == "Needs attention", $"Expected an error, received {report.State}");

static void Assert(bool success, string message)
{
    if (!success)
        throw new Exception(message);
}

static void Put(string root, string name, string content)
{
    var path = Path.Combine(root, name);
    Dir(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
}

static void Junction(string link, string target)
{
    using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
    })!;
    var result = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
    process.WaitForExit();
    Assert(process.ExitCode == 0, result);
}

static void Link(string link, string original) =>
    Assert(Native.CreateHardLink(link, original, IntPtr.Zero), $"Hard link fixture failed: {Marshal.GetLastWin32Error()}");

static async Task Eventually(Func<bool> condition, string message)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
    try
    {
        while (!condition())
            await Task.Delay(100, timeout.Token);
    }
    catch (OperationCanceledException) { throw new Exception($"Timed out: {message}"); }
}

void Check(string name, Action test) => CheckAsync(name, () => { test(); return Task.CompletedTask; }).GetAwaiter().GetResult();

async Task CheckAsync(string name, Func<Task> test)
{
    try
    {
        await test();
        passed++;
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception error)
    {
        failed++;
        Console.WriteLine($"FAIL  {name}\n      {error}");
    }
}

static class Native
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateHardLink(string link, string existing, IntPtr reserved);

    [DllImport("kernel32.dll")]
    internal static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DefineDosDevice(uint flags, string name, string target);
}
