namespace ReallyGoodRobocopy.Core;

public sealed class BackupMonitor : IAsyncDisposable
{
    private sealed class WatchState(BackupJob job, bool watch)
    {
        public BackupJob Job { get; } = job;
        public bool Watch { get; } = watch;
        public FileSystemWatcher? SourceWatcher { get; set; }
        public FileSystemWatcher? DestinationWatcher { get; set; }
        public bool Running { get; set; }
        public bool Reopen { get; set; }
        public bool Force { get; set; }
        public bool ForceVerify { get; set; }
        public bool RetriedFailure { get; set; }
        public long Due { get; set; } = long.MaxValue;
        public long FirstChange { get; set; } = long.MaxValue;
        public long NextCheck { get; set; }
        public long NextVerify { get; set; }
        public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly BackupSettings settings;
    private readonly Action<BackupReport> publish;
    private readonly BackupEngine engine = new();
    private readonly WatchState[] states;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly Task worker;
    private volatile bool verbose;

    public BackupMonitor(BackupSettings settings, Action<BackupReport> publish, bool paused = false)
    {
        settings.Validate();
        this.settings = settings;
        this.publish = publish;
        verbose = settings.Verbose;
        states = settings.Jobs.Where(job => job.Enabled).Select(job => new WatchState(job, !paused && settings.Watches(job))).ToArray();
        worker = Task.Run(Pump);
    }

    public void SetVerbose(bool enabled) => verbose = enabled;

    public void RequestBackup(Guid? jobId = null, bool verify = false)
    {
        lock (gate)
        {
            foreach (var state in states.Where(state => jobId is null || state.Job.Id == jobId))
            {
                state.Force = true;
                state.ForceVerify |= verify;
                state.Due = 0;
                state.RetriedFailure = false;
            }
        }
    }

