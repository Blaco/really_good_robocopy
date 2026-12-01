using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Microsoft.Win32.SafeHandles;

namespace ReallyGoodRobocopy.App;
public partial class App : System.Windows.Application
{
    private Mutex? mutex;
    private CancellationTokenSource? activationStop;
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
            settings = Path.GetFullPath(settings ?? Path.Combine(AppContext.BaseDirectory, "settings.json"));
            if (isolated && !Path.GetFileName(settings).Equals("settings.json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("An isolated profile path must end with settings.json.");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ToUpperInvariant())));
            var trayOnly = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase) || a.Equals("/tray", StringComparison.OrdinalIgnoreCase));
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var pipeName = $"ReallyGoodRobocopy-activate-{process.SessionId}-{key}";
            mutex = new Mutex(true, @"Local\ReallyGoodRobocopy-" + key, out var first);
            if (!first)
            {
                if (!trayOnly) ActivateExistingWindow(pipeName);
                Shutdown();
                return;
            }
            var window = new MainWindow(settings, isolated);
            MainWindow = window;
            activationStop = new CancellationTokenSource();
            _ = ListenForActivationAsync(pipeName, window, activationStop.Token);
            if (!trayOnly) window.Show();
        }
        catch (Exception ex) { System.Windows.MessageBox.Show(ex.Message, "Really Good Robocopy", MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(1); }
    }
    private static void ActivateExistingWindow(string pipeName)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        try
        {
            client.Connect(2000);
            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out var processId))
                AllowSetForegroundWindow(processId);
            client.WriteByte(1);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { }
    }

    private static async Task ListenForActivationAsync(string pipeName, MainWindow window, CancellationToken stop)
    {
        try
        {
            using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var message = new byte[1];
            while (!stop.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                try
                {
                    if (await server.ReadAsync(message, stop).ConfigureAwait(false) == 1 && message[0] == 1)
                        _ = window.Dispatcher.BeginInvoke(window.ShowWindow);
                }
                catch (IOException) { }
                finally { server.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    protected override void OnExit(ExitEventArgs e)
    {
        activationStop?.Cancel();
        activationStop?.Dispose();
        mutex?.Dispose();
        base.OnExit(e);
    }
}
