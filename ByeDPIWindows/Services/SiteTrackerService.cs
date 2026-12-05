using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

public sealed class SiteTrackerService : IDisposable
{
    private const int MaxTrackedSites = 1200;
    private const int PrunedSiteTarget = 800;
    private const int MaxIpMappings = 50_000;

    private sealed class MutableSiteState
    {
        public string Host = string.Empty;
        public string Category = "Web";
        public string Protocol = "TLS";
        public string RemoteEndpoint = string.Empty;
        public string ProcessName = string.Empty;
        public string AppliedTrick = string.Empty;
        public string Status = "Active";
        public int ActiveConnections;
        public int TotalConnections;
        public long BytesSent;
        public long BytesReceived;
        public long LastLatencyMs;
        public long LastSeenTicks = DateTime.Now.Ticks;
        public SiteBypassAction Action = SiteBypassAction.AutoBypass;
    }

    private readonly record struct TcpRow(IPAddress LocalAddr, int LocalPort, IPAddress RemoteAddr, int RemotePort, int Pid, uint State);

    private readonly ConcurrentDictionary<string, MutableSiteState> _sites = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _ipToHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, string> _pidToName = new();
    private readonly object _tcpTableLock = new();
    private List<TcpRow> _tcpTableCache = [];
    private DateTime _tcpTableTime = DateTime.MinValue;
    private CancellationTokenSource? _bgCts;
    private readonly object _bgLock = new();

    public bool KernelMonitorEnabled { get; set; }
    public Func<string, string>? KernelRuleResolver { get; set; }

    public void StartBackgroundDnsAndProcessSync()
    {
        CancellationToken ct;
        lock (_bgLock)
        {
            StopBackgroundSyncInternal();
            _bgCts = new CancellationTokenSource();
            ct = _bgCts.Token;
        }

        _ = Task.Run(async () =>
        {
            var lastDns = DateTime.MinValue;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (DateTime.UtcNow - lastDns > TimeSpan.FromSeconds(4))
                    {
                        lastDns = DateTime.UtcNow;
                        await RefreshWindowsDnsCacheAsync(ct);
                    }
                    if (KernelMonitorEnabled)
                    {
                        SampleKernelConnections();
                    }
                    Prune();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Keep monitor resilient
                }

                try
                {
                    await Task.Delay(KernelMonitorEnabled ? 1500 : 2000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, ct);
    }

    public void StopBackgroundSync()
    {
        lock (_bgLock)
        {
            StopBackgroundSyncInternal();
        }
    }

    private void StopBackgroundSyncInternal()
    {
        if (_bgCts == null) return;
        try { _bgCts.Cancel(); } catch { }
        _bgCts.Dispose();
        _bgCts = null;
    }

    public void LearnIpHostMapping(string ip, string host)
    {
        if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(host)) return;
        if (IPAddress.TryParse(host, out _)) return;
        _ipToHost[ip] = host;
    }

    public string? ResolveHostFromIp(string ip)
    {
        return _ipToHost.TryGetValue(ip, out var host) ? host : null;
    }

    public string BeginConnection(
        string host,
        string remoteEndpoint,
        string protocol,
        string appliedTrick,
        SiteBypassAction action,
        long connectLatencyMs = 0,
        string processName = "")
    {
        var key = NormalizeSiteKey(host);
        var state = _sites.GetOrAdd(key, k => new MutableSiteState
        {
            Host = k,
            Category = SiteClassifier.Classify(k)
        });

        lock (state)
        {
            state.Protocol = protocol;
            if (!string.IsNullOrWhiteSpace(remoteEndpoint)) state.RemoteEndpoint = remoteEndpoint;
            if (!string.IsNullOrWhiteSpace(processName)) state.ProcessName = processName;
            state.AppliedTrick = appliedTrick;
            state.Action = action;
            state.Status = action == SiteBypassAction.DirectExclude ? "Direct" : "Active";
            if (connectLatencyMs > 0) state.LastLatencyMs = connectLatencyMs;
            state.LastSeenTicks = DateTime.Now.Ticks;
            state.ActiveConnections++;
            state.TotalConnections++;
        }
        return key;
    }

    public void SetProcessName(string key, string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        if (_sites.TryGetValue(key, out var state))
        {
            lock (state) state.ProcessName = processName;
        }
    }

    public void AddBytes(string key, long sent, long received)
    {
        if (_sites.TryGetValue(key, out var state))
        {
            if (sent > 0) Interlocked.Add(ref state.BytesSent, sent);
            if (received > 0) Interlocked.Add(ref state.BytesReceived, received);
            Interlocked.Exchange(ref state.LastSeenTicks, DateTime.Now.Ticks);
        }
    }

    public void EndConnection(string key, bool hadError = false)
    {
        if (_sites.TryGetValue(key, out var state))
        {
            lock (state)
            {
                state.ActiveConnections = Math.Max(0, state.ActiveConnections - 1);
                state.LastSeenTicks = DateTime.Now.Ticks;
                if (state.ActiveConnections == 0)
                {
                    state.Status = hadError
                        ? "Reset/Err"
                        : state.Action == SiteBypassAction.DirectExclude ? "Direct" : "Bypassed ✓";
                }
            }
        }
    }

    public void UpdateActionForHost(string host, SiteBypassAction action, string appliedTrick)
    {
        var key = NormalizeSiteKey(host);
        if (_sites.TryGetValue(key, out var state))
        {
            lock (state)
            {
                state.Action = action;
                state.AppliedTrick = appliedTrick;
                if (action == SiteBypassAction.DirectExclude) state.Status = "Direct";
            }
        }
    }

    public void Clear() => _sites.Clear();

    public List<LiveSiteEntry> GetSnapshot()
    {
        var list = new List<LiveSiteEntry>(_sites.Count);
        foreach (var kv in _sites)
        {
            var s = kv.Value;
            lock (s)
            {
                list.Add(new LiveSiteEntry
                {
                    Host = s.Host,
                    Category = s.Category,
                    Protocol = s.Protocol,
                    RemoteEndpoint = s.RemoteEndpoint,
                    ProcessName = s.ProcessName,
                    AppliedTrick = s.AppliedTrick,
                    Status = s.Status,
                    ActiveConnections = s.ActiveConnections,
                    TotalConnections = s.TotalConnections,
                    BytesSent = Interlocked.Read(ref s.BytesSent),
                    BytesReceived = Interlocked.Read(ref s.BytesReceived),
                    LastLatencyMs = s.LastLatencyMs,
                    LastSeen = new DateTime(Interlocked.Read(ref s.LastSeenTicks)),
                    Action = s.Action
                });
            }
        }

        return list
            .OrderByDescending(x => x.ActiveConnections > 0)
            .ThenByDescending(x => x.LastSeen)
            .ToList();
    }

    private static string NormalizeSiteKey(string host)
    {
        var trimmed = (host ?? string.Empty).Trim().TrimEnd('.');
        return string.IsNullOrEmpty(trimmed) ? "unknown" : trimmed.ToLowerInvariant();
    }

    private void Prune()
    {
        if (_sites.Count > MaxTrackedSites)
        {
            var victims = _sites
                .Where(kv => Volatile.Read(ref kv.Value.ActiveConnections) == 0)
                .OrderBy(kv => Interlocked.Read(ref kv.Value.LastSeenTicks))
                .Take(_sites.Count - PrunedSiteTarget)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in victims) _sites.TryRemove(key, out _);
        }

        if (_ipToHost.Count > MaxIpMappings) _ipToHost.Clear();
        if (_pidToName.Count > 2000) _pidToName.Clear();
    }

