using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ByeDPIWindows.Models;
using ByeDPIWindows.Services;
using WinForms = System.Windows.Forms;

namespace ByeDPIWindows;

public partial class MainWindow : Window
{
    private const int MaxLogChars = 200_000;
    private const int TrimLogChars = 100_000;
    private const string ErrorTitle = "ByeDPI Ultra Connection Error";

    private static readonly SolidColorBrush GreyBrush = Frozen(100, 116, 139);
    private static readonly SolidColorBrush RingIdleBrush = Frozen(38, 51, 77);
    private static readonly SolidColorBrush BlueBrush = Frozen(56, 189, 248);
    private static readonly SolidColorBrush GreenBrush = Frozen(34, 197, 94);
    private static readonly SolidColorBrush AmberBrush = Frozen(245, 158, 11);
    private static readonly SolidColorBrush SlateBrush = Frozen(148, 163, 184);

    private readonly VpnController _controller = new();
    private readonly StrategyTesterService _tester = new();
    private readonly ObservableCollection<LiveSiteEntry> _visibleSites = new();
    private readonly ObservableCollection<StrategyTestResult> _testResults = new();
    private readonly DispatcherTimer _uiRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly DispatcherTimer _logFlushTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ConcurrentQueue<string> _pendingLogs = new();
    private readonly AppSettings _settings;

    private List<StrategyDefinition> _allByeDpiStrategies = [];
    private List<ZapretPresetDefinition> _allZapretPresets = [];

    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _trayToggleItem;
    private CancellationTokenSource? _testCts;
    private bool _isExplicitExit;
    private bool _isInitializing = true;
    private bool _isShutDown;
    private bool _connectBusy;
    private bool _trayHintShown;
    private int _logChars;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        LiveSitesList.ItemsSource = _visibleSites;
        TestResultsList.ItemsSource = _testResults;

        _controller.StateChanged += OnConnectionStateChanged;
        _controller.LogReceived += AppendLog;
        _controller.ErrorOccurred += OnControllerError;

        _uiRefreshTimer.Tick += (_, _) => SafeUi(RefreshLiveTelemetry);
        _logFlushTimer.Tick += (_, _) => FlushLogs();
        _logFlushTimer.Start();

        InitializeTrayIcon();
        LoadStrategiesAndPacks();
        LoadSettingsIntoUi();
        UpdateAdminBadge();

        _isInitializing = false;

        if (_settings.AutoConnectOnLaunch)
        {
            Loaded += async (_, _) => await ToggleConnectionAsync();
        }
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void SafeUi(Action action)
    {
        try { action(); }
        catch (Exception ex) { AppendLog($"[ui] {ex.GetType().Name}: {ex.Message}"); }
    }

    #region Tray

    private void InitializeTrayIcon()
    {
        _trayToggleItem = new WinForms.ToolStripMenuItem("Connect", null, (_, _) =>
            Dispatcher.BeginInvoke(new Action(async () => await ToggleConnectionAsync())));

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open ByeDPI Ultra", null, (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray)));
        menu.Items.Add(_trayToggleItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Dispatcher.BeginInvoke(new Action(ExitApplication)));

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "ByeDPI Ultra (Disconnected)",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
    }

    /// <summary>Brings the window to the foreground (also used when a second instance is launched).</summary>
    public void ShowFromTray()
    {
        if (_isShutDown) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ShowBalloon(string title, string text, WinForms.ToolTipIcon icon)
    {
        try { _trayIcon?.ShowBalloonTip(4000, title, text, icon); }
        catch { /* tray may be unavailable */ }
    }

    private static string TrayText(string text) => text.Length > 63 ? text[..63] : text;

    #endregion

    #region Settings <-> UI

    private void LoadStrategiesAndPacks()
    {
        _allByeDpiStrategies = StrategyLibrary.GetByeDpiStrategies(_settings.FakeSni);
        _allZapretPresets = StrategyLibrary.GetZapretPresets();
        UpdateLibraryCounts();
        ZapretPresetsList.ItemsSource = _allZapretPresets;
        ApplyStrategyLibraryFilter();

        TestPackCombo.ItemsSource = StrategyLibrary.TestSitePacks.Keys.ToList();
        TestPackCombo.SelectedIndex = 0;
    }

    private void UpdateLibraryCounts()
    {
        LibByeDpiRadio.Content = $"ByeDPI ({_allByeDpiStrategies.Count})";
        LibZapretRadio.Content = $"Zapret Kernel ({_allZapretPresets.Count})";
    }

    private void LoadSettingsIntoUi()
    {
        FakeSniBox.Text = _settings.FakeSni;
        ArgsTextBox.Text = _settings.ActiveArgs;
        ExcludedDomainsBox.Text = string.Join(Environment.NewLine, _settings.ExcludedDomains);
        BoostedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BoostedDomains);

        ListenIpBox.Text = _settings.ListenIp;
        ListenPortBox.Text = _settings.ListenPort.ToString();
        ZapretGameFilterCheck.IsChecked = _settings.ZapretGameFilter;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        AutoConnectCheck.IsChecked = _settings.AutoConnectOnLaunch;
        TestDomainsBox.Text = string.Join(Environment.NewLine, _settings.TestDomains);

        SelectDnsInCombo(_settings.CustomDnsServer);

        switch (_settings.RoutingMode)
        {
            case RoutingMode.TunVpn:
                ModeTunVpnRadio.IsChecked = true;
                break;
            case RoutingMode.ZapretKernel:
                ModeZapretKernelRadio.IsChecked = true;
                break;
            default:
                ModeSystemProxyRadio.IsChecked = true;
                break;
        }

        RefreshHomeStrategyPreview();
    }

