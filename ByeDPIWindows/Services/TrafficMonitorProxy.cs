using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

public sealed class TrafficMonitorProxy : IDisposable
{
    private readonly SiteTrackerService _tracker;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly object _lock = new();

    public string MainStrategyLabel { get; set; } = "ByeDPI Auto-Chain";
    public string BoostStrategyLabel { get; set; } = "Boost: Fake TLS + Disorder";
    public int MainCiadpiPort { get; set; } = 1081;
    public int BoostCiadpiPort { get; set; } = 1082;
    public bool HasBoostWorker { get; set; }
    public string? PhysicalBindIp { get; set; }
    public Func<string, SiteBypassAction>? RuleResolver { get; set; }

    public event Action<string>? LogReceived;

    public TrafficMonitorProxy(SiteTrackerService tracker)
    {
        _tracker = tracker;
    }

    public int Start(string listenIp, int preferredPort)
    {
        lock (_lock)
        {
            StopInternal();
            _cts = new CancellationTokenSource();
            var addr = IPAddress.Parse(listenIp);

            Exception? lastEx = null;
            for (int offset = 0; offset < 50; offset++)
            {
                int port = preferredPort + offset;
                if (port > 65535) break;
                try
                {
                    var listener = new TcpListener(addr, port);
                    listener.Start(256);
                    _listener = listener;
                    LogReceived?.Invoke($"[inspector] Live Traffic Inspector listening on {listenIp}:{port} -> ciadpi :{MainCiadpiPort}");
                    _ = AcceptLoopAsync(_listener, _cts.Token);
                    return port;
                }
                catch (SocketException ex)
                {
                    lastEx = ex;
                }
            }

            throw lastEx ?? new InvalidOperationException($"Unable to bind TrafficMonitorProxy near port {preferredPort}.");
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Keep accept loop alive
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            NetworkStream clientStream = client.GetStream();
            try
            {
                // 1. SOCKS5 Greeting
                var hdr = new byte[2];
                if (!await ReadExactAsync(clientStream, hdr, ct) || hdr[0] != 0x05) return;
                int nMethods = hdr[1];
                if (nMethods > 0)
                {
                    var methods = new byte[nMethods];
                    if (!await ReadExactAsync(clientStream, methods, ct)) return;
                }
                await clientStream.WriteAsync(new byte[] { 0x05, 0x00 }, ct);

                // 2. SOCKS5 Request Header (VER, CMD, RSV, ATYP)
                var reqHdr = new byte[4];
                if (!await ReadExactAsync(clientStream, reqHdr, ct) || reqHdr[0] != 0x05) return;

                byte cmd = reqHdr[1];
                byte atyp = reqHdr[3];
                var (rawAddrBytes, hostOrIp, targetPort) = await ReadAddressAndPortAsync(clientStream, atyp, ct);
                if (rawAddrBytes == null) return;

                if (cmd == 0x03)
                {
                    await HandleUdpAssociateAsync(clientStream, reqHdr, rawAddrBytes, targetPort, ct);
                    return;
                }

                if (cmd != 0x01)
                {
                    await clientStream.WriteAsync(new byte[] { 0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                    return;
                }

                await HandleTcpConnectAsync(clientStream, reqHdr, atyp, rawAddrBytes, hostOrIp, targetPort, ct);
            }
            catch
            {
                // Client disconnected or timed out
            }
        }
    }

    private async Task HandleTcpConnectAsync(
        NetworkStream clientStream,
        byte[] reqHdr,
        byte atyp,
        byte[] rawAddrBytes,
        string hostOrIp,
        int targetPort,
        CancellationToken ct)
    {
        string resolvedHost = hostOrIp;
        if (atyp != 0x03)
        {
            resolvedHost = _tracker.ResolveHostFromIp(hostOrIp) ?? hostOrIp;
        }

        var action = IsLocalOrPrivate(hostOrIp)
            ? SiteBypassAction.DirectExclude
            : (RuleResolver?.Invoke(resolvedHost) ?? SiteBypassAction.AutoBypass);

        var appliedTrick = action switch
        {
            SiteBypassAction.DirectExclude => "Direct (Bypassed DPI)",
            SiteBypassAction.ForceAggressive when HasBoostWorker => BoostStrategyLabel,
            _ => MainStrategyLabel
        };

        string proto = targetPort == 80 ? "HTTP" : "TLS";
        var sw = Stopwatch.StartNew();
        TcpClient? upstream = null;
        string? siteKey = null;
        bool hadError = false;

        try
        {
            if (action == SiteBypassAction.DirectExclude)
            {
                upstream = await ConnectDirectAsync(hostOrIp, targetPort, ct);
                sw.Stop();
                await clientStream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            }
            else
            {
                int dpiPort = (action == SiteBypassAction.ForceAggressive && HasBoostWorker)
                    ? BoostCiadpiPort
                    : MainCiadpiPort;

                upstream = new TcpClient { NoDelay = true };
                await upstream.ConnectAsync(IPAddress.Loopback, dpiPort, ct);
                var upStream = upstream.GetStream();

                // Forward SOCKS5 greeting & CONNECT request to ciadpi
                await upStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
                var authRep = new byte[2];
                if (!await ReadExactAsync(upStream, authRep, ct) || authRep[1] != 0x00)
                {
                    await clientStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                    return;
                }

                var connectPacket = BuildSocks5Packet(reqHdr, rawAddrBytes, targetPort);
                await upStream.WriteAsync(connectPacket, ct);

                var replyBytes = await ReadSocks5ReplyAsync(upStream, ct);
                sw.Stop();
                if (replyBytes == null)
                {
                    await clientStream.WriteAsync(new byte[] { 0x05, 0x04, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                    return;
                }

                await clientStream.WriteAsync(replyBytes, ct);
                if (replyBytes[1] != 0x00)
                {
                    hadError = true;
                    return;
                }
            }

            siteKey = _tracker.BeginConnection(
                resolvedHost,
                $"{hostOrIp}:{targetPort}",
                proto,
                appliedTrick,
                action,
                sw.ElapsedMilliseconds);

            var upstreamStream = upstream.GetStream();
            bool needFirstPacketHostInspect = atyp != 0x03 && IPAddress.TryParse(resolvedHost, out _);

            var c2s = PumpClientToServerAsync(clientStream, upstreamStream, siteKey, needFirstPacketHostInspect, appliedTrick, action, targetPort, ct);
            var s2c = PumpServerToClientAsync(upstreamStream, clientStream, siteKey, ct);

            await Task.WhenAny(c2s, s2c);
        }
        catch
        {
            hadError = true;
        }
        finally
        {
            upstream?.Dispose();
            if (siteKey != null)
            {
                _tracker.EndConnection(siteKey, hadError);
            }
        }
    }

    private async Task PumpClientToServerAsync(
        NetworkStream src,
        NetworkStream dst,
        string siteKey,
        bool inspectFirstPacket,
        string appliedTrick,
        SiteBypassAction action,
        int targetPort,
        CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(16384);
        string activeKey = siteKey;
        bool inspected = !inspectFirstPacket;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                if (n <= 0) break;

                if (!inspected)
                {
                    inspected = true;
                    var host = TlsSniParser.TryExtractHost(buf.AsSpan(0, n));
                    if (!string.IsNullOrWhiteSpace(host))
                    {
                        var proto = buf[0] == 0x16 ? "TLS" : (targetPort == 80 ? "HTTP" : "TCP");
                        var updatedAction = RuleResolver?.Invoke(host) ?? action;
                        var updatedTrick = updatedAction == SiteBypassAction.DirectExclude
                            ? "Direct (Bypassed DPI)"
                            : appliedTrick;
                        _tracker.UpgradeConnectionHost(activeKey, host, proto, updatedTrick, updatedAction);
                        activeKey = host;
                    }
                }

                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                _tracker.AddBytes(activeKey, n, 0);
            }
        }
        catch
        {
            // Stream closed
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async Task PumpServerToClientAsync(NetworkStream src, NetworkStream dst, string siteKey, CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct);
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                _tracker.AddBytes(siteKey, 0, n);
            }
        }
        catch
        {
            // Stream closed
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async Task HandleUdpAssociateAsync(
        NetworkStream clientStream,
        byte[] reqHdr,
        byte[] rawAddrBytes,
        int targetPort,
        CancellationToken ct)
    {
        using var upstreamCtrl = new TcpClient { NoDelay = true };
        await upstreamCtrl.ConnectAsync(IPAddress.Loopback, MainCiadpiPort, ct);
        var upStream = upstreamCtrl.GetStream();

        await upStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
        var authRep = new byte[2];
        if (!await ReadExactAsync(upStream, authRep, ct) || authRep[1] != 0x00) return;

        var assocPacket = BuildSocks5Packet(reqHdr, rawAddrBytes, targetPort);
        await upStream.WriteAsync(assocPacket, ct);

        var reply = await ReadSocks5ReplyAsync(upStream, ct);
        if (reply == null || reply[1] != 0x00)
        {
            await clientStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            return;
        }

        var upstreamUdpEp = ParseReplyEndpoint(reply);
        if (upstreamUdpEp == null) return;

        using var localUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int localPort = ((IPEndPoint)localUdp.Client.LocalEndPoint!).Port;

        var clientReply = new byte[]
        {
            0x05, 0x00, 0x00, 0x01,
            127, 0, 0, 1,
            (byte)(localPort >> 8), (byte)(localPort & 0xFF)
        };
        await clientStream.WriteAsync(clientReply, ct);

        using var assocCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IPEndPoint? clientUdpEp = null;

        // Monitor TCP control connection closure
        var ctrlWait = Task.Run(async () =>
        {
            var tmp = new byte[16];
            try
            {
                while (await clientStream.ReadAsync(tmp, assocCts.Token) > 0) { }
            }
            catch { }
            assocCts.Cancel();
        }, assocCts.Token);

        var relayTask = Task.Run(async () =>
        {
            while (!assocCts.Token.IsCancellationRequested)
            {
                try
                {
                    var res = await localUdp.ReceiveAsync(assocCts.Token);
                    if (res.RemoteEndPoint.Equals(upstreamUdpEp))
                    {
                        if (clientUdpEp != null)
                        {
                            await localUdp.SendAsync(res.Buffer, res.Buffer.Length, clientUdpEp);
                        }
                    }
                    else
                    {
                        clientUdpEp = res.RemoteEndPoint;
                        TrackUdpDatagram(res.Buffer);
                        await localUdp.SendAsync(res.Buffer, res.Buffer.Length, upstreamUdpEp);
                    }
                }
                catch
                {
                    break;
                }
            }
        }, assocCts.Token);

        await Task.WhenAll(ctrlWait, relayTask);
    }

    private void TrackUdpDatagram(byte[] packet)
    {
        try
        {
            if (packet.Length < 10) return;
            byte atyp = packet[3];
            string? host = null;
            int port = 0;

            if (atyp == 0x01 && packet.Length >= 10)
            {
                var ip = new IPAddress(packet.AsSpan(4, 4)).ToString();
                port = (packet[8] << 8) | packet[9];
                host = _tracker.ResolveHostFromIp(ip) ?? ip;
            }
            else if (atyp == 0x03 && packet.Length >= 7)
            {
                int len = packet[4];
                if (packet.Length >= 5 + len + 2)
                {
                    host = Encoding.ASCII.GetString(packet, 5, len);
                    port = (packet[5 + len] << 8) | packet[6 + len];
                }
            }

            if (!string.IsNullOrEmpty(host) && !IsLocalOrPrivate(host))
            {
                var proto = port == 443 ? "UDP/QUIC" : (port == 53 ? "DNS" : "UDP");
                var key = _tracker.BeginConnection(host, $"{host}:{port}", proto, MainStrategyLabel, SiteBypassAction.AutoBypass);
                _tracker.AddBytes(key, packet.Length, 0);
                _tracker.EndConnection(key, false);
            }
        }
        catch
        {
            // Ignore malformed datagrams
        }
    }

    private async Task<TcpClient> ConnectDirectAsync(string hostOrIp, int port, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        if (!string.IsNullOrWhiteSpace(PhysicalBindIp) && IPAddress.TryParse(PhysicalBindIp, out var bindAddr))
        {
            socket.Bind(new IPEndPoint(bindAddr, 0));
        }

        if (IPAddress.TryParse(hostOrIp, out var targetIp))
        {
            await socket.ConnectAsync(new IPEndPoint(targetIp, port), ct);
        }
        else
        {
            await socket.ConnectAsync(hostOrIp, port, ct);
        }
        return new TcpClient { Client = socket };
    }

    private static async Task<(byte[]? RawAddr, string HostOrIp, int Port)> ReadAddressAndPortAsync(
        NetworkStream stream,
        byte atyp,
        CancellationToken ct)
    {
        byte[] rawAddr;
        string host;
        if (atyp == 0x01)
        {
            rawAddr = new byte[4];
            if (!await ReadExactAsync(stream, rawAddr, ct)) return (null, string.Empty, 0);
            host = new IPAddress(rawAddr).ToString();
        }
        else if (atyp == 0x03)
        {
            var lenBuf = new byte[1];
            if (!await ReadExactAsync(stream, lenBuf, ct)) return (null, string.Empty, 0);
            int len = lenBuf[0];
            var domBuf = new byte[len];
            if (!await ReadExactAsync(stream, domBuf, ct)) return (null, string.Empty, 0);
            rawAddr = new byte[1 + len];
            rawAddr[0] = (byte)len;
            Buffer.BlockCopy(domBuf, 0, rawAddr, 1, len);
            host = Encoding.ASCII.GetString(domBuf);
        }
        else if (atyp == 0x04)
        {
            rawAddr = new byte[16];
            if (!await ReadExactAsync(stream, rawAddr, ct)) return (null, string.Empty, 0);
            host = new IPAddress(rawAddr).ToString();
        }
        else
        {
            return (null, string.Empty, 0);
        }

        var portBuf = new byte[2];
        if (!await ReadExactAsync(stream, portBuf, ct)) return (null, string.Empty, 0);
        int port = (portBuf[0] << 8) | portBuf[1];
        return (rawAddr, host, port);
    }

    private static byte[] BuildSocks5Packet(byte[] reqHdr, byte[] rawAddr, int port)
    {
        var pkt = new byte[4 + rawAddr.Length + 2];
        Buffer.BlockCopy(reqHdr, 0, pkt, 0, 4);
        Buffer.BlockCopy(rawAddr, 0, pkt, 4, rawAddr.Length);
        pkt[4 + rawAddr.Length] = (byte)(port >> 8);
        pkt[4 + rawAddr.Length + 1] = (byte)(port & 0xFF);
        return pkt;
    }

    private static async Task<byte[]?> ReadSocks5ReplyAsync(NetworkStream stream, CancellationToken ct)
    {
        var hdr = new byte[4];
        if (!await ReadExactAsync(stream, hdr, ct)) return null;

        int addrLen = hdr[3] switch
        {
            0x01 => 4,
            0x04 => 16,
            _ => -1
        };

        byte[] addr;
        if (addrLen > 0)
        {
            addr = new byte[addrLen];
            if (!await ReadExactAsync(stream, addr, ct)) return null;
        }
        else if (hdr[3] == 0x03)
        {
            var lb = new byte[1];
            if (!await ReadExactAsync(stream, lb, ct)) return null;
            addr = new byte[1 + lb[0]];
            addr[0] = lb[0];
            if (lb[0] > 0 && !await ReadExactAsync(stream, addr.AsMemory(1, lb[0]), ct)) return null;
        }
        else
        {
            return null;
        }

        var portBuf = new byte[2];
        if (!await ReadExactAsync(stream, portBuf, ct)) return null;

        var full = new byte[4 + addr.Length + 2];
        Buffer.BlockCopy(hdr, 0, full, 0, 4);
        Buffer.BlockCopy(addr, 0, full, 4, addr.Length);
        Buffer.BlockCopy(portBuf, 0, full, 4 + addr.Length, 2);
        return full;
    }

    private static IPEndPoint? ParseReplyEndpoint(byte[] reply)
    {
        if (reply.Length < 10) return null;
        if (reply[3] == 0x01)
        {
            var ip = new IPAddress(reply.AsSpan(4, 4));
            if (ip.Equals(IPAddress.Any)) ip = IPAddress.Loopback;
            int port = (reply[8] << 8) | reply[9];
            return new IPEndPoint(ip, port);
        }
        return null;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[offset..], ct);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private static bool IsLocalOrPrivate(string hostOrIp)
    {
        if (hostOrIp.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(hostOrIp, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            if (b[0] == 10 || b[0] == 127 || b[0] == 0) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
        }
        return false;
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    public void Dispose() => Stop();
}
