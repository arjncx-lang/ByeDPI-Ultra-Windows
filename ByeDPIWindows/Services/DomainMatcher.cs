namespace ByeDPIWindows.Services;

/// <summary>Suffix-based domain matching: "example.com" matches "example.com" and "*.example.com".</summary>
public static class DomainMatcher
{
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var d = raw.Trim().ToLowerInvariant();

        int scheme = d.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) d = d[(scheme + 3)..];
        int slash = d.IndexOf('/');
        if (slash >= 0) d = d[..slash];
        if (!d.StartsWith('[') && d.Count(c => c == ':') == 1) d = d[..d.IndexOf(':')];

        if (d.StartsWith("*.")) d = d[2..];
        return d.Trim('.');
    }

    public static bool Matches(string host, IReadOnlySet<string> domains)
    {
        if (domains.Count == 0 || string.IsNullOrEmpty(host)) return false;
        var h = host.Trim().TrimEnd('.');
        while (true)
        {
            if (domains.Contains(h)) return true;
            int dot = h.IndexOf('.');
            if (dot < 0) return false;
            h = h[(dot + 1)..];
        }
    }

    public static HashSet<string> BuildSet(IEnumerable<string>? domains)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (domains == null) return set;
        foreach (var d in domains)
        {
            var n = Normalize(d);
            if (n.Length > 0) set.Add(n);
        }
        return set;
    }
}
