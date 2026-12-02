using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

public sealed class SiteTrackerService : IDisposable
{
    private sealed class MutableSiteState
    {
        public string Host { get; set; } = string.Empty;
        public string Category { get; set; } = "Web";
        public string Protocol { get; set; } = "TLS";
        public string RemoteEndpoint { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public string AppliedTrick { get; set; } = string.Empty;
        public string Status { get; set; } = "Active";
        public int ActiveConnections;
        public int TotalConnections;
        public long BytesSent;
        public long BytesReceived;
        public long LastLatencyMs;
        public DateTime LastSeen { get; set; } = DateTime.Now;
        public SiteBypassAction Action { get; set; } = SiteBypassAction.AutoBypass;
    }

    private readonly ConcurrentDictionary<string, MutableSiteState> _sites = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _ipToHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, string> _pidToName = new();
    private CancellationTokenSource? _bgCts;

    public bool KernelMonitorEnabled { get; set; }
    public Func<string, string>? KernelRuleResolver { get; set; }

    public void StartBackgroundDnsAndProcessSync()
    {
        StopBackgroundSync();
        _bgCts = new CancellationTokenSource();
        var ct = _bgCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RefreshWindowsDnsCacheAsync(ct);
                    if (KernelMonitorEnabled)
                    {
                        SampleKernelConnections();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Keep monitor resilient
                }
                await Task.Delay(KernelMonitorEnabled ? 1200 : 2500, ct);
            }
        }, ct);
    }

    public void StopBackgroundSync()
    {
        _bgCts?.Cancel();
        _bgCts?.Dispose();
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
            state.LastSeen = DateTime.Now;
        }
        Interlocked.Increment(ref state.ActiveConnections);
        Interlocked.Increment(ref state.TotalConnections);
        return key;
    }

    public void UpgradeConnectionHost(string oldKey, string newHost, string protocol, string appliedTrick, SiteBypassAction action)
    {
        if (string.IsNullOrWhiteSpace(newHost) || oldKey.Equals(newHost, StringComparison.OrdinalIgnoreCase))
            return;

        if (_sites.TryGetValue(oldKey, out var oldState))
        {
            Interlocked.Decrement(ref oldState.ActiveConnections);
        }

        var remoteIp = oldKey.Split(':')[0];
        LearnIpHostMapping(remoteIp, newHost);
        BeginConnection(newHost, oldState?.RemoteEndpoint ?? string.Empty, protocol, appliedTrick, action, oldState?.LastLatencyMs ?? 0);
    }

    public void AddBytes(string key, long sent, long received)
    {
        if (_sites.TryGetValue(key, out var state))
        {
            if (sent > 0) Interlocked.Add(ref state.BytesSent, sent);
            if (received > 0) Interlocked.Add(ref state.BytesReceived, received);
            state.LastSeen = DateTime.Now;
        }
    }

    public void EndConnection(string key, bool hadError = false)
    {
        if (_sites.TryGetValue(key, out var state))
        {
            var remaining = Interlocked.Decrement(ref state.ActiveConnections);
            if (remaining < 0) Interlocked.Exchange(ref state.ActiveConnections, 0);
            lock (state)
            {
                state.LastSeen = DateTime.Now;
                if (hadError && state.ActiveConnections == 0)
                    state.Status = "Reset/Err";
                else if (state.ActiveConnections == 0)
                    state.Status = state.Action == SiteBypassAction.DirectExclude ? "Direct" : "Bypassed ✓";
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
                    ActiveConnections = Volatile.Read(ref s.ActiveConnections),
                    TotalConnections = Volatile.Read(ref s.TotalConnections),
                    BytesSent = Volatile.Read(ref s.BytesSent),
                    BytesReceived = Volatile.Read(ref s.BytesReceived),
                    LastLatencyMs = s.LastLatencyMs,
                    LastSeen = s.LastSeen,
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
        var trimmed = host.Trim();
        return string.IsNullOrEmpty(trimmed) ? "unknown" : trimmed;
    }

    private async Task RefreshWindowsDnsCacheAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ipconfig.exe",
            Arguments = "/displaydns",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return;
        var output = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        string? currentRecord = null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Record Name", StringComparison.OrdinalIgnoreCase))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) currentRecord = line[(colon + 1)..].Trim();
            }
            else if (currentRecord != null &&
                     (line.StartsWith("A (Host) Record", StringComparison.OrdinalIgnoreCase) ||
                      line.StartsWith("AAAA Record", StringComparison.OrdinalIgnoreCase)))
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    var ip = line[(colon + 1)..].Trim();
                    if (IPAddress.TryParse(ip, out _))
                    {
                        _ipToHost[ip] = currentRecord;
                    }
                }
            }
        }
    }

    private void SampleKernelConnections()
    {
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (remoteIp, remotePort, pid) in GetActiveTcpConnections())
        {
            if (IsLocalOrPrivate(remoteIp)) continue;
            var host = ResolveHostFromIp(remoteIp) ?? remoteIp;
            var procName = GetProcessName(pid);
            var rule = KernelRuleResolver?.Invoke(host) ?? "Zapret Kernel Filter";
            var action = rule.Contains("Excluded", StringComparison.OrdinalIgnoreCase)
                ? SiteBypassAction.DirectExclude
                : SiteBypassAction.AutoBypass;

            var key = NormalizeSiteKey(host);
            activeKeys.Add(key);

            var state = _sites.GetOrAdd(key, k => new MutableSiteState
            {
                Host = k,
                Category = SiteClassifier.Classify(k),
                TotalConnections = 1
            });

            lock (state)
            {
                state.Protocol = remotePort == 80 ? "HTTP" : "TLS";
                state.RemoteEndpoint = $"{remoteIp}:{remotePort}";
                state.ProcessName = procName;
                state.AppliedTrick = rule;
                state.Action = action;
                state.Status = action == SiteBypassAction.DirectExclude ? "Direct" : "Active";
                state.LastSeen = DateTime.Now;
                Volatile.Write(ref state.ActiveConnections, 1);
            }
        }

        foreach (var kv in _sites)
        {
            if (!activeKeys.Contains(kv.Key))
            {
                Volatile.Write(ref kv.Value.ActiveConnections, 0);
                lock (kv.Value)
                {
                    kv.Value.Status = kv.Value.Action == SiteBypassAction.DirectExclude ? "Direct" : "Bypassed ✓";
                }
            }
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

    private static bool IsLocalOrPrivate(string ipStr)
    {
        if (!IPAddress.TryParse(ipStr, out var ip)) return true;
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
        }
        return false;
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

    private static List<(string RemoteIp, int RemotePort, int Pid)> GetActiveTcpConnections()
    {
        var results = new List<(string, int, int)>();
        int buffSize = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref buffSize, false, AfInet, TcpTableOwnerPidAll, 0);
        if (buffSize <= 0) return results;

        IntPtr buff = Marshal.AllocHGlobal(buffSize);
        try
        {
            if (GetExtendedTcpTable(buff, ref buffSize, false, AfInet, TcpTableOwnerPidAll, 0) != 0)
                return results;

            int numEntries = Marshal.ReadInt32(buff);
            IntPtr rowPtr = buff + 4;
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

            for (int i = 0; i < numEntries; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                // 5 = ESTABLISHED, 3 = SYN_SENT
                if (row.state is 5 or 3 && row.remoteAddr != 0)
                {
                    var ip = new IPAddress(row.remoteAddr).ToString();
                    int port = ((int)(row.remotePort & 0xFF) << 8) | (int)((row.remotePort >> 8) & 0xFF);
                    results.Add((ip, port, (int)row.owningPid));
                }
                rowPtr += rowSize;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buff);
        }
        return results;
    }

    #endregion

    public void Dispose() => StopBackgroundSync();
}
