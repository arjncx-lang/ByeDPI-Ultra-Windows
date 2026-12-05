using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace ByeDPIWindows.Services;

public class StrategyTestResult
{
    public StrategyDefinition Strategy { get; init; } = new();
    public int PassedCount { get; init; }
    public int TotalCount { get; init; }
    public long AverageLatencyMs { get; init; }
    public string DomainBreakdown { get; init; } = string.Empty;

    public string Summary => TotalCount == 0
        ? "No domains"
        : $"{PassedCount}/{TotalCount} OK · {AverageLatencyMs} ms";

    public double Score => TotalCount == 0
        ? 0
        : (PassedCount * 10000.0 / TotalCount) - AverageLatencyMs;
}

public sealed class StrategyTesterService
{
    /// <summary>
    /// Benchmarks strategies one by one: each gets its own temporary ciadpi on a free loopback port and
    /// all test URLs are fetched through it concurrently.
    /// </summary>
    /// <param name="bindIp">Physical NIC address; set while the TUN tunnel is active so test traffic does not
    /// go through the currently active strategy.</param>
    public async Task<List<StrategyTestResult>> TestStrategiesAsync(
        IReadOnlyList<StrategyDefinition> strategies,
        IReadOnlyList<string> domains,
        int baseTestPort = 10910,
        Action<StrategyTestResult, int, int>? onProgress = null,
        CancellationToken ct = default,
        string? bindIp = null)
    {
        var results = new List<StrategyTestResult>(strategies.Count);
        var urls = domains
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Select(d => d.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         d.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? d : $"https://{d}")
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (int i = 0; i < strategies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var result = await TestOneAsync(strategies[i], urls, baseTestPort, bindIp, ct);
            results.Add(result);
            onProgress?.Invoke(result, i + 1, strategies.Count);
        }

        return results;
    }

    private static async Task<StrategyTestResult> TestOneAsync(
        StrategyDefinition strategy,
        IReadOnlyList<string> urls,
        int baseTestPort,
        string? bindIp,
        CancellationToken ct)
    {
        if (urls.Count == 0)
        {
            return new StrategyTestResult { Strategy = strategy, DomainBreakdown = "No valid test URLs" };
        }

        int port = NetUtil.FindAvailableTcpPort(baseTestPort);
        using var dpi = new CiaDpiService("tester");
        try
        {
            dpi.Start("127.0.0.1", port, strategy.Arguments, bindIp);
        }
        catch (Exception ex)
        {
            return Failed(strategy, urls.Count, $"Failed to start ciadpi: {ex.Message}");
        }

        try
        {
            if (!await NetUtil.WaitForTcpPortAsync(IPAddress.Loopback, port, TimeSpan.FromSeconds(4), ct))
            {
                return Failed(strategy, urls.Count, dpi.IsRunning
                    ? "ciadpi did not start listening"
                    : "ciadpi rejected these flags");
            }

            using var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"socks5://127.0.0.1:{port}"),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromSeconds(30)
            };
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(7) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");

            var tasks = urls.Select(async url =>
            {
                var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
                var sw = Stopwatch.StartNew();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, url);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    // Any HTTP response means the TLS handshake got through the DPI
                    return (Host: host, Ok: true, Ms: sw.ElapsedMilliseconds);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return (Host: host, Ok: false, Ms: sw.ElapsedMilliseconds);
                }
            }).ToArray();

            var outcomes = await Task.WhenAll(tasks);
            int passed = outcomes.Count(o => o.Ok);
            long avgMs = passed > 0 ? (long)outcomes.Where(o => o.Ok).Average(o => o.Ms) : 0;

            return new StrategyTestResult
            {
                Strategy = strategy,
                PassedCount = passed,
                TotalCount = urls.Count,
                AverageLatencyMs = avgMs,
                DomainBreakdown = string.Join(", ", outcomes.Select(o => $"{o.Host}: {(o.Ok ? $"{o.Ms}ms" : "FAIL")}"))
            };
        }
        finally
        {
            dpi.Stop();
        }
    }

    private static StrategyTestResult Failed(StrategyDefinition strategy, int total, string reason) => new()
    {
        Strategy = strategy,
        PassedCount = 0,
        TotalCount = total,
        AverageLatencyMs = 0,
        DomainBreakdown = reason
    };
}
