namespace ReallyGoodRobocopy.Core;

public sealed record BackupJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Source { get; init; } = "";
    public string Destination { get; init; } = "";
    public string[] Filters { get; init; } = [];
    public bool Enabled { get; init; } = true;
    public bool ResumeExistingBackup { get; init; }
    public bool FastComparison { get; init; }
    public bool Mirror { get; init; }
    public bool Junctions { get; init; }
    public string Label => string.IsNullOrWhiteSpace(Name) ? Source : Name;
}

public sealed record BackupSettings
{
    public BackupJob[] Jobs { get; init; } = [];
    public int DebounceSeconds { get; init; } = 3;
    public int ScanSeconds { get; init; } = 60;
    public int VerifyMinutes { get; init; } = 360;
    public bool Monitor { get; init; } = true;
    public bool Verbose { get; init; }

    public void Validate()
    {
        if (DebounceSeconds is < 1 or > 60 || ScanSeconds is < 5 or > 3600 ||
            VerifyMinutes is < 1 or > 1440)
            throw new ArgumentException("Use 1–60 seconds for the change delay, 5–3600 seconds for checks, and 1–1440 minutes for verification.");
        var ids = new HashSet<Guid>();
        foreach (var job in Jobs)
        {
            if (job.Id == Guid.Empty || !ids.Add(job.Id))
                throw new ArgumentException("Each backup job needs a unique identifier.");
            WindowsPaths.ValidateInput(job.Source);
            var destination = WindowsPaths.ValidateInput(job.Destination);
            if (destination.Length == 3)
                throw new ArgumentException("Choose a dedicated folder as the backup destination.");
            if (job.ResumeExistingBackup && job.Mirror)
                throw new ArgumentException("Resuming an existing backup requires keeping extra files in the destination.");
            if (job.Filters.Any(filter => string.IsNullOrWhiteSpace(filter) ||
                filter.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || filter is "." or ".."))
                throw new ArgumentException("Enter exclusion folder names, one per line, without paths or wildcards.");
        }
    }
}

public enum BackupChangeKind { Copied, Updated, Removed }

public sealed record BackupChange(BackupChangeKind Kind, string Path);

public sealed record BackupReport(Guid JobId, DateTimeOffset Time, string State, string Message,
    int Copied = 0, int Removed = 0, bool Verified = false)
{
    public IReadOnlyList<BackupChange> Changes { get; init; } = [];
}
