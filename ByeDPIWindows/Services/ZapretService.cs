using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace ByeDPIWindows.Services;

public sealed class ZapretService : IDisposable
{
    // Zapret treats an empty list file badly, so (like Flowseal's service.bat) we keep a harmless placeholder in user lists.
    private const string PlaceholderDomain = "domain.example.abc";
    private const string PlaceholderIp = "203.0.113.113/32";

    private readonly ManagedProcess _process = new("zapret");

    private volatile HashSet<string> _googleHosts = new(StringComparer.OrdinalIgnoreCase);
    private volatile HashSet<string> _generalHosts = new(StringComparer.OrdinalIgnoreCase);
    private volatile HashSet<string> _excludeHosts = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string>? LogReceived
    {
        add => _process.LogReceived += value;
        remove => _process.LogReceived -= value;
    }

    public event Action<int>? Exited
    {
        add => _process.Exited += value;
        remove => _process.Exited -= value;
    }

    public bool IsRunning => _process.IsRunning;

    public static string WinwsPath => Path.Combine(StrategyLibrary.ZapretDir, "bin", "winws.exe");
    public static string BinDir => Path.Combine(StrategyLibrary.ZapretDir, "bin") + Path.DirectorySeparatorChar;
    public static string ListsDir => Path.Combine(StrategyLibrary.ZapretDir, "lists") + Path.DirectorySeparatorChar;

    public void Start(string presetFileName, bool enableGameFilter, IEnumerable<string> extraExcludeHosts, IEnumerable<string> extraIncludeHosts)
    {
        if (!TunService.IsAdministrator())
            throw new UnauthorizedAccessException("Kernel Turbo (Zapret) mode requires Administrator privileges.");

        if (!File.Exists(WinwsPath))
            throw new FileNotFoundException($"winws.exe not found at {WinwsPath}");

        foreach (var required in new[] { "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll" })
        {
            if (!File.Exists(Path.Combine(BinDir, required)))
                throw new FileNotFoundException($"{required} is missing from {BinDir}. It may have been quarantined by antivirus.");
        }

        WarnAboutForeignDivertProcesses();

        WriteUserList(Path.Combine(ListsDir, "list-exclude-user.txt"), extraExcludeHosts, PlaceholderDomain);
        WriteUserList(Path.Combine(ListsDir, "list-general-user.txt"), extraIncludeHosts, PlaceholderDomain);
        EnsureNonEmpty(Path.Combine(ListsDir, "ipset-exclude-user.txt"), PlaceholderIp);

        LoadHostSets();

        var presetPath = Path.Combine(StrategyLibrary.ZapretDir, "presets", Path.GetFileName(presetFileName ?? string.Empty));
        if (!File.Exists(presetPath))
        {
            _process.Log($"Preset '{presetFileName}' not found; falling back to general.bat.");
            presetPath = Path.Combine(StrategyLibrary.ZapretDir, "presets", "general.bat");
        }

        var args = BuildArgumentsFromPreset(presetPath, enableGameFilter);
        _process.Log($"Starting {Path.GetFileName(presetPath)} (WinDivert kernel mode, GameFilter {(enableGameFilter ? "ON" : "OFF")})...");
        _process.Start(WinwsPath, args, BinDir);
    }

    public static string BuildArgumentsFromPreset(string batPath, bool gameFilter)
    {
        var raw = File.ReadAllText(batPath);
        int idx = raw.IndexOf("winws.exe\"", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            throw new InvalidOperationException($"Could not locate winws.exe arguments in {Path.GetFileName(batPath)}");

        var tail = raw[(idx + "winws.exe\"".Length)..];
        var joined = Regex.Replace(tail, @"\^[ \t]*\r?\n", " ");
        var firstLine = joined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(firstLine))
            throw new InvalidOperationException($"Preset {Path.GetFileName(batPath)} has no winws arguments.");

        // Flowseal uses port 12 as an inert placeholder when the game filter is disabled
        var gamePorts = gameFilter ? "1024-65535" : "12";

        var args = firstLine
            .Replace("^!", "!")
            .Replace("%BIN%", BinDir)
            .Replace("%LISTS%", ListsDir)
            .Replace("%GameFilterTCP%", gamePorts)
            .Replace("%GameFilterUDP%", gamePorts)
            .Replace("%GameFilter%", gamePorts);

        var unresolved = Regex.Match(args, @"%[A-Za-z_][A-Za-z0-9_]*%");
        if (unresolved.Success)
            throw new InvalidOperationException($"Preset {Path.GetFileName(batPath)} uses unsupported variable {unresolved.Value}.");

        return args.Trim();
    }

    public string ResolveRuleForHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "Zapret Kernel";
        if (DomainMatcher.Matches(host, _excludeHosts)) return "Zapret: Excluded (Direct)";
        if (DomainMatcher.Matches(host, _googleHosts)) return "Zapret: YouTube / Google TLS";
        if (DomainMatcher.Matches(host, _generalHosts)) return "Zapret: General / Discord Desync";
        return "Zapret: IPSet / Passive";
    }

    private void LoadHostSets()
    {
        var google = ReadList(Path.Combine(ListsDir, "list-google.txt"));
        var general = ReadList(Path.Combine(ListsDir, "list-general.txt"));
        general.UnionWith(ReadList(Path.Combine(ListsDir, "list-general-user.txt")));
        var exclude = ReadList(Path.Combine(ListsDir, "list-exclude.txt"));
        exclude.UnionWith(ReadList(Path.Combine(ListsDir, "list-exclude-user.txt")));

        _googleHosts = google;
        _generalHosts = general;
        _excludeHosts = exclude;
    }

    private static HashSet<string> ReadList(string path)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return set;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = DomainMatcher.Normalize(raw.Trim().TrimStart('^'));
            if (line.Length > 0 && !line.StartsWith('#') && line != PlaceholderDomain)
                set.Add(line);
        }
        return set;
    }

    private static void WriteUserList(string path, IEnumerable<string> hosts, string placeholder)
    {
        var lines = hosts
            .Select(DomainMatcher.Normalize)
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (lines.Count == 0) lines.Add(placeholder);
        File.WriteAllLines(path, lines);
    }

    /// <summary>Makes sure the user list files referenced by presets exist (winws fails on missing/empty lists).</summary>
    public static void EnsureUserListFiles()
    {
        Directory.CreateDirectory(ListsDir);
        EnsureNonEmpty(Path.Combine(ListsDir, "list-exclude-user.txt"), PlaceholderDomain);
        EnsureNonEmpty(Path.Combine(ListsDir, "list-general-user.txt"), PlaceholderDomain);
        EnsureNonEmpty(Path.Combine(ListsDir, "ipset-exclude-user.txt"), PlaceholderIp);
    }

    private static void EnsureNonEmpty(string path, string placeholder)
    {
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(File.ReadAllText(path)))
            File.WriteAllText(path, placeholder + Environment.NewLine);
    }

    private void WarnAboutForeignDivertProcesses()
    {
        var ownBin = Path.GetFullPath(BinDir);
        foreach (var name in new[] { "winws", "goodbyedpi" })
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); } catch { continue; }
            foreach (var p in procs)
            {
                using (p)
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (path == null || !Path.GetFullPath(path).StartsWith(ownBin, StringComparison.OrdinalIgnoreCase))
                    {
                        _process.Log($"Warning: another {name}.exe (PID {p.Id}) is running. Two WinDivert bypass tools conflict — close it if connections fail.");
                    }
                }
            }
        }
    }

    public void Stop() => _process.Stop();

    public void Dispose() => _process.Dispose();
}
