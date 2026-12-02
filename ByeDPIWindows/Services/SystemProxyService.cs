using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ByeDPIWindows.Services;

public sealed class SystemProxyService
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    private int? _previousProxyEnable;
    private string? _previousProxyServer;
    private string? _previousProxyOverride;
    private bool _hasSavedState;

    public bool IsEnabled { get; private set; }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public void Enable(string ip, int port)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true)
            ?? throw new InvalidOperationException("Unable to open Windows Internet Settings registry key.");

        if (!_hasSavedState)
        {
            _previousProxyEnable = key.GetValue("ProxyEnable") as int?;
            _previousProxyServer = key.GetValue("ProxyServer") as string;
            _previousProxyOverride = key.GetValue("ProxyOverride") as string;
            _hasSavedState = true;
        }

        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", $"socks={ip}:{port}", RegistryValueKind.String);
        key.SetValue("ProxyOverride", "localhost;127.*;10.*;172.16.*;192.168.*;<local>", RegistryValueKind.String);

        RefreshWinInet();
        IsEnabled = true;
    }

    public void Disable()
    {
        if (!IsEnabled && !_hasSavedState) return;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            if (key != null && _hasSavedState)
            {
                if (_previousProxyEnable.HasValue)
                    key.SetValue("ProxyEnable", _previousProxyEnable.Value, RegistryValueKind.DWord);
                else
                    key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);

                if (_previousProxyServer != null)
                    key.SetValue("ProxyServer", _previousProxyServer, RegistryValueKind.String);
                else
                    key.DeleteValue("ProxyServer", throwOnMissingValue: false);

                if (_previousProxyOverride != null)
                    key.SetValue("ProxyOverride", _previousProxyOverride, RegistryValueKind.String);
                else
                    key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
            }
            RefreshWinInet();
        }
        finally
        {
            _hasSavedState = false;
            IsEnabled = false;
        }
    }

    private static void RefreshWinInet()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}
