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
    public async Task<List<StrategyTestResult>> TestStrategiesAsync(
        IReadOnlyList<StrategyDefinition> strategies,
        IReadOnlyList<string> domains,
        int baseTestPort = 10910,
        Action<StrategyTestResult, int, int>? onProgress = null,
        CancellationToken ct = default)
    {
        var results = new List<StrategyTestResult>(strategies.Count);

        for (int i = 0; i < strategies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var strategy = strategies[i];
            int port = baseTestPort + (i % 20);

            using var dpi = new CiaDpiService();
            dpi.Start("127.0.0.1", port, strategy.Arguments);
            await Task.Delay(250, ct);

            if (!dpi.IsRunning)
            {
                var failedResult = new StrategyTestResult
                {
                    Strategy = strategy,
                    PassedCount = 0,
                    TotalCount = domains.Count,
                    AverageLatencyMs = 0,
                    DomainBreakdown = "Failed to start ciadpi with these flags"
                };
                results.Add(failedResult);
                onProgress?.Invoke(failedResult, i + 1, strategies.Count);
                continue;
            }

            var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"socks5://127.0.0.1:{port}"),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(4)
            };

            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

            // Test domains concurrently for this strategy (much faster!)
            var tasks = domains.Select(async rawDomain =>
            {
                var url = rawDomain.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? rawDomain
                    : $"https://{rawDomain}";
                var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : rawDomain;

                var sw = Stopwatch.StartNew();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, url);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    return (Host: host, Ok: true, Ms: sw.ElapsedMilliseconds);
                }
                catch
                {
                    return (Host: host, Ok: false, Ms: sw.ElapsedMilliseconds);
                }
            }).ToArray();

            var outcomes = await Task.WhenAll(tasks);
            dpi.Stop();

            int passed = outcomes.Count(o => o.Ok);
            long avgMs = passed > 0 ? (long)outcomes.Where(o => o.Ok).Average(o => o.Ms) : 0;
            var breakdown = string.Join(", ", outcomes.Select(o => $"{o.Host}: {(o.Ok ? $"{o.Ms}ms" : "FAIL")}"));

            var result = new StrategyTestResult
            {
                Strategy = strategy,
                PassedCount = passed,
                TotalCount = domains.Count,
                AverageLatencyMs = avgMs,
                DomainBreakdown = breakdown
            };

            results.Add(result);
            onProgress?.Invoke(result, i + 1, strategies.Count);
        }

        return results;
    }
}
