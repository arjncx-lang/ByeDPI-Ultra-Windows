using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ByeDPIWindows.Models;

public enum SiteBypassAction
{
    AutoBypass,
    ForceAggressive,
    DirectExclude
}

public class LiveSiteEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _category = "Web";
    private string _protocol = "TLS";
    private string _remoteEndpoint = string.Empty;
    private string _processName = string.Empty;
    private string _appliedTrick = string.Empty;
    private string _status = "Active";
    private int _activeConnections;
    private int _totalConnections;
    private long _bytesSent;
    private long _bytesReceived;
    private long _lastLatencyMs;
    private DateTime _lastSeen;
    private SiteBypassAction _action = SiteBypassAction.AutoBypass;

    public string Host { get; set; } = string.Empty;

    public string Category
    {
        get => _category;
        set => SetField(ref _category, value);
    }

    public string Protocol
    {
        get => _protocol;
        set => SetField(ref _protocol, value);
    }

    public string RemoteEndpoint
    {
        get => _remoteEndpoint;
        set => SetField(ref _remoteEndpoint, value);
    }

    public string ProcessName
    {
        get => _processName;
        set => SetField(ref _processName, value);
    }

    public string AppliedTrick
    {
        get => _appliedTrick;
        set => SetField(ref _appliedTrick, value);
    }

    public string Status
    {
        get => _status;
        set { if (SetField(ref _status, value)) OnPropertyChanged(nameof(StatusBadge)); }
    }

    public int ActiveConnections
    {
        get => _activeConnections;
        set
        {
            if (SetField(ref _activeConnections, value))
            {
                OnPropertyChanged(nameof(IsActiveNow));
                OnPropertyChanged(nameof(ConnectionsFormatted));
                OnPropertyChanged(nameof(StatusBadge));
            }
        }
    }

    public int TotalConnections
    {
        get => _totalConnections;
        set { if (SetField(ref _totalConnections, value)) OnPropertyChanged(nameof(ConnectionsFormatted)); }
    }

    public long BytesSent
    {
        get => _bytesSent;
        set { if (SetField(ref _bytesSent, value)) OnPropertyChanged(nameof(TrafficFormatted)); }
    }

    public long BytesReceived
    {
        get => _bytesReceived;
        set { if (SetField(ref _bytesReceived, value)) OnPropertyChanged(nameof(TrafficFormatted)); }
    }

    public long LastLatencyMs
    {
        get => _lastLatencyMs;
        set { if (SetField(ref _lastLatencyMs, value)) OnPropertyChanged(nameof(LatencyFormatted)); }
    }

    public DateTime LastSeen
    {
        get => _lastSeen;
        set => SetField(ref _lastSeen, value);
    }

    public SiteBypassAction Action
    {
        get => _action;
        set { if (SetField(ref _action, value)) OnPropertyChanged(nameof(StatusBadge)); }
    }

    public bool IsActiveNow => ActiveConnections > 0;
    public string TrafficFormatted => $"↑ {FormatBytes(BytesSent)}  ↓ {FormatBytes(BytesReceived)}";
    public string LatencyFormatted => LastLatencyMs > 0 ? $"{LastLatencyMs} ms" : "—";
    public string ConnectionsFormatted => ActiveConnections > 0
        ? $"{ActiveConnections} active / {TotalConnections}"
        : $"{TotalConnections} total";
    public string StatusBadge => Action == SiteBypassAction.DirectExclude
        ? "Direct"
        : ActiveConnections > 0 ? "Active" : Status;

    public void CopyFrom(LiveSiteEntry other)
    {
        Category = other.Category;
        Protocol = other.Protocol;
        RemoteEndpoint = other.RemoteEndpoint;
        ProcessName = other.ProcessName;
        AppliedTrick = other.AppliedTrick;
        Status = other.Status;
        ActiveConnections = other.ActiveConnections;
        TotalConnections = other.TotalConnections;
        BytesSent = other.BytesSent;
        BytesReceived = other.BytesReceived;
        LastLatencyMs = other.LastLatencyMs;
        LastSeen = other.LastSeen;
        Action = other.Action;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(prop);
        return true;
    }

    private void OnPropertyChanged(string? prop) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

public static class SiteClassifier
{
    public static string Classify(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "Web";
        var h = host.ToLowerInvariant();

        if (h is "localhost" || h.StartsWith("127.") || h.StartsWith("192.168.") || h.StartsWith("10."))
            return "Local";
        if (h.Contains("youtube") || h.Contains("youtu.be") || h.Contains("googlevideo") || h.Contains("ytimg") || h.Contains("ggpht"))
            return "YouTube";
        if (h.Contains("discord") || h.Contains("discordapp") || h.Contains("dis.gd"))
            return "Discord";
        if (h.Contains("cloudflare"))
            return "Cloudflare";
        if (h.Contains("telegram") || h.Contains("t.me") || h.Contains("telegra.ph") || h.Contains("telesco.pe"))
            return "Telegram";
        if (h.Contains("x.com") || h.Contains("twitter") || h.Contains("twimg") ||
            h.Contains("instagram") || h.Contains("cdninstagram") ||
            h.Contains("facebook") || h.Contains("fbcdn") || h.Contains("meta.com") ||
            h.Contains("proton.me") || h.Contains("medium.com"))
            return "Social";
        if (h.Contains("google") || h.Contains("gstatic") || h.Contains("googleapis"))
            return "Google";

        return "Web";
    }
}
