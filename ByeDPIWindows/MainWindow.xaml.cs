using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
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
    private readonly VpnController _controller = new();
    private readonly StrategyTesterService _tester = new();
    private readonly ObservableCollection<LiveSiteEntry> _visibleSites = new();
    private readonly ObservableCollection<StrategyTestResult> _testResults = new();
    private readonly DispatcherTimer _uiRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly StringBuilder _logBuffer = new();
    private readonly AppSettings _settings;

    private List<StrategyDefinition> _allByeDpiStrategies = [];
    private List<ZapretPresetDefinition> _allZapretPresets = [];

    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _trayToggleItem;
    private CancellationTokenSource? _testCts;
    private bool _isExplicitExit;
    private bool _isInitializing = true;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        LiveSitesList.ItemsSource = _visibleSites;
        TestResultsList.ItemsSource = _testResults;

        _controller.StateChanged += OnConnectionStateChanged;
        _controller.LogReceived += AppendLog;

        _uiRefreshTimer.Tick += (_, _) => RefreshLiveTelemetry();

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

    private void InitializeTrayIcon()
    {
        _trayToggleItem = new WinForms.ToolStripMenuItem("Connect", null, async (_, _) =>
        {
            await Dispatcher.InvokeAsync(async () => await ToggleConnectionAsync());
        });

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open ByeDPI Ultra", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add(_trayToggleItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "ByeDPI Ultra (Disconnected)",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void LoadStrategiesAndPacks()
    {
        _allByeDpiStrategies = StrategyLibrary.GetByeDpiStrategies(_settings.FakeSni);
        _allZapretPresets = StrategyLibrary.GetZapretPresets();
        ZapretPresetsList.ItemsSource = _allZapretPresets;
        ApplyStrategyLibraryFilter();

        TestPackCombo.ItemsSource = StrategyLibrary.TestSitePacks.Keys.ToList();
        TestPackCombo.SelectedIndex = 0;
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

        foreach (ComboBoxItem item in DnsServerCombo.Items)
        {
            if (item.Content?.ToString() == _settings.CustomDnsServer)
            {
                DnsServerCombo.SelectedItem = item;
                break;
            }
        }
        if (DnsServerCombo.SelectedItem == null) DnsServerCombo.SelectedIndex = 0;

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

    private void UpdateAdminBadge()
    {
        bool isAdmin = TunService.IsAdministrator();
        AdminBadgeText.Text = isAdmin ? "Administrator" : "Standard User";
        AdminBadgeText.Foreground = isAdmin
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184));

        bool needsAdmin = _settings.RoutingMode is RoutingMode.TunVpn or RoutingMode.ZapretKernel;
        ElevateAdminBtn.Visibility = (!isAdmin && needsAdmin)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RefreshHomeStrategyPreview()
    {
        if (_settings.RoutingMode == RoutingMode.ZapretKernel)
        {
            var z = _allZapretPresets.FirstOrDefault(p => p.FileName.Equals(_settings.SelectedZapretPreset, StringComparison.OrdinalIgnoreCase));
            ActivePresetLabel.Text = z != null ? $"Zapret: {z.DisplayName}" : $"Zapret: {_settings.SelectedZapretPreset}";
            ActiveTricksLabel.Text = z?.Description ?? "Kernel WinDivert Packet Desync + Discord Voice + QUIC";
            ActiveArgsPreview.Text = $"Preset: {_settings.SelectedZapretPreset}  |  GameFilter: {(_settings.ZapretGameFilter ? "ON" : "OFF")}";
            EndpointText.Text = "Kernel WinDivert Driver (System-Wide)";
        }
        else
        {
            ActivePresetLabel.Text = _settings.SelectedPresetName;
            ActiveTricksLabel.Text = StrategyLibrary.DescribeFlags(_settings.ActiveArgs);
            ActiveArgsPreview.Text = _settings.ActiveArgs;
            EndpointText.Text = $"SOCKS5: {_settings.ListenIp}:{_settings.ListenPort}";
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        await ToggleConnectionAsync();
    }

    private async Task ToggleConnectionAsync()
    {
        if (_controller.State == ConnectionState.Disconnected)
        {
            SaveUiToSettings();
            try
            {
                await _controller.StartAsync(_settings);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    ex.Message,
                    "ByeDPI Ultra Connection Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        else if (_controller.State == ConnectionState.Connected)
        {
            await _controller.StopAsync();
        }
    }

    private void OnConnectionStateChanged(ConnectionState state)
    {
        Dispatcher.Invoke(() =>
        {
            var ring = ConnectButton.Template?.FindName("OuterRing", ConnectButton) as Ellipse;
            var label = ConnectButton.Template?.FindName("ConnectLabel", ConnectButton) as TextBlock;

            switch (state)
            {
                case ConnectionState.Disconnected:
                    _uiRefreshTimer.Stop();
                    UptimeText.Text = "00:00:00";
                    StatusText.Text = "Disconnected";
                    HeaderStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
                    if (ring != null) ring.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(38, 51, 77));
                    if (label != null) label.Text = "CONNECT";
                    ConnectButton.IsEnabled = true;
                    if (_trayToggleItem != null) _trayToggleItem.Text = "Connect";
                    if (_trayIcon != null) _trayIcon.Text = "ByeDPI Ultra (Disconnected)";
                    break;

                case ConnectionState.Connecting:
                    StatusText.Text = "Connecting...";
                    HeaderStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
                    if (ring != null) ring.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
                    if (label != null) label.Text = "WAIT...";
                    ConnectButton.IsEnabled = false;
                    break;

                case ConnectionState.Connected:
                    _uiRefreshTimer.Start();
                    RefreshLiveTelemetry();
                    StatusText.Text = _settings.RoutingMode switch
                    {
                        RoutingMode.TunVpn => "Connected · Full VPN",
                        RoutingMode.ZapretKernel => "Connected · Kernel Turbo",
                        _ => "Connected · Smart Proxy"
                    };
                    if (_settings.RoutingMode != RoutingMode.ZapretKernel)
                        EndpointText.Text = $"SOCKS5: {_settings.ListenIp}:{_controller.ActiveListenPort}";
                    HeaderStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
                    if (ring != null) ring.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94));
                    if (label != null) label.Text = "DISCONNECT";
                    ConnectButton.IsEnabled = true;
                    if (_trayToggleItem != null) _trayToggleItem.Text = "Disconnect";
                    if (_trayIcon != null) _trayIcon.Text = "ByeDPI Ultra (Connected)";
                    break;

                case ConnectionState.Disconnecting:
                    StatusText.Text = "Disconnecting...";
                    ConnectButton.IsEnabled = false;
                    break;
            }
        });
    }

    private void RefreshLiveTelemetry()
    {
        if (_controller.ConnectedAt.HasValue)
        {
            var elapsed = DateTimeOffset.Now - _controller.ConnectedAt.Value;
            UptimeText.Text = elapsed.ToString(@"hh\:mm\:ss");
        }

        var snapshot = _controller.SiteTracker.GetSnapshot();
        long totalSent = snapshot.Sum(s => s.BytesSent);
        long totalRecv = snapshot.Sum(s => s.BytesReceived);
        GlobalTrafficText.Text = $"↑ {FormatCompactBytes(totalSent)}  ·  ↓ {FormatCompactBytes(totalRecv)}";

        int activeCount = snapshot.Count(s => s.ActiveConnections > 0);
        int directCount = snapshot.Count(s => s.Action == SiteBypassAction.DirectExclude);
        LiveSitesSummaryText.Text = $"{snapshot.Count} sites tracked · {activeCount} active now · {directCount} direct/excluded";

        var search = SiteSearchBox.Text.Trim();
        var filtered = snapshot.Where(s =>
        {
            if (FilterActiveSites.IsChecked == true && s.ActiveConnections == 0) return false;
            if (FilterDirectSites.IsChecked == true && s.Action != SiteBypassAction.DirectExclude) return false;
            if (!string.IsNullOrEmpty(search) &&
                !s.Host.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !s.Category.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !s.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }).Take(150).ToList();

        SyncVisibleSitesInPlace(filtered);
    }

    private void SyncVisibleSitesInPlace(List<LiveSiteEntry> target)
    {
        var byHost = _visibleSites.ToDictionary(x => x.Host, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < target.Count; i++)
        {
            var item = target[i];
            if (byHost.TryGetValue(item.Host, out var existing))
            {
                existing.CopyFrom(item);
                int curIdx = _visibleSites.IndexOf(existing);
                if (curIdx != i && curIdx >= 0)
                {
                    _visibleSites.Move(curIdx, i);
                }
            }
            else
            {
                _visibleSites.Insert(Math.Min(i, _visibleSites.Count), item);
            }
        }

        var targetHosts = target.Select(t => t.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = _visibleSites.Count - 1; i >= 0; i--)
        {
            if (!targetHosts.Contains(_visibleSites[i].Host))
                _visibleSites.RemoveAt(i);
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
        if (!_isInitializing) RefreshLiveTelemetry();
    }

    private void ClearSitesBtn_Click(object sender, RoutedEventArgs e)
    {
        _controller.SiteTracker.Clear();
        _visibleSites.Clear();
        RefreshLiveTelemetry();
    }

    private void ToggleSiteDirect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string host)
        {
            if (_settings.ExcludedDomains.Any(d => d.Equals(host, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.ExcludedDomains.RemoveAll(d => d.Equals(host, StringComparison.OrdinalIgnoreCase));
                _controller.NotifySiteRuleChanged(host, SiteBypassAction.AutoBypass);
                AppendLog($"[rule] Removed Direct exclusion for {host}");
            }
            else
            {
                _settings.BoostedDomains.RemoveAll(d => d.Equals(host, StringComparison.OrdinalIgnoreCase));
                _settings.ExcludedDomains.Add(host);
                _controller.NotifySiteRuleChanged(host, SiteBypassAction.DirectExclude);
                AppendLog($"[rule] {host} set to Direct (Bypass DPI)");
            }
            ExcludedDomainsBox.Text = string.Join(Environment.NewLine, _settings.ExcludedDomains);
            BoostedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BoostedDomains);
            _settings.Save();
            RefreshLiveTelemetry();
        }
    }

    private void ToggleSiteBoost_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string host)
        {
            if (_settings.BoostedDomains.Any(d => d.Equals(host, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.BoostedDomains.RemoveAll(d => d.Equals(host, StringComparison.OrdinalIgnoreCase));
                _controller.NotifySiteRuleChanged(host, SiteBypassAction.AutoBypass);
                AppendLog($"[rule] Removed Boost override for {host}");
            }
            else
            {
                _settings.ExcludedDomains.RemoveAll(d => d.Equals(host, StringComparison.OrdinalIgnoreCase));
                _settings.BoostedDomains.Add(host);
                _controller.EnsureBoostWorkerStarted(_settings);
                _controller.NotifySiteRuleChanged(host, SiteBypassAction.ForceAggressive);
                AppendLog($"[rule] {host} routed to Aggressive Boost worker");
            }
            ExcludedDomainsBox.Text = string.Join(Environment.NewLine, _settings.ExcludedDomains);
            BoostedDomainsBox.Text = string.Join(Environment.NewLine, _settings.BoostedDomains);
            _settings.Save();
            RefreshLiveTelemetry();
        }
    }

    private async void TestSpecificSite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string host)
        {
            TestDomainsBox.Text = host.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? host : $"https://{host}";
            MainTabs.SelectedIndex = 2;
            await RunBenchmarkAsync(autoApplyBest: false);
        }
    }

    private void RoutingMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (ModeZapretKernelRadio.IsChecked == true)
            _settings.RoutingMode = RoutingMode.ZapretKernel;
        else if (ModeTunVpnRadio.IsChecked == true)
            _settings.RoutingMode = RoutingMode.TunVpn;
        else
            _settings.RoutingMode = RoutingMode.SystemProxy;

        _settings.Save();
        UpdateAdminBadge();
        RefreshHomeStrategyPreview();
    }

    private void ElevateAdminBtn_Click(object sender, RoutedEventArgs e)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            });
            ExitApplication();
        }
        catch (Win32Exception)
        {
            // User declined UAC prompt
        }
    }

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
        if (sender is System.Windows.Controls.Button btn && btn.Tag is StrategyDefinition strategy)
        {
            ArgsTextBox.Text = strategy.Arguments;
            _settings.SelectedPresetName = strategy.Name;
            _settings.ActiveArgs = strategy.Arguments;
            if (_settings.RoutingMode == RoutingMode.ZapretKernel)
            {
                ModeSystemProxyRadio.IsChecked = true;
                _settings.RoutingMode = RoutingMode.SystemProxy;
            }
            _settings.Save();
            RefreshHomeStrategyPreview();
            AppendLog($"[strategy] Applied ByeDPI strategy: {strategy.Name}");
            MainTabs.SelectedIndex = 0;

            if (_controller.State == ConnectionState.Connected)
            {
                try
                {
                    await _controller.StopAsync();
                    await _controller.StartAsync(_settings);
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show(ex.Message, "ByeDPI Ultra Connection Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
    }

    private async void ApplyZapretPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is ZapretPresetDefinition preset)
        {
            _settings.SelectedZapretPreset = preset.FileName;
            ModeZapretKernelRadio.IsChecked = true;
            _settings.RoutingMode = RoutingMode.ZapretKernel;
            _settings.Save();
            UpdateAdminBadge();
            RefreshHomeStrategyPreview();
            AppendLog($"[strategy] Selected Zapret Kernel preset: {preset.DisplayName}");
            MainTabs.SelectedIndex = 0;

            if (_controller.State == ConnectionState.Connected && TunService.IsAdministrator())
            {
                try
                {
                    await _controller.StopAsync();
                    await _controller.StartAsync(_settings);
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show(ex.Message, "ByeDPI Ultra Connection Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
    }

    private void AppendFlag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string flag)
        {
            var current = ArgsTextBox.Text.Trim();
            ArgsTextBox.Text = string.IsNullOrEmpty(current) ? flag : $"{current} {flag}";
        }
    }

    private void AppendGoogleBlob_Click(object sender, RoutedEventArgs e)
    {
        var blob = StrategyLibrary.GoogleTlsBlob;
        var flag = System.IO.File.Exists(blob)
            ? $"-d1 -f-1 -l \"{blob}\" -Qr -t6"
            : $"-d1 -f-1 -n {FakeSniBox.Text.Trim()} -Qr -t6";
        var current = ArgsTextBox.Text.Trim();
        ArgsTextBox.Text = string.IsNullOrEmpty(current) ? flag : $"{current} {flag}";
    }

    private void SaveSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveUiToSettings();
        _allByeDpiStrategies = StrategyLibrary.GetByeDpiStrategies(_settings.FakeSni);
        ApplyStrategyLibraryFilter();
        AppendLog("[settings] Settings saved.");
    }

    private void SaveUiToSettings()
    {
        _settings.FakeSni = string.IsNullOrWhiteSpace(FakeSniBox.Text) ? "www.google.com" : FakeSniBox.Text.Trim();
        _settings.ActiveArgs = ArgsTextBox.Text.Trim();
        _settings.ListenIp = string.IsNullOrWhiteSpace(ListenIpBox.Text) ? "127.0.0.1" : ListenIpBox.Text.Trim();
        _settings.ListenPort = int.TryParse(ListenPortBox.Text.Trim(), out var port) && port is > 0 and <= 65535
            ? port
            : 1080;
        _settings.CustomDnsServer = (DnsServerCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1.1.1.1";
        _settings.ZapretGameFilter = ZapretGameFilterCheck.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.AutoConnectOnLaunch = AutoConnectCheck.IsChecked == true;

        _settings.ExcludedDomains = SplitLines(ExcludedDomainsBox.Text);
        _settings.BoostedDomains = SplitLines(BoostedDomainsBox.Text);
        _settings.TestDomains = SplitLines(TestDomainsBox.Text);

        var matched = _allByeDpiStrategies.FirstOrDefault(s => s.Arguments == _settings.ActiveArgs);
        _settings.SelectedPresetName = matched?.Name ?? "Custom CLI";

        _settings.Save();
        RefreshHomeStrategyPreview();
    }

    private static List<string> SplitLines(string text) =>
        text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void TestPackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (TestPackCombo.SelectedItem is string pack && StrategyLibrary.TestSitePacks.TryGetValue(pack, out var sites))
        {
            TestDomainsBox.Text = string.Join(Environment.NewLine, sites);
        }
    }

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
        SaveUiToSettings();
        if (_settings.TestDomains.Count == 0)
        {
            TesterStatusText.Text = "Please enter at least one test domain.";
            return;
        }

        _testResults.Clear();
        _testCts = new CancellationTokenSource();
        RunTestBtn.IsEnabled = false;
        QuickAutoTuneBtn.IsEnabled = false;
        StopTestBtn.IsEnabled = true;
        TesterProgressBar.Value = 0;

        var candidates = TestAllCommunityCheck.IsChecked == true
            ? _allByeDpiStrategies.ToList()
            : _allByeDpiStrategies.Where(s => s.Group != "ByeByeDPI Library").ToList();

        if (!candidates.Any(c => c.Arguments == _settings.ActiveArgs))
        {
            candidates.Insert(0, new StrategyDefinition
            {
                Name = "Current Custom Strategy",
                Group = "Custom",
                Arguments = _settings.ActiveArgs
            });
        }

        TesterStatusText.Text = $"Benchmarking {candidates.Count} strategies against {_settings.TestDomains.Count} domains...";

        try
        {
            var results = await _tester.TestStrategiesAsync(
                candidates,
                _settings.TestDomains,
                baseTestPort: 10910,
                onProgress: (r, idx, total) => Dispatcher.Invoke(() =>
                {
                    _testResults.Add(r);
                    var sorted = _testResults.OrderByDescending(x => x.Score).ToList();
                    _testResults.Clear();
                    foreach (var s in sorted) _testResults.Add(s);

                    TesterProgressBar.Value = idx * 100.0 / total;
                    TesterStatusText.Text = $"Tested {idx}/{total}: {r.Strategy.Name} -> {r.Summary}";
                }),
                ct: _testCts.Token);

            var best = results.OrderByDescending(r => r.Score).FirstOrDefault();
            if (best != null)
            {
                TesterStatusText.Text = $"Benchmark complete! #1 Winner: {best.Strategy.Name} ({best.Summary})";
                if (autoApplyBest && best.PassedCount > 0)
                {
                    await ApplyStrategyAndReconnectAsync(best.Strategy);
                }
            }
        }
        catch (OperationCanceledException)
        {
            TesterStatusText.Text = "Benchmark cancelled.";
        }
        finally
        {
            RunTestBtn.IsEnabled = true;
            QuickAutoTuneBtn.IsEnabled = true;
            StopTestBtn.IsEnabled = false;
            _testCts?.Dispose();
            _testCts = null;
        }
    }

    private void StopTestBtn_Click(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
    }

    private async void ApplyAndConnectTested_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is StrategyDefinition strategy)
        {
            await ApplyStrategyAndReconnectAsync(strategy);
        }
    }

    private async Task ApplyStrategyAndReconnectAsync(StrategyDefinition strategy)
    {
        ArgsTextBox.Text = strategy.Arguments;
        _settings.SelectedPresetName = strategy.Name;
        _settings.ActiveArgs = strategy.Arguments;
        if (_settings.RoutingMode == RoutingMode.ZapretKernel)
        {
            ModeSystemProxyRadio.IsChecked = true;
            _settings.RoutingMode = RoutingMode.SystemProxy;
        }
        _settings.Save();
        RefreshHomeStrategyPreview();
        MainTabs.SelectedIndex = 0;

        try
        {
            if (_controller.State == ConnectionState.Connected)
                await _controller.StopAsync();

            await _controller.StartAsync(_settings);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                ex.Message,
                "ByeDPI Ultra Connection Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Dispatcher.InvokeAsync(() =>
        {
            if (_logBuffer.Length > 64_000)
            {
                _logBuffer.Remove(0, 32_000);
            }
            _logBuffer.AppendLine(line);
            LogsTextBox.Text = _logBuffer.ToString();
            LogsTextBox.ScrollToEnd();
        });
    }

    private void CopyLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(LogsTextBox.Text);
    }

    private void ClearLogsBtn_Click(object sender, RoutedEventArgs e)
    {
        _logBuffer.Clear();
        LogsTextBox.Clear();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        ShutdownCleanup();
    }

    private void ExitAppBtn_Click(object sender, RoutedEventArgs e)
    {
        ExitApplication();
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        ShutdownCleanup();
        System.Windows.Application.Current.Shutdown();
    }

    public void ShutdownCleanup()
    {
        _uiRefreshTimer.Stop();
        _testCts?.Cancel();
        _controller.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }
}
