using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ByeDPIWindows.Services;

namespace ByeDPIWindows;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\ByeDPIUltra_SingleInstance";
    private const string ShowEventName = @"Local\ByeDPIUltra_Show";

    private MainWindow? _mainWindow;
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private int _cleanedUp;
    private DateTime _lastErrorDialog = DateTime.MinValue;

    private static string DebugLogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ByeDPIWindows", "startup.log");

    private static readonly object LogLock = new();

    internal static void LogDebug(string msg)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DebugLogPath)!);
                var fi = new FileInfo(DebugLogPath);
                if (fi.Exists && fi.Length > 1_000_000)
                {
                    File.Copy(DebugLogPath, DebugLogPath + ".old", overwrite: true);
                    File.Delete(DebugLogPath);
                }
                File.AppendAllText(DebugLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            LogDebug($"UnobservedTaskException: {ex.Exception}");
            ex.SetObserved();
        };
        SessionEnding += (_, _) =>
        {
            LogDebug("Windows session ending - cleaning up.");
            Cleanup();
        };

        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            int code = 1;
            try { code = await SelfTestRunner.RunAsync(); }
            catch (Exception ex) { LogDebug($"Selftest crash: {ex}"); }
            Shutdown(code);
            return;
        }

        bool restarted = e.Args.Any(a => a.Equals("--restarted", StringComparison.OrdinalIgnoreCase));
        if (!AcquireSingleInstance(restarted))
        {
            Shutdown(0);
            return;
        }

        try { SystemProxyService.RecoverFromCrash(); }
        catch (Exception ex) { LogDebug($"Proxy crash recovery failed: {ex.Message}"); }

        try { ZapretService.EnsureUserListFiles(); }
        catch (Exception ex) { LogDebug($"Zapret list init failed: {ex.Message}"); }

        try
        {
            LogDebug("Creating MainWindow...");
            _mainWindow = new MainWindow();
            MainWindow = _mainWindow;
            _mainWindow.Show();
            _mainWindow.Activate();
            LogDebug("MainWindow shown.");
            ListenForShowRequests();
        }
        catch (Exception ex)
        {
            LogDebug($"Startup crash: {ex}");
            System.Windows.MessageBox.Show(
                $"ByeDPI Ultra failed to start:\n\n{ex.Message}\n\nDetails were written to:\n{DebugLogPath}",
                "ByeDPI Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Ensures only one instance runs. A second launch asks the running instance to show its window.
    /// After an elevation restart we wait for the old (non-elevated) instance to exit.
    /// </summary>
    private bool AcquireSingleInstance(bool restarted)
    {
        try
        {
            _instanceMutex = new Mutex(false, MutexName);
            try
            {
                _ownsMutex = _instanceMutex.WaitOne(restarted ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }
        }
        catch (Exception ex)
        {
            LogDebug($"Single-instance mutex unavailable ({ex.Message}); continuing.");
            return true;
        }

        if (_ownsMutex) return true;

        LogDebug("Another instance is running; asking it to show its window.");
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ShowEventName);
            ev.Set();
        }
        catch
        {
            System.Windows.MessageBox.Show(
                "ByeDPI Ultra is already running. Look for its icon in the system tray.",
                "ByeDPI Ultra", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return false;
    }

    private void ListenForShowRequests()
    {
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
            {
                Dispatcher.BeginInvoke(new Action(() => _mainWindow?.ShowFromTray()));
            }, null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            LogDebug($"Show-event listener unavailable: {ex.Message}");
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs ex)
    {
        LogDebug($"DispatcherUnhandledException: {ex.Exception}");
        ex.Handled = true;

        if ((DateTime.UtcNow - _lastErrorDialog).TotalSeconds < 10) return;
        _lastErrorDialog = DateTime.UtcNow;
        try
        {
            System.Windows.MessageBox.Show(
                $"An unexpected error occurred, but ByeDPI Ultra is still running:\n\n{ex.Exception.Message}\n\nLog: {DebugLogPath}",
                "ByeDPI Ultra", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { }
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs ex)
    {
        LogDebug($"UnhandledException (terminating={ex.IsTerminating}): {ex.ExceptionObject}");
        if (!ex.IsTerminating) return;

        // Process is going down: make sure the Windows proxy and child engines do not outlive us.
        try { _mainWindow?.EmergencyStop(); } catch { }
    }

    private void Cleanup()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0) return;

        try { _showWait?.Unregister(null); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        try { _mainWindow?.ShutdownCleanup(); } catch (Exception ex) { LogDebug($"Cleanup error: {ex}"); }

        if (_instanceMutex != null)
        {
            try { if (_ownsMutex) _instanceMutex.ReleaseMutex(); } catch { }
            try { _instanceMutex.Dispose(); } catch { }
            _instanceMutex = null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogDebug($"OnExit code={e.ApplicationExitCode}");
        Cleanup();
        base.OnExit(e);
    }
}
