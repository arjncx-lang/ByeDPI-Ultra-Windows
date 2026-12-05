using System.Text;

namespace ByeDPIWindows.Services;

public static class TlsSniParser
{
    private static readonly string[] HttpMethods =
        ["GET ", "POST ", "HEAD ", "PUT ", "DELETE ", "OPTIONS ", "PATCH ", "TRACE ", "CONNECT "];

    public static string? TryExtractHost(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return null;

        if (data[0] == 0x16 && data[1] == 0x03)
        {
            return TryExtractTlsSni(data);
        }

        return TryExtractHttpHost(data);
    }

    public static bool LooksLikeHttpRequest(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return false;
        var prefix = Encoding.ASCII.GetString(data[..Math.Min(data.Length, 8)]);
        foreach (var m in HttpMethods)
        {
            if (prefix.StartsWith(m, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string? TryExtractTlsSni(ReadOnlySpan<byte> data)
    {
        try
        {
            if (data.Length < 43) return null;
            int recordLen = (data[3] << 8) | data[4];
            int maxEnd = Math.Min(data.Length, 5 + recordLen);

            int pos = 5;
            if (pos + 4 > maxEnd || data[pos] != 0x01) return null; // ClientHello
            pos += 4;

            pos += 2 + 32; // version + random
            if (pos >= maxEnd) return null;

            int sessionIdLen = data[pos++];
            pos += sessionIdLen;
            if (pos + 2 > maxEnd) return null;

            int cipherLen = (data[pos] << 8) | data[pos + 1];
            pos += 2 + cipherLen;
            if (pos >= maxEnd) return null;

            int compLen = data[pos++];
            pos += compLen;
            if (pos + 2 > maxEnd) return null;

            int extTotalLen = (data[pos] << 8) | data[pos + 1];
            pos += 2;
            int extEnd = Math.Min(maxEnd, pos + extTotalLen);

            while (pos + 4 <= extEnd)
            {
                int extType = (data[pos] << 8) | data[pos + 1];
                int extLen = (data[pos + 2] << 8) | data[pos + 3];
                pos += 4;
                if (pos + extLen > extEnd) break;

                if (extType == 0x0000 && extLen >= 5) // server_name
                {
                    int listLen = (data[pos] << 8) | data[pos + 1];
                    int sniPos = pos + 2;
                    int sniEnd = Math.Min(pos + extLen, sniPos + listLen);
                    while (sniPos + 3 <= sniEnd)
                    {
                        byte nameType = data[sniPos];
                        int nameLen = (data[sniPos + 1] << 8) | data[sniPos + 2];
                        sniPos += 3;
                        if (sniPos + nameLen > sniEnd) break;
                        if (nameType == 0x00 && nameLen > 0)
                        {
                            return Sanitize(Encoding.ASCII.GetString(data.Slice(sniPos, nameLen)));
                        }
                        sniPos += nameLen;
                    }
                }
                pos += extLen;
            }
        }
        catch
        {
            // Ignore malformed ClientHello
        }
        return null;
    }

    private static string? TryExtractHttpHost(ReadOnlySpan<byte> data)
    {
        if (!LooksLikeHttpRequest(data)) return null;
        try
        {
            var text = Encoding.ASCII.GetString(data[..Math.Min(data.Length, 4096)]);
            var lines = text.Split('\n');
            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Length == 0) break;
                if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                {
                    return Sanitize(StripPort(line[5..].Trim()));
                }
            }
        }
        catch
        {
            // Ignore non-HTTP data
        }
        return null;
    }

    /// <summary>Strips ":port" from "host:port" or "[v6]:port"; leaves bare IPv6 literals untouched.</summary>
    public static string StripPort(string hostPort)
    {
        if (hostPort.StartsWith('['))
        {
            int close = hostPort.IndexOf(']');
            return close > 0 ? hostPort[1..close] : hostPort.Trim('[', ']');
        }
        int colon = hostPort.LastIndexOf(':');
        if (colon > 0 && hostPort.IndexOf(':') == colon) return hostPort[..colon];
        return hostPort;
    }

    private static string? Sanitize(string host)
    {
        host = host.Trim().TrimEnd('.');
        if (host.Length == 0 || host.Length > 253) return null;
        foreach (char c in host)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or ':')) return null;
        }
        return host.ToLowerInvariant();
    }
}