    /// <summary>
    /// Parses "ipconfig /displaydns" without relying on English labels: each block starts with the queried
    /// name followed by a dashed line, and every "label : value" line whose value is an IP maps to that name.
    /// </summary>
    private async Task RefreshWindowsDnsCacheAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = System.IO.Path.Combine(Environment.SystemDirectory, "ipconfig.exe"),
            Arguments = "/displaydns",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string output;
        try
        {
            output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(); } catch { }
            if (ct.IsCancellationRequested) throw;
            return;
        }

        string? blockName = null;
        string? previousLine = null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("----", StringComparison.Ordinal))
            {
                blockName = previousLine;
                previousLine = null;
                continue;
            }

            if (blockName != null)
            {
                int colon = line.LastIndexOf(" : ", StringComparison.Ordinal);
                if (colon > 0)
                {
                    var value = line[(colon + 3)..].Trim();
                    if (IPAddress.TryParse(value, out _) && !IPAddress.TryParse(blockName, out _))
                    {
                        _ipToHost[value] = blockName.ToLowerInvariant();
                    }
                }
            }
            previousLine = line;
        }
    }

    private void SampleKernelConnections()
    {
        var counts = new Dictionary<string, (int Count, string Endpoint, int Port, int Pid)>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in GetTcpTable(forceRefresh: true))
        {
            if (row.State is not (5 or 3)) continue; // ESTABLISHED, SYN_SENT
            if (NetUtil.IsLocalOrPrivate(row.RemoteAddr)) continue;

            var ip = row.RemoteAddr.ToString();
            var key = NormalizeSiteKey(ResolveHostFromIp(ip) ?? ip);
            counts[key] = counts.TryGetValue(key, out var c)
                ? (c.Count + 1, c.Endpoint, c.Port, c.Pid)
                : (1, $"{ip}:{row.RemotePort}", row.RemotePort, row.Pid);
        }

        foreach (var (key, info) in counts)
        {
            var rule = KernelRuleResolver?.Invoke(key) ?? "Zapret Kernel Filter";
            var action = rule.Contains("Excluded", StringComparison.OrdinalIgnoreCase)
                ? SiteBypassAction.DirectExclude
                : SiteBypassAction.AutoBypass;

            var state = _sites.GetOrAdd(key, k => new MutableSiteState
            {
                Host = k,
                Category = SiteClassifier.Classify(k)
            });

            lock (state)
            {
                if (info.Count > state.ActiveConnections)
                    state.TotalConnections += info.Count - state.ActiveConnections;
                state.Protocol = info.Port == 80 ? "HTTP" : info.Port == 443 ? "TLS" : "TCP";
                state.RemoteEndpoint = info.Endpoint;
                state.ProcessName = GetProcessName(info.Pid);
                state.AppliedTrick = rule;
                state.Action = action;
                state.Status = action == SiteBypassAction.DirectExclude ? "Direct" : "Active";
                state.LastSeenTicks = DateTime.Now.Ticks;
                state.ActiveConnections = info.Count;
            }
        }

        foreach (var kv in _sites)
        {
            if (counts.ContainsKey(kv.Key)) continue;
            lock (kv.Value)
            {
                if (kv.Value.ActiveConnections == 0) continue;
                kv.Value.ActiveConnections = 0;
                kv.Value.Status = kv.Value.Action == SiteBypassAction.DirectExclude ? "Direct" : "Bypassed ✓";
            }
        }
    }

    /// <summary>Finds which local application owns the client side of a loopback proxy connection.</summary>
    public string? LookupClientProcessName(int clientPort, int proxyPort)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            foreach (var row in GetTcpTable(forceRefresh: attempt > 0))
            {
                if (row.LocalPort == clientPort && row.RemotePort == proxyPort)
                {
                    if (row.Pid == Environment.ProcessId) continue;
                    return GetProcessName(row.Pid);
                }
            }
        }
        return null;
    }

    private List<TcpRow> GetTcpTable(bool forceRefresh)
    {
        lock (_tcpTableLock)
        {
            var age = DateTime.UtcNow - _tcpTableTime;
            if (age < TimeSpan.FromMilliseconds(forceRefresh ? 100 : 750))
                return _tcpTableCache;

            _tcpTableCache = ReadTcpTable();
            _tcpTableTime = DateTime.UtcNow;
            return _tcpTableCache;
        }
    }

    private string GetProcessName(int pid)
    {
        if (pid <= 4) return "System";
        if (_pidToName.TryGetValue(pid, out var cached)) return cached;
        try
        {
            using var p = Process.GetProcessById(pid);
            var name = p.ProcessName + ".exe";
            _pidToName[pid] = name;
            return name;
        }
        catch
        {
            return $"PID:{pid}";
        }
    }

    #region iphlpapi.dll TCP Table P/Invoke

    private const int AfInet = 2;
    private const int TcpTableOwnerPidAll = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    private static int NetworkPort(uint raw) => (int)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));

    private static List<TcpRow> ReadTcpTable()
    {
        var results = new List<TcpRow>();
        int buffSize = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref buffSize, false, AfInet, TcpTableOwnerPidAll, 0);

        for (int attempt = 0; attempt < 3 && buffSize > 0; attempt++)
        {
            // Table can grow between the size query and the read; over-allocate a little
            buffSize += 4096;
            IntPtr buff = Marshal.AllocHGlobal(buffSize);
            try
            {
                uint rc = GetExtendedTcpTable(buff, ref buffSize, false, AfInet, TcpTableOwnerPidAll, 0);
                if (rc == 122) continue; // ERROR_INSUFFICIENT_BUFFER
                if (rc != 0) return results;

                int numEntries = Marshal.ReadInt32(buff);
                IntPtr rowPtr = buff + 4;
                int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

                for (int i = 0; i < numEntries; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                    results.Add(new TcpRow(
                        new IPAddress(row.localAddr),
                        NetworkPort(row.localPort),
                        new IPAddress(row.remoteAddr),
                        NetworkPort(row.remotePort),
                        (int)row.owningPid,
                        row.state));
                    rowPtr += rowSize;
                }
                return results;
            }
            finally
            {
                Marshal.FreeHGlobal(buff);
            }
        }
        return results;
    }

    #endregion

    public void Dispose() => StopBackgroundSync();
}
