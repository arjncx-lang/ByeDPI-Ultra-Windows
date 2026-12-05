using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

/// <summary>Headless diagnostics for "--selftest"; writes selftest_report.txt and returns a process exit code.</summary>
public static class SelfTestRunner
{
    public static async Task<int> RunAsync()
    {
        var results = new List<string>();
        int exitCode = 0;

        try
        {
            exitCode |= await ValidateByeDpiStrategiesAsync(results);
            exitCode |= await ValidateZapretPresetsAsync(results);
            exitCode |= await RunLiveProxyTestAsync(results);
        }
        catch (Exception ex)
        {
            exitCode = 1;
            results.Add($"FATAL: {ex}");
        }

        var reportPath = Path.Combine(AppContext.BaseDirectory, "selftest_report.txt");
        try
        {
            File.WriteAllLines(reportPath, results);
        }
        catch
        {
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "byedpi_selftest_report.txt"), results);
        }
        return exitCode;
    }

    private static async Task<int> ValidateByeDpiStrategiesAsync(List<string> results)
    {
        var strategies = StrategyLibrary.GetByeDpiStrategies("www.google.com");
        int failed = 0;
        foreach (var s in strategies)
        {
            int port = NetUtil.FindAvailableTcpPort(11200);
            using var dpi = new CiaDpiService("selftest");
            dpi.Start("127.0.0.1", port, s.Arguments);
            bool ok = await NetUtil.WaitForTcpPortAsync(IPAddress.Loopback, port, TimeSpan.FromSeconds(3));
            if (!ok)
            {
                failed++;
                results.Add($"FAIL ByeDPI strategy [{s.Name}]: {s.Arguments}");
            }
            dpi.Stop();
        }
        results.Add($"ByeDPI strategies validated: {strategies.Count - failed}/{strategies.Count} passed.");
        return failed > 0 ? 1 : 0;
    }

    private static async Task<int> ValidateZapretPresetsAsync(List<string> results)
    {
        var presets = StrategyLibrary.GetZapretPresets();
        ZapretService.EnsureUserListFiles();
        int failed = 0;

        foreach (var zp in presets)
        {
            var batPath = Path.Combine(StrategyLibrary.ZapretDir, "presets", zp.FileName);
            string args;
            try
            {
                args = ZapretService.BuildArgumentsFromPreset(batPath, gameFilter: false);
            }
            catch (Exception ex)
            {
                failed++;
                results.Add($"FAIL Zapret preset [{zp.FileName}]: {ex.Message}");
                continue;
            }

            var psi = new ProcessStartInfo
            {
                FileName = ZapretService.WinwsPath,
                Arguments = $"--dry-run {args}",
                WorkingDirectory = ZapretService.BinDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(); } catch { }
            }
            await Task.WhenAll(stdout, stderr);

            if (!proc.HasExited || proc.ExitCode != 0)
            {
                failed++;
                results.Add($"FAIL Zapret preset [{zp.FileName}] exit={(proc.HasExited ? proc.ExitCode : -1)}: {stderr.Result.Trim()}");
            }
        }
        results.Add($"Zapret presets validated (--dry-run): {presets.Count - failed}/{presets.Count} passed.");
        return failed > 0 ? 1 : 0;
    }

    private static async Task<int> RunLiveProxyTestAsync(List<string> results)
    {
        int exitCode = 0;
        var strategies = StrategyLibrary.GetByeDpiStrategies("www.google.com");

        using var tracker = new SiteTrackerService();
        using var mainDpi = new CiaDpiService("selftest");
        int dpiPort = NetUtil.FindAvailableTcpPort(11301);
        mainDpi.Start("127.0.0.1", dpiPort, strategies[0].Arguments);
        if (!await NetUtil.WaitForTcpPortAsync(IPAddress.Loopback, dpiPort, TimeSpan.FromSeconds(5)))
        {
            results.Add("FAIL: ciadpi did not start for the live test.");
            return 1;
        }

        using var proxy = new TrafficMonitorProxy(tracker)
        {
            MainCiadpiPort = dpiPort,
            MainStrategyLabel = "ByeDPI: Universal Master",
            AttributeProcesses = false,
            RuleResolver = h => h.Equals("example.com", StringComparison.OrdinalIgnoreCase)
                ? SiteBypassAction.DirectExclude
                : SiteBypassAction.AutoBypass
        };
        int proxyPort = proxy.Start("127.0.0.1", NetUtil.FindAvailableTcpPort(11300, dpiPort));

        foreach (var scheme in new[] { "socks5", "socks4a", "http" })
        {
            var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"{scheme}://127.0.0.1:{proxyPort}"),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(6)
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            foreach (var url in new[] { "https://www.google.com", "https://example.com", "http://example.com" })
            {
                try
                {
                    using var resp = await http.GetAsync(url);
                    results.Add($"Live {scheme} {url} -> {(int)resp.StatusCode}");
                }
                catch (Exception ex)
                {
                    exitCode = 1;
                    results.Add($"FAIL live {scheme} {url}: {ex.GetBaseException().Message}");
                }
            }
        }

        await Task.Delay(1500); // let pooled client connections close
        var snapshot = tracker.GetSnapshot();
        foreach (var entry in snapshot)
        {
            results.Add($"Tracked Site -> {entry.Host} | {entry.Category} | {entry.AppliedTrick} | {entry.StatusBadge} | {entry.TrafficFormatted} | {entry.LatencyFormatted}");
        }

        if (snapshot.Count < 2)
        {
            exitCode = 1;
            results.Add("FAIL: Expected at least 2 tracked sites in snapshot.");
        }
        if (snapshot.Any(e => e.ActiveConnections > 0))
        {
            exitCode = 1;
            results.Add("FAIL: Connections still marked active after all requests completed.");
        }
        return exitCode;
    }
}
