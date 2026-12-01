using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace ReallyGoodRobocopy.App;
public partial class App : System.Windows.Application
{
    private Mutex? mutex;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            string? settings = null;
            for (int i = 0; i < e.Args.Length; i++)
                if (e.Args[i].Equals("--settings", StringComparison.OrdinalIgnoreCase))
                    settings = i + 1 < e.Args.Length ? e.Args[++i] : throw new ArgumentException("--settings requires a file path.");
            var isolated = settings is not null;
            settings = Path.GetFullPath(settings ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReallyGoodRobocopy", "settings.json"));
            if (isolated && !Path.GetFileName(settings).Equals("settings.json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("An isolated profile path must end with settings.json.");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ToUpperInvariant())));
            mutex = new Mutex(true, @"Local\ReallyGoodRobocopy-" + key, out var first);
            if (!first) { System.Windows.MessageBox.Show("Really Good Robocopy is already running for these settings. Check the notification area.", "Already running"); Shutdown(); return; }
            var window = new MainWindow(settings, isolated);
            MainWindow = window;
            if (!e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase) || a.Equals("/tray", StringComparison.OrdinalIgnoreCase))) window.Show();
        }
        catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "Really Good Robocopy", MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(1); }
    }
    protected override void OnExit(ExitEventArgs e) { mutex?.Dispose(); base.OnExit(e); }
}