    private void SelectDnsInCombo(string dns)
    {
        foreach (ComboBoxItem item in DnsServerCombo.Items)
        {
            if (string.Equals(item.Content?.ToString(), dns, StringComparison.OrdinalIgnoreCase))
            {
                DnsServerCombo.SelectedItem = item;
                return;
            }
        }

        if (IPAddress.TryParse(dns, out _))
        {
            var custom = new ComboBoxItem { Content = dns };
            DnsServerCombo.Items.Add(custom);
            DnsServerCombo.SelectedItem = custom;
            return;
        }

        DnsServerCombo.SelectedIndex = 0;
    }

    /// <summary>Copies UI values into settings and persists them. Invalid network fields are corrected and reported.</summary>
    private void SaveUiToSettings()
    {
        _settings.FakeSni = string.IsNullOrWhiteSpace(FakeSniBox.Text) ? "www.google.com" : FakeSniBox.Text.Trim();
        _settings.ActiveArgs = ArgsTextBox.Text.Trim();

        var ipText = ListenIpBox.Text.Trim().Trim('[', ']');
        if (string.IsNullOrEmpty(ipText) || !IPAddress.TryParse(ipText, out _))
        {
            if (!string.IsNullOrEmpty(ipText))
                AppendLog($"[settings] '{ipText}' is not a valid IP address; using 127.0.0.1.");
            ipText = "127.0.0.1";
        }
        _settings.ListenIp = ipText;
        ListenIpBox.Text = ipText;

        if (int.TryParse(ListenPortBox.Text.Trim(), out var port) && port is >= 1 and <= 65535)
        {
            _settings.ListenPort = port;
        }
        else
        {
            AppendLog($"[settings] '{ListenPortBox.Text.Trim()}' is not a valid port; using 1080.");
            _settings.ListenPort = 1080;
        }
        ListenPortBox.Text = _settings.ListenPort.ToString();

        _settings.CustomDnsServer = (DnsServerCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1.1.1.1";
        _settings.ZapretGameFilter = ZapretGameFilterCheck.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.AutoConnectOnLaunch = AutoConnectCheck.IsChecked == true;

        _settings.ExcludedDomains = SplitLines(ExcludedDomainsBox.Text);
        _settings.BoostedDomains = SplitLines(BoostedDomainsBox.Text)
            .Where(b => !_settings.ExcludedDomains.Contains(b, StringComparer.OrdinalIgnoreCase))
            .ToList();
        _settings.TestDomains = SplitLines(TestDomainsBox.Text);

        var matched = _allByeDpiStrategies.FirstOrDefault(s => s.Arguments == _settings.ActiveArgs);
        _settings.SelectedPresetName = matched?.Name ?? (string.IsNullOrEmpty(_settings.ActiveArgs) ? "Default" : "Custom CLI");

        _settings.Save();
        _controller.UpdateRules(_settings.ExcludedDomains, _settings.BoostedDomains);
        RefreshHomeStrategyPreview();
    }

    /// <summary>Values that require an engine restart to take effect.</summary>
    private string EngineSignature() => string.Join("\u001f",
        _settings.RoutingMode, _settings.ActiveArgs, _settings.ListenIp, _settings.ListenPort,
        _settings.CustomDnsServer, _settings.ZapretGameFilter, _settings.SelectedZapretPreset, _settings.FakeSni,
        _settings.BoostedDomains.Count > 0);

    private static List<string> SplitLines(string? text) =>
        (text ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void SyncRuleBoxes()
    {
        ExcludedDomainsBox.Text = string.Join(Environment.NewLine, _settings.ExcludedDomains);
        BoostedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BoostedDomains);
    }

    #endregion

    #region Status / preview

    private void UpdateAdminBadge()
    {
        bool isAdmin = TunService.IsAdministrator();
        AdminBadgeText.Text = isAdmin ? "Administrator" : "Standard User";
        AdminBadgeText.Foreground = isAdmin ? GreenBrush : SlateBrush;

        bool needsAdmin = _settings.RoutingMode is RoutingMode.TunVpn or RoutingMode.ZapretKernel;
        ElevateAdminBtn.Visibility = (!isAdmin && needsAdmin) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshHomeStrategyPreview()
    {
        if (_settings.RoutingMode == RoutingMode.ZapretKernel)
        {
            var z = _allZapretPresets.FirstOrDefault(p => p.FileName.Equals(_settings.SelectedZapretPreset, StringComparison.OrdinalIgnoreCase));
            ActivePresetLabel.Text = z != null ? $"Zapret: {z.DisplayName}" : $"Zapret: {_settings.SelectedZapretPreset}";
            ActiveTricksLabel.Text = z?.Description ?? "Kernel WinDivert Packet Desync + Discord Voice + QUIC";
            ActiveArgsPreview.Text = $"Preset: {_settings.SelectedZapretPreset}  |  GameFilter: {(_settings.ZapretGameFilter ? "ON" : "OFF")}";
        }
        else
        {
            ActivePresetLabel.Text = _settings.SelectedPresetName;
            ActiveTricksLabel.Text = StrategyLibrary.DescribeFlags(_settings.ActiveArgs);
            ActiveArgsPreview.Text = string.IsNullOrEmpty(_settings.ActiveArgs) ? "(ciadpi defaults)" : _settings.ActiveArgs;
        }

        if (_controller.State == ConnectionState.Connected)
        {
            EndpointText.Text = _controller.ActiveEndpointDescription;
        }
        else
        {
            EndpointText.Text = _settings.RoutingMode switch
            {
                RoutingMode.ZapretKernel => "Kernel WinDivert Driver (System-Wide)",
                RoutingMode.TunVpn => "Full tunnel (Wintun) · all apps",
                _ => $"Proxy (HTTP/SOCKS): {FormatHostPort(_settings.ListenIp, _settings.ListenPort)}"
            };
        }
    }

    private static string FormatHostPort(string ip, int port) => ip.Contains(':') ? $"[{ip}]:{port}" : $"{ip}:{port}";

    #endregion

    #region Connection

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        await ToggleConnectionAsync();
    }

    private async Task ToggleConnectionAsync()
    {
        if (_connectBusy || _isShutDown) return;
        _connectBusy = true;
        try
        {
            switch (_controller.State)
            {
                case ConnectionState.Disconnected:
                    SaveUiToSettings();
                    if (!EnsureAdminForMode()) return;
                    await _controller.StartAsync(_settings);
                    break;
                case ConnectionState.Connected:
                    await _controller.StopAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowConnectionError(ex);
        }
        finally
        {
            _connectBusy = false;
        }
    }

    /// <summary>Restarts the running session with the current settings. Does nothing when disconnected.</summary>
    private async Task ReconnectIfConnectedAsync()
    {
        if (_controller.State != ConnectionState.Connected || _connectBusy || _isShutDown) return;
        if (!EnsureAdminForMode()) return;

        _connectBusy = true;
        try
        {
            AppendLog("[engine] Applying new settings to the running session...");
            await _controller.RestartAsync(_settings);
        }
        catch (Exception ex)
        {
            ShowConnectionError(ex);
        }
        finally
        {
            _connectBusy = false;
        }
    }

    /// <summary>Returns false (and offers elevation) when the selected mode needs admin rights we do not have.</summary>
    private bool EnsureAdminForMode()
    {
        if (_settings.RoutingMode == RoutingMode.SystemProxy || TunService.IsAdministrator()) return true;

        var modeName = _settings.RoutingMode == RoutingMode.TunVpn ? "Full VPN Tunnel" : "Kernel Turbo (Zapret)";
        var answer = System.Windows.MessageBox.Show(
            $"{modeName} requires Administrator rights.\n\nRestart ByeDPI Ultra as Administrator now?\n" +
            "(Choose No to keep running as a standard user; Smart Proxy mode works without Admin.)",
            "Administrator required", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer == MessageBoxResult.Yes) RestartElevated();
        return false;
    }

    private void ShowConnectionError(Exception ex)
    {
        AppendLog($"[error] {ex.Message}");
        if (_isShutDown) return;
        System.Windows.MessageBox.Show(this, ex.Message, ErrorTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnControllerError(string message)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isShutDown) return;
            AppendLog($"[error] {message}");
            ShowBalloon("ByeDPI Ultra stopped", message, WinForms.ToolTipIcon.Warning);
            if (IsVisible && WindowState != WindowState.Minimized)
                System.Windows.MessageBox.Show(this, message, ErrorTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        }));
    }

