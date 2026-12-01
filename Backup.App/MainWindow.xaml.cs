using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ReallyGoodRobocopy.Core;
using Forms = System.Windows.Forms;

namespace ReallyGoodRobocopy.App;
public partial class MainWindow : Window
{
    private sealed record SettingsDocument(string Format, BackupSettings Settings);
    private sealed record WindowPosition(double Left, double Top, double Width, double Height, bool Maximized);
    private const string SettingsFormat = "ReallyGoodRobocopy/1";
    private readonly string settingsPath;
    private BackupSettings settings = new();
    private BackupMonitor? monitor;
    private readonly Forms.NotifyIcon tray;
    private readonly Dictionary<Guid, BackupReport> lastReports = new();
    private readonly Dictionary<(Guid Job, string Path), string> copyingItems = new();
    private bool paused, quitting, busy, selecting, startupEnabled;
    private bool loadingSettings = true;
    private const string RunName = "Really Good Robocopy";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly JsonSerializerOptions json = new() { WriteIndented = true };

    public MainWindow(string path, bool isolated)
    {
        InitializeComponent();
        settingsPath = path;
        RestorePosition();
        try
        {
            if (File.Exists(path))
            {
                var document = JsonSerializer.Deserialize<SettingsDocument>(File.ReadAllText(path));
                if (document is not { Format: SettingsFormat, Settings: not null })
                    throw new InvalidDataException("Choose an app settings file or a new profile location.");
                settings = document.Settings;
            }
            settings.Validate();
        }
        catch (Exception ex) { throw new InvalidDataException($"Could not load settings from {path}. The file was not changed.\n\n{ex.Message}", ex); }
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
    private void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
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
        if (report.State == "Progress")
        {
            StatusText.Text = $"{job.Label}: {report.Message}";
            StatusText.ToolTip = StatusText.Text;
            return;
        }
        if (report.State != "Detail")
        {
            StatusText.Text = $"{job.Label}: {report.State} — {report.Message.Replace(Environment.NewLine, " ")}";
            StatusText.ToolTip = StatusText.Text;
        }
        lastReports.TryGetValue(report.JobId, out var prior);
        if (report.State is not ("Detail" or "Checking"))
            lastReports[report.JobId] = report;
        if (!settings.Verbose && (report.State == "Checking" ||
            (prior?.State == report.State && prior.Message == report.Message &&
                report.Copied == 0 && report.Removed == 0 && !report.Verified)))
            return;
        var activity = $"{report.Time:MMM d, h:mm:ss tt}  ·  {job.Label}  ·  {report.State}\n{report.Message}";
        if (report.State == "Detail" && report.Message.StartsWith("Copying ", StringComparison.Ordinal))
        {
            var key = (report.JobId, report.Message["Copying ".Length..]);
            copyingItems[key] = activity;
        }
        else if (report.State == "Detail" && report.Message.StartsWith("Copied ", StringComparison.Ordinal))
        {
            var key = (report.JobId, report.Message["Copied ".Length..]);
            if (copyingItems.Remove(key, out var previous))
            {
                var index = ActivityList.Items.IndexOf(previous);
                if (index >= 0)
                {
                    ActivityList.Items[index] = activity;
                    return;
                }
            }
        }
        else if (report.State is "Needs attention" or "Up to date")
        {
            foreach (var key in copyingItems.Keys.Where(key => key.Job == report.JobId).ToArray())
            {
                var index = ActivityList.Items.IndexOf(copyingItems[key]);
                if (index >= 0) ActivityList.Items[index] = copyingItems[key].Replace("\nCopying ", "\nCopy incomplete: ");
                copyingItems.Remove(key);
            }
        }
        ActivityList.Items.Insert(0, activity);
        if (ActivityList.Items.Count > 500)
        {
            var removed = ActivityList.Items[ActivityList.Items.Count - 1];
            foreach (var key in copyingItems.Where(pair => Equals(pair.Value, removed)).Select(pair => pair.Key).ToArray())
                copyingItems.Remove(key);
            ActivityList.Items.RemoveAt(ActivityList.Items.Count - 1);
        }
    }
    private void RefreshJobs(Guid? selected)
    {
        selecting = true;
        JobsList.ItemsSource = null; JobsList.ItemsSource = settings.Jobs;
        JobsList.SelectedItem = settings.Jobs.FirstOrDefault(j => j.Id == selected) ?? settings.Jobs.FirstOrDefault();
        selecting = false; LoadJob();
    }
    private void LoadJob()
    {
        var job = JobsList.SelectedItem as BackupJob;
        Editor.IsEnabled = job is not null;
        NameBox.Text = job?.Name ?? ""; SourceBox.Text = job?.Source ?? ""; DestinationBox.Text = job?.Destination ?? "";
        FiltersBox.Text = job is null ? "" : string.Join(", ", job.Filters);
        EnabledBox.IsChecked = job?.Enabled == true;
        ResumeExistingBox.IsChecked = job?.ResumeExistingBackup == true;
        FastComparisonBox.IsChecked = job?.FastComparison == true;
        MirrorRadio.IsChecked = job?.Mirror == true; AdditiveRadio.IsChecked = job?.Mirror != true; JunctionBox.IsChecked = job?.Junctions == true;
        if (job is { Enabled: false }) StatusText.Text = $"{job.Label}: Inactive";
        else if (job is not null && lastReports.TryGetValue(job.Id, out var report)) StatusText.Text = $"{job.Label}: {report.State} — {report.Message.Replace(Environment.NewLine, " ")}";
    }
    private void Jobs_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!selecting) LoadJob(); }
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        // A new job remains a draft until saved; it never reaches the engine with empty paths.
        var draft = new BackupJob { Name = "New backup" };
        selecting = true;
        JobsList.ItemsSource = settings.Jobs.Append(draft).ToArray(); JobsList.SelectedItem = draft;
        selecting = false; LoadJob(); NameBox.SelectAll(); NameBox.Focus();
    }
    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (JobsList.SelectedItem is not BackupJob job || busy) return;
        if (!settings.Jobs.Any(j => j.Id == job.Id)) { RefreshJobs(null); return; }
        if (System.Windows.MessageBox.Show(this, $"Remove the job ‘{job.Label}’? Its source and backup files will be left in place.", "Remove job", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await ApplyAsync(settings with { Jobs = settings.Jobs.Where(j => j.Id != job.Id).ToArray() }, null);
    }
    private async void SaveJob_Click(object sender, RoutedEventArgs e)
    {
        if (JobsList.SelectedItem is not BackupJob old || busy) return;
        var job = old with { Name = NameBox.Text.Trim(), Source = SourceBox.Text.Trim(), Destination = DestinationBox.Text.Trim(),
            Filters = FiltersBox.Text.Split([',','\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Enabled = EnabledBox.IsChecked == true, Mirror = MirrorRadio.IsChecked == true, Junctions = JunctionBox.IsChecked == true,
            ResumeExistingBackup = ResumeExistingBox.IsChecked == true, FastComparison = FastComparisonBox.IsChecked == true };
        if (job.ResumeExistingBackup && job.Mirror)
        {
            Error("To resume an existing backup, select Keep extra files in the destination.");
            return;
        }
        if (job.ResumeExistingBackup && (!old.ResumeExistingBackup ||
            !string.Equals(old.Source, job.Source, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(old.Destination, job.Destination, StringComparison.OrdinalIgnoreCase)))
        {
            if (System.Windows.MessageBox.Show(this,
                "Use the destination as this job’s existing backup? Matching files stay in place. Before replacing a changed backup, the app saves its previous copy.",
                "Resume existing backup", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }
        if (job.Mirror && (!old.Mirror || !string.Equals(old.Source, job.Source, StringComparison.OrdinalIgnoreCase) || !string.Equals(old.Destination, job.Destination, StringComparison.OrdinalIgnoreCase)))
            if (System.Windows.MessageBox.Show(this, "Mirror mode can permanently delete files and folders in the destination that are absent from the source.\n\nOnly use a dedicated backup folder. Enable mirror mode for this job?", "Confirm mirror mode", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var jobs = settings.Jobs.Any(j => j.Id == job.Id) ? settings.Jobs.Select(j => j.Id == job.Id ? job : j).ToArray() : settings.Jobs.Append(job).ToArray();
        await ApplyAsync(settings with { Jobs = jobs }, job.Id);
    }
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

    private void WriteSettings(BackupSettings next)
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
                JsonSerializer.Serialize(file, new SettingsDocument(SettingsFormat, next), json);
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
    protected override void OnClosing(CancelEventArgs e) { SavePosition(); if (!quitting) { e.Cancel = true; Hide(); } base.OnClosing(e); }
    private string PositionPath => Path.Combine(Path.GetDirectoryName(settingsPath)!, "window-position.json");
    private void RestorePosition()
    {
        try
        {
            if (!File.Exists(PositionPath)) return;
            var position = JsonSerializer.Deserialize<WindowPosition>(File.ReadAllText(PositionPath));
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
            Directory.CreateDirectory(Path.GetDirectoryName(PositionPath)!);
            File.WriteAllText(PositionPath, JsonSerializer.Serialize(new WindowPosition(bounds.Left, bounds.Top,
                bounds.Width, bounds.Height, WindowState == WindowState.Maximized)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
