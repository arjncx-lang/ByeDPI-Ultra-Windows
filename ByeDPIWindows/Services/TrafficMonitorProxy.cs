using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

/// <summary>
/// Local front proxy that every client talks to. It accepts SOCKS5, SOCKS4/4a and HTTP proxy requests
/// (Windows system proxy settings use HTTP), learns the real site name from the TLS SNI / HTTP Host,
/// applies the per-site rules (direct / main ciadpi / boost ciadpi) and records live statistics.
/// </summary>
public sealed class TrafficMonitorProxy : IDisposable
{
    private const int BufferSize = 32 * 1024;
    private const int MaxHttpHeaderBytes = 64 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan UdpIdleTimeout = TimeSpan.FromMinutes(2);

    private enum ProxyKind { Socks5, Socks4, HttpConnect, HttpForward }
    private enum PumpResult { Eof, Error, Cancelled }

    private sealed class ClientRequest
    {
        public ProxyKind Kind;
        public string Host = string.Empty;
        public int Port;
        public bool IsDomain;
        public bool IsUdpAssociate;
        public byte[]? InitialPayload;
    }

    private sealed class SocksReplyException(byte code) : Exception($"upstream SOCKS error 0x{code:X2}")
    {
        public byte Code { get; } = code;
    }

    private readonly SiteTrackerService _tracker;
    private readonly object _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private volatile string? _physicalBindIp;
    private volatile int _physicalIfIndex;
    private volatile bool _ciadpiUdpUnsupported;
    private int _activeConnections;
    private long _lastFailureLogTicks;

    public string MainStrategyLabel { get; set; } = "ByeDPI Auto-Chain";
    public string BoostStrategyLabel { get; set; } = "Boost: Fake TLS + Disorder";
    public int MainCiadpiPort { get; set; } = 1081;
    public int BoostCiadpiPort { get; set; } = 1082;
    public bool HasBoostWorker { get; set; }
    public bool AttributeProcesses { get; set; } = true;
    public Func<string, SiteBypassAction>? RuleResolver { get; set; }
    public int ListenPort { get; private set; }
    public int ActiveConnections => Volatile.Read(ref _activeConnections);

    /// <summary>Physical NIC address used for direct connections (TUN mode), so they don't loop into the tunnel.</summary>
    public string? PhysicalBindIp
    {
        get => _physicalBindIp;
        set
        {
            _physicalBindIp = string.IsNullOrWhiteSpace(value) ? null : value;
            _physicalIfIndex = NetUtil.GetInterfaceIndex(_physicalBindIp);
        }
    }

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
            _ciadpiUdpUnsupported = false;
            var cts = new CancellationTokenSource();
            var addr = IPAddress.Parse(listenIp);

            Exception? lastEx = null;
            for (int offset = 0; offset < 50; offset++)
            {
                int port = preferredPort + offset;
                if (port > 65535) break;
                try
                {
                    var listener = new TcpListener(addr, port);
                    if (addr.Equals(IPAddress.IPv6Any)) listener.Server.DualMode = true;
                    listener.Start(512);
                    _listener = listener;
                    _cts = cts;
                    ListenPort = port;
                    Log($"Live Traffic Inspector listening on {FormatEndpoint(listenIp, port)} (SOCKS5/SOCKS4/HTTP) -> ciadpi :{MainCiadpiPort}");
                    _ = AcceptLoopAsync(listener, cts.Token);
                    return port;
                }
                catch (SocketException ex)
                {
                    lastEx = ex;
                }
            }

