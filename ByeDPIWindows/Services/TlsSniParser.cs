using System.Text;

namespace ByeDPIWindows.Services;

public static class TlsSniParser
{
    public static string? TryExtractHost(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return null;

        // TLS Handshake record (0x16)
        if (data[0] == 0x16 && data[1] == 0x03)
        {
            return TryExtractTlsSni(data);
        }

        // Plaintext HTTP request
        return TryExtractHttpHost(data);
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
                            return Encoding.ASCII.GetString(data.Slice(sniPos, nameLen));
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
        try
        {
            int len = Math.Min(data.Length, 2048);
            var text = Encoding.ASCII.GetString(data[..len]);
            var lines = text.Split('\n');
            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd('\r');
                if (line.Length == 0) break;
                if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                {
                    var host = line[5..].Trim();
                    int colon = host.IndexOf(':');
                    if (colon > 0) host = host[..colon];
                    return host;
                }
            }
        }
        catch
        {
            // Ignore non-HTTP data
        }
        return null;
    }
}
