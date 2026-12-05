using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Disconnecting
}

/// <summary>
/// Orchestrates one bypass session: ciadpi workers + inspector + (system proxy | Wintun tunnel), or Zapret.
/// All lifecycle changes are serialized through a single gate; workers that die unexpectedly trigger a
/// bounded automatic restart of the session.
/// </summary>
public sealed class VpnController : IDisposable
{
    private const int MaxAutoRestarts = 3;
    private static readonly TimeSpan AutoRestartWindow = TimeSpan.FromSeconds(90);

    private sealed record RuleSet(HashSet<string> Excluded, HashSet<string> Boosted);

    private readonly CiaDpiService _mainCiadpi = new("ciadpi");
    private readonly CiaDpiService _boostCiadpi = new("ciadpi-boost");
    private readonly SystemProxyService _systemProxy = new();
    private readonly TunService _tun = new();
    private readonly ZapretService _zapret = new();
    private readonly TrafficMonitorProxy _inspector;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTime> _recentRestarts = new();

    private volatile RuleSet _rules = new([], []);
    private AppSettings? _session;
    private int _sessionId;
    private volatile bool _disposed;
    private CancellationTokenSource? _netChangeDebounce;
    private bool _networkWatchActive;

    public SiteTrackerService SiteTracker { get; } = new();
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public DateTimeOffset? ConnectedAt { get; private set; }
    public RoutingMode ActiveMode { get; private set; }
    public int ActiveListenPort { get; private set; } = 1080;
    public string ActiveClientIp { get; private set; } = "127.0.0.1";
    public string? PhysicalIp { get; private set; }

    public event Action<ConnectionState>? StateChanged;
    public event Action<string>? LogReceived;

    /// <summary>Raised when a running session fails on its own (not from a user action).</summary>
    public event Action<string>? ErrorOccurred;

    public VpnController()
    {
        _inspector = new TrafficMonitorProxy(SiteTracker) { RuleResolver = ResolveSiteRule };

        _mainCiadpi.LogReceived += Log;
        _boostCiadpi.LogReceived += Log;
        _tun.LogReceived += Log;
        _zapret.LogReceived += Log;
        _inspector.LogReceived += Log;

        _mainCiadpi.Exited += code => OnWorkerExited($"ciadpi exited unexpectedly (code {code})");
        _tun.Exited += code => OnWorkerExited($"tun2socks exited unexpectedly (code {code})");
        _zapret.Exited += code => OnWorkerExited($"winws exited unexpectedly (code {code})");
        _boostCiadpi.Exited += code =>
        {
            _inspector.HasBoostWorker = false;
            Log($"[core] Boost worker exited (code {code}); boosted sites now use the main strategy.");
        };
    }

    private void Log(string msg) => LogReceived?.Invoke(msg);

    public string ActiveEndpointDescription => ActiveMode switch
    {
        RoutingMode.ZapretKernel => "Kernel filter (WinDivert)",
        RoutingMode.TunVpn => $"TUN → {FormatHostPort(ActiveClientIp, ActiveListenPort)} via {PhysicalIp ?? "auto"}",
        _ => $"Proxy (HTTP/SOCKS): {FormatHostPort(ActiveClientIp, ActiveListenPort)}"
    };

    private static string FormatHostPort(string ip, int port) => ip.Contains(':') ? $"[{ip}]:{port}" : $"{ip}:{port}";

    #region Rules

    /// <summary>Replaces the per-site rules. Safe to call from any thread at any time.</summary>
    public void UpdateRules(IEnumerable<string>? excluded, IEnumerable<string>? boosted)
    {
        _rules = new RuleSet(DomainMatcher.BuildSet(excluded), DomainMatcher.BuildSet(boosted));
    }

    private SiteBypassAction ResolveSiteRule(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return SiteBypassAction.AutoBypass;
        var rules = _rules;
        if (DomainMatcher.Matches(host, rules.Excluded)) return SiteBypassAction.DirectExclude;
        if (DomainMatcher.Matches(host, rules.Boosted)) return SiteBypassAction.ForceAggressive;
        return SiteBypassAction.AutoBypass;
    }

    public void NotifySiteRuleChanged(string host, SiteBypassAction newAction)
    {
        var label = newAction switch
        {
            SiteBypassAction.DirectExclude => "Direct (Bypassed DPI)",
            SiteBypassAction.ForceAggressive => _inspector.HasBoostWorker ? _inspector.BoostStrategyLabel : _inspector.MainStrategyLabel,
            _ => _inspector.MainStrategyLabel
        };
        SiteTracker.UpdateActionForHost(host, newAction, label);
    }

