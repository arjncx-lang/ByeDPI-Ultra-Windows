using System.Diagnostics;
using System.IO;

namespace ByeDPIWindows.Services;

/// <summary>
/// Runs a single helper process: forwards its output, ties it to the kill-on-close job object and raises
/// <see cref="Exited"/> only for unexpected exits (never for processes we stopped or replaced ourselves).
/// </summary>
public sealed class ManagedProcess : IDisposable
{
    private readonly string _tag;
    private readonly object _lock = new();
    private Process? _process;

    public event Action<string>? LogReceived;
    public event Action<int>? Exited;

    public ManagedProcess(string tag)
    {
        _tag = tag;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                try
                {
                    return _process is { HasExited: false };
                }
                catch
                {
                    return false;
                }
            }
        }
    }

    public void Log(string message) => LogReceived?.Invoke($"[{_tag}] {message}");

    public void Start(string fileName, string arguments, string? workingDirectory = null)
    {
        Process? previous;
        lock (_lock)
        {
            previous = _process;
            _process = null;
        }
        TerminateAndDispose(previous);

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(fileName) ?? AppContext.BaseDirectory
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Log(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) Log(e.Data);
        };
        proc.Exited += (_, _) => OnProcessExited(proc);

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start {Path.GetFileName(fileName)}.");
        }
        catch
        {
            proc.Dispose();
            throw;
        }

        ProcessJob.TryAssign(proc);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        lock (_lock)
        {
            _process = proc;
        }
    }

    private void OnProcessExited(Process proc)
    {
        bool unexpected;
        lock (_lock)
        {
            unexpected = ReferenceEquals(_process, proc);
            if (unexpected) _process = null;
        }

        if (!unexpected) return;

        int code = -1;
        try { code = proc.ExitCode; } catch { }
        try { proc.Dispose(); } catch { }

        Log($"Process exited unexpectedly (code {code}).");
        Exited?.Invoke(code);
    }

    public void Stop()
    {
        Process? proc;
        lock (_lock)
        {
            proc = _process;
            _process = null;
        }
        TerminateAndDispose(proc);
    }

    private static void TerminateAndDispose(Process? proc)
    {
        if (proc == null) return;

        // Run outside _lock so proc.Dispose() never deadlocks with the Exited callback.
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
            // Already exited or access denied
        }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }

    public void Dispose() => Stop();
}
