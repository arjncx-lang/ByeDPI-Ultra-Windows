using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

public static class SelfTestRunner
{
    public static async Task<int> RunAsync()
    {
        var results = new List<string>();
        int exitCode = 0;

        // 1. Validate all ByeDPI strategies against ciadpi.exe
        var strategies = StrategyLibrary.GetByeDpiStrategies("www.google.com");
        int dpiFailed = 0;
        for (int i = 0; i < strategies.Count; i++)
        {
            var s = strategies[i];
            using var dpi = new CiaDpiService();
            dpi.Start("127.0.0.1", 11200 + (i % 40), s.Arguments);
            await Task.Delay(180);
            if (!dpi.IsRunning)
            {
                dpiFailed++;
                results.Add($"FAIL ByeDPI strategy [{s.Name}]: {s.Arguments}");
                exitCode = 1;
            }
            dpi.Stop();
        }
        results.Add($"ByeDPI strategies validated: {strategies.Count - dpiFailed}/{strategies.Count} passed.");

        // 2. Validate Zapret presets via winws.exe --dry-run
        var zapretPresets = StrategyLibrary.GetZapretPresets();
        int zapretFailed = 0;
        var binDir = Path.Combine(StrategyLibrary.ZapretDir, "bin") + Path.DirectorySeparatorChar;
        var listsDir = Path.Combine(StrategyLibrary.ZapretDir, "lists") + Path.DirectorySeparatorChar;
        foreach (var f in new[] { "list-general-user.txt", "list-exclude-user.txt", "ipset-exclude-user.txt" })
        {
            var p = Path.Combine(listsDir, f);
            if (!File.Exists(p)) File.WriteAllText(p, string.Empty);
        }

        foreach (var zp in zapretPresets)
        {
            var batPath = Path.Combine(StrategyLibrary.ZapretDir, "presets", zp.FileName);
            var raw = File.ReadAllText(batPath);
            int idx = raw.IndexOf("winws.exe\"", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) { zapretFailed++; exitCode = 1; continue; }
            var tail = raw[(idx + "winws.exe\"".Length)..];
            var joined = System.Text.RegularExpressions.Regex.Replace(tail, @"\^\r?\n", " ");
            var cmd = joined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim()
                .Replace("^!", "!")
                .Replace("%BIN%", binDir)
                .Replace("%LISTS%", listsDir)
                .Replace("%GameFilterTCP%", "12")
                .Replace("%GameFilterUDP%", "12");

            var psi = new ProcessStartInfo
            {
                FileName = ZapretService.WinwsPath,
                Arguments = $"--dry-run {cmd}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi)!;
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0)
            {
                zapretFailed++;
                exitCode = 1;
                results.Add($"FAIL Zapret preset [{zp.FileName}] exit={proc.ExitCode}");
            }
        }
        results.Add($"Zapret presets validated (--dry-run): {zapretPresets.Count - zapretFailed}/{zapretPresets.Count} passed.");

        // 3. End-to-end live test: TrafficMonitorProxy + CiaDpiService + SiteTrackerService
        using var tracker = new SiteTrackerService();
        using var mainDpi = new CiaDpiService();
        using var proxy = new TrafficMonitorProxy(tracker)
        {
            MainCiadpiPort = 11301,
            MainStrategyLabel = "ByeDPI: Universal Master",
            RuleResolver = h => h.Equals("example.com", StringComparison.OrdinalIgnoreCase)
                ? SiteBypassAction.DirectExclude
                : SiteBypassAction.AutoBypass
        };

        mainDpi.Start("127.0.0.1", 11301, strategies[0].Arguments);
        await Task.Delay(300);
        proxy.Start("127.0.0.1", 11300);

        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy("socks5://127.0.0.1:11300"),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        var code1 = (int)(await http.GetAsync("https://www.google.com")).StatusCode;
        var code2 = (int)(await http.GetAsync("https://example.com")).StatusCode;
        results.Add($"Live TrafficMonitorProxy HTTPS: google.com={code1}, example.com={code2}");

        await Task.Delay(150);
        foreach (var entry in tracker.GetSnapshot())
        {
            results.Add($"Tracked Site -> {entry.Host} | {entry.Category} | {entry.AppliedTrick} | {entry.StatusBadge} | {entry.TrafficFormatted} | {entry.LatencyFormatted}");
        }

        if (tracker.GetSnapshot().Count < 2)
        {
            exitCode = 1;
            results.Add("FAIL: Expected at least 2 tracked sites in snapshot.");
        }

        var reportPath = Path.Combine(AppContext.BaseDirectory, "selftest_report.txt");
        File.WriteAllLines(reportPath, results);
        return exitCode;
    }
}