    #endregion

    #region Lifecycle

    public async Task StartAsync(AppSettings settings, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct);
        try
        {
            if (State != ConnectionState.Disconnected) return;
            _session = Snapshot(settings);
            _recentRestarts.Clear();
            UpdateRules(_session.ExcludedDomains, _session.BoostedDomains);
            SiteTracker.Clear();

            try
            {
                await StartCoreAsync(_session, ct);
                ConnectedAt = DateTimeOffset.Now;
                SetState(ConnectionState.Connected);
            }
            catch (Exception ex)
            {
                Log($"[error] {ex.Message}");
                CleanupInternal();
                SetState(ConnectionState.Disconnected);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies new settings to a running session (stop + start). No-op when disconnected.</summary>
    public async Task RestartAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (State == ConnectionState.Disconnected) return;
        await StopAsync();
        await StartAsync(settings, ct);
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (State == ConnectionState.Disconnected) return;
            SetState(ConnectionState.Disconnecting);
            Interlocked.Increment(ref _sessionId);
            CleanupInternal();
            ConnectedAt = null;
            SetState(ConnectionState.Disconnected);
            Log("[core] Disconnected.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartCoreAsync(AppSettings s, CancellationToken ct)
    {
        Interlocked.Increment(ref _sessionId);
        SetState(ConnectionState.Connecting);
        ActiveMode = s.RoutingMode;
        CleanupOrphanedOwnedProcesses();

        if (s.RoutingMode == RoutingMode.ZapretKernel)
        {
            await StartZapretAsync(s, ct);
            return;
        }

        PhysicalIp = null;
        if (s.RoutingMode == RoutingMode.TunVpn)
        {
            if (!TunService.IsAdministrator())
                throw new UnauthorizedAccessException("Full VPN Tunnel (Wintun) requires Administrator privileges.");

            var (iface, ip) = TunService.GetPrimaryPhysicalInterface();
            if (string.IsNullOrWhiteSpace(ip))
                throw new InvalidOperationException("No active physical network adapter with an IPv4 address was found. Check your network connection.");
            PhysicalIp = ip;
            Log($"[core] Primary physical interface: {iface ?? "auto"} ({ip})");
        }

        // 1. Front proxy (what clients connect to)
        int listenPort = _inspector.Start(s.ListenIp, s.ListenPort);
        ActiveListenPort = listenPort;
        ActiveClientIp = NetUtil.ClientFacingIp(s.ListenIp);
        if (listenPort != s.ListenPort)
            Log($"[core] Port {s.ListenPort} was busy; using {listenPort} instead.");

        // 2. ciadpi workers on private loopback ports
        int mainPort = NetUtil.FindAvailableTcpPort(listenPort + 1, listenPort);
        _mainCiadpi.Start("127.0.0.1", mainPort, s.ActiveArgs, PhysicalIp);
        _inspector.MainCiadpiPort = mainPort;
        _inspector.HasBoostWorker = false;
        _inspector.PhysicalBindIp = s.RoutingMode == RoutingMode.TunVpn ? PhysicalIp : null;
        _inspector.MainStrategyLabel = BuildShortStrategyLabel(s.SelectedPresetName, s.ActiveArgs);
        _inspector.BoostStrategyLabel = "Boost: Aggressive Multi-Chain";
        // In TUN mode every client is tun2socks, so per-app attribution would be meaningless
        _inspector.AttributeProcesses = s.RoutingMode == RoutingMode.SystemProxy;

        if (!await NetUtil.WaitForTcpPortAsync(IPAddress.Loopback, mainPort, TimeSpan.FromSeconds(8), ct))
        {
            throw new InvalidOperationException(_mainCiadpi.IsRunning
                ? "ciadpi did not start listening in time. See the Logs tab."
                : "ciadpi exited immediately — the strategy arguments are probably invalid. See the Logs tab.");
        }

        if (_rules.Boosted.Count > 0 && !string.IsNullOrWhiteSpace(s.BoostArgs))
        {
            await StartBoostWorkerAsync(s.BoostArgs, listenPort, mainPort, ct);
        }

        // 3. Live site monitor
        SiteTracker.KernelMonitorEnabled = false;
        SiteTracker.KernelRuleResolver = null;
        SiteTracker.StartBackgroundDnsAndProcessSync();

        // 4. Route traffic into the front proxy
        if (s.RoutingMode == RoutingMode.SystemProxy)
        {
            _systemProxy.Enable(ActiveClientIp, listenPort);
            Log($"[proxy] Windows system proxy enabled -> {FormatHostPort(ActiveClientIp, listenPort)} (HTTP + HTTPS).");
        }
        else
        {
            await _tun.StartAsync(ActiveClientIp, listenPort, s.CustomDnsServer, ct);
            StartNetworkWatch();
        }

        Log($"[core] Connected ({s.RoutingMode}).");
    }

    private async Task StartZapretAsync(AppSettings s, CancellationToken ct)
    {
        if (!TunService.IsAdministrator())
            throw new UnauthorizedAccessException("Kernel Turbo (Zapret) mode requires Administrator privileges.");

        _zapret.Start(s.SelectedZapretPreset, s.ZapretGameFilter, s.ExcludedDomains, s.BoostedDomains);

        // winws exits within a moment when the WinDivert driver cannot load
        await Task.Delay(1500, ct);
        if (!_zapret.IsRunning)
        {
            throw new InvalidOperationException(
                "winws.exe stopped right after starting. Usually another WinDivert tool (GoodbyeDPI, another Zapret, some VPNs) " +
                "is running, or antivirus / driver policy blocked WinDivert64.sys. See the Logs tab for details.");
        }

        SiteTracker.KernelRuleResolver = _zapret.ResolveRuleForHost;
        SiteTracker.KernelMonitorEnabled = true;
        SiteTracker.StartBackgroundDnsAndProcessSync();
        Log($"[core] Connected in Kernel Turbo (Zapret: {s.SelectedZapretPreset}).");
    }

    private async Task<bool> StartBoostWorkerAsync(string boostArgs, int listenPort, int mainPort, CancellationToken ct)
    {
        int boostPort = NetUtil.FindAvailableTcpPort(mainPort + 1, listenPort, mainPort);
        try
        {
            _boostCiadpi.Start("127.0.0.1", boostPort, boostArgs, PhysicalIp);
            if (await NetUtil.WaitForTcpPortAsync(IPAddress.Loopback, boostPort, TimeSpan.FromSeconds(6), ct))
            {
                _inspector.BoostCiadpiPort = boostPort;
                _inspector.HasBoostWorker = true;
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"[core] Boost worker failed: {ex.Message}");
        }

        _boostCiadpi.Stop();
        Log("[core] Boost worker unavailable; boosted sites will use the main strategy.");
        return false;
    }

    /// <summary>Starts the boost worker on demand (e.g. after the user boosts a site while connected).</summary>
    public void EnsureBoostWorkerStarted(AppSettings settings)
    {
        var boostArgs = settings.BoostArgs;
        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (State != ConnectionState.Connected || ActiveMode == RoutingMode.ZapretKernel) return;
                if (_boostCiadpi.IsRunning && _inspector.HasBoostWorker) return;
                if (string.IsNullOrWhiteSpace(boostArgs)) return;
                await StartBoostWorkerAsync(boostArgs, ActiveListenPort, _inspector.MainCiadpiPort, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log($"[core] Boost worker failed: {ex.Message}");
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    #endregion

    #region Auto-recovery

    private void OnWorkerExited(string reason)
    {
        if (_disposed || State != ConnectionState.Connected) return;
        int sid = Volatile.Read(ref _sessionId);
        _ = Task.Run(() => RecoverAsync(sid, reason, countsAsFailure: true));
    }

    private async Task RecoverAsync(int sid, string reason, bool countsAsFailure)
    {
        try
        {
            await _gate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed || sid != Volatile.Read(ref _sessionId) || State != ConnectionState.Connected || _session == null) return;

            if (countsAsFailure)
            {
                var now = DateTime.UtcNow;
                while (_recentRestarts.Count > 0 && now - _recentRestarts.Peek() > AutoRestartWindow) _recentRestarts.Dequeue();
                if (_recentRestarts.Count >= MaxAutoRestarts)
                {
                    Log($"[error] {reason}. It keeps failing, so the connection was stopped.");
                    SetState(ConnectionState.Disconnecting);
                    Interlocked.Increment(ref _sessionId);
                    CleanupInternal();
                    ConnectedAt = null;
                    SetState(ConnectionState.Disconnected);
                    ErrorOccurred?.Invoke($"{reason}. Auto-restart gave up after {MaxAutoRestarts} attempts. Check the Logs tab, or try another strategy.");
                    return;
                }
                _recentRestarts.Enqueue(now);
                Log($"[core] {reason}; restarting session (attempt {_recentRestarts.Count}/{MaxAutoRestarts})...");
            }
            else
            {
                Log($"[core] {reason}; restarting session...");
            }

            CleanupInternal();
            await Task.Delay(800);
            try
            {
                await StartCoreAsync(_session, CancellationToken.None);
                SetState(ConnectionState.Connected);
            }
            catch (Exception ex)
            {
                Log($"[error] Restart failed: {ex.Message}");
                CleanupInternal();
                ConnectedAt = null;
                SetState(ConnectionState.Disconnected);
                ErrorOccurred?.Invoke($"Connection lost and could not be restarted: {ex.Message}");
            }
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void StartNetworkWatch()
    {
        if (_networkWatchActive) return;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _networkWatchActive = true;
    }

    private void StopNetworkWatch()
    {
        if (!_networkWatchActive) return;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _networkWatchActive = false;
        try { _netChangeDebounce?.Cancel(); } catch { }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        CancellationTokenSource cts;
        lock (_recentRestarts)
        {
            try { _netChangeDebounce?.Cancel(); } catch { }
            _netChangeDebounce = cts = new CancellationTokenSource();
        }
        int sid = Volatile.Read(ref _sessionId);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000, cts.Token);
                if (State != ConnectionState.Connected || ActiveMode != RoutingMode.TunVpn) return;
                var (_, ip) = TunService.GetPrimaryPhysicalInterface();
                if (string.IsNullOrWhiteSpace(ip) || ip == PhysicalIp) return;
                await RecoverAsync(sid, $"Physical network changed ({PhysicalIp} -> {ip})", countsAsFailure: false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer change event
            }
            catch (Exception ex)
            {
                Log($"[core] Network change handling failed: {ex.Message}");
            }
        });
    }

    #endregion

    #region Helpers

    private static AppSettings Snapshot(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings);
        var copy = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        copy.Normalize();
        return copy;
    }

    private void CleanupOrphanedOwnedProcesses()
    {
        // Leftovers from a previous crash of an older build (current builds use a kill-on-close job object)
        var baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        foreach (var procName in new[] { "ciadpi", "tun2socks", "winws" })
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(procName); }
            catch { continue; }

            foreach (var proc in procs)
            {
                using (proc)
                {
                    try
                    {
                        var path = proc.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path) &&
                            Path.GetFullPath(path).StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
                        {
                            Log($"[core] Cleaning up leftover {procName} process (PID {proc.Id}).");
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(1500);
                        }
                    }
                    catch
                    {
                        // Access denied (elevated process) or already exited
                    }
                }
            }
        }
    }

    private static string BuildShortStrategyLabel(string presetName, string args)
    {
        if (!string.IsNullOrWhiteSpace(presetName) && presetName != "Custom CLI")
        {
            int paren = presetName.IndexOf('(');
            var clean = paren > 0 ? presetName[..paren].Trim() : presetName;
            return $"ByeDPI: {clean}";
        }
        return $"ByeDPI: {StrategyLibrary.DescribeFlags(args)}";
    }

    private void CleanupInternal()
    {
        StopNetworkWatch();
        Try(SiteTracker.StopBackgroundSync);
        Try(_systemProxy.Disable);   // first, so apps stop sending to a proxy that is going away
        Try(_tun.Stop);
        Try(_inspector.Stop);
        Try(_boostCiadpi.Stop);
        Try(_mainCiadpi.Stop);
        Try(_zapret.Stop);
        _inspector.HasBoostWorker = false;
        SiteTracker.KernelMonitorEnabled = false;
        SiteTracker.KernelRuleResolver = null;
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log($"[core] Cleanup warning: {ex.Message}");
        }
    }

    private void SetState(ConnectionState state)
    {
        State = state;
        try { StateChanged?.Invoke(state); } catch { }
    }

    /// <summary>Synchronous teardown for app exit / session end. Restores the system proxy.</summary>
    public void EmergencyStop()
    {
        Interlocked.Increment(ref _sessionId);
        CleanupInternal();
        State = ConnectionState.Disconnected;
        ConnectedAt = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyStop();
        SiteTracker.Dispose();
        _inspector.Dispose();
        _tun.Dispose();
        _boostCiadpi.Dispose();
        _mainCiadpi.Dispose();
        _zapret.Dispose();
    }

    #endregion
}
