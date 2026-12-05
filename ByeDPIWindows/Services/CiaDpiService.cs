using System.IO;
using System.Text.RegularExpressions;

namespace ByeDPIWindows.Services;

public sealed class CiaDpiService : IDisposable
{
    private readonly ManagedProcess _process;

    public CiaDpiService(string tag = "ciadpi")
    {
        _process = new ManagedProcess(tag);
    }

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
    public int ListenPort { get; private set; }

    public static string BinaryPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "bin", "ciadpi.exe");

    public void Start(string listenIp, int listenPort, string strategyArgs, string? bindOutgoingIp = null)
    {
        if (!File.Exists(BinaryPath))
            throw new FileNotFoundException($"ciadpi.exe not found at {BinaryPath}");

        var args = BuildArguments(listenIp, listenPort, strategyArgs, bindOutgoingIp);
        _process.Log($"Starting: ciadpi.exe {args}");
        _process.Start(BinaryPath, args);
        ListenPort = listenPort;
    }

    public static string BuildArguments(string listenIp, int listenPort, string strategyArgs, string? bindOutgoingIp = null)
    {
        // The app owns the listen address/port; strip any user-supplied -i/-p so ports never collide.
        var strategy = Regex.Replace(strategyArgs ?? string.Empty, @"[\r\n\t]+", " ");
        strategy = Regex.Replace(strategy, @"(?<!\S)(?:-i|-p)\s*(?!-)\S+", " ");
        strategy = Regex.Replace(strategy, @"(?<!\S)--(?:ip|port)(?:=|\s+)\S+", " ");
        strategy = RepairBlobPaths(strategy);
        strategy = Regex.Replace(strategy, @"\s+", " ").Trim();

        var parts = new List<string> { $"-i {listenIp}", $"-p {listenPort}" };

        if (!string.IsNullOrWhiteSpace(bindOutgoingIp) &&
            !Regex.IsMatch(strategy, @"(?<!\S)(?:-I|--conn-ip)(?=\s|=|\S)"))
        {
            parts.Add($"-I {bindOutgoingIp}");
        }

        if (strategy.Length > 0) parts.Add(strategy);
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Saved strategies contain absolute paths to fake TLS blobs. If the app was moved, point them at the
    /// bundled copy; if the blob is gone entirely, fall back to a fake SNI so ciadpi still starts.
    /// </summary>
    private static string RepairBlobPaths(string args)
    {
        return Regex.Replace(args, "(?<!\\S)(-l|--fake-data)(\\s+|=)\"([^\"]+)\"", m =>
        {
            var path = m.Groups[3].Value;
            if (File.Exists(path)) return m.Value;

            var bundled = Path.Combine(StrategyLibrary.ZapretDir, "bin", Path.GetFileName(path));
            if (File.Exists(bundled)) return $"{m.Groups[1].Value}{m.Groups[2].Value}\"{bundled}\"";

            return "-n www.google.com";
        });
    }

    public void Stop() => _process.Stop();

    public void Dispose() => _process.Dispose();
}
