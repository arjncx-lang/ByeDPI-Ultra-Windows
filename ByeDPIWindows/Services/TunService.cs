using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ByeDPIWindows.Services;

public sealed class TunService : IDisposable
{
    public const string TunAdapterName = "ByeDPI-TUN";
    private const string TunIp = "198.18.0.1";
    private const string TunMask = "255.255.255.0";

    private readonly ManagedProcess _process = new("tun2socks");

    public event Action<string>? LogReceived
    {
        add => _process.LogReceived += value;
        remove => _process.LogReceived -= value;
    }

    public event Action<int>? Exited
    {
        add => _process.Exited += value;
        remove => _process.Exited -= value;
    }

    public bool IsRunning => _process.IsRunning;

    public static string Tun2SocksPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "bin", "tun2socks.exe");

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the interface Windows currently uses for Internet traffic (ignoring our own TUN adapter).
    /// </summary>
    public static (string? InterfaceName, string? IPv4Address) GetPrimaryPhysicalInterface()
    {
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return (null, null);
        }

        // 1. Ask the routing table which interface reaches the Internet
        try
        {
            if (GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse("1.1.1.1").GetAddressBytes(), 0), out uint bestIndex) == 0)
            {
                foreach (var nic in nics)
                {
                    if (!IsUsablePhysical(nic)) continue;
                    var v4 = nic.GetIPProperties().GetIPv4Properties();
                    if (v4 != null && v4.Index == bestIndex)
                    {
                        var ip = GetIPv4(nic);
                        if (ip != null) return (nic.Name, ip);
                    }
                }
            }
        }
        catch
        {
            // Fall through to enumeration
        }

        // 2. Fallback: first Up adapter with a default gateway, preferring Ethernet/Wi-Fi
        foreach (var nic in nics
                     .Where(IsUsablePhysical)
                     .OrderBy(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 ? 0 : 1))
        {
            var props = nic.GetIPProperties();
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                continue;
            var ip = GetIPv4(nic);
            if (ip != null) return (nic.Name, ip);
        }

        return (null, null);
    }

    private static bool IsUsablePhysical(NetworkInterface nic)
    {
        if (nic.OperationalStatus != OperationalStatus.Up) return false;
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) return false;
        if (nic.Name.Equals(TunAdapterName, StringComparison.OrdinalIgnoreCase)) return false;
        if (nic.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static string? GetIPv4(NetworkInterface nic)
    {
        return nic.GetIPProperties().UnicastAddresses
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => a.Address.ToString())
            .FirstOrDefault(a => !a.StartsWith("169.254.", StringComparison.Ordinal));
    }

    public async Task StartAsync(string socksIp, int socksPort, string dnsServer = "1.1.1.1", CancellationToken ct = default)
    {
        if (!IsAdministrator())
            throw new UnauthorizedAccessException("TUN/VPN mode requires Administrator privileges.");

        if (!File.Exists(Tun2SocksPath))
            throw new FileNotFoundException($"tun2socks.exe not found at {Tun2SocksPath}");

        if (!File.Exists(Path.Combine(Path.GetDirectoryName(Tun2SocksPath)!, "wintun.dll")))
            throw new FileNotFoundException("wintun.dll is missing next to tun2socks.exe.");

        Stop();

        // The SOCKS proxy is on loopback, which never routes through the TUN adapter, so no -interface binding is needed.
        var proxyHost = socksIp.Contains(':') ? $"[{socksIp}]" : socksIp;
        var args = $"-device tun://{TunAdapterName} -proxy socks5://{proxyHost}:{socksPort} -loglevel warn";
        _process.Log($"Starting: tun2socks.exe {args}");
        _process.Start(Tun2SocksPath, args);

        if (!await WaitForTunInterfaceAsync(TimeSpan.FromSeconds(10), ct))
        {
            Stop();
            throw new TimeoutException($"Timed out waiting for Wintun adapter '{TunAdapterName}'. Check that wintun.dll is not blocked by antivirus.");
        }

        var (primaryDns, secondaryDns) = ResolveDnsPair(dnsServer);

        if (!await RunNetshWithRetryAsync($"interface ipv4 set address name=\"{TunAdapterName}\" source=static addr={TunIp} mask={TunMask}", ct))
        {
            Stop();
            throw new InvalidOperationException($"Failed to assign an IP address to '{TunAdapterName}'. See logs for netsh output.");
        }

        await RunNetshWithRetryAsync($"interface ipv4 set interface \"{TunAdapterName}\" metric=1", ct);
        await RunNetshWithRetryAsync($"interface ipv4 set dnsservers name=\"{TunAdapterName}\" source=static address={primaryDns} register=none validate=no", ct);
        await RunNetshWithRetryAsync($"interface ipv4 add dnsservers name=\"{TunAdapterName}\" address={secondaryDns} index=2 validate=no", ct);

        // Two /1 routes beat the physical 0.0.0.0/0 route without deleting it, so Windows restores normal routing when the adapter disappears.
        bool r1 = await RunNetshWithRetryAsync($"interface ipv4 add route 0.0.0.0/1 \"{TunAdapterName}\" {TunIp} metric=1", ct);
        bool r2 = await RunNetshWithRetryAsync($"interface ipv4 add route 128.0.0.0/1 \"{TunAdapterName}\" {TunIp} metric=1", ct);
        if (!r1 || !r2)
        {
            Stop();
            throw new InvalidOperationException($"Failed to add routes through '{TunAdapterName}'. See logs for netsh output.");
        }

        if (!IsRunning)
            throw new InvalidOperationException("tun2socks exited during setup. See logs for details.");

        _process.Log($"Wintun adapter '{TunAdapterName}' configured ({TunIp}/24, DNS {primaryDns}, {secondaryDns}).");
    }

    private static (string Primary, string Secondary) ResolveDnsPair(string dnsServer)
    {
        var primary = string.IsNullOrWhiteSpace(dnsServer) || !IPAddress.TryParse(dnsServer.Trim(), out _)
            ? "1.1.1.1"
            : dnsServer.Trim();

        var secondary = primary switch
        {
            "1.1.1.1" => "1.0.0.1",
            "8.8.8.8" => "8.8.4.4",
            "9.9.9.9" => "149.112.112.112",
            "208.67.222.222" => "208.67.220.220",
            "94.140.14.14" => "94.140.15.15",
            _ => primary == "1.0.0.1" ? "1.1.1.1" : "8.8.8.8"
        };
        return (primary, secondary);
    }

    private static async Task<bool> WaitForTunInterfaceAsync(TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => n.Name.Equals(TunAdapterName, StringComparison.OrdinalIgnoreCase));
                if (nic != null)
                {
                    // Give Windows a moment to finish registering the adapter before netsh touches it
                    await Task.Delay(400, ct);
                    return true;
                }
            }
            catch
            {
                // Enumeration can fail transiently while adapters change
            }
            await Task.Delay(250, ct);
        }
        return false;
    }

    private async Task<bool> RunNetshWithRetryAsync(string arguments, CancellationToken ct, int attempts = 3)
    {
        for (int i = 1; i <= attempts; i++)
        {
            var (code, output) = await RunNetshAsync(arguments, ct);
            if (code == 0) return true;

            // "Object already exists" for routes/DNS is harmless
            if (output.Contains("already exists", StringComparison.OrdinalIgnoreCase)) return true;

            if (i == attempts)
            {
                _process.Log($"netsh ({code}) {arguments} -> {output}");
                return false;
            }
            await Task.Delay(500 * i, ct);
        }
        return false;
    }

    private static async Task<(int ExitCode, string Output)> RunNetshAsync(string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "netsh failed to start");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(); } catch { }
            return (-1, "netsh timed out");
        }

        var output = $"{await stdoutTask} {await stderrTask}".Trim();
        return (proc.ExitCode, output);
    }

    public void Stop() => _process.Stop();

    public void Dispose() => _process.Dispose();

    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);
}