    private void OnConnectionStateChanged(ConnectionState state)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isShutDown) return;
            SafeUi(() => ApplyConnectionState(state));
        }));
    }

    private void ApplyConnectionState(ConnectionState state)
    {
        var ring = ConnectButton.Template?.FindName("OuterRing", ConnectButton) as Ellipse;
        var label = ConnectButton.Template?.FindName("ConnectLabel", ConnectButton) as TextBlock;

        switch (state)
        {
            case ConnectionState.Disconnected:
                _uiRefreshTimer.Stop();
                UptimeText.Text = "00:00:00";
                StatusText.Text = "Disconnected";
                HeaderStatusDot.Fill = GreyBrush;
                if (ring != null) ring.Stroke = RingIdleBrush;
                if (label != null) label.Text = "CONNECT";
                ConnectButton.IsEnabled = true;
                if (_trayToggleItem != null) { _trayToggleItem.Text = "Connect"; _trayToggleItem.Enabled = true; }
                if (_trayIcon != null) _trayIcon.Text = "ByeDPI Ultra (Disconnected)";
                RefreshHomeStrategyPreview();
                break;

            case ConnectionState.Connecting:
                StatusText.Text = "Connecting...";
                HeaderStatusDot.Fill = BlueBrush;
                if (ring != null) ring.Stroke = BlueBrush;
                if (label != null) label.Text = "WAIT...";
                ConnectButton.IsEnabled = false;
                if (_trayToggleItem != null) _trayToggleItem.Enabled = false;
                if (_trayIcon != null) _trayIcon.Text = "ByeDPI Ultra (Connecting...)";
                break;

            case ConnectionState.Connected:
                _uiRefreshTimer.Start();
                RefreshLiveTelemetry();
                StatusText.Text = _controller.ActiveMode switch
                {
                    RoutingMode.TunVpn => "Connected · Full VPN",
                    RoutingMode.ZapretKernel => "Connected · Kernel Turbo",
                    _ => "Connected · Smart Proxy"
                };
                EndpointText.Text = _controller.ActiveEndpointDescription;
                HeaderStatusDot.Fill = GreenBrush;
                if (ring != null) ring.Stroke = GreenBrush;
                if (label != null) label.Text = "DISCONNECT";
                ConnectButton.IsEnabled = true;
                if (_trayToggleItem != null) { _trayToggleItem.Text = "Disconnect"; _trayToggleItem.Enabled = true; }
                if (_trayIcon != null) _trayIcon.Text = TrayText($"ByeDPI Ultra (Connected · {_controller.ActiveMode})");
                break;

            case ConnectionState.Disconnecting:
                StatusText.Text = "Disconnecting...";
                HeaderStatusDot.Fill = AmberBrush;
                if (ring != null) ring.Stroke = AmberBrush;
                ConnectButton.IsEnabled = false;
                if (_trayToggleItem != null) _trayToggleItem.Enabled = false;
                break;
        }
    }

    #endregion

    #region Live sites

    private void RefreshLiveTelemetry()
    {
        if (_controller.ConnectedAt is { } connectedAt && _controller.State == ConnectionState.Connected)
        {
            var elapsed = DateTimeOffset.Now - connectedAt;
            UptimeText.Text = elapsed.TotalDays >= 1
                ? $"{(int)elapsed.TotalDays}d {elapsed:hh\\:mm\\:ss}"
                : elapsed.ToString(@"hh\:mm\:ss");
        }

        var snapshot = _controller.SiteTracker.GetSnapshot();
        long totalSent = 0, totalRecv = 0;
        int activeCount = 0, directCount = 0;
        foreach (var s in snapshot)
        {
            totalSent += s.BytesSent;
            totalRecv += s.BytesReceived;
            if (s.ActiveConnections > 0) activeCount++;
            if (s.Action == SiteBypassAction.DirectExclude) directCount++;
        }
        GlobalTrafficText.Text = $"↑ {FormatCompactBytes(totalSent)}  ·  ↓ {FormatCompactBytes(totalRecv)}";
        LiveSitesSummaryText.Text = $"{snapshot.Count} sites tracked · {activeCount} active now · {directCount} direct/excluded";

        var search = SiteSearchBox.Text?.Trim() ?? string.Empty;
        bool onlyActive = FilterActiveSites.IsChecked == true;
        bool onlyDirect = FilterDirectSites.IsChecked == true;
        var filtered = snapshot.Where(s =>
        {
            if (onlyActive && s.ActiveConnections == 0) return false;
            if (onlyDirect && s.Action != SiteBypassAction.DirectExclude) return false;
            if (!string.IsNullOrEmpty(search) &&
                !s.Host.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !(s.Category ?? string.Empty).Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !(s.ProcessName ?? string.Empty).Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }).Take(150).ToList();

        SyncVisibleSitesInPlace(filtered);
    }

    private void SyncVisibleSitesInPlace(List<LiveSiteEntry> target)
    {
        var byHost = new Dictionary<string, LiveSiteEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in _visibleSites) byHost.TryAdd(v.Host, v);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        foreach (var item in target)
        {
            if (!seen.Add(item.Host)) continue;

            if (byHost.TryGetValue(item.Host, out var existing))
            {
                existing.CopyFrom(item);
                int curIdx = _visibleSites.IndexOf(existing);
                if (curIdx >= 0 && curIdx != pos) _visibleSites.Move(curIdx, pos);
            }
            else
            {
                _visibleSites.Insert(Math.Min(pos, _visibleSites.Count), item);
            }
            pos++;
        }

        for (int i = _visibleSites.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(_visibleSites[i].Host)) _visibleSites.RemoveAt(i);
        }
    }

    private static string FormatCompactBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private void SiteFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing) SafeUi(RefreshLiveTelemetry);
    }

    private void ClearSitesBtn_Click(object sender, RoutedEventArgs e)
    {
        _controller.SiteTracker.Clear();
        _visibleSites.Clear();
        SafeUi(RefreshLiveTelemetry);
    }

    private static bool ContainsHost(List<string> list, string host) =>
        list.Any(d => d.Equals(host, StringComparison.OrdinalIgnoreCase));

    private static void RemoveHost(List<string> list, string host) =>
        list.RemoveAll(d => d.Equals(host, StringComparison.OrdinalIgnoreCase));

    private void ToggleSiteDirect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string host } || string.IsNullOrWhiteSpace(host)) return;

        if (ContainsHost(_settings.ExcludedDomains, host))
        {
            RemoveHost(_settings.ExcludedDomains, host);
            ApplySiteRule(host, SiteBypassAction.AutoBypass, $"[rule] Removed Direct exclusion for {host}");
        }
        else
        {
            RemoveHost(_settings.BoostedDomains, host);
            _settings.ExcludedDomains.Add(host);
            ApplySiteRule(host, SiteBypassAction.DirectExclude, $"[rule] {host} set to Direct (no DPI bypass)");
        }
    }

    private void ToggleSiteBoost_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string host } || string.IsNullOrWhiteSpace(host)) return;

        if (ContainsHost(_settings.BoostedDomains, host))
        {
            RemoveHost(_settings.BoostedDomains, host);
            ApplySiteRule(host, SiteBypassAction.AutoBypass, $"[rule] Removed Boost override for {host}");
        }
        else
        {
            RemoveHost(_settings.ExcludedDomains, host);
            _settings.BoostedDomains.Add(host);
            if (_controller.State == ConnectionState.Connected) _controller.EnsureBoostWorkerStarted(_settings);
            ApplySiteRule(host, SiteBypassAction.ForceAggressive, $"[rule] {host} routed to Aggressive Boost worker");
        }
    }

    private void ApplySiteRule(string host, SiteBypassAction action, string logLine)
    {
        _controller.UpdateRules(_settings.ExcludedDomains, _settings.BoostedDomains);
        _controller.NotifySiteRuleChanged(host, action);
        AppendLog(logLine);
        if (_controller.State == ConnectionState.Connected && _controller.ActiveMode == RoutingMode.ZapretKernel)
            AppendLog("[rule] Note: per-site rules apply to Smart Proxy / VPN modes; Kernel Turbo uses Zapret lists.");
        SyncRuleBoxes();
        _settings.Save();
        SafeUi(RefreshLiveTelemetry);
    }

    private async void TestSpecificSite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string host } && !string.IsNullOrWhiteSpace(host))
        {
            if (_testCts != null)
            {
                TesterStatusText.Text = "A benchmark is already running. Stop it first.";
                MainTabs.SelectedIndex = 2;
                return;
            }
            TestDomainsBox.Text = host.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? host : $"https://{host}";
            MainTabs.SelectedIndex = 2;
            await RunBenchmarkAsync(autoApplyBest: false);
        }
    }

    #endregion

    #region Mode / elevation

    private async void RoutingMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        var newMode = ModeZapretKernelRadio.IsChecked == true ? RoutingMode.ZapretKernel
            : ModeTunVpnRadio.IsChecked == true ? RoutingMode.TunVpn
            : RoutingMode.SystemProxy;
        if (newMode == _settings.RoutingMode) return;

        _settings.RoutingMode = newMode;
        _settings.Save();
        UpdateAdminBadge();
        RefreshHomeStrategyPreview();

        if (_controller.State == ConnectionState.Connected && _controller.ActiveMode != newMode)
        {
            if (newMode == RoutingMode.SystemProxy || TunService.IsAdministrator())
                await ReconnectIfConnectedAsync();
            else
                AppendLog("[mode] The selected mode needs Administrator rights; it will be used after restarting as Administrator.");
        }
    }

    private void ElevateAdminBtn_Click(object sender, RoutedEventArgs e) => RestartElevated();

    private void RestartElevated()
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;

        try { SaveUiToSettings(); } catch { /* best effort */ }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--restarted",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory
            });
            ExitApplication();
        }
        catch (Win32Exception)
        {
            AppendLog("[admin] Elevation was cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog($"[admin] Could not restart as Administrator: {ex.Message}");
        }
    }

    #endregion

    #region Strategy library

    private void JumpToStrategies_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedIndex = 1;
        if (_settings.RoutingMode == RoutingMode.ZapretKernel)
            LibZapretRadio.IsChecked = true;
        else
            LibByeDpiRadio.IsChecked = true;
    }

    private void StrategyGroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializing) ApplyStrategyLibraryFilter();
    }

    private void StrategyLibraryFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing) ApplyStrategyLibraryFilter();
    }

    private void ApplyStrategyLibraryFilter()
    {
        if (ByeDpiStrategiesList == null || ZapretPresetsList == null) return;

        bool showZapret = LibZapretRadio.IsChecked == true;
        ByeDpiStrategiesList.Visibility = showZapret ? Visibility.Collapsed : Visibility.Visible;
        ZapretPresetsList.Visibility = showZapret ? Visibility.Visible : Visibility.Collapsed;
        StrategyGroupCombo.IsEnabled = !showZapret;

        var search = StrategySearchBox?.Text?.Trim() ?? string.Empty;
        if (showZapret)
        {
            ZapretPresetsList.ItemsSource = _allZapretPresets
                .Where(z => string.IsNullOrEmpty(search) ||
                            z.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                            z.Description.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        else
        {
            var group = (StrategyGroupCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All Groups";
            ByeDpiStrategiesList.ItemsSource = _allByeDpiStrategies
                .Where(s => (group == "All Groups" || s.Group == group) &&
                            (string.IsNullOrEmpty(search) ||
                             s.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                             s.TricksSummary.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                             s.Arguments.Contains(search, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
    }

    private async void ApplyByeDpiStrategy_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: StrategyDefinition strategy })
        {
            await ApplyStrategyAsync(strategy, connectIfDisconnected: false);
        }
    }

    private async void ApplyZapretPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ZapretPresetDefinition preset }) return;

        _settings.SelectedZapretPreset = preset.FileName;
        _isInitializing = true;
        ModeZapretKernelRadio.IsChecked = true;
        _isInitializing = false;
        _settings.RoutingMode = RoutingMode.ZapretKernel;
        _settings.Save();
        UpdateAdminBadge();
        RefreshHomeStrategyPreview();
        AppendLog($"[strategy] Selected Zapret Kernel preset: {preset.DisplayName}");
        MainTabs.SelectedIndex = 0;

        await ReconnectIfConnectedAsync();
    }

    private async Task ApplyStrategyAsync(StrategyDefinition strategy, bool connectIfDisconnected)
    {
        ArgsTextBox.Text = strategy.Arguments;
        _settings.SelectedPresetName = strategy.Name;
        _settings.ActiveArgs = strategy.Arguments;
        if (_settings.RoutingMode == RoutingMode.ZapretKernel)
        {
            _isInitializing = true;
            ModeSystemProxyRadio.IsChecked = true;
            _isInitializing = false;
            _settings.RoutingMode = RoutingMode.SystemProxy;
            UpdateAdminBadge();
        }
        _settings.Save();
        RefreshHomeStrategyPreview();
        AppendLog($"[strategy] Applied ByeDPI strategy: {strategy.Name}");
        MainTabs.SelectedIndex = 0;

        if (_controller.State == ConnectionState.Connected)
            await ReconnectIfConnectedAsync();
        else if (connectIfDisconnected && _controller.State == ConnectionState.Disconnected)
            await ToggleConnectionAsync();
    }

    private void AppendFlag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string flag })
        {
            var current = ArgsTextBox.Text.Trim();
            ArgsTextBox.Text = string.IsNullOrEmpty(current) ? flag : $"{current} {flag}";
        }
    }

    private void AppendGoogleBlob_Click(object sender, RoutedEventArgs e)
    {
        var blob = StrategyLibrary.GoogleTlsBlob;
        var sni = string.IsNullOrWhiteSpace(FakeSniBox.Text) ? "www.google.com" : FakeSniBox.Text.Trim();
        var flag = System.IO.File.Exists(blob)
            ? $"-d1 -f-1 -l \"{blob}\" -Qr -t6"
            : $"-d1 -f-1 -n {sni} -Qr -t6";
        var current = ArgsTextBox.Text.Trim();
        ArgsTextBox.Text = string.IsNullOrEmpty(current) ? flag : $"{current} {flag}";
    }

    private async void SaveSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        var before = EngineSignature();
        var oldSni = _settings.FakeSni;
        SaveUiToSettings();

        if (!string.Equals(oldSni, _settings.FakeSni, StringComparison.Ordinal))
        {
            _allByeDpiStrategies = StrategyLibrary.GetByeDpiStrategies(_settings.FakeSni);
            UpdateLibraryCounts();
            ApplyStrategyLibraryFilter();
        }
        AppendLog("[settings] Settings saved.");

        if (before != EngineSignature())
            await ReconnectIfConnectedAsync();
    }

    private void TestPackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (TestPackCombo.SelectedItem is string pack && StrategyLibrary.TestSitePacks.TryGetValue(pack, out var sites))
        {
            TestDomainsBox.Text = string.Join(Environment.NewLine, sites);
        }
    }

    #endregion

    #region Benchmark

    private async void QuickAutoTuneBtn_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedIndex = 2;
        await RunBenchmarkAsync(autoApplyBest: true);
    }

    private async void RunTestBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunBenchmarkAsync(autoApplyBest: false);
    }

    private async Task RunBenchmarkAsync(bool autoApplyBest)
    {
        if (_testCts != null) return;

        SaveUiToSettings();
        if (_settings.TestDomains.Count == 0)
        {
            TesterStatusText.Text = "Please enter at least one test domain.";
            return;
        }

        bool connected = _controller.State == ConnectionState.Connected;
        string? bindIp = connected && _controller.ActiveMode == RoutingMode.TunVpn ? _controller.PhysicalIp : null;
        string note = connected && _controller.ActiveMode == RoutingMode.ZapretKernel
            ? " (Kernel Turbo is active: results may be skewed by Zapret)"
            : string.Empty;

        _testResults.Clear();
        var cts = new CancellationTokenSource();
        _testCts = cts;
        RunTestBtn.IsEnabled = false;
        QuickAutoTuneBtn.IsEnabled = false;
        StopTestBtn.IsEnabled = true;
        TesterProgressBar.Value = 0;

        var candidates = TestAllCommunityCheck.IsChecked == true
            ? _allByeDpiStrategies.ToList()
            : _allByeDpiStrategies.Where(s => s.Group != "ByeByeDPI Library").ToList();

        if (!string.IsNullOrWhiteSpace(_settings.ActiveArgs) && !candidates.Any(c => c.Arguments == _settings.ActiveArgs))
        {
            candidates.Insert(0, new StrategyDefinition
            {
                Name = "Current Custom Strategy",
                Group = "Custom",
                Arguments = _settings.ActiveArgs
            });
        }

        TesterStatusText.Text = $"Benchmarking {candidates.Count} strategies against {_settings.TestDomains.Count} domains...{note}";

        try
        {
            var results = await _tester.TestStrategiesAsync(
                candidates,
                _settings.TestDomains,
                baseTestPort: 10910,
                onProgress: (r, idx, total) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isShutDown || !ReferenceEquals(_testCts, cts)) return;
                    InsertSorted(r);
                    TesterProgressBar.Value = total == 0 ? 100 : idx * 100.0 / total;
                    TesterStatusText.Text = $"Tested {idx}/{total}: {r.Strategy.Name} -> {r.Summary}";
                })),
                ct: cts.Token,
                bindIp: bindIp);

            if (_isShutDown) return;
            TesterProgressBar.Value = 100;
            var best = results.OrderByDescending(r => r.Score).ThenBy(r => r.AverageLatencyMs).FirstOrDefault();
            if (best == null || best.PassedCount == 0)
            {
                TesterStatusText.Text = "Benchmark complete: no strategy could reach the test sites. Check your network or try other sites.";
            }
            else
            {
                TesterStatusText.Text = $"Benchmark complete! #1 Winner: {best.Strategy.Name} ({best.Summary}){note}";
                if (autoApplyBest)
                {
                    ReleaseBenchmark(cts);
                    await ApplyStrategyAsync(best.Strategy, connectIfDisconnected: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isShutDown) TesterStatusText.Text = "Benchmark cancelled.";
        }
        catch (Exception ex)
        {
            if (!_isShutDown) TesterStatusText.Text = $"Benchmark failed: {ex.Message}";
            AppendLog($"[tester] {ex}");
        }
        finally
        {
            ReleaseBenchmark(cts);
        }
    }

    private void ReleaseBenchmark(CancellationTokenSource cts)
    {
        if (!ReferenceEquals(_testCts, cts)) return;
        _testCts = null;
        cts.Dispose();
        if (_isShutDown) return;
        RunTestBtn.IsEnabled = true;
        QuickAutoTuneBtn.IsEnabled = true;
        StopTestBtn.IsEnabled = false;
    }

    private void InsertSorted(StrategyTestResult r)
    {
        int i = 0;
        while (i < _testResults.Count &&
               (_testResults[i].Score > r.Score ||
                (_testResults[i].Score == r.Score && _testResults[i].AverageLatencyMs <= r.AverageLatencyMs)))
        {
            i++;
        }
        _testResults.Insert(i, r);
    }

    private void StopTestBtn_Click(object sender, RoutedEventArgs e)
    {
        try { _testCts?.Cancel(); } catch (ObjectDisposedException) { }
        TesterStatusText.Text = "Stopping benchmark...";
    }

    private async void ApplyAndConnectTested_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: StrategyDefinition strategy })
        {
            await ApplyStrategyAsync(strategy, connectIfDisconnected: true);
        }
    }

    #endregion

    #region Logs

    private void AppendLog(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        _pendingLogs.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
        while (_pendingLogs.Count > 5000 && _pendingLogs.TryDequeue(out _)) { }
    }

    private void FlushLogs()
    {
        if (_pendingLogs.IsEmpty || _isShutDown) return;

        var sb = new StringBuilder();
        while (_pendingLogs.TryDequeue(out var line)) sb.AppendLine(line);
        var chunk = sb.ToString();

        if (_logChars + chunk.Length > MaxLogChars)
        {
            var all = LogsTextBox.Text + chunk;
            var keep = all[^Math.Min(all.Length, TrimLogChars)..];
            int nl = keep.IndexOf('\n');
            if (nl >= 0 && nl < keep.Length - 1) keep = keep[(nl + 1)..];
            LogsTextBox.Text = keep;
            _logChars = keep.Length;
        }
        else
        {
            LogsTextBox.AppendText(chunk);
            _logChars += chunk.Length;
        }
        LogsTextBox.ScrollToEnd();
    }

    private void CopyLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        FlushLogs();
        try { System.Windows.Clipboard.SetText(LogsTextBox.Text); }
        catch (Exception ex) { AppendLog($"[ui] Clipboard is busy: {ex.Message}"); }
    }

    private void ClearLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        while (_pendingLogs.TryDequeue(out _)) { }
        LogsTextBox.Clear();
        _logChars = 0;
    }

    #endregion

    #region Shutdown

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _settings.MinimizeToTray && _trayIcon != null)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                ShowBalloon("ByeDPI Ultra is still running",
                    "It keeps working in the tray. Right-click the tray icon and choose Quit to exit.",
                    WinForms.ToolTipIcon.Info);
            }
            return;
        }

        _isExplicitExit = true;
        ShutdownCleanup();
        System.Windows.Application.Current?.Shutdown();
    }

    private void ExitAppBtn_Click(object sender, RoutedEventArgs e)
    {
        ExitApplication();
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        ShutdownCleanup();
        System.Windows.Application.Current?.Shutdown();
    }

    /// <summary>Synchronous last-resort stop of all engines (restores the system proxy). Safe from any thread.</summary>
    public void EmergencyStop()
    {
        try { _controller.EmergencyStop(); } catch { }
    }

    /// <summary>Stops everything and releases resources. Idempotent.</summary>
    public void ShutdownCleanup()
    {
        if (_isShutDown) return;
        _isShutDown = true;

        try { _uiRefreshTimer.Stop(); } catch { }
        try { _logFlushTimer.Stop(); } catch { }
        try { _testCts?.Cancel(); } catch { }

        _controller.StateChanged -= OnConnectionStateChanged;
        _controller.LogReceived -= AppendLog;
        _controller.ErrorOccurred -= OnControllerError;

        try { _controller.Dispose(); } catch { }

        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.ContextMenuStrip?.Dispose();
                _trayIcon.Dispose();
            }
            catch { }
            _trayIcon = null;
        }
    }

    #endregion
}
