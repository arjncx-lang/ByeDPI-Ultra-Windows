using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using ByeDPIWindows.Models;

namespace ByeDPIWindows.Services;

/// <summary>
/// Points the Windows (WinINet) system proxy at the local inspector and restores the user's previous
/// configuration afterwards. The previous configuration is also persisted to disk so it can be restored
/// on the next launch if the app is killed or crashes while the proxy is active.
/// </summary>
public sealed class SystemProxyService
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string BypassList = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*;[::1];<local>";

    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionPerConnectionOption = 75;
    private const int InternetOptionProxySettingsChanged = 95;

    private const int PerConnFlags = 1;
    private const int PerConnProxyServer = 2;
    private const int PerConnProxyBypass = 3;
    private const int PerConnAutoConfigUrl = 4;

    private const int ProxyTypeDirect = 0x1;
    private const int ProxyTypeProxy = 0x2;
    private const int ProxyTypeAutoProxyUrl = 0x4;
    private const int ProxyTypeAutoDetect = 0x8;

    private static readonly object FileLock = new();

    private sealed class ProxyBackup
    {
        public int Flags { get; set; } = ProxyTypeDirect;
        public string? ProxyServer { get; set; }
        public string? ProxyBypass { get; set; }
        public string? AutoConfigUrl { get; set; }
        public string? AppliedServer { get; set; }
    }

    private ProxyBackup? _backup;

    public bool IsEnabled { get; private set; }

    private static string BackupPath => Path.Combine(AppSettings.DataDir, "proxy_backup.json");

    public void Enable(string ip, int port)
    {
        var host = ip.Contains(':') ? $"[{ip}]" : ip;
        var server = $"{host}:{port}";

        if (_backup == null)
        {
            // If a backup is still on disk (crash), it holds the user's real settings; never overwrite it
            _backup = ReadBackupFile() ?? CaptureCurrent();
            _backup.AppliedServer = server;
            WriteBackupFile(_backup);
        }
        else
        {
            _backup.AppliedServer = server;
            WriteBackupFile(_backup);
        }

        // A single HTTP proxy entry is used for every scheme: browsers and WinINet speak HTTP CONNECT to it,
        // which the inspector understands (a "socks=" entry would be treated as SOCKS4 by most apps).
        if (!Apply(ProxyTypeDirect | ProxyTypeProxy, server, BypassList, null))
        {
            ApplyViaRegistry(enable: true, server, BypassList, null);
        }
        IsEnabled = true;
    }

    public void Disable()
    {
        if (!IsEnabled && _backup == null) return;
        try
        {
            var backup = _backup ?? ReadBackupFile();
            if (backup != null) Restore(backup);
        }
        finally
        {
            _backup = null;
            IsEnabled = false;
            DeleteBackupFile();
        }
    }

    /// <summary>Restores the proxy if a previous session crashed while it was active. Safe to call any time.</summary>
    public static void RecoverFromCrash()
    {
        try
        {
            var backup = ReadBackupFile();
            if (backup == null) return;

            // Only roll back if our proxy is still the active one, so user changes made since are kept
            var current = CaptureCurrent();
            bool stillOurs = (current.Flags & ProxyTypeProxy) != 0 &&
                             string.Equals(current.ProxyServer, backup.AppliedServer, StringComparison.OrdinalIgnoreCase);
            if (stillOurs) Restore(backup);
            DeleteBackupFile();
        }
        catch
        {
            // Never block startup on proxy recovery
        }
    }

    private static void Restore(ProxyBackup backup)
    {
        int flags = backup.Flags == 0 ? ProxyTypeDirect : backup.Flags | ProxyTypeDirect;
        if (!Apply(flags, backup.ProxyServer, backup.ProxyBypass, backup.AutoConfigUrl))
        {
            ApplyViaRegistry((backup.Flags & ProxyTypeProxy) != 0, backup.ProxyServer, backup.ProxyBypass, backup.AutoConfigUrl);
        }
    }

    private static ProxyBackup CaptureCurrent()
    {
        var backup = QueryPerConnection();
        if (backup != null) return backup;

        // Fallback: read the registry directly
        backup = new ProxyBackup();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey);
            if (key != null)
            {
                bool enabled = key.GetValue("ProxyEnable") is int e && e != 0;
                backup.ProxyServer = key.GetValue("ProxyServer") as string;
                backup.ProxyBypass = key.GetValue("ProxyOverride") as string;
                backup.AutoConfigUrl = key.GetValue("AutoConfigURL") as string;
                backup.Flags = ProxyTypeDirect |
                               (enabled ? ProxyTypeProxy : 0) |
                               (!string.IsNullOrEmpty(backup.AutoConfigUrl) ? ProxyTypeAutoProxyUrl : 0);
            }
        }
        catch
        {
            // Defaults to "direct"
        }
        return backup;
    }

    #region WinINet per-connection options

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    private struct PerConnValue
    {
        [FieldOffset(0)] public int dwValue;
        [FieldOffset(0)] public IntPtr pszValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerConnOption
    {
        public int dwOption;
        public PerConnValue Value;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PerConnOptionList
    {
        public int dwSize;
        public IntPtr pszConnection;
        public int dwOptionCount;
        public int dwOptionError;
        public IntPtr pOptions;
    }

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "InternetSetOptionW")]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "InternetQueryOptionW")]
    private static extern bool InternetQueryOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private static bool Apply(int flags, string? server, string? bypass, string? autoConfigUrl)
    {
        var strings = new List<IntPtr>();
        IntPtr optionsPtr = IntPtr.Zero;
        IntPtr listPtr = IntPtr.Zero;
        try
        {
            IntPtr Str(string? s)
            {
                var p = Marshal.StringToHGlobalUni(s ?? string.Empty);
                strings.Add(p);
                return p;
            }

            var options = new[]
            {
                new PerConnOption { dwOption = PerConnFlags, Value = new PerConnValue { dwValue = flags } },
                new PerConnOption { dwOption = PerConnProxyServer, Value = new PerConnValue { pszValue = Str(server) } },
                new PerConnOption { dwOption = PerConnProxyBypass, Value = new PerConnValue { pszValue = Str(bypass) } },
                new PerConnOption { dwOption = PerConnAutoConfigUrl, Value = new PerConnValue { pszValue = Str(autoConfigUrl) } }
            };

            int optSize = Marshal.SizeOf<PerConnOption>();
            optionsPtr = Marshal.AllocHGlobal(optSize * options.Length);
            for (int i = 0; i < options.Length; i++)
            {
                Marshal.StructureToPtr(options[i], optionsPtr + i * optSize, false);
            }

            var list = new PerConnOptionList
            {
                dwSize = Marshal.SizeOf<PerConnOptionList>(),
                pszConnection = IntPtr.Zero, // LAN / default connection
                dwOptionCount = options.Length,
                pOptions = optionsPtr
            };
            listPtr = Marshal.AllocHGlobal(list.dwSize);
            Marshal.StructureToPtr(list, listPtr, false);

            bool ok = InternetSetOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, list.dwSize);
            InternetSetOption(IntPtr.Zero, InternetOptionProxySettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
            return ok;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
            if (optionsPtr != IntPtr.Zero) Marshal.FreeHGlobal(optionsPtr);
            foreach (var p in strings) Marshal.FreeHGlobal(p);
        }
    }

    private static ProxyBackup? QueryPerConnection()
    {
        IntPtr optionsPtr = IntPtr.Zero;
        IntPtr listPtr = IntPtr.Zero;
        int[] ids = [PerConnFlags, PerConnProxyServer, PerConnProxyBypass, PerConnAutoConfigUrl];
        int optSize = Marshal.SizeOf<PerConnOption>();
        try
        {
            optionsPtr = Marshal.AllocHGlobal(optSize * ids.Length);
            for (int i = 0; i < ids.Length; i++)
            {
                Marshal.StructureToPtr(new PerConnOption { dwOption = ids[i] }, optionsPtr + i * optSize, false);
            }

            var list = new PerConnOptionList
            {
                dwSize = Marshal.SizeOf<PerConnOptionList>(),
                dwOptionCount = ids.Length,
                pOptions = optionsPtr
            };
            int size = list.dwSize;
            listPtr = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(list, listPtr, false);

            if (!InternetQueryOption(IntPtr.Zero, InternetOptionPerConnectionOption, listPtr, ref size)) return null;

            var result = new ProxyBackup();
            for (int i = 0; i < ids.Length; i++)
            {
                var opt = Marshal.PtrToStructure<PerConnOption>(optionsPtr + i * optSize);
                if (ids[i] == PerConnFlags)
                {
                    result.Flags = opt.Value.dwValue;
                    continue;
                }

                string? value = null;
                if (opt.Value.pszValue != IntPtr.Zero)
                {
                    value = Marshal.PtrToStringUni(opt.Value.pszValue);
                    GlobalFree(opt.Value.pszValue);
                }
                if (string.IsNullOrEmpty(value)) value = null;
                switch (ids[i])
                {
                    case PerConnProxyServer: result.ProxyServer = value; break;
                    case PerConnProxyBypass: result.ProxyBypass = value; break;
                    case PerConnAutoConfigUrl: result.AutoConfigUrl = value; break;
                }
            }
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
            if (optionsPtr != IntPtr.Zero) Marshal.FreeHGlobal(optionsPtr);
        }
    }

    private static void ApplyViaRegistry(bool enable, string? server, string? bypass, string? autoConfigUrl)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            if (key == null) return;

            key.SetValue("ProxyEnable", enable ? 1 : 0, RegistryValueKind.DWord);
            SetOrDelete(key, "ProxyServer", server);
            SetOrDelete(key, "ProxyOverride", bypass);
            SetOrDelete(key, "AutoConfigURL", autoConfigUrl);
        }
        catch
        {
            // Registry may be locked down by policy
        }
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    private static void SetOrDelete(RegistryKey key, string name, string? value)
    {
        if (string.IsNullOrEmpty(value)) key.DeleteValue(name, throwOnMissingValue: false);
        else key.SetValue(name, value, RegistryValueKind.String);
    }

    #endregion

    #region Backup file

    private static ProxyBackup? ReadBackupFile()
    {
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(BackupPath)) return null;
                return JsonSerializer.Deserialize<ProxyBackup>(File.ReadAllText(BackupPath));
            }
            catch
            {
                return null;
            }
        }
    }

    private static void WriteBackupFile(ProxyBackup backup)
    {
        lock (FileLock)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                AppSettings.WriteAllTextAtomic(BackupPath, JsonSerializer.Serialize(backup));
            }
            catch
            {
                // Best effort; in-memory backup still restores on normal disconnect
            }
        }
    }

    private static void DeleteBackupFile()
    {
        lock (FileLock)
        {
            try { File.Delete(BackupPath); } catch { }
        }
    }

    #endregion
}
