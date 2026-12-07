<div align="center">
  <br />
  <img src="docs/logo.png" alt="S-D-M Logo" width="96" height="96" />
  <h1>SteamDownloadManager <kbd>S-D-M</kbd></h1>
  <p>
    <strong>Real-time Steam download monitor, smart power scheduler, library browser, live speedtest &amp; LAN mobile remote.</strong>
  </p>

  <p>
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=for-the-badge&logo=windows11&logoColor=white" alt="Windows" />
    <img src="https://img.shields.io/badge/.NET-4.7.2-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 4.7.2" />
    <img src="https://img.shields.io/badge/UI-WebView2-10B981?style=for-the-badge&logo=microsoftedge&logoColor=white" alt="WebView2" />
    <img src="https://img.shields.io/badge/VAC-100%25%20Read--Only-22C55E?style=for-the-badge&logo=steam&logoColor=white" alt="VAC Safe" />
    <img src="https://img.shields.io/badge/License-CC%20BY--NC--SA%204.0-8B5CF6?style=for-the-badge" alt="License" />
  </p>

  <p>
    <a href="#preview">Preview</a> &nbsp;•&nbsp;
    <a href="#features">Features</a> &nbsp;•&nbsp;
    <a href="#how-it-works">How It Works</a> &nbsp;•&nbsp;
    <a href="#build-from-source">Build</a> &nbsp;•&nbsp;
    <a href="#license">License</a>
  </p>
  <br />
</div>

---

## Preview

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/downloads.png" alt="Download Manager" />
      <br />
      <strong>Download Manager</strong> — Live 1s speed, ETA, graph &amp; post-download actions
    </td>
    <td align="center" width="50%">
      <img src="docs/library.png" alt="Steam Library" />
      <br />
      <strong>Steam Library</strong> — All owned &amp; installed games with vertical cover art
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/speedtest.png" alt="Live Speedtest" />
      <br />
      <strong>Live Speedtest</strong> — 240° animated dial for Ping, Jitter, Download &amp; Upload
    </td>
    <td align="center" width="50%">
      <img src="docs/settings-lan.png" alt="Settings & LAN Remote" />
      <br />
      <strong>LAN Mobile Remote</strong> — Control downloads &amp; shutdown from your phone via QR
    </td>
  </tr>
</table>

---

## Features

| Module | What it does |
| :--- | :--- |
| **Instant Download Detection** | Watches `logs\content_log.txt`, `steamapps\downloading\`, and `appmanifest_*.acf` via `FileSystemWatcher` + read-only `steam.exe` disk I/O (`GetProcessIoCounters`). Updates speed (`MB/s`) and ETA every second without waiting for Steam's 30–60s manifest flushes. |
| **Smart Power Actions** | When a download finishes: **Shut down PC** (cancelable 60s countdown), **Sleep**, **Launch game** (`steam://run/<AppID>`), or send a **Discord Webhook** alert. |
| **LAN Web Remote** | Zero-admin `TcpListener` HTTP server built into the executable. Toggle it in Settings, scan the QR code from your phone on the same Wi-Fi, and monitor or cancel shutdown remotely. |
| **Discord Rich Presence** | Automatically picks up the game you are downloading or playing on Steam and displays it on Discord with a 512×512 square game cover. |
| **Single-EXE Embedded UI** | `index.html`, `styles.css`, `app.js`, `i18n.js`, and icons are compiled straight into `SteamDownloadManager.exe` and served in memory via WebView2 (`https://sdm.app/`). |
| **12 Languages + Onboarding** | Auto-detects OS language on first launch with an interactive tutorial. |

---

## How It Works

```mermaid
flowchart LR
    subgraph Steam ["Steam Client (Read-Only)"]
        R["Registry\nHKCU\\Software\\Valve\\Steam"]
        L["logs/content_log.txt\n& appmanifest_*.acf"]
        IO["steam.exe Process I/O\nGetProcessIoCounters"]
    end

    subgraph SDM ["SteamDownloadManager.exe"]
        M["SteamDownloadMonitor\n(FileSystemWatcher + 1s Telemetry)"]
        W["EmbeddedWebServer\n(TcpListener 0.0.0.0:8080)"]
        UI["WebView2 Host\n(https://sdm.app/ in-memory)"]
        RPC["DiscordRpcClient\n(512x512 Game Cover)"]
    end

    R & L & IO --> M
    M --> UI
    M --> W
    M --> RPC
    W --> Phone["Phone / Browser on LAN"]
```

<details>
<summary><strong>VAC &amp; Account Safety Details</strong></summary>
<br />

- Zero memory reading, zero DLL injection, zero process hooks.
- Reads `PID`, `ActiveUser`, `SteamPath`, and `RunningAppId` from Windows Registry only.
- Opens `.vdf`, `.acf`, and `content_log.txt` with `FileShare.ReadWrite | FileShare.Delete` (read-only).
- Disk write throughput uses standard Win32 `GetProcessIoCounters` with `PROCESS_QUERY_LIMITED_INFORMATION`.

</details>

<details>
<summary><strong>Supported Languages (12)</strong></summary>
<br />

| | | | |
| :--- | :--- | :--- | :--- |
| English (`en`) | Türkçe (`tr`) | Deutsch (`de`) | Français (`fr`) |
| Español (`es`) | Русский (`ru`) | Português (`pt`) | Italiano (`it`) |
| 日本語 (`ja`) | 한국어 (`ko`) | 简体中文 (`zh`) | العربية (`ar`) |

</details>

<details>
<summary><strong>Repository Layout</strong></summary>
<br />

```text
├── SteamDownloadManager.sln
├── docs/                          # README screenshots & logo
└── src/
    ├── SteamDownloadManager.csproj
    ├── packages.config
    ├── MainWindow.xaml(.cs)       # WebView2 virtual host & Discord RPC bridge
    ├── SteamService.cs            # Registry, libraryfolders.vdf, localconfig.vdf, ACF parser
    ├── SteamDownloadMonitor.cs    # Real-time FileSystemWatcher + content_log + Process IO
    ├── EmbeddedWebServer.cs       # Zero-admin LAN TcpListener HTTP server & mobile UI
    ├── Assets/                    # App icon (.ico / .png)
    └── WebUI/                     # Embedded frontend (index.html, styles.css, app.js, i18n.js)
```

</details>

---

## Build from Source

**Requirements:** Windows 10/11, [Edge WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/), .NET Framework 4.7.2 SDK / MSBuild, NuGet CLI.

```powershell
git clone https://github.com/Col-Vargas/Steam-Download-Manager.git
cd Steam-Download-Manager

nuget restore SteamDownloadManager.sln
msbuild SteamDownloadManager.sln /p:Configuration=Release /t:Rebuild
```

Compiled output is placed in `src\bin\Release\SteamDownloadManager.exe` with only the required runtime DLLs — no loose HTML/CSS/JS files.

---

## License

Licensed under **Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International (CC BY-NC-SA 4.0)**.

- Free and open-source for personal use and modification.
- **Commercial use and resale are strictly prohibited.**
- Derivative works must use the same license. See [LICENSE](LICENSE).
