using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace ByeDPIWindows.Services;

public sealed class CiaDpiService : IDisposable
{
    private Process? _process;
    private readonly object _lock = new();

    public event Action<string>? LogReceived;
    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public static string BinaryPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "bin", "ciadpi.exe");

    public void Start(string listenIp, int listenPort, string strategyArgs, string? bindOutgoingIp = null)
    {
        lock (_lock)
        {
            StopInternal();

            if (!File.Exists(BinaryPath))
            {
                throw new FileNotFoundException($"ciadpi.exe not found at {BinaryPath}");
            }

            var args = BuildArguments(listenIp, listenPort, strategyArgs, bindOutgoingIp);
            LogReceived?.Invoke($"[ciadpi] Starting: ciadpi.exe {args}");

            var psi = new ProcessStartInfo
            {
                FileName = BinaryPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(BinaryPath)!
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    LogReceived?.Invoke($"[ciadpi] {e.Data}");
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    LogReceived?.Invoke($"[ciadpi:err] {e.Data}");
            };
            proc.Exited += (_, _) =>
            {
                int code = -1;
                try { code = proc.ExitCode; } catch { }
                LogReceived?.Invoke($"[ciadpi] Process exited (code {code}).");
                Exited?.Invoke(code);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;
        }
    }

    public static string BuildArguments(string listenIp, int listenPort, string strategyArgs, string? bindOutgoingIp = null)
    {
        var parts = new List<string>();
        var trimmed = strategyArgs.Trim();

        if (!Regex.IsMatch(trimmed, @"(^|\s)(-i|--ip)\b"))
        {
            parts.Add($"-i {listenIp}");
        }
        if (!Regex.IsMatch(trimmed, @"(^|\s)(-p|--port)\b"))
        {
            parts.Add($"-p {listenPort}");
        }
        if (!string.IsNullOrWhiteSpace(bindOutgoingIp) && !Regex.IsMatch(trimmed, @"(^|\s)(-I|--conn-ip)\b"))
        {
            parts.Add($"-I {bindOutgoingIp}");
        }
        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            parts.Add(trimmed);
        }

        return string.Join(" ", parts);
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        if (_process == null) return;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    public void Dispose() => Stop();
}
