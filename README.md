<div align="center">
  <img src="app-icon.png" alt="SteamDownloadManager Logo" width="84" height="84" />
  <h1>SteamDownloadManager (S-D-M)</h1>
  <p>
    A lightweight Windows desktop utility for monitoring Steam downloads, scheduling automatic shutdown/sleep, browsing your Steam library, testing network speed, and managing downloads from your phone over LAN.
  </p>

  <p>
    <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6?style=flat-square" alt="Windows" />
    <img src="https://img.shields.io/badge/.NET%20Framework-4.7.2-512BD4?style=flat-square" alt=".NET 4.7.2" />
    <img src="https://img.shields.io/badge/UI-Edge%20WebView2-10B981?style=flat-square" alt="WebView2" />
    <img src="https://img.shields.io/badge/VAC-Read--Only%20Safe-22C55E?style=flat-square" alt="VAC Safe" />
    <img src="https://img.shields.io/badge/License-CC%20BY--NC--SA%204.0-8B5CF6?style=flat-square" alt="License" />
  </p>
</div>

---

## Screenshots

### Download Manager
Monitors active Steam downloads in real time (`FileSystemWatcher` + `content_log.txt` + read-only `steam.exe` disk I/O), displays live network speed (`MB/s`), ETA, and executes your chosen power action when complete.

![Download Manager](docs/downloads.png)

### Steam Library & Filters
Lists all games on your Steam account (installed and uninstalled) across every Steam library folder (`libraryfolders.vdf`, `appmanifest_*.acf`, `localconfig.vdf`) with vertical cover art, instant search, and sorting/status filters.

![Steam Library](docs/library.png)

### Live Speedtest
Measures Ping, Jitter, Download, and Upload over Cloudflare Edge with a real-time 240° logarithmic speedometer dial and live sparkline graph.

![Speedtest](docs/speedtest.png)

### Settings & LAN Mobile Remote
Switch between 12 languages, toggle Discord Rich Presence, configure Discord Webhooks, or enable the built-in LAN Web Server to monitor and control downloads from your phone via QR code.

![Settings and LAN Remote](docs/settings-lan.png)

---

## Key Features

- **Instant Steam Download Detection** — Watches Steam's `logs\content_log.txt`, `steamapps\downloading\`, and `appmanifest_*.acf` via `FileSystemWatcher`. Combines Steam's log rate with read-only `GetProcessIoCounters` telemetry so speed (`MB/s`) and ETA update every second instead of stalling between manifest flushes.
- **Post-Download Power Actions** — Automatically shut down (with a cancelable 60-second timer), put the PC to sleep, launch the downloaded game (`steam://run/<AppID>`), or send a Discord Webhook notification.
- **LAN Web Version (Mobile Remote)** — Built-in zero-admin `TcpListener` HTTP server. Enable it in Settings, scan the QR code from any phone on the same Wi-Fi, and monitor progress or cancel/trigger shutdown remotely.
- **Discord Rich Presence** — Automatically detects the game you are downloading or playing on Steam and displays it on your Discord profile with a 512×512 square cover image.
- **Single-EXE Embedded UI** — All HTML, CSS, JS, and icon assets are compiled into `SteamDownloadManager.exe` as embedded resources and served in memory through WebView2 (`https://sdm.app/`). No loose web files in the Release directory.
- **12 Languages + Auto-Detect** — Automatically matches your OS locale on first launch (English, Türkçe, Deutsch, Français, Español, Русский, Português, Italiano, 日本語, 한국어, 简体中文, العربية) and includes a built-in onboarding tutorial.

---

## VAC & Account Safety

S-D-M **never** reads or writes Steam process memory, never injects DLLs, and never hooks game or Steam binaries.

- Process info (`PID`, `ActiveUser`, `SteamPath`, `RunningAppId`) is read strictly from `HKCU\Software\Valve\Steam`.
- Library and download data is read strictly in read-only mode (`FileShare.ReadWrite | FileShare.Delete`) from local `.vdf`, `.acf`, and `content_log.txt` files.
- Throughput telemetry uses standard Windows `GetProcessIoCounters` with `PROCESS_QUERY_LIMITED_INFORMATION`.

---

## Project Structure

```text
├── SteamSmartShutdownLauncher.sln
├── SteamSmartShutdownLauncher/
│   ├── SteamSmartShutdownLauncher.csproj
│   ├── MainWindow.xaml / MainWindow.xaml.cs    # WebView2 host, embedded resource router, Discord RPC
│   ├── SteamService.cs                         # Registry, libraryfolders.vdf, localconfig.vdf, ACF reader
│   ├── SteamDownloadMonitor.cs                 # FileSystemWatcher + content_log + Process IO monitor
│   ├── EmbeddedWebServer.cs                    # Zero-admin LAN TcpListener HTTP server & mobile UI
│   ├── app-icon.ico / app-icon.png
│   └── Properties/AssemblyInfo.cs
├── index.html                                  # Embedded into EXE
├── styles.css                                  # Embedded into EXE
├── app.js                                      # Embedded into EXE
├── i18n.js                                     # 12-language dictionary (embedded into EXE)
├── docs/                                       # README screenshots
└── LICENSE                                     # CC BY-NC-SA 4.0
```

---

## Building from Source

### Requirements
- Windows 10 / 11 with [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) (preinstalled on Windows 11)
- Visual Studio 2022 or MSBuild Build Tools with **.NET Framework 4.7.2** targeting pack
- NuGet CLI (`nuget restore`)

### Build Steps

```powershell
# 1. Clone the repository
git clone https://github.com/Col-Vargas/Steam-Download-Manager.git
cd Steam-Download-Manager

# 2. Restore NuGet packages (WebView2, DiscordRichPresence, Newtonsoft.Json)
nuget restore SteamSmartShutdownLauncher.sln

# 3. Build Release
msbuild SteamSmartShutdownLauncher.sln /p:Configuration=Release /t:Rebuild
```

The clean Release build is output to `SteamSmartShutdownLauncher\bin\Release\SteamDownloadManager.exe` alongside only its required runtime DLLs.

---

## License

This project is free and open-source software licensed under **Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International (CC BY-NC-SA 4.0)**.

- Free for personal use, inspection, and modification.
- **Commercial use and resale are strictly prohibited.**
- Derivative works must be shared under the same license.

See [LICENSE](LICENSE) for full details.
