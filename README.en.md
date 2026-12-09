<div align="center">

<p><a href="README.md">Русский</a> | <strong>English</strong></p>

<img src="Assets/README/icon.png" alt="ZapretManager" width="84" height="84" />

# ZapretManager

**ZapretManager — a modern Zapret manager for Windows.**

Installation, automatic profile selection, updates, diagnostics, network configuration, and Telegram Proxy management in one desktop app.

[![GitHub Release](https://img.shields.io/github/v/release/Valturere/zapretmanager-desktop?label=release&style=flat-square)](https://github.com/Valturere/zapretmanager-desktop/releases/latest)
[![License: MIT](https://img.shields.io/github/license/Valturere/zapretmanager-desktop?label=license&style=flat-square)](LICENSE)
[![Windows x64](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-2b2d30?style=flat-square)](https://github.com/Valturere/zapretmanager-desktop/releases/latest)
[![GitHub Downloads](https://img.shields.io/github/downloads/Valturere/zapretmanager-desktop/total?label=downloads&style=flat-square)](https://github.com/Valturere/zapretmanager-desktop/releases)

**[Download the latest stable release (`ZapretManager.exe`)](https://github.com/Valturere/zapretmanager-desktop/releases/latest)**

</div>

> `ZapretManager` is an independent open-source project under the **MIT License**. It brings together [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) builds (**Zapret 1.x / `winws`** and **Zapret 2.x / `winws2` + Lua**), Windows service management, DNS, IPSet, list editing, [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy), and system diagnostics in a single window without switching between `.bat` scripts and folders.
>
> *Note: The application UI is currently in Russian.*

![ZapretManager Overview](Assets/README/overview.png)

## Key Highlights

- **Modern minimalist interface** with Light, Dark, and System themes and instant settings autosave.
- **Zapret 1.x and 2.x support** (`winws.exe` and `winws2.exe` + Lua) with automatic core generation and capability detection.
- **Automatic profile selection** — downloads the latest Flowseal build, tests profiles, and starts a working configuration.
- **Independent component updates** — update `ZapretManager`, `Flowseal Zapret`, and `TG WS Proxy` separately with version and channel selection.
- **Transactional recovery and rollback** — preserves custom lists, settings, and Windows service state, with one-click rollback to the previous working version.
- **Detailed profile testing** — standard availability checks and **TCP 16–20** testing with structured tabular reports.
- **Built-in large list editor** — handles files up to `8 MiB` (including the full `ipset-all.txt`) with `Ctrl+F` search and match highlighting.
- **TG WS Proxy management** — install, update, rollback, configure `MTProto` / `Cloudflare` / `DC → IP`, and inspect logs.
- **Low-overhead system tray mode** — fully unloads WebView2 when hidden (`0` `msedgewebview2` processes) while keeping quick actions in the tray menu.
- **Free and open source** — distributed under the **MIT License**.

## Features

- **React + WebView2 UI with fallback mode**: Light, Dark, and System themes, automatic settings persistence, and an automatic fallback prompt to the classic WPF UI (`--legacy-ui`) if WebView2 Runtime is unavailable.
- **Automatic profile picker**: on first run, can download the latest Flowseal build into a managed folder, update `IPSet`/`hosts`, test profiles across HTTP, TLS 1.2, TLS 1.3, and ping, pick the best result, and install the Windows service.
- **GitHub Releases catalog, updates, and rollback**: install a specific release version, switch between stable and prerelease channels, run independent transactional updates for ZapretManager, Flowseal Zapret, and TG WS Proxy while preserving user lists, configs, and service/profile state, and roll back to the previous version.
- **Profile testing and tabular reports**: standard reachability tests and **TCP 16–20** mode, target group selection, hiding non-working profiles, and structured reports exportable as TSV or plain text.
- **Network, DNS, GameFilter, and YouTube WS**: System (DHCP), Cloudflare, Google, Quad9, and custom DNS with DoH support, `IPSet` mode controls, extended `GameFilter` (TCP/UDP port ranges), `YouTube WS` mode (for compatible 2.x builds), and active UDP fake management.
- **Built-in large list editor**: supports files up to `8 MiB` (including the full 30,000+ line `ipset-all.txt`), floating `Ctrl+F` search with match highlighting, `Ctrl+S` save, encoding and line-ending preservation, line validation, "Open in Notepad", and external file change detection.
- **TG WS Proxy**: install, update, rollback, auto-setup, `MTProto`, `DC → IP` rules, `Cloudflare Proxy` / `Worker`, `HTTP/2` for media, `no_secure`, `force_test_dc`, live log viewer, and portable `TgWsProxy_data` folder support.
- **Step-by-step system diagnostics**: live per-check progress, Windows service checks (`BFE`, `MpsSvc`, `WinDivert`, conflicting services), TCP timestamps, Cyrillic/OneDrive path checks, file integrity checks, and Discord cache cleanup.
- **System tray operation**: closing the window (with "Close to tray" enabled) unloads WebView2 from memory; reopening restores the UI in ~1 second on the active page; tray menu actions include Zapret start/stop, service control, GameFilter, TG WS Proxy, DNS switching, and update checks; autostart uses Windows Task Scheduler with `--start-hidden`.

## Screenshots

### Profile Testing and Selection

![ZapretManager Profiles](Assets/README/profiles.png)

### Built-in List Editor and Search (`Ctrl+F`)

![IPSet List Editor](Assets/README/list-editor.png)

### Windows Environment Diagnostics

![System Diagnostics](Assets/README/diagnostics.png)

## Quick Start

1. Download the single executable `ZapretManager.exe` from the [latest release](https://github.com/Valturere/zapretmanager-desktop/releases/latest).
2. Run `ZapretManager.exe` — no installer required (Single-File Self-Contained build).
3. Connect an existing `zapret` folder, install a build in **Компоненты** (Components), or click **Подобрать конфиг** (Pick profile) on the **Обзор** (Overview) page.
4. Optionally set up `TG WS Proxy` in the **Telegram** section.

## System Requirements

- **OS**: Windows 10 / Windows 11 (x64).
- **WebView2 Runtime**: the modern UI requires [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download) (preinstalled on most Windows 10/11 systems; if missing, the app offers to install the official runtime or launch the classic WPF interface).
- **Administrator privileges**: required to manage the Windows service, `WinDivert` driver, system `hosts` file, and DNS/TCP settings.

## Upgrading from a Previous Version

- Users on the official **ZapretManager v1.1.0** can upgrade to **v2.0.0** via the built-in **Update** button or manually by replacing `ZapretManager.exe` with the binary from [Releases](https://github.com/Valturere/zapretmanager-desktop/releases/latest).
- Existing settings, Flowseal build path, custom lists, and Windows service state are preserved; on first launch of `2.0.0`, a backup snapshot of previous settings is created.
- **Note**: the initial transition from `v1.1.0` is executed by the legacy `v1.1.0` updater, which does not verify SHA-256 checksums or support the new transactional rollback flow. Starting with `v2.0.0`, all subsequent `ZapretManager` updates use the new transactional updater with integrity verification and startup confirmation.

## Windows Defender Notice

`ZapretManager.exe` itself is a management GUI, while external `zapret` builds use low-level networking components (`winws.exe`, `winws2.exe`, `WinDivert64.sys`) that Windows Defender or third-party antivirus software may flag or quarantine.

If an antivirus blocks a component:

1. Check Protection History and Quarantine in Windows Security (or your antivirus) to see which file was blocked and why.
2. Verify that `ZapretManager.exe`, Flowseal Zapret, and `TG WS Proxy` were downloaded exclusively from their official GitHub repositories.
3. Run file integrity and driver checks in the **Диагностика** (Diagnostics) section.
4. If build files were removed or damaged, restore the build in **Компоненты** (reinstall or roll back to the previous version).

Do not disable antivirus protection completely or exclude arbitrary directories without verifying file origins.

## License and Third-Party Projects

`ZapretManager` is licensed under the **[MIT License](LICENSE)** (`Copyright (c) 2026 Valturere`).

**ZapretManager is an independent project and is not officially affiliated with Flowseal or Zapret.**

External projects managed by ZapretManager (downloaded separately from their official repositories):

- [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) — Zapret build for Windows (MIT)
- [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) — Telegram Proxy (MIT)
- [bol-van/zapret](https://github.com/bol-van/zapret) — first-generation `winws` core (MIT)
- [bol-van/zapret2](https://github.com/bol-van/zapret2) — second-generation `winws2` / Lua core (MIT)
- [basil00/WinDivert](https://github.com/basil00/WinDivert) — network driver bundled in external builds (GNU LGPL v3.0 / GPL v2.0)
- [hyperion-cs/dpi-checkers](https://github.com/hyperion-cs/dpi-checkers) — TCP 16–20 test target list (Apache License 2.0)

Full license notices for bundled libraries (React, React DOM, Lucide, .NET 10 Self-Contained Windows Runtime, `System.ServiceProcess.ServiceController`, Microsoft Edge WebView2 SDK) and external projects are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and are available offline inside the app (**Настройки → Лицензии**).

## Feedback

Report bugs or suggest improvements in [GitHub Issues](https://github.com/Valturere/zapretmanager-desktop/issues).

---

## Disclaimer

> ⚠️ In the event of legal or technical restrictions imposed by ISPs or government authorities, the author bears no responsibility for the consequences of using this software. By downloading and using the application, you agree to these terms.
