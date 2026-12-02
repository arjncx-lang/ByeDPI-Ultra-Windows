using System.IO;
using System.Text.Json;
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

    private static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ByeDPIWindows");

    private static string SettingsPath => Path.Combine(SettingsDir, "settings.json");

    public static AppSettings Load()
    {
        AppSettings? loaded = null;
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                loaded = JsonSerializer.Deserialize<AppSettings>(json);
            }
        }
        catch
        {
            // Fall back to defaults
        }

        var settings = loaded ?? new AppSettings();
        var defaults = StrategyLibrary.GetByeDpiStrategies(settings.FakeSni);

        if (string.IsNullOrWhiteSpace(settings.ActiveArgs))
            settings.ActiveArgs = defaults[0].Arguments;

        if (string.IsNullOrWhiteSpace(settings.BoostArgs))
            settings.BoostArgs = defaults.FirstOrDefault(p => p.Name.Contains("Aggressive"))?.Arguments ?? defaults[0].Arguments;

        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors
        }
    }
}
