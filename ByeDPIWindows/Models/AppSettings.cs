using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ByeDPIWindows.Services;

namespace ByeDPIWindows.Models;

public enum RoutingMode
{
    SystemProxy,
    TunVpn,
    ZapretKernel
}

public class AppSettings
{
    public string ListenIp { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; } = 1080;
    public RoutingMode RoutingMode { get; set; } = RoutingMode.SystemProxy;

    public string FakeSni { get; set; } = "www.google.com";
    public string SelectedPresetName { get; set; } = "Universal Master Auto-Chain (Best All-Round)";
    public string ActiveArgs { get; set; } = string.Empty;
    public string BoostArgs { get; set; } = string.Empty;

    public string SelectedZapretPreset { get; set; } = "general.bat";
    public bool ZapretGameFilter { get; set; } = false;
    public string CustomDnsServer { get; set; } = "1.1.1.1";

    public bool AutoConnectOnLaunch { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;

    public List<string> ExcludedDomains { get; set; } =
    [
        "localhost",
        "127.0.0.1",
        "steampowered.com",
        "steamcommunity.com"
    ];

    public List<string> BoostedDomains { get; set; } = [];

    public List<string> TestDomains { get; set; } =
    [
        "https://www.youtube.com",
        "https://discord.com",
        "https://x.com",
        "https://www.instagram.com",
        "https://cloudflare-ech.com"
    ];


    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ByeDPIWindows");

    private static string SettingsPath => Path.Combine(DataDir, "settings.json");

    private static readonly object SaveLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static AppSettings Load()
    {
        AppSettings? loaded = null;
        foreach (var path in new[] { SettingsPath, SettingsPath + ".bak" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
                if (loaded != null) break;
            }
            catch
            {
                // Corrupt file: try the backup, then fall back to defaults
            }
        }

        var settings = loaded ?? new AppSettings();
        settings.Normalize();
        return settings;
    }

    /// <summary>Repairs values that may be missing or invalid in hand-edited or older settings files.</summary>
    public void Normalize()
    {
        ExcludedDomains = CleanList(ExcludedDomains);
        BoostedDomains = CleanList(BoostedDomains);
        TestDomains = CleanList(TestDomains);

        if (string.IsNullOrWhiteSpace(ListenIp) || !System.Net.IPAddress.TryParse(ListenIp.Trim(), out _))
            ListenIp = "127.0.0.1";
        ListenIp = ListenIp.Trim();
        if (ListenPort is < 1024 or > 65535) ListenPort = 1080;
        if (!Enum.IsDefined(RoutingMode)) RoutingMode = RoutingMode.SystemProxy;

        FakeSni = string.IsNullOrWhiteSpace(FakeSni) ? "www.google.com" : FakeSni.Trim();
        SelectedPresetName ??= string.Empty;
        CustomDnsServer = string.IsNullOrWhiteSpace(CustomDnsServer) || !System.Net.IPAddress.TryParse(CustomDnsServer.Trim(), out _)
            ? "1.1.1.1"
            : CustomDnsServer.Trim();
        if (string.IsNullOrWhiteSpace(SelectedZapretPreset)) SelectedZapretPreset = "general.bat";

        var defaults = StrategyLibrary.GetByeDpiStrategies(FakeSni);
        if (string.IsNullOrWhiteSpace(ActiveArgs))
            ActiveArgs = defaults[0].Arguments;

        if (string.IsNullOrWhiteSpace(BoostArgs))
            BoostArgs = defaults.FirstOrDefault(p => p.Name.Contains("Aggressive"))?.Arguments ?? defaults[0].Arguments;
    }

    private static List<string> CleanList(List<string>? list) =>
        (list ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public void Save()
    {
        lock (SaveLock)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                WriteAllTextAtomic(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
            }
            catch
            {
                // Ignore write errors (read-only profile, AV lock); settings stay in memory
            }
        }
    }

    /// <summary>Writes via a temp file and atomic replace so a crash or power loss never leaves a truncated file.</summary>
    public static void WriteAllTextAtomic(string path, string contents)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);
        if (File.Exists(path))
        {
            try
            {
                File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                return;
            }
            catch (IOException)
            {
                // Fall through to a plain move (e.g. file systems without replace support)
            }
        }
        File.Move(tmp, path, overwrite: true);
    }
}
