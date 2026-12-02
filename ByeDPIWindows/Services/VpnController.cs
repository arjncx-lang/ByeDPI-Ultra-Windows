using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Disconnecting
}

public sealed class VpnController : IDisposable
{
    private readonly CiaDpiService _mainCiadpi = new();
    private readonly CiaDpiService _boostCiadpi = new();
    private readonly SystemProxyService _systemProxy = new();
    private readonly TunService _tun = new();
    private readonly ZapretService _zapret = new();
    private readonly TrafficMonitorProxy _inspector;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private AppSettings? _activeSettings;
    private string? _physicalIp;

    public SiteTrackerService SiteTracker { get; } = new();
    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public DateTimeOffset? ConnectedAt { get; private set; }
    public RoutingMode ActiveMode { get; private set; }
    public int ActiveListenPort { get; private set; } = 1080;

    public event Action<ConnectionState>? StateChanged;
    public event Action<string>? LogReceived;

    public VpnController()
    {
        _inspector = new TrafficMonitorProxy(SiteTracker);
        _inspector.RuleResolver = ResolveSiteRule;

        _mainCiadpi.LogReceived += msg => LogReceived?.Invoke(msg);
        _boostCiadpi.LogReceived += msg => LogReceived?.Invoke("[boost] " + msg);
        _tun.LogReceived += msg => LogReceived?.Invoke(msg);
        _zapret.LogReceived += msg => LogReceived?.Invoke(msg);
        _inspector.LogReceived += msg => LogReceived?.Invoke(msg);

        _mainCiadpi.Exited += _code =>
        {
            if (State is ConnectionState.Connected or ConnectionState.Connecting && ActiveMode != RoutingMode.ZapretKernel)
                _ = StopAsync();
        };

        _tun.Exited += _code =>
        {
            if (State is ConnectionState.Connected or ConnectionState.Connecting && ActiveMode == RoutingMode.TunVpn)
                _ = StopAsync();
        };

        _zapret.Exited += _code =>
        {
            if (State is ConnectionState.Connected or ConnectionState.Connecting && ActiveMode == RoutingMode.ZapretKernel)
                _ = StopAsync();
        };
    }

