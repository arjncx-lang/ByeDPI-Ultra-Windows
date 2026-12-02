using System.IO;
using System.Windows;
using ByeDPIWindows.Services;

namespace ByeDPIWindows;

public partial class App : System.Windows.Application
{
    private MainWindow? _mainWindow;

    private static string DebugLogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ByeDPIWindows", "startup.log");

    private static void LogDebug(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DebugLogPath)!);
            File.AppendAllText(DebugLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
            LogDebug($"UnhandledException: {ex.ExceptionObject}");
        DispatcherUnhandledException += (_, ex) =>
        {
            LogDebug($"DispatcherUnhandledException: {ex.Exception}");
            ex.Handled = false;
        };

        base.OnStartup(e);
        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            int code = await SelfTestRunner.RunAsync();
            Shutdown(code);
            return;
        }

        try
        {
            LogDebug("Creating MainWindow...");
            _mainWindow = new MainWindow();
            LogDebug("Showing MainWindow...");
            _mainWindow.Show();
            _mainWindow.Activate();
            LogDebug($"MainWindow shown. HandlePresent={new System.Windows.Interop.WindowInteropHelper(_mainWindow).Handle != IntPtr.Zero}");
        }
        catch (Exception ex)
        {
            LogDebug($"Startup crash: {ex}");
            System.Windows.MessageBox.Show(ex.ToString(), "ByeDPI Startup Error");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogDebug($"OnExit code={e.ApplicationExitCode}");
        _mainWindow?.ShutdownCleanup();
        base.OnExit(e);
    }
}
