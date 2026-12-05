# ByeDPI Ultra for Windows

A native **.NET 8 WPF** DPI bypass suite for Windows combining **ByeDPI (`ciadpi`)**, **Wintun (`tun2socks`)**, and **Zapret (`winws`)** with a live per-site traffic & strategy monitor.

## Features

- **3 Routing Modes**
  - **Smart Proxy (No Admin)**: Sets Windows System Proxy (`127.0.0.1:1080`) routed through the live traffic inspector and `ciadpi.exe`.
  - **Full VPN Tunnel (Admin)**: Creates a `ByeDPI-TUN` Wintun virtual adapter (`tun2socks.exe` + `wintun.dll`) to capture all Windows IPv4 TCP/UDP traffic with configurable DNS (`1.1.1.1`, `8.8.8.8`, `9.9.9.9`, OpenDNS, AdGuard).
  - **Kernel Turbo (Zapret, Admin)**: Runs `winws.exe` + `WinDivert64.sys` with 22 presets from `Flowseal/zapret-discord-youtube` (including Discord Voice UDP, QUIC fakes, and YouTube TLS payloads).
- **Live Sites Currently Under Bypass**
  - Real-time domain tracking via SOCKS5 hostnames, TLS `ClientHello` SNI peeking, HTTP `Host:` peeking, Windows DNS cache correlation, and active TCP table attribution.
  - Shows **Category**, **Protocol**, **Applied Strategy/Trick**, **Traffic (`↑/↓`)**, and **Latency (`ms`)**.
  - Per-site instant actions: **Direct** (exclude banking/local sites from DPI mangling), **Boost** (dedicated aggressive multi-chain worker), and **Test**.
- **34 ByeDPI Strategies + 22 Zapret Presets + Auto-Tuner**
  - Windows-tuned auto-chains (`-At,r,s -L3`), authentic Google & 4PDA TLS ClientHello blobs, wildcard fake SNI, Windows split+disorder (`-s1+s -d3+s`), OOB/DisOOB, HTTP header mixing, and 24 sanitized community presets adapted from `ByeByeDPI`.
  - Built-in **Auto-Tuner** benchmarks strategies against target site packs and connects with the #1 winner.

## Reliability

- **Multi-protocol local proxy**: the inspector accepts **SOCKS5** (incl. UDP ASSOCIATE), **SOCKS4/4a** and **HTTP** (`CONNECT` + plain `http://`) on one port, so apps that only speak the Windows HTTP proxy work too.
- **Crash-safe system proxy**: the previous WinINet proxy/PAC settings are backed up to `%APPDATA%\ByeDPIWindows\proxy_backup.json` and restored on disconnect, on exit, on Windows logoff and on the next launch after a crash.
- **No orphan processes**: `ciadpi`, `tun2socks` and `winws` run inside a Windows Job Object and are killed with the app.
- **Auto-recovery**: if an engine dies, the session restarts automatically (max 3 times per 90 s, then it stops and notifies you). In VPN mode a network change (Wi-Fi switch, VPN, etc.) re-creates the tunnel.
- **Readiness checks**: each engine must actually accept connections before the system proxy / tunnel is switched on; ports are picked automatically if the configured one is busy.
- **Single instance**: launching the app again brings the running window to the front. "Restart as Administrator" hands over cleanly.
- **Atomic settings**: `settings.json` is written atomically with a `.bak` fallback; invalid values are repaired on load.
- **Live rules**: Direct / Boost changes and the excluded/boosted lists apply instantly without reconnecting (subdomains match, e.g. `google.com` covers `www.google.com`).

### Known limitations

- VPN mode captures IPv4 only; IPv6 traffic is not tunnelled.
- Per-site Direct/Boost rules apply to Smart Proxy and VPN modes; Kernel Turbo uses Zapret's own host lists.
- UDP through ciadpi depends on the bundled build; if unsupported, UDP is relayed directly (unmodified).
- Startup/diagnostic log: `%APPDATA%\ByeDPIWindows\startup.log`.

## Build & Run

Requires **.NET 8 SDK** (Windows Desktop):

```powershell
dotnet build ByeDPIWindows\ByeDPIWindows.csproj -c Release
```

Run the GUI:
```powershell
.\ByeDPIWindows\bin\Release\net8.0-windows\ByeDPIWindows.exe
```

Run the automated self-test (validates all 34 ByeDPI strategies, 22 Zapret presets via `--dry-run`, and live SOCKS5/SOCKS4a/HTTP proxy tracking):
```powershell
.\ByeDPIWindows\bin\Release\net8.0-windows\ByeDPIWindows.exe --selftest
```

## Credits & Bundled Tools

- [hufrea/byedpi](https://github.com/hufrea/byedpi) (`ciadpi.exe`)
- [romanvht/ByeByeDPI](https://github.com/romanvht/ByeByeDPI) (strategy library & site lists)
- [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) & [bol-van/zapret](https://github.com/bol-van/zapret) (`winws.exe`, `WinDivert`, fake payloads & presets)
- [xjasonlyu/tun2socks](https://github.com/xjasonlyu/tun2socks) & [WireGuard Wintun](https://www.wintun.net/)