            cts.Dispose();
            throw new InvalidOperationException(
                $"Unable to listen near {listenIp}:{preferredPort}: {lastEx?.Message ?? "no free port"}", lastEx);
        }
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
        // The CTS is intentionally not disposed: in-flight connections may still link to its token.
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    public void Dispose() => Stop();

    private void Log(string msg) => LogReceived?.Invoke($"[inspector] {msg}");

    private void LogFailureThrottled(string msg)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastFailureLogTicks);
        if (now - last < 3000) return;
        if (Interlocked.CompareExchange(ref _lastFailureLogTicks, now, last) == last) Log(msg);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptSocketAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                // Transient accept failure (e.g. client reset before accept); keep listening
                continue;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            client.NoDelay = true;
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(Socket clientSock, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        try
        {
            using var clientStream = new NetworkStream(clientSock, ownsSocket: true);
            ClientRequest? req;
            using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hsCts.CancelAfter(HandshakeTimeout);
                var first = new byte[1];
                if (!await ReadExactAsync(clientStream, first, hsCts.Token)) return;
                req = first[0] switch
                {
                    0x05 => await ReadSocks5RequestAsync(clientStream, hsCts.Token),
                    0x04 => await ReadSocks4RequestAsync(clientStream, hsCts.Token),
                    _ => await ReadHttpProxyRequestAsync(clientStream, first[0], hsCts.Token)
                };
            }
            if (req == null) return;

            if (req.IsUdpAssociate)
            {
                await HandleUdpAssociateAsync(clientSock, clientStream, ct);
            }
            else
            {
                await HandleTcpAsync(clientSock, clientStream, req, ct);
            }
        }
        catch
        {
            // Client went away, handshake timed out or proxy is stopping
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    #region Client protocol parsing

    private static async Task<ClientRequest?> ReadSocks5RequestAsync(NetworkStream s, CancellationToken ct)
    {
        var nm = new byte[1];
        if (!await ReadExactAsync(s, nm, ct)) return null;
        var methods = new byte[nm[0]];
        if (methods.Length > 0 && !await ReadExactAsync(s, methods, ct)) return null;
        if (Array.IndexOf(methods, (byte)0x00) < 0)
        {
            await s.WriteAsync(new byte[] { 0x05, 0xFF }, ct);
            return null;
        }
        await s.WriteAsync(new byte[] { 0x05, 0x00 }, ct);

        var hdr = new byte[4];
        if (!await ReadExactAsync(s, hdr, ct) || hdr[0] != 0x05) return null;
        byte cmd = hdr[1];

        var addr = await ReadSocks5AddressAsync(s, hdr[3], ct);
        if (addr == null)
        {
            await s.WriteAsync(Socks5Reply(0x08), ct);
            return null;
        }

        if (cmd != 0x01 && cmd != 0x03)
        {
            await s.WriteAsync(Socks5Reply(0x07), ct);
            return null;
        }

        return new ClientRequest
        {
            Kind = ProxyKind.Socks5,
            Host = addr.Value.Host,
            Port = addr.Value.Port,
            IsDomain = addr.Value.IsDomain,
            IsUdpAssociate = cmd == 0x03
        };
    }

    private static async Task<(string Host, int Port, bool IsDomain)?> ReadSocks5AddressAsync(NetworkStream s, byte atyp, CancellationToken ct)
    {
        string host;
        bool isDomain = false;
        switch (atyp)
        {
            case 0x01:
            {
                var b = new byte[4];
                if (!await ReadExactAsync(s, b, ct)) return null;
                host = new IPAddress(b).ToString();
                break;
            }
            case 0x04:
            {
                var b = new byte[16];
                if (!await ReadExactAsync(s, b, ct)) return null;
                host = NetUtil.Unmap(new IPAddress(b)).ToString();
                break;
            }
            case 0x03:
            {
                var lb = new byte[1];
                if (!await ReadExactAsync(s, lb, ct) || lb[0] == 0) return null;
                var d = new byte[lb[0]];
                if (!await ReadExactAsync(s, d, ct)) return null;
                host = Encoding.ASCII.GetString(d).Trim().TrimEnd('.');
                if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
                {
                    host = NetUtil.Unmap(literal).ToString();
                }
                else
                {
                    isDomain = true;
                }
                break;
            }
            default:
                return null;
        }

        var p = new byte[2];
        if (!await ReadExactAsync(s, p, ct)) return null;
        return (host, (p[0] << 8) | p[1], isDomain);
    }

    private static async Task<ClientRequest?> ReadSocks4RequestAsync(NetworkStream s, CancellationToken ct)
    {
        var hdr = new byte[7]; // CMD, PORT(2), IP(4)
        if (!await ReadExactAsync(s, hdr, ct)) return null;
        if (await ReadNullTerminatedAsync(s, ct) == null) return null; // user id

        int port = (hdr[1] << 8) | hdr[2];
        string host;
        bool isDomain = false;
        bool socks4a = hdr[3] == 0 && hdr[4] == 0 && hdr[5] == 0 && hdr[6] != 0;
        if (socks4a)
        {
            var domain = await ReadNullTerminatedAsync(s, ct);
            if (string.IsNullOrWhiteSpace(domain)) return null;
            host = domain.Trim().TrimEnd('.');
            if (IPAddress.TryParse(host, out var literal)) host = NetUtil.Unmap(literal).ToString();
            else isDomain = true;
        }
        else
        {
            host = new IPAddress(hdr.AsSpan(3, 4)).ToString();
        }

        if (hdr[0] != 0x01 || port == 0)
        {
            await s.WriteAsync(Socks4Reply(false), ct);
            return null;
        }

        return new ClientRequest { Kind = ProxyKind.Socks4, Host = host, Port = port, IsDomain = isDomain };
    }

    private static async Task<string?> ReadNullTerminatedAsync(NetworkStream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var b = new byte[1];
        while (sb.Length <= 255)
        {
            if (!await ReadExactAsync(s, b, ct)) return null;
            if (b[0] == 0) return sb.ToString();
            sb.Append((char)b[0]);
        }
        return null;
    }

    private static async Task<ClientRequest?> ReadHttpProxyRequestAsync(NetworkStream s, byte firstByte, CancellationToken ct)
    {
        var buf = new byte[MaxHttpHeaderBytes];
        buf[0] = firstByte;
        int len = 1;
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            if (len >= buf.Length)
            {
                await WriteHttpErrorAsync(s, 431, "Request Header Fields Too Large", ct);
                return null;
            }
            int n = await s.ReadAsync(buf.AsMemory(len), ct);
            if (n <= 0) return null;
            int searchFrom = Math.Max(0, len - 3);
            len += n;
            int idx = buf.AsSpan(searchFrom, len - searchFrom).IndexOf("\r\n\r\n"u8);
            if (idx >= 0) headerEnd = searchFrom + idx + 4;
        }

        var head = Encoding.Latin1.GetString(buf, 0, headerEnd);
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHttpErrorAsync(s, 400, "Bad Request", ct);
            return null;
        }

        string method = parts[0], target = parts[1], version = parts[2];
        byte[]? leftover = len > headerEnd ? buf.AsSpan(headerEnd, len - headerEnd).ToArray() : null;

        if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var authority = ParseAuthority(target, 443);
            if (authority == null)
            {
                await WriteHttpErrorAsync(s, 400, "Bad Request", ct);
                return null;
            }
            return MakeHttpRequest(ProxyKind.HttpConnect, authority.Value.Host, authority.Value.Port, leftover);
        }

        int schemeEnd = target.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0 || !target[..schemeEnd].Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHttpErrorAsync(s, 400, "Bad Request", ct);
            return null;
        }

        var rest = target[(schemeEnd + 3)..];
        int pathStart = rest.IndexOfAny(['/', '?', '#']);
        var authorityText = pathStart < 0 ? rest : rest[..pathStart];
        var path = pathStart < 0 ? "/" : rest[pathStart..];
        if (path.StartsWith('?')) path = "/" + path;
        int hashIdx = path.IndexOf('#');
        if (hashIdx >= 0) path = path[..hashIdx];
        int at = authorityText.LastIndexOf('@');
        if (at >= 0) authorityText = authorityText[(at + 1)..];

        var dest = ParseAuthority(authorityText, 80);
        if (dest == null)
        {
            await WriteHttpErrorAsync(s, 400, "Bad Request", ct);
            return null;
        }

        bool isUpgrade = lines.Any(l => l.StartsWith("Upgrade:", StringComparison.OrdinalIgnoreCase));
        var sb = new StringBuilder(head.Length + 32);
        sb.Append(method).Append(' ').Append(path).Append(' ').Append(version).Append("\r\n");
        bool hasHost = false;
        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            var name = colon > 0 ? line[..colon].Trim() : line;
            if (name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!isUpgrade && name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) hasHost = true;
            sb.Append(line).Append("\r\n");
        }
        if (!hasHost) sb.Append("Host: ").Append(authorityText).Append("\r\n");
        // One request per upstream connection keeps the plain-HTTP path simple and correct
        if (!isUpgrade) sb.Append("Connection: close\r\n");
        sb.Append("\r\n");

        var newHead = Encoding.Latin1.GetBytes(sb.ToString());
        var payload = leftover == null ? newHead : [.. newHead, .. leftover];
        return MakeHttpRequest(ProxyKind.HttpForward, dest.Value.Host, dest.Value.Port, payload);
    }

    private static ClientRequest MakeHttpRequest(ProxyKind kind, string host, int port, byte[]? payload)
    {
        bool isIp = IPAddress.TryParse(host, out var ip);
        return new ClientRequest
        {
            Kind = kind,
            Host = isIp ? NetUtil.Unmap(ip!).ToString() : host.TrimEnd('.'),
            Port = port,
            IsDomain = !isIp,
            InitialPayload = payload is { Length: > 0 } ? payload : null
        };
    }

    private static (string Host, int Port)? ParseAuthority(string authority, int defaultPort)
    {
        authority = authority.Trim();
        if (authority.Length == 0) return null;
        string host;
        string? portText = null;

        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close < 0) return null;
            host = authority[1..close];
            var after = authority[(close + 1)..];
            if (after.StartsWith(':')) portText = after[1..];
            else if (after.Length > 0) return null;
        }
        else
        {
            int first = authority.IndexOf(':');
            int last = authority.LastIndexOf(':');
            if (first >= 0 && first == last)
            {
                host = authority[..first];
                portText = authority[(first + 1)..];
            }
            else
            {
                host = authority; // bare host or bare IPv6 literal
            }
        }

        int port = defaultPort;
        if (!string.IsNullOrEmpty(portText) && (!int.TryParse(portText, out port) || port is < 1 or > 65535)) return null;
        if (string.IsNullOrWhiteSpace(host)) return null;
        return (host, port);
    }

    #endregion

    #region Replies

    private static byte[] Socks5Reply(byte code) => [0x05, code, 0x00, 0x01, 0, 0, 0, 0, 0, 0];

    private static byte[] Socks4Reply(bool ok) => [0x00, (byte)(ok ? 0x5A : 0x5B), 0, 0, 0, 0, 0, 0];

    private static Task WriteHttpErrorAsync(NetworkStream s, int code, string reason, CancellationToken ct)
    {
        var body = $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\nProxy-Agent: ByeDPI-Ultra\r\n\r\n";
        return s.WriteAsync(Encoding.ASCII.GetBytes(body), ct).AsTask();
    }

    private static async Task SendReplyAsync(NetworkStream s, ProxyKind kind, byte socksError, CancellationToken ct)
    {
        bool ok = socksError == 0;
        switch (kind)
        {
            case ProxyKind.Socks5:
                await s.WriteAsync(Socks5Reply(socksError), ct);
                break;
            case ProxyKind.Socks4:
                await s.WriteAsync(Socks4Reply(ok), ct);
                break;
            case ProxyKind.HttpConnect:
                if (ok)
                    await s.WriteAsync("HTTP/1.1 200 Connection established\r\nProxy-Agent: ByeDPI-Ultra\r\n\r\n"u8.ToArray(), ct);
                else
                    await WriteHttpErrorAsync(s, socksError == 0x04 ? 504 : 502, socksError == 0x04 ? "Gateway Timeout" : "Bad Gateway", ct);
                break;
            case ProxyKind.HttpForward:
                if (!ok) await WriteHttpErrorAsync(s, socksError == 0x04 ? 504 : 502, socksError == 0x04 ? "Gateway Timeout" : "Bad Gateway", ct);
                break;
        }
    }

    private static byte MapError(Exception ex) => ex switch
    {
        SocksReplyException sre => sre.Code == 0 ? (byte)0x01 : sre.Code,
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => 0x05,
        SocketException { SocketErrorCode: SocketError.NetworkUnreachable } => 0x03,
        SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData } => 0x04,
        SocketException { SocketErrorCode: SocketError.TimedOut } => 0x04,
        OperationCanceledException => 0x04,
        _ => 0x01
    };

    #endregion

    #region TCP

    private (string DisplayHost, SiteBypassAction Action) DecideRoute(string targetHost, bool isDomain, string? sniHost)
    {
        if (NetUtil.IsLocalOrPrivate(targetHost))
        {
            var local = isDomain ? targetHost : (_tracker.ResolveHostFromIp(targetHost) ?? targetHost);
            return (local, SiteBypassAction.DirectExclude);
        }

        if (sniHost != null && !isDomain && !IPAddress.TryParse(sniHost, out _))
        {
            _tracker.LearnIpHostMapping(targetHost, sniHost);
        }

        var display = sniHost ?? (isDomain ? targetHost : (_tracker.ResolveHostFromIp(targetHost) ?? targetHost));
        SiteBypassAction action;
        try
        {
            action = RuleResolver?.Invoke(display) ?? SiteBypassAction.AutoBypass;
        }
        catch
        {
            action = SiteBypassAction.AutoBypass;
        }
        return (display, action);
    }

    private static string DetectProtocol(int port, ReadOnlySpan<byte> firstData)
    {
        if (firstData.Length >= 3 && firstData[0] == 0x16 && firstData[1] == 0x03) return "TLS";
        if (TlsSniParser.LooksLikeHttpRequest(firstData)) return "HTTP";
        return port switch { 443 => "TLS", 80 => "HTTP", _ => "TCP" };
    }

    private async Task HandleTcpAsync(Socket clientSock, NetworkStream clientStream, ClientRequest req, CancellationToken ct)
    {
        bool privateTarget = NetUtil.IsLocalOrPrivate(req.Host);
        // For IP targets the real site name is only known after the client sends its first bytes,
        // so confirm the tunnel first and pick the route once the TLS SNI / HTTP Host has been seen.
        bool lateBind = !req.IsDomain && !privateTarget && req.Kind != ProxyKind.HttpForward;

        var c2sBuf = new byte[BufferSize];
        int firstLen = 0;
        Task<int>? pendingRead = null;
        string? sniHost = null;

        if (lateBind)
        {
            await SendReplyAsync(clientStream, req.Kind, 0, ct);
            int waitMs = req.Port is 443 or 80 ? 1500 : 400;
            var readTask = clientStream.ReadAsync(c2sBuf.AsMemory(), ct).AsTask();
            var winner = await Task.WhenAny(readTask, Task.Delay(waitMs, ct));
            if (winner == readTask)
            {
                firstLen = await readTask;
                if (firstLen <= 0) return;
                sniHost = TlsSniParser.TryExtractHost(c2sBuf.AsSpan(0, firstLen));
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                pendingRead = readTask; // server-speaks-first protocol; hand the read to the pump
            }
        }
        else if (req.InitialPayload != null)
        {
            sniHost = TlsSniParser.TryExtractHost(req.InitialPayload);
        }

        var (displayHost, action) = DecideRoute(req.Host, req.IsDomain, sniHost);
        bool useBoost = action == SiteBypassAction.ForceAggressive && HasBoostWorker;
        string trick = action == SiteBypassAction.DirectExclude
            ? "Direct (Bypassed DPI)"
            : useBoost ? BoostStrategyLabel : MainStrategyLabel;
        string proto = firstLen > 0
            ? DetectProtocol(req.Port, c2sBuf.AsSpan(0, firstLen))
            : DetectProtocol(req.Port, req.InitialPayload);
        string endpoint = FormatEndpoint(req.Host, req.Port);

        var sw = Stopwatch.StartNew();
        Socket upstream;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(UpstreamConnectTimeout);
            upstream = action == SiteBypassAction.DirectExclude
                ? await ConnectDirectAsync(req.Host, req.Port, connectCts.Token)
                : await ConnectViaCiadpiAsync(useBoost ? BoostCiadpiPort : MainCiadpiPort, req.Host, req.IsDomain, req.Port, connectCts.Token);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (!lateBind)
            {
                try { await SendReplyAsync(clientStream, req.Kind, MapError(ex), ct); } catch { }
            }
            var failedKey = _tracker.BeginConnection(displayHost, endpoint, proto, trick, action);
            _tracker.EndConnection(failedKey, hadError: true);
            LogFailureThrottled($"{displayHost}:{req.Port} via {trick} failed: {DescribeError(ex)}");
            return;
        }
        sw.Stop();

        string siteKey = _tracker.BeginConnection(displayHost, endpoint, proto, trick, action, Math.Max(1, sw.ElapsedMilliseconds));
        AttributeProcessAsync(clientSock, siteKey);

        bool hadError = false;
        try
        {
            using var upStream = new NetworkStream(upstream, ownsSocket: true);
            if (!lateBind) await SendReplyAsync(clientStream, req.Kind, 0, ct);

            if (req.InitialPayload != null)
            {
                await upStream.WriteAsync(req.InitialPayload, ct);
                _tracker.AddBytes(siteKey, req.InitialPayload.Length, 0);
            }
            if (firstLen > 0)
            {
                await upStream.WriteAsync(c2sBuf.AsMemory(0, firstLen), ct);
                _tracker.AddBytes(siteKey, firstLen, 0);
            }

            using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var c2s = PumpAsync(clientStream, upStream, c2sBuf, pendingRead, siteKey, true, relayCts.Token);
            var s2c = PumpAsync(upStream, clientStream, new byte[BufferSize], null, siteKey, false, relayCts.Token);

            var firstDone = await Task.WhenAny(c2s, s2c);
            var (result, _) = await firstDone;
            if (firstDone == c2s && result == PumpResult.Eof)
            {
                // Client finished sending: half-close upstream and let the response drain
                try { upstream.Shutdown(SocketShutdown.Send); } catch { }
                var (s2cResult, received) = await s2c;
                hadError = s2cResult == PumpResult.Error && received == 0;
            }
            else if (firstDone == s2c && result == PumpResult.Eof)
            {
                try { clientSock.Shutdown(SocketShutdown.Send); } catch { }
            }
            else if (result == PumpResult.Error)
            {
                hadError = firstDone == s2c && firstDone.Result.Item2 == 0;
            }

            relayCts.Cancel();
            try { await Task.WhenAll(c2s, s2c); } catch { }
        }
        catch
        {
            hadError = true;
        }
        finally
        {
            _tracker.EndConnection(siteKey, hadError);
        }
    }

    private async Task<(PumpResult, long)> PumpAsync(
        NetworkStream src,
        NetworkStream dst,
        byte[] buf,
        Task<int>? pendingRead,
        string siteKey,
        bool clientToServer,
        CancellationToken ct)
    {
        long total = 0;
        try
        {
            while (true)
            {
                int n;
                if (pendingRead != null)
                {
                    n = await pendingRead.WaitAsync(ct);
                    pendingRead = null;
                }
                else
                {
                    n = await src.ReadAsync(buf.AsMemory(), ct);
                }
                if (n <= 0) return (PumpResult.Eof, total);

                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                total += n;
                if (clientToServer) _tracker.AddBytes(siteKey, n, 0);
                else _tracker.AddBytes(siteKey, 0, n);
            }
        }
        catch (OperationCanceledException)
        {
            return (PumpResult.Cancelled, total);
        }
        catch
        {
            return (ct.IsCancellationRequested ? PumpResult.Cancelled : PumpResult.Error, total);
        }
    }

    private void AttributeProcessAsync(Socket clientSock, string siteKey)
    {
        if (!AttributeProcesses) return;
        try
        {
            if (clientSock.RemoteEndPoint is not IPEndPoint rep) return;
            var addr = NetUtil.Unmap(rep.Address);
            if (addr.AddressFamily != AddressFamily.InterNetwork) return;
            int clientPort = rep.Port;
            int proxyPort = ListenPort;
            _ = Task.Run(() =>
            {
                try
                {
                    var name = _tracker.LookupClientProcessName(clientPort, proxyPort);
                    if (name != null) _tracker.SetProcessName(siteKey, name);
                }
                catch
                {
                    // Attribution is best effort
                }
            });
        }
        catch
        {
            // Socket already closed
        }
    }

    private async Task<Socket> ConnectDirectAsync(string host, int port, CancellationToken ct)
    {
        IPAddress[] candidates = IPAddress.TryParse(host, out var literal)
            ? [NetUtil.Unmap(literal)]
            : await Dns.GetHostAddressesAsync(host, ct);

        IPAddress? bindIp = null;
        var physical = PhysicalBindIp;
        if (physical != null && IPAddress.TryParse(physical, out var parsedBind)) bindIp = parsedBind;
        int ifIndex = _physicalIfIndex;

        var ordered = candidates
            .Select(NetUtil.Unmap)
            .Where(a => bindIp == null || a.AddressFamily == bindIp.AddressFamily || NetUtil.IsLocalOrPrivate(a))
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Take(4)
            .ToList();
        if (ordered.Count == 0) throw new SocketException((int)SocketError.HostNotFound);

        Exception? last = null;
        foreach (var addr in ordered)
        {
            var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (bindIp != null && !IPAddress.IsLoopback(addr)) NetUtil.BindToInterface(socket, bindIp, ifIndex);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(ordered.Count > 1 ? 5 : 10));
                await socket.ConnectAsync(new IPEndPoint(addr, port), attemptCts.Token);
                return socket;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                if (ct.IsCancellationRequested) throw;
                last = ex;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<Socket> ConnectViaCiadpiAsync(int ciadpiPort, string host, bool isDomain, int port, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, ciadpiPort), ct);
            using var s = new NetworkStream(socket, ownsSocket: false);

            await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
            var auth = new byte[2];
            if (!await ReadExactAsync(s, auth, ct) || auth[0] != 0x05 || auth[1] != 0x00)
                throw new SocksReplyException(0x01);

            await s.WriteAsync(BuildSocks5Request(0x01, host, isDomain, port), ct);
            var (rep, _) = await ReadSocks5ReplyAsync(s, ct);
            if (rep != 0x00) throw new SocksReplyException(rep);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static byte[] BuildSocks5Request(byte cmd, string host, bool isDomain, int port)
    {
        byte[] addrPart;
        if (isDomain)
        {
            var d = Encoding.ASCII.GetBytes(host.Length > 255 ? host[..255] : host);
            addrPart = [0x03, (byte)d.Length, .. d];
        }
        else
        {
            var ip = NetUtil.Unmap(IPAddress.Parse(host));
            addrPart = [ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04, .. ip.GetAddressBytes()];
        }
        return [0x05, cmd, 0x00, .. addrPart, (byte)(port >> 8), (byte)(port & 0xFF)];
    }

    /// <summary>Reads a SOCKS5 reply; returns the reply code and the bound endpoint (if it is an IP).</summary>
    private static async Task<(byte Code, IPEndPoint? Bound)> ReadSocks5ReplyAsync(NetworkStream s, CancellationToken ct)
    {
        var hdr = new byte[4];
        if (!await ReadExactAsync(s, hdr, ct) || hdr[0] != 0x05) throw new SocksReplyException(0x01);

        byte[] addr;
        switch (hdr[3])
        {
            case 0x01: addr = new byte[4]; break;
            case 0x04: addr = new byte[16]; break;
            case 0x03:
                var lb = new byte[1];
                if (!await ReadExactAsync(s, lb, ct)) throw new SocksReplyException(0x01);
                addr = new byte[lb[0]];
                break;
            default:
                throw new SocksReplyException(0x01);
        }

        if (addr.Length > 0 && !await ReadExactAsync(s, addr, ct)) throw new SocksReplyException(0x01);
        var portBuf = new byte[2];
        if (!await ReadExactAsync(s, portBuf, ct)) throw new SocksReplyException(0x01);

        IPEndPoint? bound = hdr[3] is 0x01 or 0x04
            ? new IPEndPoint(new IPAddress(addr), (portBuf[0] << 8) | portBuf[1])
            : null;
        return (hdr[1], bound);
    }

    #endregion

    #region UDP ASSOCIATE

    private sealed class UdpFlow(string siteKey)
    {
        public string SiteKey { get; } = siteKey;
    }

    private async Task HandleUdpAssociateAsync(Socket ctrlSock, NetworkStream ctrl, CancellationToken ct)
    {
        var localEp = (IPEndPoint)ctrlSock.LocalEndPoint!;
        var clientAddr = NetUtil.Unmap(((IPEndPoint)ctrlSock.RemoteEndPoint!).Address);
        var relayAddr = NetUtil.Unmap(localEp.Address);

        using var relay = new Socket(relayAddr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        relay.Bind(new IPEndPoint(relayAddr, 0));
        var relayEp = (IPEndPoint)relay.LocalEndPoint!;

        Socket? ciaCtrl = null;
        Socket? ciaUdp = null;
        if (!_ciadpiUdpUnsupported)
        {
            try
            {
                using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                openCts.CancelAfter(TimeSpan.FromSeconds(5));
                (ciaCtrl, ciaUdp) = await OpenCiadpiUdpAsync(openCts.Token);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                _ciadpiUdpUnsupported = true;
                Log($"ciadpi UDP relay unavailable ({DescribeError(ex)}); UDP/QUIC will be relayed directly.");
            }
        }

        var flows = new Dictionary<string, UdpFlow>(StringComparer.OrdinalIgnoreCase);
        var directReplyMap = new Dictionary<IPEndPoint, UdpFlow>();
        var dnsCache = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        var flowLock = new object();
        Socket? direct4 = null, direct6 = null;
        IPEndPoint? clientUdpEp = null;
        long lastActivity = Environment.TickCount64;

        using var assocCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = assocCts.Token;
        var background = new List<Task>();

        try
        {
            byte[] reply = relayEp.AddressFamily == AddressFamily.InterNetwork
                ? [0x05, 0x00, 0x00, 0x01, .. relayEp.Address.GetAddressBytes(), (byte)(relayEp.Port >> 8), (byte)(relayEp.Port & 0xFF)]
                : [0x05, 0x00, 0x00, 0x04, .. relayEp.Address.GetAddressBytes(), (byte)(relayEp.Port >> 8), (byte)(relayEp.Port & 0xFF)];
            await ctrl.WriteAsync(reply, ct);

            // The association lives as long as the TCP control connection (RFC 1928)
            background.Add(WatchControlAsync(ctrl, assocCts));
            if (ciaCtrl != null) background.Add(WatchControlSocketAsync(ciaCtrl, assocCts));
            background.Add(IdleWatchdogAsync(() => Interlocked.Read(ref lastActivity), assocCts));

            UdpFlow GetFlow(string host, bool isDomain, int port, bool direct)
            {
                lock (flowLock)
                {
                    var flowKey = FormatEndpoint(host, port);
                    if (flows.TryGetValue(flowKey, out var existing)) return existing;
                    var display = isDomain ? host : (_tracker.ResolveHostFromIp(host) ?? host);
                    var proto = port switch { 443 => "QUIC", 53 => "DNS", _ => "UDP" };
                    var trick = direct ? "Direct (Bypassed DPI)" : MainStrategyLabel;
                    var action = direct ? SiteBypassAction.DirectExclude : SiteBypassAction.AutoBypass;
                    var flow = new UdpFlow(_tracker.BeginConnection(display, flowKey, proto, trick, action));
                    flows[flowKey] = flow;
                    return flow;
                }
            }

            Socket GetDirectSocket(AddressFamily family)
            {
                lock (flowLock)
                {
                    ref Socket? slot = ref family == AddressFamily.InterNetwork ? ref direct4 : ref direct6;
                    if (slot != null) return slot;
                    var sock = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
                    var physical = PhysicalBindIp;
                    if (physical != null && IPAddress.TryParse(physical, out var bindIp) && bindIp.AddressFamily == family)
                        NetUtil.BindToInterface(sock, bindIp, _physicalIfIndex);
                    else
                        sock.Bind(new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0));
                    slot = sock;
                    background.Add(DirectReceiveLoopAsync(sock));
                    return sock;
                }
            }

            async Task DirectReceiveLoopAsync(Socket sock)
            {
                var buf = new byte[65535];
                EndPoint any = new IPEndPoint(sock.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
                while (!token.IsCancellationRequested)
                {
                    SocketReceiveFromResult r;
                    try { r = await sock.ReceiveFromAsync(buf, SocketFlags.None, any, token); }
                    catch (OperationCanceledException) { break; }
                    catch (SocketException) { continue; } // ICMP port unreachable surfaces as ConnectionReset
                    catch { break; }

                    var target = clientUdpEp;
                    if (target == null) continue;
                    var src = (IPEndPoint)r.RemoteEndPoint;
                    var srcIp = NetUtil.Unmap(src.Address);
                    byte[] header = srcIp.AddressFamily == AddressFamily.InterNetwork
                        ? [0, 0, 0, 0x01, .. srcIp.GetAddressBytes(), (byte)(src.Port >> 8), (byte)(src.Port & 0xFF)]
                        : [0, 0, 0, 0x04, .. srcIp.GetAddressBytes(), (byte)(src.Port >> 8), (byte)(src.Port & 0xFF)];
                    var packet = new byte[header.Length + r.ReceivedBytes];
                    header.CopyTo(packet, 0);
                    Buffer.BlockCopy(buf, 0, packet, header.Length, r.ReceivedBytes);
                    try { await relay.SendToAsync(packet, SocketFlags.None, target, token); } catch { }

                    Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                    UdpFlow? flow;
                    lock (flowLock) directReplyMap.TryGetValue(new IPEndPoint(srcIp, src.Port), out flow);
                    if (flow != null) _tracker.AddBytes(flow.SiteKey, 0, r.ReceivedBytes);
                }
            }

            if (ciaUdp != null)
            {
                var cia = ciaUdp;
                background.Add(Task.Run(async () =>
                {
                    var buf = new byte[65535];
                    while (!token.IsCancellationRequested)
                    {
                        int n;
                        try { n = await cia.ReceiveAsync(buf, SocketFlags.None, token); }
                        catch (OperationCanceledException) { break; }
                        catch (SocketException) { continue; }
                        catch { break; }

                        var target = clientUdpEp;
                        if (target == null || n < 4) continue;
                        try { await relay.SendToAsync(buf.AsMemory(0, n), SocketFlags.None, target, token); } catch { }

                        Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                        var parsed = ParseUdpHeader(buf.AsSpan(0, n));
                        if (parsed == null) continue;
                        UdpFlow? flow;
                        lock (flowLock) flows.TryGetValue(FormatEndpoint(parsed.Value.Host, parsed.Value.Port), out flow);
                        if (flow != null) _tracker.AddBytes(flow.SiteKey, 0, n - parsed.Value.HeaderLength);
                    }
                }, CancellationToken.None));
            }

            // Client -> destination loop
            var inBuf = new byte[65535];
            EndPoint anyEp = new IPEndPoint(relayAddr.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
            while (!token.IsCancellationRequested)
            {
                SocketReceiveFromResult r;
                try { r = await relay.ReceiveFromAsync(inBuf, SocketFlags.None, anyEp, token); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { continue; }

                var from = (IPEndPoint)r.RemoteEndPoint;
                if (!NetUtil.Unmap(from.Address).Equals(clientAddr)) continue; // only the associating client
                clientUdpEp = from;
                Interlocked.Exchange(ref lastActivity, Environment.TickCount64);

                var parsed = ParseUdpHeader(inBuf.AsSpan(0, r.ReceivedBytes));
                if (parsed == null) continue; // malformed or fragmented (FRAG != 0): drop
                var (host, isDomain, port, headerLen) = parsed.Value;
                int payloadLen = r.ReceivedBytes - headerLen;

                bool direct = ciaUdp == null || NetUtil.IsLocalOrPrivate(host);
                if (!direct)
                {
                    var display = isDomain ? host : (_tracker.ResolveHostFromIp(host) ?? host);
                    try { direct = RuleResolver?.Invoke(display) == SiteBypassAction.DirectExclude; } catch { }
                }

                var flow = GetFlow(host, isDomain, port, direct);
                _tracker.AddBytes(flow.SiteKey, payloadLen, 0);

                try
                {
                    if (!direct)
                    {
                        await ciaUdp!.SendAsync(inBuf.AsMemory(0, r.ReceivedBytes), SocketFlags.None, token);
                        continue;
                    }

                    IPAddress? destIp;
                    if (isDomain)
                    {
                        lock (flowLock) dnsCache.TryGetValue(host, out destIp);
                        if (destIp == null)
                        {
                            var resolved = await Dns.GetHostAddressesAsync(host, token);
                            destIp = resolved.Select(NetUtil.Unmap).OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault();
                            if (destIp == null) continue;
                            lock (flowLock) dnsCache[host] = destIp;
                        }
                    }
                    else
                    {
                        destIp = IPAddress.Parse(host);
                    }

                    var destEp = new IPEndPoint(destIp, port);
                    lock (flowLock) directReplyMap[destEp] = flow;
                    var sock = GetDirectSocket(destIp.AddressFamily);
                    await sock.SendToAsync(inBuf.AsMemory(headerLen, payloadLen), SocketFlags.None, destEp, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Drop this datagram; UDP is best effort
                }
            }
        }
        finally
        {
            try { assocCts.Cancel(); } catch { }
            try { ciaCtrl?.Dispose(); } catch { }
            try { ciaUdp?.Dispose(); } catch { }
            lock (flowLock)
            {
                try { direct4?.Dispose(); } catch { }
                try { direct6?.Dispose(); } catch { }
                foreach (var flow in flows.Values) _tracker.EndConnection(flow.SiteKey);
                flows.Clear();
            }
            try { await Task.WhenAll(background.ToArray()).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    private async Task<(Socket Ctrl, Socket Udp)> OpenCiadpiUdpAsync(CancellationToken ct)
    {
        var ctrl = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        Socket? udp = null;
        try
        {
            await ctrl.ConnectAsync(new IPEndPoint(IPAddress.Loopback, MainCiadpiPort), ct);
            using var s = new NetworkStream(ctrl, ownsSocket: false);
            await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
            var auth = new byte[2];
            if (!await ReadExactAsync(s, auth, ct) || auth[1] != 0x00) throw new SocksReplyException(0x01);

            await s.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            var (rep, bound) = await ReadSocks5ReplyAsync(s, ct);
            if (rep != 0x00) throw new SocksReplyException(rep);
            if (bound == null || bound.Port == 0) throw new SocksReplyException(0x01);

            var relayAddr = bound.Address.Equals(IPAddress.Any) || bound.Address.Equals(IPAddress.IPv6Any)
                ? IPAddress.Loopback
                : NetUtil.Unmap(bound.Address);
            udp = new Socket(relayAddr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            udp.Bind(new IPEndPoint(relayAddr.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback, 0));
            udp.Connect(new IPEndPoint(relayAddr, bound.Port));
            return (ctrl, udp);
        }
        catch
        {
            udp?.Dispose();
            ctrl.Dispose();
            throw;
        }
    }

    private static (string Host, bool IsDomain, int Port, int HeaderLength)? ParseUdpHeader(ReadOnlySpan<byte> p)
    {
        if (p.Length < 4 || p[2] != 0) return null;
        int pos = 4;
        string host;
        bool isDomain = false;
        switch (p[3])
        {
            case 0x01:
                if (p.Length < pos + 4 + 2) return null;
                host = new IPAddress(p.Slice(pos, 4)).ToString();
                pos += 4;
                break;
            case 0x04:
                if (p.Length < pos + 16 + 2) return null;
                host = NetUtil.Unmap(new IPAddress(p.Slice(pos, 16))).ToString();
                pos += 16;
                break;
            case 0x03:
                if (p.Length < pos + 1) return null;
                int len = p[pos++];
                if (len == 0 || p.Length < pos + len + 2) return null;
                host = Encoding.ASCII.GetString(p.Slice(pos, len)).TrimEnd('.');
                pos += len;
                if (IPAddress.TryParse(host, out var literal)) host = NetUtil.Unmap(literal).ToString();
                else isDomain = true;
                break;
            default:
                return null;
        }
        int port = BinaryPrimitives.ReadUInt16BigEndian(p.Slice(pos, 2));
        pos += 2;
        return (host, isDomain, port, pos);
    }

    private static async Task WatchControlAsync(NetworkStream ctrl, CancellationTokenSource assocCts)
    {
        var tmp = new byte[256];
        try
        {
            while (await ctrl.ReadAsync(tmp, assocCts.Token) > 0) { }
        }
        catch { }
        try { assocCts.Cancel(); } catch { }
    }

    private static async Task WatchControlSocketAsync(Socket sock, CancellationTokenSource assocCts)
    {
        var tmp = new byte[64];
        try
        {
            while (await sock.ReceiveAsync(tmp, SocketFlags.None, assocCts.Token) > 0) { }
        }
        catch { }
        try { assocCts.Cancel(); } catch { }
    }

    private static async Task IdleWatchdogAsync(Func<long> lastActivity, CancellationTokenSource assocCts)
    {
        try
        {
            while (!assocCts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), assocCts.Token);
                if (Environment.TickCount64 - lastActivity() > UdpIdleTimeout.TotalMilliseconds)
                {
                    assocCts.Cancel();
                }
            }
        }
        catch { }
    }

    #endregion

    #region Helpers

    private static string FormatEndpoint(string host, int port) =>
        host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    private static string DescribeError(Exception ex) => ex switch
    {
        SocketException se => se.SocketErrorCode.ToString(),
        OperationCanceledException => "timed out",
        SocksReplyException sre => sre.Message,
        _ => ex.Message
    };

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

    #endregion
}
