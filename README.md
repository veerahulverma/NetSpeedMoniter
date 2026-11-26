# NetSpeed Monitor

Free and open-source Windows app that shows your **live upload / download speed on the taskbar**,
runs an **internet speed test on every connection**, and can **automatically switch** to the
internet connection you prefer (Ethernet, Wi-Fi, USB tethering, mobile broadband...).

## Download
**[⬇ Download the latest version (installer)](https://github.com/veerahulverma/NetSpeedMoniter/releases/latest/download/NetSpeedMonitor-Setup.exe)**
— Windows 10/11, nothing else needed.

| Version | Installer | Portable | Bonding server | What's new |
|---|---|---|---|---|
| 1.5.0 (latest) | [NetSpeedMonitor-Setup.exe](https://github.com/veerahulverma/NetSpeedMoniter/releases/download/v1.5.0/NetSpeedMonitor-Setup.exe) | [NetSpeedMonitor.exe](https://github.com/veerahulverma/NetSpeedMoniter/releases/download/v1.5.0/NetSpeedMonitor.exe) | [nsm-bond-server.py](https://github.com/veerahulverma/NetSpeedMoniter/releases/download/v1.5.0/nsm-bond-server.py) | [Release notes](https://github.com/veerahulverma/NetSpeedMoniter/releases/tag/v1.5.0) |

All versions: [Releases](https://github.com/veerahulverma/NetSpeedMoniter/releases) · full history: [CHANGELOG.md](CHANGELOG.md)

## Features
- **Taskbar speed** in the same font and colour as the Windows clock (follows light/dark taskbar,
  display scaling and Windows text size). Docks in a fixed slot:
  - **Right**: next to the tray icons (^, mic, language, speaker, clock), following them as they change.
  - **Left**: the left edge of the taskbar (after Widgets, or after the app icons when Start is left-aligned).
  Drag it to move it to the other slot. It hides only for real full-screen apps/games/presentations.
- **Speed test**: click the taskbar speed (or *Run speed test*). It measures ping, download and upload
  for **each connected network separately** (each test is forced through that adapter) and marks the fastest.
  Uses Cloudflare's public speed test service (speed.cloudflare.com).
- **Auto-switch**: order your connections (top = preferred). Every 5 s each one is checked for real
  internet access, and Windows is made to use the highest one that works, with automatic failover and fail-back.
- **Combined internet**: uses all connected networks at the same time. A built-in local load balancer
  sends every new connection from browsers and apps over the least busy network that has working internet
  (weighted by each network's measured speed), with automatic failover. Pages, streaming and multi-connection
  downloads get the combined speed; a single connection still uses one network. Everything is built in (no extra
  software): it uses Windows' own proxy setting, so it covers all browsers, most apps and Windows services
  (Windows Update, Microsoft Store). A built-in watchdog, a sign-in safety task and shutdown handling restore the
  normal settings automatically if the app ever stops, so the internet never stays broken.
  Includes an option to keep Wi-Fi and Ethernet connected together, and a *Combined* row in the speed test.
  **Sites that check your IP stay safe:** every part of a website (www., login., api.) is pinned to one network
  for 12 hours, and a *never combine* list (pre-filled with major banks, payment and trading sites, editable)
  sends those sites over the normal connection so their IP address never changes.
  Because of that pinning, a *single* website normally gets one network's speed. **Speed boost sites**
  (pre-filled with Speedtest.net/Ookla and Cloudflare's speed test, editable) spread every connection over all
  networks, so browser speed tests and trusted download sites get the combined speed.
- **Bonding server (optional, on/off)**: for combined speed *and* one IP, even on a single download. NetSpeed
  Monitor sends every connection in pieces over all networks to your own server, which joins them and talks to
  websites from its one IP. The server is one Python file (`server/nsm-bond-server.py`, no other software needed)
  that installs itself as a service; a free Oracle Cloud "Always Free" server is enough. The app shows a
  step-by-step setup guide. If the server can't be reached, normal Combined internet is used automatically.
- **Ad blocker**: blocks ad, tracker and malware domains for every browser and app through the Windows
  hosts file. Full list (~150,000 domains, open-source [StevenBlack/hosts](https://github.com/StevenBlack/hosts))
  or a small built-in list. Add your own domains to block, and an allow list for sites that break.
  Only the app's own marked section of the hosts file is changed, and it is removed on uninstall.
- **DNS changer**: Automatic, Cloudflare, Google, AdGuard (blocks ads), Quad9, Cloudflare for Families,
  OpenDNS or custom servers, applied to every connected network. *Test speed* measures each one from your network.
- **Speed test history**: every result saved with date and time (CSV, opens in Excel).
- **Light / dark theme**: *System* by default (follows Windows), or force Light / Dark.
- Live 60-second graph, per-connection speeds, session totals, activity log.

## Install
Download `NetSpeedMonitor-Setup.exe` and run it (Windows 10/11, nothing else needed).
The file isn't code-signed, so SmartScreen may warn: click **More info → Run anyway**.
Uninstall from **Settings → Apps → Installed apps → NetSpeed Monitor**.

## Notes on auto-switch
- Works between network adapters that are connected at the same time (e.g. cable + Wi-Fi).
- It changes the Windows *interface metric*; open downloads/calls may need to reconnect after a switch.
- Turning auto-switch off, or exiting the app, gives the choice back to Windows.

## Build from source
```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
Uses the C# compiler included with Windows (.NET Framework 4.x); no SDK or downloads required.
Output: `dist\NetSpeedMonitor-Setup.exe` (installer) and `dist\NetSpeedMonitor.exe` (portable).

To publish a new version: raise the version in `src\Program.cs`, add it to `CHANGELOG.md` and the Download
table above, then run `release.ps1` (builds, pushes, and creates the GitHub release with its download links).

| Folder | Contents |
|---|---|
| `src\` | The app (WinForms + WPF text rendering) |
| `setup\` | The installer (embeds the app) |
| `tools\` | Icon generator used by the build |
| `server\` | Bonding server script (runs on your own Linux server) |

## Credits
Created by **[Rahul Verma](https://github.com/veerahulverma)**, Khakhreru, Fatehpur, India.

The *About* screen in the app shows the developer's current GitHub name and profile photo, loaded
live from GitHub.

## License
[MIT](LICENSE) © 2026 Rahul Verma. You are free to use, modify and share this software.
