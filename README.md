# ByeDPI Ultra for Windows

A native **.NET 8 WPF** DPI bypass suite for Windows combining **ByeDPI (`ciadpi`)**, **Wintun (`tun2socks`)**, and **Zapret (`winws`)** with a live per-site traffic & strategy monitor.

## Features

- **3 Routing Modes**
  - **Smart Proxy (No Admin)**: Sets Windows System Proxy (`127.0.0.1:1080`) routed through the live traffic inspector and `ciadpi.exe`.
  - **Full VPN Tunnel (Admin)**: Creates a `ByeDPI-TUN` Wintun virtual adapter (`tun2socks.exe` + `wintun.dll`) to capture all Windows IPv4 TCP/UDP traffic with configurable DNS (`1.1.1.1`, `8.8.8.8`, `9.9.9.9`).
  - **Kernel Turbo (Zapret, Admin)**: Runs `winws.exe` + `WinDivert64.sys` with 22 presets from `Flowseal/zapret-discord-youtube` (including Discord Voice UDP, QUIC fakes, and YouTube TLS payloads).
- **Live Sites Currently Under Bypass**
  - Real-time domain tracking via SOCKS5 hostnames, TLS `ClientHello` SNI peeking, HTTP `Host:` peeking, Windows DNS cache correlation, and active TCP table attribution.
  - Shows **Category**, **Protocol**, **Applied Strategy/Trick**, **Traffic (`↑/↓`)**, and **Latency (`ms`)**.
  - Per-site instant actions: **Direct** (exclude banking/local sites from DPI mangling), **Boost** (dedicated aggressive multi-chain worker), and **Test**.
- **34 ByeDPI Strategies + 22 Zapret Presets + Auto-Tuner**
  - Windows-tuned auto-chains (`-At,r,s -L3`), authentic Google & 4PDA TLS ClientHello blobs, wildcard fake SNI, Windows split+disorder (`-s1+s -d3+s`), OOB/DisOOB, HTTP header mixing, and 24 sanitized community presets adapted from `ByeByeDPI`.
  - Built-in **Auto-Tuner** benchmarks strategies against target site packs and connects with the #1 winner.

## Build & Run

Requires **.NET 8 SDK** (Windows Desktop):

```powershell
dotnet build ByeDPIWindows\ByeDPIWindows.csproj -c Release
```

Run the GUI:
```powershell
.\ByeDPIWindows\bin\Release\net8.0-windows\ByeDPIWindows.exe
```

Run the automated self-test (validates all 34 ByeDPI strategies, 22 Zapret presets via `--dry-run`, and live SOCKS5/SNI proxy tracking):
```powershell
.\ByeDPIWindows\bin\Release\net8.0-windows\ByeDPIWindows.exe --selftest
```

## Credits & Bundled Tools

- [hufrea/byedpi](https://github.com/hufrea/byedpi) (`ciadpi.exe`)
- [romanvht/ByeByeDPI](https://github.com/romanvht/ByeByeDPI) (strategy library & site lists)
- [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) & [bol-van/zapret](https://github.com/bol-van/zapret) (`winws.exe`, `WinDivert`, fake payloads & presets)
- [xjasonlyu/tun2socks](https://github.com/xjasonlyu/tun2socks) & [WireGuard Wintun](https://www.wintun.net/)
