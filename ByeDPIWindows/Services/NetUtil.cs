using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ByeDPIWindows.Services;

public static class NetUtil
{
    /// <summary>Polls until something accepts TCP connections on the endpoint, or the timeout expires.</summary>
    public static async Task<bool> WaitForTcpPortAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var probe = new TcpClient(address.AddressFamily);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(500);
                await probe.ConnectAsync(address, port, attemptCts.Token);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Attempt timed out; retry
            }
            catch (SocketException)
            {
                // Not listening yet
            }
            await Task.Delay(100, ct);
        }
        return false;
    }

    public static int FindAvailableTcpPort(int preferredPort, params int[] exclude)
    {
        var used = new HashSet<int>(exclude.Where(p => p > 0));
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var ep in props.GetActiveTcpListeners()) used.Add(ep.Port);
            foreach (var conn in props.GetActiveTcpConnections()) used.Add(conn.LocalEndPoint.Port);
        }
        catch
        {
            // Fall back to the exclusion list only
        }

        if (preferredPort < 1024 || preferredPort > 65535) preferredPort = 1080;
        for (int port = preferredPort; port <= 65535 && port < preferredPort + 500; port++)
        {
            if (!used.Contains(port)) return port;
        }

        // Let the OS pick an ephemeral port
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int any = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return any;
    }

    /// <summary>Loopback, private, link-local, CGNAT, multicast and local host names never need DPI bypass.</summary>
    public static bool IsLocalOrPrivate(string hostOrIp)
    {
        if (string.IsNullOrWhiteSpace(hostOrIp)) return true;
        var h = hostOrIp.Trim().TrimEnd('.');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            h.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            h.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(h.Trim('[', ']'), out var ip)) return false;
        return IsLocalOrPrivate(ip);
    }

    public static bool IsLocalOrPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0 || b[0] == 10 || b[0] == 127 ||
                   (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                   b[0] >= 224;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return true;
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC || ip.Equals(IPAddress.IPv6None);
        }

        return false;
    }

    public static IPAddress Unmap(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    /// <summary>Returns the OS interface index that owns <paramref name="localIp"/>, or 0 if unknown.</summary>
    public static int GetInterfaceIndex(string? localIp)
    {
        if (string.IsNullOrWhiteSpace(localIp) || !IPAddress.TryParse(localIp, out var target)) return 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var props = nic.GetIPProperties();
                if (!props.UnicastAddresses.Any(a => a.Address.Equals(target))) continue;
                if (target.AddressFamily == AddressFamily.InterNetwork)
                    return props.GetIPv4Properties()?.Index ?? 0;
                return props.GetIPv6Properties()?.Index ?? 0;
            }
        }
        catch
        {
            // Interface enumeration can fail transiently while adapters change
        }
        return 0;
    }

    /// <summary>
    /// Binds a socket to a physical source address and pins it to that interface (IP_UNICAST_IF),
    /// so its traffic bypasses the TUN default routes instead of looping back into the tunnel.
    /// </summary>
    public static void BindToInterface(Socket socket, IPAddress localIp, int interfaceIndex)
    {
        if (socket.AddressFamily != localIp.AddressFamily) return;
        socket.Bind(new IPEndPoint(localIp, 0));
        if (interfaceIndex <= 0) return;
        try
        {
            const SocketOptionName UnicastIf = (SocketOptionName)31; // IP_UNICAST_IF / IPV6_UNICAST_IF
            if (socket.AddressFamily == AddressFamily.InterNetwork)
                socket.SetSocketOption(SocketOptionLevel.IP, UnicastIf, IPAddress.HostToNetworkOrder(interfaceIndex));
            else
                socket.SetSocketOption(SocketOptionLevel.IPv6, UnicastIf, interfaceIndex);
        }
        catch
        {
            // Source-address binding alone is still effective under the strong host model
        }
    }

    /// <summary>Address that local clients should use to reach a listener bound to <paramref name="listenIp"/>.</summary>
    public static string ClientFacingIp(string listenIp)
    {
        if (!IPAddress.TryParse(listenIp, out var ip)) return "127.0.0.1";
        if (ip.Equals(IPAddress.Any)) return "127.0.0.1";
        if (ip.Equals(IPAddress.IPv6Any)) return "::1";
        return ip.ToString();
    }
}
