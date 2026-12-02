using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;

namespace ByeDPIWindows.Services;

public sealed class TunService : IDisposable
{
    public const string TunAdapterName = "ByeDPI-TUN";
    private const string TunIp = "198.18.0.1";
    private const string TunMask = "255.255.255.0";
    private const string TunPrefix = "24";

    private Process? _tunProcess;
    private readonly object _lock = new();

    public event Action<string>? LogReceived;
    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _tunProcess is { HasExited: false };
            }
        }
    }

    public static string Tun2SocksPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "bin", "tun2socks.exe");

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static (string? InterfaceName, string? IPv4Address) GetPrimaryPhysicalInterface()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (nic.Name.Equals(TunAdapterName, StringComparison.OrdinalIgnoreCase)) continue;

            var props = nic.GetIPProperties();
            if (props.GatewayAddresses.Count == 0) continue;

            var ipv4 = props.UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 != null)
            {
                return (nic.Name, ipv4.Address.ToString());
            }
        }
        return (null, null);
    }

    public async Task StartAsync(string socksIp, int socksPort, string? physicalInterfaceName, string dnsServer = "1.1.1.1", CancellationToken ct = default)
    {
        if (!IsAdministrator())
            throw new UnauthorizedAccessException("TUN/VPN mode requires Administrator privileges.");

        if (!File.Exists(Tun2SocksPath))
            throw new FileNotFoundException($"tun2socks.exe not found at {Tun2SocksPath}");

        Stop();

        var ifaceArg = !string.IsNullOrWhiteSpace(physicalInterfaceName)
            ? $"-interface \"{physicalInterfaceName}\""
            : string.Empty;

        var args = $"-device tun://{TunAdapterName} -proxy socks5://{socksIp}:{socksPort} {ifaceArg} -loglevel info".Trim();
        LogReceived?.Invoke($"[tun2socks] Starting: tun2socks.exe {args}");

        var psi = new ProcessStartInfo
        {
            FileName = Tun2SocksPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Tun2SocksPath)!
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                LogReceived?.Invoke($"[tun2socks] {e.Data}");
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                LogReceived?.Invoke($"[tun2socks:err] {e.Data}");
        };
        proc.Exited += (_, _) =>
        {
            int code = -1;
            try { code = proc.ExitCode; } catch { }
            LogReceived?.Invoke($"[tun2socks] Process exited (code {code}).");
            Exited?.Invoke(code);
        };

        lock (_lock)
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _tunProcess = proc;
        }

        // Wait for the Wintun interface to appear
        var appeared = await WaitForTunInterfaceAsync(TimeSpan.FromSeconds(8), ct);
        if (!appeared)
        {
            Stop();
            throw new TimeoutException($"Timed out waiting for Wintun adapter '{TunAdapterName}'.");
        }

        var primaryDns = string.IsNullOrWhiteSpace(dnsServer) || dnsServer.Equals("System", StringComparison.OrdinalIgnoreCase)
            ? "1.1.1.1"
            : dnsServer.Trim();

        // Assign IP, DNS, and split default routes so all IPv4 traffic goes through ByeDPI-TUN
        await RunNetshAsync($"interface ipv4 set address name=\"{TunAdapterName}\" source=static addr={TunIp} mask={TunMask}");
        await RunNetshAsync($"interface ipv4 set dnsservers name=\"{TunAdapterName}\" source=static address={primaryDns} register=none validate=no");
        await RunNetshAsync($"interface ipv4 add dnsservers name=\"{TunAdapterName}\" address=8.8.8.8 index=2 validate=no");
        await RunNetshAsync($"interface ipv4 add route 0.0.0.0/1 \"{TunAdapterName}\" {TunIp} metric=1");
        await RunNetshAsync($"interface ipv4 add route 128.0.0.0/1 \"{TunAdapterName}\" {TunIp} metric=1");
        LogReceived?.Invoke($"[tun2socks] Wintun adapter '{TunAdapterName}' configured ({TunIp}/{TunPrefix}, DNS {primaryDns}).");
    }

    private static async Task<bool> WaitForTunInterfaceAsync(TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var exists = NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => n.Name.Equals(TunAdapterName, StringComparison.OrdinalIgnoreCase));
            if (exists) return true;
            await Task.Delay(250, ct);
        }
        return false;
    }

    private async Task RunNetshAsync(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            LogReceived?.Invoke($"[netsh] ({proc.ExitCode}) {arguments} -> {stdout.Trim()} {stderr.Trim()}");
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_tunProcess == null) return;
            try
            {
                if (!_tunProcess.HasExited)
                {
                    _tunProcess.Kill(entireProcessTree: true);
                    _tunProcess.WaitForExit(3000);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
            finally
            {
                _tunProcess.Dispose();
                _tunProcess = null;
            }
        }
    }

    public void Dispose() => Stop();
}
