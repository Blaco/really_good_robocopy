using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Win32;
using ReallyGoodRobocopy.Core;
using Forms = System.Windows.Forms;

namespace ReallyGoodRobocopy.App;
public partial class MainWindow : Window
{
    private sealed record SettingsDocument(string Format, BackupSettings Settings, WindowPosition? WindowPosition = null);
    private sealed record WindowPosition(double Left, double Top, double Width, double Height, bool Maximized);
    private const string SettingsFormat = "ReallyGoodRobocopy/1";
    private readonly string settingsPath;
    private BackupSettings settings = new();
    private WindowPosition? windowPosition;
    private BackupMonitor? monitor;
    private readonly Forms.NotifyIcon tray;
    private readonly Dictionary<Guid, BackupReport> lastReports = new();
    private sealed record ActivityRun(string Summary, BackupReport Report);
    private System.Windows.Point dragStart;
    private Guid? dragJob;
    private BackupJob? draftJob;
    private JobDropLine? dropLine;
    private bool paused, quitting, busy, selecting, startupEnabled;
    private bool loadingSettings = true;
    private const string RunName = "Really Good Robocopy";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly JsonSerializerOptions json = new() { WriteIndented = true };

    public MainWindow(string path, bool isolated)
    {
        InitializeComponent();
        settingsPath = path;
        try
        {
            if (File.Exists(path))
            {
                var document = JsonSerializer.Deserialize<SettingsDocument>(File.ReadAllText(path));
                if (document is not { Format: SettingsFormat, Settings: not null })
                    throw new InvalidDataException("Choose an app settings file or a new profile location.");
                settings = document.Settings;
                windowPosition = document.WindowPosition;
            }
            settings.Validate();
            if (!File.Exists(path)) WriteSettings(settings);
        }
        catch (Exception ex) { throw new InvalidDataException($"Could not load settings from {path}. The file was not changed.\n\n{ex.Message}", ex); }
        RestorePosition();
        MonitorBox.IsChecked = settings.Monitor; VerboseBox.IsChecked = settings.Verbose;
        DebounceBox.Text = settings.DebounceSeconds.ToString(); ScanBox.Text = settings.ScanSeconds.ToString(); VerifyBox.Text = settings.VerifyMinutes.ToString();
        if (isolated)
        {
            StartupBox.IsEnabled = false;
            StartupBox.ToolTip = "Windows startup is available in the default profile.";
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            StartupBox.IsChecked = startupEnabled = key?.GetValue(RunName) is string;
        }
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        menu.Items.Add("Pause / resume monitoring", null, async (_, _) => await Dispatcher.InvokeAsync(TogglePause));
        menu.Items.Add("Run all jobs", null, (_, _) => Dispatcher.Invoke(() => RequestBackup(null)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, async (_, _) => await Dispatcher.InvokeAsync(ExitAsync));
        using var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/robot.ico"))!.Stream;
        using var icon = new System.Drawing.Icon(iconStream);
        tray = new Forms.NotifyIcon { Text = "Really Good Robocopy", Icon = (System.Drawing.Icon)icon.Clone(), ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        RefreshJobs(null);
        StartMonitor();
        loadingSettings = false;
    }
    internal void ShowWindow()
    {
        if (quitting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    private void StartMonitor()
    {
        var hasEnabledJobs = settings.Jobs.Any(job => job.Enabled);
        if (hasEnabledJobs)
        {
            monitor = new BackupMonitor(settings with { Monitor = settings.Monitor && !paused },
                report => Dispatcher.BeginInvoke(() => Receive(report)));
            StatusText.Text = settings.Monitor && !paused
                ? "Monitoring is active"
                : (paused ? "Monitoring paused" : "Monitoring is off") + " · Manual runs are available";
        }
        else StatusText.Text = settings.Jobs.Length > 0 ? "All saved jobs are inactive" : "Add a job to get started";
        PauseButton.IsEnabled = settings.Monitor && hasEnabledJobs;
        PauseButton.Content = paused ? "Resume monitoring" : "Pause monitoring";
    }
    private void Receive(BackupReport report)
    {
        if (quitting) return;
        var job = settings.Jobs.FirstOrDefault(j => j.Id == report.JobId);
        if (job is not { Enabled: true }) return;
        if (report.State is "Checking" or "Progress")
        {
            if (report.State == "Checking") LiveChanges.Items.Clear();
            LiveStatus.Text = $"{job.Label} · {report.Message}";
            StatusText.Text = $"{job.Label}: {report.Message}";
            StatusText.ToolTip = StatusText.Text;
            return;
        }
        if (report.State == "Detail")
        {
            LiveChanges.Items.Insert(0, report.Message);
            if (LiveChanges.Items.Count > 100) LiveChanges.Items.RemoveAt(LiveChanges.Items.Count - 1);
            return;
        }

        lastReports.TryGetValue(report.JobId, out var prior);
        lastReports[report.JobId] = report;
        var updated = report.Changes.Count(change => change.Kind == BackupChangeKind.Updated);
        var counts = $"{report.Copied - updated} copied · {updated} updated · {report.Removed} removed";
        StatusText.Text = $"{job.Label} · {report.State} · {counts}";
        StatusText.ToolTip = StatusText.Text;
        LiveStatus.Text = $"{job.Label} · {report.State} · {counts}";
        if (report.Changes.Count == 0 && prior?.State == report.State && prior.Message == report.Message && !report.Verified)
            return;
        var followLatest = ActivityList.SelectedIndex <= 0;
        var run = new ActivityRun($"{report.Time:MMM d, h:mm:ss tt} · {job.Label} · {report.State}\n{counts}", report);
        ActivityList.Items.Insert(0, run);
        if (followLatest) ActivityList.SelectedItem = run;
        if (ActivityList.Items.Count > 50)
            ActivityList.Items.RemoveAt(ActivityList.Items.Count - 1);
    }

    private void Activity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var report = (ActivityList.SelectedItem as ActivityRun)?.Report;
        ActivityChanges.ItemsSource = report?.Changes;
        ActivityChangeHeading.Text = report is null ? "Select a run to see its file changes." :
            report.Changes.Count == 0 ? "No files changed in this run." : "Files changed in this run";
        ActivityIssue.Text = report?.State == "Needs attention" ? report.Message : "";
        ActivityIssues.Visibility = ActivityIssue.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (ActivityList.SelectedItem is not ActivityRun run) return;
        var lines = new List<string> { run.Summary, "", "File changes:" };
        if (run.Report.Changes.Count == 0) lines.Add("None");
        else lines.AddRange(run.Report.Changes.Select(change => $"{change.Kind}: {change.Path}"));
        if (run.Report.State == "Needs attention") { lines.Add(""); lines.Add("Issues: " + run.Report.Message); }
        try { System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, lines)); }
        catch (System.Runtime.InteropServices.ExternalException) { StatusText.Text = "Could not access the clipboard. Try again."; }
    }
    private void RefreshJobs(Guid? selected)
    {
        if (draftJob is not null && !settings.Jobs.Any(job => job.Id == draftJob.Id))
        {
            var index = JobsList.Items.Cast<BackupJob>().TakeWhile(job => job.Id != draftJob.Id).Count();
            if ((JobsList.SelectedItem as BackupJob)?.Id == draftJob.Id) draftJob = ReadJobEditor(draftJob);
            var jobs = settings.Jobs.ToList();
            jobs.Insert(Math.Min(index, jobs.Count), draftJob);
            ShowJobs(jobs.ToArray(), selected);
            return;
        }
        draftJob = null;
        ShowJobs(settings.Jobs, selected);
    }
    private void ShowJobs(BackupJob[] jobs, Guid? selected)
    {
        selecting = true;
        try
        {
            JobsList.ItemsSource = jobs;
            JobsList.SelectedItem = jobs.FirstOrDefault(j => j.Id == selected) ?? jobs.FirstOrDefault();
        }
        finally { selecting = false; }
        LoadJob();
    }
    private void LoadJob()
    {
        var job = JobsList.SelectedItem as BackupJob;
        if (job is not null && job.Id == draftJob?.Id) job = draftJob;
        Editor.IsEnabled = job is not null;
        NameBox.Text = job?.Name ?? ""; SourceBox.Text = job?.Source ?? ""; DestinationBox.Text = job?.Destination ?? "";
        FiltersBox.Text = job is null ? "" : string.Join(", ", job.Filters);
        ShowJobOptions(job);
        UpdateJobDetailsAction();
        if (job is { Enabled: false }) StatusText.Text = $"{job.Label}: Inactive";
        else if (job is not null && lastReports.TryGetValue(job.Id, out var report)) StatusText.Text = $"{job.Label}: {report.State} — {report.Message.Replace(Environment.NewLine, " ")}";
    }
    private void Jobs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (selecting) return;
        if (draftJob is not null && e.RemovedItems.OfType<BackupJob>().Any(job => job.Id == draftJob.Id))
            draftJob = ReadJobEditor(draftJob);
        LoadJob();
    }
    private void Jobs_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        dragStart = e.GetPosition(JobsList);
        var item = ItemsControl.ContainerFromElement(JobsList, e.OriginalSource as DependencyObject) as ListBoxItem;
        dragJob = (item?.DataContext as BackupJob)?.Id;
    }
    private void Jobs_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (busy || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || dragJob is not Guid id) return;
        var point = e.GetPosition(JobsList);
        if (Math.Abs(point.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragJob = null;
        try { System.Windows.DragDrop.DoDragDrop(JobsList, new System.Windows.DataObject("RgrJobId", id.ToString()), System.Windows.DragDropEffects.Move); }
        finally { ClearDropLine(); }
    }
    private void Jobs_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        var target = GetDropTarget(e);
        e.Effects = target is null ? System.Windows.DragDropEffects.None : System.Windows.DragDropEffects.Move;
        if (target is { } hit)
        {
            if (dropLine?.AdornedElement != hit.Row || dropLine.After != hit.After)
            {
                ClearDropLine();
                if (AdornerLayer.GetAdornerLayer(hit.Row) is { } layer)
                {
                    dropLine = new JobDropLine(hit.Row, hit.After) { IsHitTestVisible = false };
                    layer.Add(dropLine);
                }
            }
        }
        else ClearDropLine();
        e.Handled = true;
    }
    private void Jobs_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        var p = e.GetPosition(JobsList);
        if (!new Rect(JobsList.RenderSize).Contains(p)) ClearDropLine();
    }
    private void ClearDropLine()
    {
        if (dropLine is null) return;
        AdornerLayer.GetAdornerLayer(dropLine.AdornedElement)?.Remove(dropLine);
        dropLine = null;
    }
    private sealed class JobDropLine(ListBoxItem row, bool after) : Adorner(row)
    {
        public bool After { get; } = after;
        protected override void OnRender(System.Windows.Media.DrawingContext drawing)
        {
            var size = AdornedElement.RenderSize;
            var y = After ? size.Height - 2 : 2;
            var pen = new System.Windows.Media.Pen(System.Windows.SystemColors.HighlightBrush, 3);
            drawing.DrawLine(pen, new(4, y), new(size.Width - 4, y));
        }
    }
    private (Guid Id, Guid Target, ListBoxItem Row, bool After)? GetDropTarget(System.Windows.DragEventArgs e)
    {
        if (busy || !Guid.TryParse(e.Data.GetData("RgrJobId") as string, out var id)) return null;
        var row = ItemsControl.ContainerFromElement(JobsList, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (row?.DataContext is not BackupJob job || job.Id == id) return null;
        return (id, job.Id, row, e.GetPosition(row).Y >= row.ActualHeight / 2);
    }
    private void Jobs_Drop(object sender, System.Windows.DragEventArgs e)
    {
        ClearDropLine();
        if (GetDropTarget(e) is not { } hit) return;
        var (id, target, _, after) = hit;
        var jobs = JobsList.Items.Cast<BackupJob>().ToList();
        var from = jobs.FindIndex(j => j.Id == id);
        if (from < 0) return;
        var moved = jobs[from];
        jobs.RemoveAt(from);
        var to = jobs.FindIndex(j => j.Id == target) + (after ? 1 : 0);
        if (to == from) return;
        jobs.Insert(to, moved);
        if (draftJob is not null && (JobsList.SelectedItem as BackupJob)?.Id == draftJob.Id)
            draftJob = ReadJobEditor(draftJob);
        try
        {
            var saved = jobs.Where(j => j.Id != draftJob?.Id).ToArray();
            var savedOrderChanged = !saved.SequenceEqual(settings.Jobs);
            if (savedOrderChanged)
            {
                var next = settings with { Jobs = saved };
                WriteSettings(next);
                settings = next;
            }
            ShowJobs(jobs.ToArray(), id);
            StatusText.Text = savedOrderChanged ? "Job order saved." : "Position updated. Save the new job to keep its position.";
        }
        catch (Exception error) { selecting = false; Error(error.Message); }
        e.Handled = true;
    }
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        // A new job remains a draft until saved; it never reaches the engine with empty paths.
        if (draftJob is null)
        {
            draftJob = new BackupJob { Name = "New backup" };
            var jobs = settings.Jobs.ToList();
            jobs.Insert(JobsList.SelectedIndex < 0 ? jobs.Count : JobsList.SelectedIndex + 1, draftJob);
            ShowJobs(jobs.ToArray(), draftJob.Id);
        }
        else if ((JobsList.SelectedItem as BackupJob)?.Id != draftJob.Id)
            JobsList.SelectedItem = JobsList.Items.Cast<BackupJob>().First(j => j.Id == draftJob.Id);
        JobsList.ScrollIntoView(JobsList.SelectedItem);
        NameBox.SelectAll(); NameBox.Focus();
    }
    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (JobsList.SelectedItem is not BackupJob job || busy) return;
        if (job.Id == draftJob?.Id) { draftJob = null; RefreshJobs(null); return; }
        if (System.Windows.MessageBox.Show(this, $"Remove the job ‘{job.Label}’? Its source and backup files will be left in place.", "Remove job", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await ApplyAsync(settings with { Jobs = settings.Jobs.Where(j => j.Id != job.Id).ToArray() }, null);
    }
    private void JobDetails_Changed(object sender, TextChangedEventArgs e) => UpdateJobDetailsAction();

    private void UpdateJobDetailsAction()
    {
        if (JobDetailsButton is null || FiltersBox is null) return;
        var job = JobsList.SelectedItem as BackupJob;
        var isDraft = job is not null && job.Id == draftJob?.Id;
        var edited = job is not null && (NameBox.Text.Trim() != job.Name || SourceBox.Text.Trim() != job.Source ||
            DestinationBox.Text.Trim() != job.Destination || !ReadFilters().SequenceEqual(job.Filters));
        JobDetailsActions.Visibility = isDraft || edited ? Visibility.Visible : Visibility.Collapsed;
        JobDetailsButton.Content = isDraft ? "Create job" : "Apply job details";
        JobDetailsButton.IsEnabled = !string.IsNullOrWhiteSpace(SourceBox.Text) && !string.IsNullOrWhiteSpace(DestinationBox.Text);
    }

    private async void JobOptions_Click(object sender, RoutedEventArgs e)
    {
        if (busy || JobsList.SelectedItem is not BackupJob old) return;
        if (old.Id == draftJob?.Id)
        {
            draftJob = ReadJobEditor(old);
            return;
        }
        var job = ReadJobOptions(old);
        if (job == old) return;
        if (job.Mirror && !old.Mirror && !ConfirmMirror())
        {
            ShowJobOptions(old);
            return;
        }

        // Options apply to the saved folder pair. Keep any pending edits in the editor.
        var details = (NameBox.Text, SourceBox.Text, DestinationBox.Text, FiltersBox.Text);
        var jobs = settings.Jobs.Select(item => item.Id == job.Id ? job : item).ToArray();
        if (!await ApplyAsync(settings with { Jobs = jobs }, job.Id))
        {
            ShowJobOptions(old);
            return;
        }
        (NameBox.Text, SourceBox.Text, DestinationBox.Text, FiltersBox.Text) = details;
        StatusText.Text = "Job options saved.";
    }

    private async void ApplyJobDetails_Click(object sender, RoutedEventArgs e)
    {
        if (JobsList.SelectedItem is not BackupJob old || busy) return;
        var job = ReadJobEditor(old);
        if (job.Mirror && (old.Id == draftJob?.Id || !string.Equals(old.Source, job.Source, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(old.Destination, job.Destination, StringComparison.OrdinalIgnoreCase)) && !ConfirmMirror()) return;
        var jobs = JobsList.Items.Cast<BackupJob>().Where(j => j.Id == job.Id || j.Id != draftJob?.Id)
            .Select(j => j.Id == job.Id ? job : j).ToArray();
        await ApplyAsync(settings with { Jobs = jobs }, job.Id);
    }

    private bool ConfirmMirror() => System.Windows.MessageBox.Show(this,
        "Mirror mode can permanently delete files and folders in the destination that are absent from the source. When adopting an existing backup, RGR protects destination-only entries already present.\n\nOnly use a dedicated backup folder. Apply mirror mode to this folder pair?",
        "Confirm mirror mode", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private void ShowJobOptions(BackupJob? job)
    {
        EnabledBox.IsChecked = job?.Enabled == true;
        FastComparisonBox.IsChecked = job?.FastComparison == true;
        MirrorRadio.IsChecked = job?.Mirror == true;
        AdditiveRadio.IsChecked = job?.Mirror != true;
        JunctionBox.IsChecked = job?.Junctions == true;
    }

    private string[] ReadFilters() => FiltersBox.Text.Split([',','\r','\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private BackupJob ReadJobEditor(BackupJob job) => ReadJobOptions(job) with
    {
        Name = NameBox.Text.Trim(), Source = SourceBox.Text.Trim(), Destination = DestinationBox.Text.Trim(), Filters = ReadFilters()
    };

    private BackupJob ReadJobOptions(BackupJob job) => job with
    {
        Enabled = EnabledBox.IsChecked == true, Mirror = MirrorRadio.IsChecked == true,
        Junctions = JunctionBox.IsChecked == true, FastComparison = FastComparisonBox.IsChecked == true
    };
    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (!int.TryParse(DebounceBox.Text, out var debounce) || !int.TryParse(ScanBox.Text, out var scan) || !int.TryParse(VerifyBox.Text, out var verify)) { Error("Enter whole numbers for the monitoring intervals."); return; }
        var next = settings with { Monitor = MonitorBox.IsChecked == true, Verbose = VerboseBox.IsChecked == true, DebounceSeconds = debounce, ScanSeconds = scan, VerifyMinutes = verify };
        if (next != settings && !await ApplyAsync(next, (JobsList.SelectedItem as BackupJob)?.Id))
            return;
        if (StartupBox.IsEnabled && (StartupBox.IsChecked == true) != startupEnabled)
        {
            try
            {
                SetStartup(StartupBox.IsChecked == true);
                startupEnabled = StartupBox.IsChecked == true;
            }
            catch (Exception ex)
            {
                StartupBox.IsChecked = startupEnabled;
                Error(ex.Message);
            }
        }
    }
    private void Verbose_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingSettings || busy) return;
        var enabled = VerboseBox.IsChecked == true;
        if (enabled == settings.Verbose) return;
        try
        {
            var next = settings with { Verbose = enabled };
            WriteSettings(next);
            settings = next;
            monitor?.SetVerbose(enabled);
        }
        catch (Exception error)
        {
            VerboseBox.IsChecked = settings.Verbose;
            Error(error.Message);
        }
    }
    private void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Could not find the app executable.");
            key.SetValue(RunName, $"\"{exe}\" --tray");
        }
        else key.DeleteValue(RunName, false);
    }
    private async Task<bool> ApplyAsync(BackupSettings next, Guid? selected)
    {
        try
        {
            next.Validate();
            busy = true;
            IsEnabled = false;
            if (monitor is not null)
            {
                await monitor.DisposeAsync();
                monitor = null;
            }
            WriteSettings(next);
            settings = next; RefreshJobs(selected); StartMonitor();
            return true;
        }
        catch (Exception ex)
        {
            Error(ex.Message);
            if (monitor is null)
                StartMonitor();
            return false;
        }
        finally { busy = false; IsEnabled = true; }
    }

    private void WriteSettings(BackupSettings next) => WriteSettings(next, windowPosition);

    private void WriteSettings(BackupSettings next, WindowPosition? position)
    {
        var directory = Path.GetDirectoryName(settingsPath)!;
        Directory.CreateDirectory(directory);
        var hasSavedSettings = File.Exists(settingsPath);
        if (hasSavedSettings)
        {
            if (File.GetAttributes(settingsPath).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Use a regular file for app settings.");
            var current = JsonSerializer.Deserialize<SettingsDocument>(File.ReadAllText(settingsPath));
            if (current is not { Format: SettingsFormat, Settings: not null })
                throw new InvalidDataException("The settings path is occupied by a different file.");
        }

        var temp = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(file, new SettingsDocument(SettingsFormat, next, position), json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, settingsPath, hasSavedSettings);
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }
    private void Error(string message) => System.Windows.MessageBox.Show(this, message, "Really Good Robocopy", MessageBoxButton.OK, MessageBoxImage.Error);
    private void BrowseSource_Click(object sender, RoutedEventArgs e) => Browse(SourceBox);
    private void BrowseDestination_Click(object sender, RoutedEventArgs e) => Browse(DestinationBox);
    private void Browse(System.Windows.Controls.TextBox box)
    {
        using var dialog = new Forms.FolderBrowserDialog { Description = "Choose a folder", UseDescriptionForTitle = true, SelectedPath = box.Text };
        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (dialog.ShowDialog(new DialogOwner(owner)) == Forms.DialogResult.OK) box.Text = dialog.SelectedPath;
    }
    private sealed class DialogOwner(IntPtr handle) : Forms.IWin32Window { public IntPtr Handle => handle; }
    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (JobsList.SelectedItem is BackupJob job) RequestBackup(job.Id);
        else StatusText.Text = "Select a saved job first.";
    }
    private void BackupAll_Click(object sender, RoutedEventArgs e) => RequestBackup(null);
    private void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (JobsList.SelectedItem is BackupJob job) RequestBackup(job.Id, verify: true);
        else StatusText.Text = "Select a saved job first.";
    }
    private void RequestBackup(Guid? id, bool verify = false)
    {
        if (busy) return;
        if (id.HasValue && settings.Jobs.Any(job => job.Id == id && !job.Enabled))
        {
            StatusText.Text = "Enable the job and save it before starting a backup.";
            return;
        }
        if (monitor is null || (id.HasValue && !settings.Jobs.Any(j => j.Id == id))) { StatusText.Text = "Save an enabled job before starting a backup."; return; }
        monitor.RequestBackup(id, verify); StatusText.Text = verify ? "SHA-256 verification requested" : "Backup requested";
    }
    private async void Pause_Click(object sender, RoutedEventArgs e) => await TogglePause();
    private async Task TogglePause()
    {
        if (busy || !settings.Monitor || monitor is null) return;
        busy = true;
        try { paused = !paused; if (monitor is not null) { await monitor.DisposeAsync(); monitor = null; } StartMonitor(); }
        catch (Exception ex) { Error(ex.Message); }
        finally { busy = false; }
    }
    protected override void OnClosing(CancelEventArgs e) { if (!quitting) { SavePosition(); e.Cancel = true; Hide(); } base.OnClosing(e); }
    private void RestorePosition()
    {
        try
        {
            var position = windowPosition;
            if (position is null)
            {
                var legacyPath = Path.Combine(Path.GetDirectoryName(settingsPath)!, "window-position.json");
                if (File.Exists(legacyPath))
                    windowPosition = position = JsonSerializer.Deserialize<WindowPosition>(File.ReadAllText(legacyPath));
            }
            if (position is null || !double.IsFinite(position.Left) || !double.IsFinite(position.Top) ||
                !double.IsFinite(position.Width) || !double.IsFinite(position.Height) ||
                position.Width < MinWidth || position.Height < MinHeight) return;
            var bounds = new Rect(position.Left, position.Top, position.Width, position.Height);
            var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (!bounds.IntersectsWith(desktop)) return;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = position.Left; Top = position.Top; Width = position.Width; Height = position.Height;
            if (position.Maximized) WindowState = WindowState.Maximized;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }
    private void SavePosition()
    {
        try
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top)) return;
            var position = new WindowPosition(bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                WindowState == WindowState.Maximized);
            WriteSettings(settings, position);
            windowPosition = position;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
    }
    private async Task ExitAsync()
    {
        if (busy) return;
        SavePosition();
        busy = true; quitting = true; tray.Visible = false;
        try { if (monitor is not null) await monitor.DisposeAsync(); }
        finally { tray.Icon?.Dispose(); tray.Dispose(); System.Windows.Application.Current.Shutdown(); }
    }
}