    private async Task Pump()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
        try
        {
            do
            {
                foreach (var state in states)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var now = Environment.TickCount64;
                    bool verify;
                    bool periodic;
                    string[] changed;
                    lock (gate)
                    {
                        periodic = false;
                        if (state.Watch && (now >= state.NextCheck || state.Reopen))
                        {
                            var initial = state.NextCheck == 0;
                            var missingWatcher = state.SourceWatcher is null || state.DestinationWatcher is null;
                            RefreshWatchers(state);
                            periodic = initial || missingWatcher || state.Job.Junctions || state.SourceWatcher is null || state.DestinationWatcher is null;
                            state.NextCheck = now + settings.ScanSeconds * 1000L;
                        }
                        var scheduledVerify = state.Watch && now >= state.NextVerify &&
                            (state.NextVerify != 0 || !state.Job.FastComparison);
                        if (!periodic && !scheduledVerify && now < state.Due)
                            continue;
                        verify = state.ForceVerify || (state.Force && !state.Job.FastComparison) || scheduledVerify;
                        changed = state.Paths.ToArray();
                        state.Paths.Clear();
                        state.Due = long.MaxValue;
                        state.FirstChange = long.MaxValue;
                        state.Force = false;
                        state.ForceVerify = false;
                        state.Running = true;
                    }
                    try
                    {
                        var checking = verify ? "Full SHA-256 verification" :
                            state.Job.FastComparison ? "Fast comparison · Checking file metadata" : "Checking for changes";
                        Publish(new(state.Job.Id, DateTimeOffset.Now, "Checking", checking));
                        var lastStatus = 0L;
                        var report = engine.Run(settings, state.Job.Id, verify, changed, stop.Token,
                            message =>
                            {
                                if (verbose && (message.StartsWith("Copied ", StringComparison.Ordinal) ||
                                    message.StartsWith("Removed backup-only entry ", StringComparison.Ordinal)))
                                    Publish(new(state.Job.Id, DateTimeOffset.Now, "Detail", message));
                            },
                            message =>
                            {
                                var nowStatus = Environment.TickCount64;
                                if (nowStatus - lastStatus < 250) return;
                                lastStatus = nowStatus;
                                Publish(new(state.Job.Id, DateTimeOffset.Now, "Progress", message));
                            }, targeted: !periodic && !verify);
                        if (state.Watch && (verify || state.NextVerify == 0))
                            state.NextVerify = Environment.TickCount64 + settings.VerifyMinutes * 60_000L;
                        lock (gate)
                        {
                            if (report.State == "Up to date") state.RetriedFailure = false;
                            if (report.State == "Needs attention" && (verify || !periodic) && !state.RetriedFailure && state.Due != 0)
                            {
                                state.RetriedFailure = true;
                                state.Force = true;
                                state.ForceVerify |= verify;
                                state.Due = Math.Min(state.Due, Environment.TickCount64 + settings.ScanSeconds * 1000L);
                            }
                        }
                        Publish(report);
                    }
                    finally
                    {
                        lock (gate)
                        {
                            state.Running = false;
                            if (!stop.IsCancellationRequested && state.Watch && state.DestinationWatcher is null)
                                state.DestinationWatcher = UpdateWatcher(state, null, destination: true);
                        }
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            foreach (var state in states)
            {
                state.SourceWatcher?.Dispose();
                state.DestinationWatcher?.Dispose();
            }
        }
    }

    private void RefreshWatchers(WatchState state)
    {
        state.SourceWatcher = UpdateWatcher(state, state.SourceWatcher, destination: false);
        state.DestinationWatcher = UpdateWatcher(state, state.DestinationWatcher, destination: true);
        state.Reopen = false;
    }

    private FileSystemWatcher? UpdateWatcher(WatchState state, FileSystemWatcher? current, bool destination)
    {
        var folder = destination ? state.Job.Destination : state.Job.Source;
        if (current is not null && !state.Reopen && Directory.Exists(folder))
            return current;
        current?.Dispose();
        if (!Directory.Exists(folder))
            return null;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                    NotifyFilters.Size | NotifyFilters.Attributes,
                InternalBufferSize = 32 * 1024
            };
            watcher.Created += (_, args) => Mark(state, args.Name, destination);
            watcher.Changed += (_, args) => Mark(state, args.Name, destination);
            watcher.Deleted += (_, args) => Mark(state, args.Name, destination);
            watcher.Renamed += (_, args) =>
            {
                Mark(state, args.OldName, destination);
                Mark(state, args.Name, destination);
            };
            watcher.Error += (_, _) => Mark(state, null, destination);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            watcher?.Dispose();
            return null;
        }
    }

    private void Mark(WatchState state, string? path, bool destination)
    {
        lock (gate)
        {
            if (path is not null)
            {
                var stream = path.IndexOf(':');
                if (stream >= 0)
                    path = path[..stream];
                // A destination event during our own pass is covered by the periodic check.
                if (destination && (state.Running || BackupEngine.IsInternalDestinationPath(path)))
                    return;
                var parent = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(parent))
                {
                    var name = Path.GetFileName(parent);
                    if (state.Job.Filters.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                        name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                        return;
                    parent = Path.GetDirectoryName(parent);
                }
            }
            if (path is null || state.Paths.Count >= 4096)
            {
                state.Reopen |= path is null;
                state.Force = true;
                state.ForceVerify = true;
                state.Paths.Clear();
            }
            else if (!state.Force)
                state.Paths.Add(path);
            if (state.Due != 0)
            {
                var now = Environment.TickCount64;
                var delay = settings.DebounceSeconds * 1000L;
                state.FirstChange = Math.Min(state.FirstChange, now);
                state.Due = Math.Min(state.FirstChange + 4 * delay, now + delay);
            }
        }
    }

    private void Publish(BackupReport report)
    {
        try { publish(report); }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            // A closing UI may stop accepting callbacks while the worker is shutting down.
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await worker.ConfigureAwait(false);
        stop.Dispose();
    }
}
