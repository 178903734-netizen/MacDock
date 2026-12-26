[简体中文](README.md) · **English**

<div align="center">

<img src="docs/hero.webp" alt="MacDock v1.0.15 cover: turn Windows into a Mac-like desktop with a native Dock" width="100%" />

# MacDock v1.0.15 — a macOS-style Dock for Windows

**Native C# / WPF · .NET 8 · DirectComposition GPU compositing · zero Electron · 11.19 MiB installer (11,735,156 bytes) · installs per-user without admin rights**

[![Version](https://img.shields.io/badge/Version-v1.0.15-0A84FF?style=for-the-badge)](https://macdock.meinb.com/)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-5E5CE6?style=for-the-badge)](https://macdock.meinb.com/)
[![Installer Size](https://img.shields.io/badge/Installer-11.19%20MiB-30D158?style=for-the-badge)](#why-macdock)
[![License](https://img.shields.io/badge/License-MIT-BF5AF2?style=for-the-badge)](LICENSE)

[🌐 Website & download](https://macdock.meinb.com/) · [⬇️ Direct installer link](https://macdock-dl.oss-cn-heyuan.aliyuncs.com/MacDock-Setup-1.0.15.exe) · [💬 Community / feedback](https://macdock.meinb.com/join.html)

<img src="docs/shot-desktop.webp" alt="MacDock full-screen overview: menu bar, desktop and a centered Dock" width="100%" />

<sub>UI illustration (Dock centered): captured on a real 3840×2160 machine; only the Dock bar was moved to the horizontal center — wallpaper and menu bar are untouched</sub>

> Independently developed and copyrighted by **the MacDock author ([@178903734-netizen](https://github.com/178903734-netizen))**

</div>

---

## ✨ Why MacDock?

Desktop-customization tools usually fall into one of two traps: a browser wrapper — a "desktop widget" that ships a full Chromium runtime and eats hundreds of MB of RAM at boot — or a 100+ MB installer that writes into system folders, demands administrator rights and leaves a pile of changes behind after uninstalling.

**MacDock** is a **native .NET 8 + WPF** desktop application that talks directly to the Windows window manager, DWM and DirectComposition. **No Electron, no embedded browser**; the installer is **11.19 MiB (11,735,156 bytes)** and installs into the current user's `%LOCALAPPDATA%\Programs\MacDockDesktop` with **no administrator rights at all**. It injects into no other process and **modifies no system files** — shortcuts and auto-start live in HKCU. On a normal exit, a crash, or even a kill from Task Manager, the taskbar and desktop work area are **restored exactly as they were**.

---

## 🎯 Key features

- 🖱️ **Hover wave magnification**: a continuous fisheye model based on cursor distance — the icon directly under the cursor stays put, its neighbors spread symmetrically, the base widens outward, and enlarged icons overflow the top of the bar, just like macOS.
- 🌀 **Minimize "into" the icon**: D3D11 + DirectComposition compose a Genie morph on the GPU, so the window is sucked into its Dock icon and grows back out on restore; the landing rect uses the geometry cached at minimize time — no black flash, no flicker.
- 🚀 **Launchpad**: click the liquid-glass icon at the far left for a full-screen app grid over a blurred desktop, with search at the top. Icons load asynchronously and the window is pre-built, so the second open takes 9–10 ms.
- 🎬 **Stage Manager**: pick the mode in *Settings → System → Stage Manager mode* or from the side-thumbnail context menu. Classic switches app sets; Smart tries to keep tools such as screen recorders and browsers opened from a work window floating; Free keeps the current layout by default. Click a side card to switch on purpose; hold Shift while clicking to tile side by side.
  - Hold Alt and click a Dock icon to launch it once without switching sets. Right-click a Dock icon or a single window thumbnail and choose "Always open this app floating" to remember it; cancel it in the same menu or remove it in Settings.
  - Inside a set, two windows tile left/right, three default to one main plus two side, four default to a 2×2 grid. Drag a divider to resize; it snaps near 1/3, 1/2 and 2/3. Double-click the divider to even it out; drag the center dot of a 2×2 grid to resize both axes. Drag a window's title bar into another cell to swap them.
  - Hover in the middle of a title bar and click "Solo" to temporarily enlarge a window; Esc or "Back to set" restores it. Right-click a divider or click "Layout" to swap sides, change the arrangement or reset. Clicking a member card in the sidebar opens it at its last solo size; the set card restores the whole set. Saved app sets remember layouts and ratios; adjustments made while Shift-tiling are kept for the current session only.
  - Smart mode judges by window type, size and where the click came from, so it may treat an ordinary link as a temporary action. Browsers control their own new tabs — MacDock only manages windows.
- 🪟 **Multi-window hover preview**: when an app has several windows open, hovering opens a frosted preview panel with one card per window (title + thumbnail); click a card to focus that window.
- 🗓️ **Menu Bar**: a working bar along the top edge — IME, Wi-Fi, Bluetooth, volume, tray icons, clock and weather, all reflecting real system state. Click the clock for Notification Center, click Control Center to adjust brightness and volume.
- 🎧 **[Dynamic Island](docs/island.md)** normally stays a thin line at the top of the main display; on hover it expands into a clock, media controls, focus timer and screen-recording controls. Integrates with MiniCode (keyboard/mouse handback, todo / approval / question cards, a persistent computer-control progress bar). Media, recording controls and the local MiniCode bridge can each be toggled in *Settings → System*.
- 🗂️ **Desktop file stack**: when desktop icons are hidden, the Dock automatically gains a "Desktop files" entry that shows the most recently added desktop files as live cards. Open the panel to browse all desktop files, search, sort, rename, or restore desktop icons in one click; the entry can be kept always visible in Settings.
- 🔔 **Notification Center & frosted banners**: grouped by app, scrollable, dismiss individual items with a swipe, plus "Clear all". New notifications appear as a banner in the top-right corner, pause while hovered, and clicking the body jumps to the source app.
- 📌 **Drag to reorder / drop to add / drag out to remove**: drag icons left and right to reorder with springy neighbors; drop a `.lnk` / `.exe` from the desktop onto the Dock to add it, drag it off the bar to remove it. Order is stored in `dock.json`.
- 🗑️ **Always-there Trash**: drop a file on it to move it to the system Recycle Bin (restorable, never permanently deleted); the lid opens as you hover and snaps shut with a squash-and-bounce when you drop.
- 🔁 **Auto-update**: checks the update manifest every 6 hours, shows a banner for new versions (once per version), verifies `sha256` after download, installs silently and rolls back to the previous version if the new one fails to start.
- 🛡️ **Taskbar on demand, restored on exit**: the Windows taskbar is hidden by default; switch back to the native taskbar with one click on the Dock or the menu bar. The Dock registers as an AppBar, so maximized windows end exactly at its top edge.
- 🖥️ **Maximize like full screen**: enable it in *Settings → System* and the Dock, menu bar and Dynamic Island hide when a normal app is maximized on the main display, reappearing when the pointer touches the screen edge. Off by default; genuinely full-screen apps are unaffected.
- ⚙️ **Settings take effect immediately**: appearance (dark / light / graphite / custom background image, opacity, icon size, magnification strength), per-item menu bar toggles, auto-start and card-column position — each change redraws on the spot, and writes to disk are debounced.

---

## 🖼️ Interface gallery

Real screenshots, all compressed from 4K originals (webp in the repo; originals are not stored here).

| Dock hover wave (largest under the cursor, falling off to both sides) | Stage Manager card column |
| :---: | :---: |
| ![Hover wave](docs/shot-hero-wave.webp) | ![Stage Manager](docs/shot-stage.webp) |

| Control Center (Wi-Fi / Bluetooth, brightness, volume, background apps) | Notification Center (grouped by app, scrollable) |
| :---: | :---: |
| ![Control Center](docs/panel-control.webp) | ![Notification Center](docs/panel-notif.webp) |

| Settings (grouped navigation on the left, one card per page on the right) | Dock close-up (small dot under running apps) |
| :---: | :---: |
| ![Settings](docs/shot-settings.webp) | ![Dock close-up](docs/strip-dock.webp) |

---

## 🧱 How the native bits work

| Capability | Approach |
|---|---|
| GPU-composited animation | Waves, bounce, drag reflow and Trash animations all run on the DirectComposition visual layer, changing only `RenderTransform` — no layout passes |
| DWM thumbnail mirroring | Minimize and restore take the window's "last frame" into a composed stand-in, so sucking in / growing back never flashes black |
| AppBar registration | The Dock's own height is deducted from the work area, so maximized windows stop at its top edge and are never covered |
| Real window grouping | Top-level windows are enumerated per exe and grouped by real process; clicking activates a real window, not a screenshot. Multi-monitor and virtual desktops follow real system state |
| Watchdog & restore | A separate watchdog process restores the taskbar and work area if the Dock process disappears, so a leftover AppBar never permanently shrinks the desktop |
| Native tray menus | Sends system messages to the original app to bring back its own context menu; apps that refuse forwarding fall back to a self-drawn menu |

Tech stack: `C# / WPF` · `net8.0-windows10.0.19041.0` · `Direct3D11` · `DirectComposition` (Vortice.D3D11 / Vortice.DirectComposition) · DWM thumbnail API · AppBar / Shell notifications.

---

## 📥 Requirements & installation

| Item | Requirement |
|---|---|
| OS | Windows 10 version 2004 (Build 19041) or later, or Windows 11 |
| Architecture | 64-bit x64 |
| Dependency | .NET 8 Desktop Runtime (x64), **not bundled** — the installer checks and prompts |
| Privileges | No admin required; installs to the current user's `%LOCALAPPDATA%\Programs\MacDockDesktop` |
| Installer | v1.0.15 · 11,735,156 bytes (11.19 MiB) |
| SHA-256 | `0b60cd002696f27878a66313b2f253a7aeaf7913e7aa5b11cfdcfc8f812ca9d7` |

1. **Install the .NET 8 Desktop Runtime**: download the .NET 8 Desktop Runtime (x64) from Microsoft; skip if already installed.
2. **Run the installer**: [download MacDock-Setup-1.0.15.exe](https://macdock-dl.oss-cn-heyuan.aliyuncs.com/MacDock-Setup-1.0.15.exe) (you can verify the sha256 above first). You may choose the install location and tick "Start with Windows", "Desktop shortcut" and "Start menu shortcut"; no admin rights are needed.
3. **The Dock appears at the bottom of the screen.**

**Exit**: right-click the Dock → "Quit Dock" — the Windows taskbar comes back immediately.
**Uninstall**: Windows Settings → Apps → Installed apps → MacDock → Uninstall.

Website <https://macdock.meinb.com/> · Community & feedback <https://macdock.meinb.com/join.html>

---

## 🔄 Auto-update

The client updates itself, so you never have to hunt for the installer again: every 6 hours it reads [update.json](https://macdock-dl.oss-cn-heyuan.aliyuncs.com/update.json) → shows a banner when a new version exists (once per version) → clicking the banner downloads and verifies `sha256`, discarding the file and trying the next mirror on mismatch → "Restart and update" installs silently and launches the new version → if the new version fails to start, it rolls back automatically.

Logs live in `%LOCALAPPDATA%\MacDockPrototype\`: `fly.log` (`update:` lines record update actions) and `setup.log` (every installer step).

---

## ⚠️ Known limitations

These are the real boundaries of the current release — written down rather than hidden:

- "Event paths" such as Win+D or an app minimizing itself get no Genie morph, only the system's own animation — one animation fewer beats two animations overlapping and misaligning.
- When a window frame cannot be captured (snapshot missing or stale), restore degrades to a simpler animation (placeholder block + correct landing rect).
- UWP / Store app windows are grouped by their host process, not one icon per tile.
- A few tray apps ignore forwarded context-menu messages (e.g. WeChat, Doubao); their tray menu is MacDock's self-drawn fallback.
- Development and testing happen on Windows 10 22H2 x64; Windows 11 is supported as required but not verified item by item, and AArch64 or older Windows 10 is unsupported.

---

## 🛠️ Building from source

```powershell
# Main app (requires the .NET 8 SDK)
cd prototype
dotnet build MacDockPrototype.csproj -c Release -r win-x64

# Build the installer (output: installer\dist\MacDock-Setup-<Version>.exe)
powershell -NoProfile -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version 1.0.15
```

`prototype\version.txt` holds the fixed local build version `1.0.0`; the public release version is injected into all three projects with `-Version` and never changes that file.

Packaging pitfalls and the post-build checklist (size, dependency size, payload self-check) are documented in [prototype/installer/BUILD-LOG.md](prototype/installer/BUILD-LOG.md) (in Chinese) — worth a skim before you start.

---

## 📄 License & third-party notice

This project is open source under the [MIT License](LICENSE).

> MacDock is an **independent third-party project with no affiliation to Apple Inc.**, and is not authorized, sponsored or endorsed by Apple. "macOS", "Mac" and "Apple" are trademarks of Apple Inc., referenced here only to describe interface similarity. This project contains no code or assets from Apple Inc.; third-party app icons and names appearing in screenshots belong to their respective owners and are shown only to demonstrate the program running.

If MacDock makes your Windows desktop a nicer place, a **⭐ Star** in the top-right corner is welcome.

> Developer & copyright: **the MacDock author** · Website [https://macdock.meinb.com](https://macdock.meinb.com/) · Community [join.html](https://macdock.meinb.com/join.html)