    public async Task StartAsync(AppSettings settings, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (State != ConnectionState.Disconnected) return;

            SetState(ConnectionState.Connecting);
            _activeSettings = settings;
            ActiveMode = settings.RoutingMode;
            SiteTracker.Clear();

            CleanupOrphanedOwnedProcesses();

            if (settings.RoutingMode == RoutingMode.ZapretKernel)
            {
                if (!TunService.IsAdministrator())
                {
                    SetState(ConnectionState.Disconnected);
                    throw new UnauthorizedAccessException("Kernel Turbo (Zapret) mode requires Administrator privileges.");
                }

                _zapret.Start(
                    settings.SelectedZapretPreset,
                    settings.ZapretGameFilter,
                    settings.ExcludedDomains,
                    settings.BoostedDomains);

                SiteTracker.KernelRuleResolver = _zapret.ResolveRuleForHost;
                SiteTracker.KernelMonitorEnabled = true;
                SiteTracker.StartBackgroundDnsAndProcessSync();

                ConnectedAt = DateTimeOffset.Now;
                SetState(ConnectionState.Connected);
                LogReceived?.Invoke($"[core] Connected in Kernel Turbo (Zapret: {settings.SelectedZapretPreset}).");
                return;
            }

            string? physicalIface = null;
            _physicalIp = null;

            if (settings.RoutingMode == RoutingMode.TunVpn)
            {
                if (!TunService.IsAdministrator())
                {
                    SetState(ConnectionState.Disconnected);
                    throw new UnauthorizedAccessException("Full VPN Tunnel (Wintun) requires Administrator privileges.");
                }

                (physicalIface, _physicalIp) = TunService.GetPrimaryPhysicalInterface();
                LogReceived?.Invoke($"[core] Primary physical interface: {physicalIface ?? "auto"} ({_physicalIp ?? "auto"})");
            }

            int listenPort = FindNextAvailableTcpPort(settings.ListenPort);
            int mainDpiPort = FindNextAvailableTcpPort(listenPort + 1, excludePort: listenPort);
            int boostDpiPort = FindNextAvailableTcpPort(mainDpiPort + 1, excludePort: listenPort, excludePort2: mainDpiPort);

            if (listenPort != settings.ListenPort)
            {
                LogReceived?.Invoke($"[core] Port {settings.ListenPort} was busy; automatically switched SOCKS5 port to {listenPort}.");
            }
            ActiveListenPort = listenPort;

            _mainCiadpi.Start("127.0.0.1", mainDpiPort, settings.ActiveArgs, _physicalIp);

            bool needBoost = settings.BoostedDomains.Count > 0 && !string.IsNullOrWhiteSpace(settings.BoostArgs);
            if (needBoost)
            {
                _boostCiadpi.Start("127.0.0.1", boostDpiPort, settings.BoostArgs, _physicalIp);
            }

            await Task.Delay(250, ct);

            _inspector.MainCiadpiPort = mainDpiPort;
            _inspector.BoostCiadpiPort = boostDpiPort;
            _inspector.HasBoostWorker = needBoost;
            _inspector.PhysicalBindIp = settings.RoutingMode == RoutingMode.TunVpn ? _physicalIp : null;
            _inspector.MainStrategyLabel = BuildShortStrategyLabel(settings.SelectedPresetName, settings.ActiveArgs);
            _inspector.BoostStrategyLabel = "Boost: Aggressive Multi-Chain";
            listenPort = _inspector.Start(settings.ListenIp, listenPort);
            ActiveListenPort = listenPort;

            SiteTracker.KernelMonitorEnabled = false;
            SiteTracker.KernelRuleResolver = null;
            SiteTracker.StartBackgroundDnsAndProcessSync();

            if (settings.RoutingMode == RoutingMode.SystemProxy)
            {
                _systemProxy.Enable(settings.ListenIp, listenPort);
                LogReceived?.Invoke($"[proxy] Windows System Proxy enabled -> socks={settings.ListenIp}:{listenPort}");
            }
            else
            {
                await _tun.StartAsync(settings.ListenIp, listenPort, physicalIface, settings.CustomDnsServer, ct);
            }

            ConnectedAt = DateTimeOffset.Now;
            SetState(ConnectionState.Connected);
            LogReceived?.Invoke($"[core] Connected ({settings.RoutingMode}).");
        }
        catch (Exception ex)
        {
            LogReceived?.Invoke($"[error] {ex.Message}");
            CleanupInternal();
            SetState(ConnectionState.Disconnected);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CleanupOrphanedOwnedProcesses()
    {
        var baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        foreach (var procName in new[] { "ciadpi", "tun2socks", "winws" })
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        try
                        {
                            var path = proc.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(path) &&
                                Path.GetFullPath(path).StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
                            {
                                LogReceived?.Invoke($"[core] Cleaning up leftover {procName} process (PID {proc.Id}).");
                                proc.Kill(entireProcessTree: true);
                                proc.WaitForExit(1500);
                            }
                        }
                        catch
                        {
                            // Ignore access-denied or already-exited
                        }
                    }
                }
            }
            catch
            {
                // Ignore enumeration errors
            }
        }
    }

    private static int FindNextAvailableTcpPort(int preferredPort, int excludePort = -1, int excludePort2 = -1)
    {
        var used = new HashSet<int>();
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var ep in props.GetActiveTcpListeners()) used.Add(ep.Port);
            foreach (var ep in props.GetActiveUdpListeners()) used.Add(ep.Port);
        }
        catch
        {
            // Fall back to preferred port
        }

        if (excludePort > 0) used.Add(excludePort);
        if (excludePort2 > 0) used.Add(excludePort2);

        for (int port = preferredPort; port < preferredPort + 100 && port <= 65535; port++)
        {
            if (!used.Contains(port)) return port;
        }
        return preferredPort;
    }

    public void EnsureBoostWorkerStarted(AppSettings settings)
    {
        if (State != ConnectionState.Connected || ActiveMode == RoutingMode.ZapretKernel) return;
        if (_boostCiadpi.IsRunning) return;

        int boostPort = FindNextAvailableTcpPort(ActiveListenPort + 2, excludePort: ActiveListenPort, excludePort2: _inspector.MainCiadpiPort);
        _boostCiadpi.Start("127.0.0.1", boostPort, settings.BoostArgs, _physicalIp);
        _inspector.BoostCiadpiPort = boostPort;
        _inspector.HasBoostWorker = true;
    }

    public void NotifySiteRuleChanged(string host, SiteBypassAction newAction)
    {
        var label = newAction switch
        {
            SiteBypassAction.DirectExclude => "Direct (Bypassed DPI)",
            SiteBypassAction.ForceAggressive => "Boost: Aggressive Multi-Chain",
            _ => _inspector.MainStrategyLabel
        };
        SiteTracker.UpdateActionForHost(host, newAction, label);
    }

    private SiteBypassAction ResolveSiteRule(string host)
    {
        var settings = _activeSettings;
        if (settings == null || string.IsNullOrWhiteSpace(host))
            return SiteBypassAction.AutoBypass;

        if (MatchesDomainList(host, settings.ExcludedDomains))
            return SiteBypassAction.DirectExclude;

        if (MatchesDomainList(host, settings.BoostedDomains))
            return SiteBypassAction.ForceAggressive;

        return SiteBypassAction.AutoBypass;
    }

    private static bool MatchesDomainList(string host, List<string> list)
    {
        foreach (var raw in list)
        {
            var domain = raw.Trim();
            if (domain.Length == 0) continue;
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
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

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (State == ConnectionState.Disconnected) return;
            SetState(ConnectionState.Disconnecting);
            CleanupInternal();
            ConnectedAt = null;
            SetState(ConnectionState.Disconnected);
            LogReceived?.Invoke("[core] Disconnected.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CleanupInternal()
    {
        SiteTracker.StopBackgroundSync();
        _tun.Stop();
        _systemProxy.Disable();
        _inspector.Stop();
        _boostCiadpi.Stop();
        _mainCiadpi.Stop();
        _zapret.Stop();
    }

    private void SetState(ConnectionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        CleanupInternal();
        SiteTracker.Dispose();
        _inspector.Dispose();
        _tun.Dispose();
        _boostCiadpi.Dispose();
        _mainCiadpi.Dispose();
        _zapret.Dispose();
        _gate.Dispose();
    }
}
