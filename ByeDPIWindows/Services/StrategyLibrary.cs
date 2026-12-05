using System.IO;
using System.Text.RegularExpressions;

namespace ByeDPIWindows.Services;

public class StrategyDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Group { get; set; } = "Recommended";
    public string TricksSummary { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
}

public class ZapretPresetDefinition
{
    public string FileName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public static class StrategyLibrary
{
    public static string ZapretDir => Path.Combine(AppContext.BaseDirectory, "Assets", "zapret");
    public static string GoogleTlsBlob => Path.Combine(ZapretDir, "bin", "tls_clienthello_www_google_com.bin");
    public static string FourPdaTlsBlob => Path.Combine(ZapretDir, "bin", "tls_clienthello_4pda_to.bin");

    public static readonly Dictionary<string, List<string>> TestSitePacks = new()
    {
        ["Popular Mix (Recommended)"] =
        [
            "https://www.youtube.com",
            "https://discord.com",
            "https://x.com",
            "https://www.instagram.com",
            "https://cloudflare-ech.com"
        ],
        ["YouTube & Googlevideo"] =
        [
            "https://www.youtube.com",
            "https://youtu.be",
            "https://i.ytimg.com",
            "https://youtubei.googleapis.com",
            "https://manifest.googlevideo.com"
        ],
        ["Discord"] =
        [
            "https://discord.com",
            "https://discord.gg",
            "https://cdn.discordapp.com",
            "https://discord.media",
            "https://gateway.discord.gg"
        ],
        ["Social Media (X / IG / FB)"] =
        [
            "https://x.com",
            "https://twitter.com",
            "https://www.instagram.com",
            "https://www.facebook.com",
            "https://proton.me"
        ],
        ["Telegram"] =
        [
            "https://telegram.org",
            "https://web.telegram.org",
            "https://t.me",
            "https://telegra.ph"
        ],
        ["Cloudflare & ECH"] =
        [
            "https://www.cloudflare.com",
            "https://cloudflare-ech.com",
            "https://1.1.1.1"
        ]
    };

    public static List<StrategyDefinition> GetByeDpiStrategies(string fakeSni = "www.google.com")
    {
        var sni = string.IsNullOrWhiteSpace(fakeSni) ? "www.google.com" : fakeSni.Trim();
        var googleBlobArg = File.Exists(GoogleTlsBlob) ? $"-l \"{GoogleTlsBlob}\"" : $"-n {sni}";
        var pdaBlobArg = File.Exists(FourPdaTlsBlob) ? $"-l \"{FourPdaTlsBlob}\"" : $"-n {sni}";

        var list = new List<StrategyDefinition>
        {
            new()
            {
                Name = "Universal Master Auto-Chain (Best All-Round)",
                Group = "Recommended",
                TricksSummary = "Auto-Fallback • Split SNI • Disorder • Fake Google TLS • OOB • UDP",
                Description = "Chains 4 proven Windows techniques with -L3 self-learning cache: starts light (Split+TLSRec), falls back to Split+Disorder, then Fake Google TLS Blob, then OOB+HTTP mix.",
                Arguments = $"-At,r,s -L3 -u3600 -T3 -s1+s -r1+s -At,r,s -s1+s -d3+s -r1+s -At,r,s -d1 -f-1 {googleBlobArg} -Qr -t6 -r1+s -At,r,s -o1+s -q1+s -Mh,d,r -a1"
            },
            new()
            {
                Name = "YouTube & Googlevideo Turbo",
                Group = "Recommended",
                TricksSummary = "OOB 25+s • Windows Split+Disorder • Fake SNI • TLSRec",
                Description = "Tuned from hufrea/byedpi discussions for YouTube & Googlevideo throttling: OOB at SNI+25, Split+Disorder, and Fake TLS fallback.",
                Arguments = $"-At,r,s -L3 -T3 -o1 -o25+s -r1+s -At,r,s -s1+s -d3+s -r1+s -At,r,s -d1 -f-1 -n {sni} -Qr -t5 -r1+s -a1"
            },
            new()
            {
                Name = "Discord & Cloudflare ECH",
                Group = "Recommended",
                TricksSummary = "Split+Disorder • Fake SNI • OOB • TLSRec End",
                Description = "Designed for Discord gateways, CDN, and Cloudflare ECH endpoints.",
                Arguments = $"-At,r,s -L3 -T3 -s1+s -d2+s -r1+s -At,r,s -f-1 -n {sni} -Qr -t6 -o1+s -At,r,s -q1+s -r-5+se -a2"
            },
            new()
            {
                Name = "Fake Google TLS Blob + Disorder",
                Group = "Fake TLS",
                TricksSummary = "Real Google ClientHello Blob • Disorder • TTL 6 • TLSRec",
                Description = "Injects an authentic Google TLS ClientHello binary payload paired with Windows disorder retransmission protection.",
                Arguments = $"-d1 -f-1 {googleBlobArg} -Qr -t6 -r1+s -At,r,s -s1+s -d3+s -a1"
            },
            new()
            {
                Name = "Fake 4PDA TLS Blob + Multi-Split",
                Group = "Fake TLS",
                TricksSummary = "4PDA ClientHello Blob • Multi-Split • Fake TTL 5",
                Description = "Uses Zapret's famous 4PDA TLS ClientHello blob combined with multi-position SNI splitting.",
                Arguments = $"-d1 -f-1 {pdaBlobArg} -Qr -t5 -s1+s -d3+s -r1+s -a1"
            },
            new()
            {
                Name = "Fake SNI Randomizer (*.google.com)",
                Group = "Fake TLS",
                TricksSummary = "Wildcard Fake SNI • Random TLS Mod • Disorder",
                Description = "Generates randomized fake SNI hostnames per connection so DPI cannot fingerprint a static fake host.",
                Arguments = "-d1 -f-1 -n *.google.com -Qr -t6 -r1+s -a1 -At,r,s -s1+s -d3+s"
            },
            new()
            {
                Name = "Windows Split + Disorder (Zero Fake)",
                Group = "Split & Disorder",
                TricksSummary = "Split+SNI • Disorder+SNI • TLSRec (No Fake Packets)",
                Description = "Clean TCP segmentation tuned for Windows ACK behavior without injecting fake TTL packets.",
                Arguments = "-s1+s -d3+s -r1+s -At,r,s -s1 -d2 -r1+s -a1"
            },
            new()
            {
                Name = "OOB + DisOOB + HTTP Header Mix",
                Group = "OOB & HTTP",
                TricksSummary = "TCP Urgent OOB • DisOOB • Host Case Mix • Remove Space",
                Description = "Sends out-of-band urgent bytes inside SNI and mixes HTTP Host casing (hOsT: / Host:name).",
                Arguments = "-o1+s -q1+s -Mh,d,r -r1+s -At,r,s -o1 -r-5+se -a1"
            },
            new()
            {
                Name = "Aggressive Multi-Chain (Strict ISP / TSPU)",
                Group = "Recommended",
                TricksSummary = "4-Stage Multi-Chain • Mid-SNI Split • Fake Offset • HTTP Mix",
                Description = "Adapted from ByeByeDPI's top-ranked multi-stage chain for aggressive national/ISP DPI boxes.",
                Arguments = "-At,r,s -L3 -T3 -s3:5:2+sm -f-200 -Qr -a1 -At,r,s -d1 -s4+sm -s8+sm -d10:3:4+sm -a1 -At,r,s -o2 -f-30 -At,r,s -Mh,d,r -r6+s -s2:7:2+sm -s16:6:3+sm -f-250 -a1"
            },
            new()
            {
                Name = "Minimal Light Bypass",
                Group = "Split & Disorder",
                TricksSummary = "Split 1 • TLSRec 1+s",
                Description = "Lowest overhead strategy for mild SNI inspection.",
                Arguments = "-s1 -r1+s"
            }
        };

        // Community strategies imported from romanvht/ByeByeDPI, sanitized for Windows ciadpi.exe
        string[] communityRaw =
        [
            "-d1 -d3:5:3+s -r1+s -a1",
            "-q2 -s4 -s3+s -r3+s -s5+s -s6+s -s7+s -s9+s -Mh,d,r -a1 -At,r,s -s2+s -r2+s -d4+s -d5+s -s6+s -s7+s -d8+s -a1",
            "-o1 -a1 -At,r,s -s1 -s5+s -s10+s -s15+s -s20+s -r1+s -a1 -At,r,s -s1 -s5+s -s10+s -s15+s -s20+s -a1",
            "-n {sni} -Qr -s1+sm -f-204 -a1 -At,r,s -d1 -s3+s -s5+s -a1 -At,r,s -o2 -f-43 -a1 -At,r,s -r6 -Mh -s1+s -s3+sm -a1",
            "-n {sni} -Qr -f-205 -a1 -At,r,s -s1:3:2+sm -a1 -At,r,s -s5:8:2+sm -a1 -At,r,s -d3 -q7 -r6 -Mh -f-43 -a1",
            "-d1+s -s50+s -a1 -At,r,s -f20 -r2+s -a1 -At,r,s -d2 -s1+s -s5+s -s10+s -s15+s -s25+s -s35+s -s50+s -s60+s -a1",
            "-o1 -a1 -At,r,s -f-1 -a1 -At,r,s -d1+sm -a1 -At,r,s -n {sni} -Qr -f1 -d1+sm -s2+sm -a1",
            "-d1 -q2 -a1 -At,r,s -s5 -o1+s -d3+s -s6+s -d9+s -s12+s -d15+s -s20+s -d25+s -s30+s -d35+s -a1",
            "-f1+nm -t6 -a1 -At,r,s -s1+sm -a1 -At,r,s -s5+sm -a1 -At,r,s -d3 -q7 -r6 -Mh -a1",
            "-d1 -s1+s -d3+s -s6+s -s9+s -s12+s -d15+s -s20+s -d25+s -s30+s -d35+s -a1",
            "-o1 -a1 -At,r,s -f-1 -a1 -At,r,s -o1 -a1 -At,r,s -r1+s -f-1 -t6 -a1",
            "-q1 -f2 -q3+h -n {sni} -Qr -r1+s -t15 -a1",
            "-n {sni} -o2 -d2:5:2+h -o50+s -f-4 -r2+s -a1",
            "-f-1 -Qr -a1 -At,r,s -r1+s -d8+s -a1",
            "-r-1+s -s3:7:2+sm -d16:3:1+sm -o20+sm -f300+s -f-1 -Qr -a1",
            "-o1 -r-5+se -a1 -At,r,s -d1 -n {sni} -Qr -f-1 -a1",
            "-n {sni} -Qr -d2 -o3 -f6 -d11 -f9+hm -t7 -a1",
            "-d1 -s1+s -o2+s -r1+s -e1 -m1 -f-1 -t2 -a1",
            "-n {sni} -Qr -f-1 -r1+s -a1",
            "-n {sni} -Qr -d1 -f-1 -a1",
            "-f64+se -n {sni} -t5 -a1",
            "-r8 -o2 -s7 -q4+s -a1",
            "-s5+s -s35+s -m3 -a1",
            "-f-1+sm -t7 -m2 -a1"
        ];

        for (int i = 0; i < communityRaw.Length; i++)
        {
            var sanitized = SanitizeForWindows(communityRaw[i], sni);
            list.Add(new StrategyDefinition
            {
                Name = $"ByeByeDPI Community #{i + 1}",
                Group = "ByeByeDPI Library",
                TricksSummary = DescribeFlags(sanitized),
                Description = "Imported from romanvht/ByeByeDPI preset library and adapted for Windows.",
                Arguments = sanitized
            });
        }

        return list;
    }

    public static string SanitizeForWindows(string rawArgs, string fakeSni)
    {
        var s = rawArgs.Replace("{sni}", string.IsNullOrWhiteSpace(fakeSni) ? "www.google.com" : fakeSni.Trim());
        s = s.Replace("-At,r,s,c", "-At,r,s");
        s = Regex.Replace(s, @"(^|\s)(-S|--md5sig|-Y|--drop-sack)\b", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    public static string DescribeFlags(string args)
    {
        var tokens = (args ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        bool Has(char shortFlag, params string[] longFlags) => tokens.Any(t =>
            (t.Length >= 2 && t[0] == '-' && t[1] == shortFlag) ||
            longFlags.Any(l => t.Equals(l, StringComparison.Ordinal) || t.StartsWith(l + "=", StringComparison.Ordinal)));

        var tags = new List<string>();
        if (Has('A', "--auto")) tags.Add("Auto-Chain");
        if (Has('s', "--split")) tags.Add("Split");
        if (Has('d', "--disorder")) tags.Add("Disorder");
        if (Has('f', "--fake")) tags.Add("Fake");
        if (Has('l', "--fake-data")) tags.Add("TLS Blob");
        if (Has('r', "--tlsrec")) tags.Add("TLSRec");
        if (Has('o', "--oob") || Has('q', "--disoob")) tags.Add("OOB");
        if (Has('M', "--mod-http")) tags.Add("HTTP Mix");
        if (Has('a', "--udp-fake")) tags.Add("UDP Fake");
        if (Has('m', "--tlsminor")) tags.Add("TLS Minor");
        return tags.Count > 0 ? string.Join(" • ", tags) : "Custom";
    }

    public static List<ZapretPresetDefinition> GetZapretPresets()
    {
        var presetsDir = Path.Combine(ZapretDir, "presets");
        var list = new List<ZapretPresetDefinition>();

        if (Directory.Exists(presetsDir))
        {
            foreach (var file in Directory.GetFiles(presetsDir, "*.bat").OrderBy(f => f))
            {
                var name = Path.GetFileName(file);
                var nice = Path.GetFileNameWithoutExtension(file);
                var desc = nice switch
                {
                    "general" => "Balanced multisplit with Google & 4PDA TLS blobs + QUIC fake + Discord Voice UDP.",
                    "general (ALT)" => "Fake + FakedSplit with TCP timestamp fooling + Google TLS blob.",
                    "general (FAKE TLS AUTO)" => "Dynamic randomized TLS ClientHello fake + multidisorder + badseq.",
                    "general (SIMPLE FAKE)" => "Lightweight fake TLS + QUIC + Discord Voice.",
                    "general (EXP)" => "Experimental multi-trick (hostfakesplit + fake multisplit + TS fooling).",
                    _ => $"Flowseal Zapret preset: {nice}"
                };

                list.Add(new ZapretPresetDefinition
                {
                    FileName = name,
                    DisplayName = nice,
                    Description = desc
                });
            }
        }

        // Put recommended presets first
        var priority = new[] { "general.bat", "general (ALT).bat", "general (FAKE TLS AUTO).bat", "general (SIMPLE FAKE).bat", "general (ALT5).bat", "general (EXP).bat" };
        return list
            .OrderBy(p =>
            {
                int idx = Array.IndexOf(priority, p.FileName);
                return idx >= 0 ? idx : 100;
            })
            .ThenBy(p => p.DisplayName)
            .ToList();
    }
}
