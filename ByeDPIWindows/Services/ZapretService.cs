using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace ByeDPIWindows.Services;

public sealed class ZapretService : IDisposable
{
    private Process? _process;
    private readonly object _lock = new();

    private HashSet<string> _googleHosts = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _generalHosts = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _excludeHosts = new(StringComparer.OrdinalIgnoreCase);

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

    public static string WinwsPath => Path.Combine(StrategyLibrary.ZapretDir, "bin", "winws.exe");

    public void Start(string presetFileName, bool enableGameFilter, IEnumerable<string> extraExcludeHosts, IEnumerable<string> extraIncludeHosts)
    {
        if (!TunService.IsAdministrator())
            throw new UnauthorizedAccessException("Kernel Turbo (Zapret) mode requires Administrator privileges.");

        if (!File.Exists(WinwsPath))
            throw new FileNotFoundException($"winws.exe not found at {WinwsPath}");

        lock (_lock)
        {
            StopInternal();

            var listsDir = Path.Combine(StrategyLibrary.ZapretDir, "lists") + Path.DirectorySeparatorChar;
            var binDir = Path.Combine(StrategyLibrary.ZapretDir, "bin") + Path.DirectorySeparatorChar;

            // Sync user include/exclude lists
            File.WriteAllLines(Path.Combine(listsDir, "list-exclude-user.txt"), extraExcludeHosts.Where(h => !string.IsNullOrWhiteSpace(h)));
            File.WriteAllLines(Path.Combine(listsDir, "list-general-user.txt"), extraIncludeHosts.Where(h => !string.IsNullOrWhiteSpace(h)));
            EnsureFile(Path.Combine(listsDir, "ipset-exclude-user.txt"));

            LoadHostSets(listsDir);

            var presetPath = Path.Combine(StrategyLibrary.ZapretDir, "presets", presetFileName);
            if (!File.Exists(presetPath))
                presetPath = Path.Combine(StrategyLibrary.ZapretDir, "presets", "general.bat");

            var args = ParseBatArguments(presetPath, binDir, listsDir, enableGameFilter);
            LogReceived?.Invoke($"[zapret] Starting {Path.GetFileName(presetPath)} (WinDivert kernel mode)...");

            var psi = new ProcessStartInfo
            {
                FileName = WinwsPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.Combine(StrategyLibrary.ZapretDir, "bin")
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    LogReceived?.Invoke($"[zapret] {e.Data}");
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    LogReceived?.Invoke($"[zapret:err] {e.Data}");
            };
            proc.Exited += (_, _) =>
            {
                int code = -1;
                try { code = proc.ExitCode; } catch { }
                LogReceived?.Invoke($"[zapret] Process exited (code {code}).");
                Exited?.Invoke(code);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;
        }
    }

    public string ResolveRuleForHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "Zapret Kernel";
        if (MatchesDomainSet(host, _excludeHosts)) return "Zapret: Excluded (Direct)";
        if (MatchesDomainSet(host, _googleHosts)) return "Zapret: YouTube / Google TLS";
        if (MatchesDomainSet(host, _generalHosts)) return "Zapret: General / Discord Desync";
        return "Zapret: IPSet / Passive";
    }

    private void LoadHostSets(string listsDir)
    {
        _googleHosts = ReadList(Path.Combine(listsDir, "list-google.txt"));
        _generalHosts = ReadList(Path.Combine(listsDir, "list-general.txt"));
        foreach (var h in ReadList(Path.Combine(listsDir, "list-general-user.txt")))
            _generalHosts.Add(h);
        _excludeHosts = ReadList(Path.Combine(listsDir, "list-exclude.txt"));
        foreach (var h in ReadList(Path.Combine(listsDir, "list-exclude-user.txt")))
            _excludeHosts.Add(h);
    }

    private static HashSet<string> ReadList(string path)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return set;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim().TrimStart('^');
            if (line.Length > 0 && !line.StartsWith("#"))
                set.Add(line);
        }
        return set;
    }

    private static bool MatchesDomainSet(string host, HashSet<string> set)
    {
        if (set.Contains(host)) return true;
        foreach (var d in set)
        {
            if (host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string ParseBatArguments(string batPath, string binDir, string listsDir, bool gameFilter)
    {
        var raw = File.ReadAllText(batPath);
        int idx = raw.IndexOf("winws.exe\"", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            throw new InvalidOperationException($"Could not locate winws.exe arguments in {batPath}");

        var tail = raw[(idx + "winws.exe\"".Length)..];
        var joined = Regex.Replace(tail, @"\^\r?\n", " ");
        var firstLine = joined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();

        var tcpPorts = gameFilter ? "1024-65535" : "12";
        var udpPorts = gameFilter ? "1024-65535" : "12";

        return firstLine
            .Replace("^!", "!")
            .Replace("%BIN%", binDir)
            .Replace("%LISTS%", listsDir)
            .Replace("%GameFilterTCP%", tcpPorts)
            .Replace("%GameFilterUDP%", udpPorts);
    }

    private static void EnsureFile(string path)
    {
        if (!File.Exists(path)) File.WriteAllText(path, string.Empty);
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
                _process.WaitForExit(3000);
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
