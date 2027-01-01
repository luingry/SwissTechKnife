<p align="center">
  <img src="assets/brand/png/logo-256.png" alt="SwissTechKnife logo" width="128" height="128" />
</p>

<h1 align="center">SwissTechKnife</h1>

<p align="center">
  <strong>All your Windows utilities in one place.</strong><br />
  Install only what you use, and turn each tool on or off whenever you want.
</p>

<p align="center">
  <a href="https://github.com/luingry/SwissTechKnife/releases/latest"><img src="https://img.shields.io/github/v/release/luingry/SwissTechKnife?style=flat-square&label=release&color=E8743C" alt="Latest release" /></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square&logo=windows&logoColor=white" alt="Windows 10 | 11" />
  <img src="https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?style=flat-square" alt=".NET Framework 4.8" />
  <img src="https://img.shields.io/badge/languages-English%20%7C%20Portugu%C3%AAs-555?style=flat-square" alt="English | Português" />
</p>

<p align="center">
  <a href="https://github.com/luingry/SwissTechKnife/releases/latest"><b>⬇ Download for Windows</b></a>
  &nbsp;·&nbsp;
  <a href="#modules">Modules</a>
  &nbsp;·&nbsp;
  <a href="#getting-started">Getting started</a>
  &nbsp;·&nbsp;
  <a href="#for-developers">For developers</a>
</p>

<p align="center">
  <img src="docs/preview.png" alt="SwissTechKnife module store" width="780" />
</p>

## What it is

SwissTechKnife is a lightweight app that brings many tools together as **modules**. Instead of installing and maintaining a separate program for every little thing, you pick the modules you want from a list and they run inside SwissTechKnife, with the same look and the same settings.

- **Lightweight.** A small Windows app that starts fast; modules only load when you enable them.
- **Modular.** Install, enable, disable and remove tools one by one, without touching the rest.
- **Always up to date.** SwissTechKnife and its modules update from inside the app, and you decide when.
- **Private by design.** Everything runs on your computer.

## Modules

| Module | What it does |
|---|---|
| **[SmoothMice](https://github.com/luingry/smoothmice)** | Smooth mouse scrolling across Windows, with per-app profiles and an option to step aside in games. |
| **[Tamarillo](https://github.com/luingry/Tamarillo)** | Hold Ctrl + Alt + Shift while dragging files and pick what to do from a wheel: convert, resize, compress, recognize text and more. |
| **[Frameboise](https://github.com/luingry/Frameboise)** | Screenshots with a real annotation editor, scrolling ones included, plus video and GIF recording. |
| **[Clicket](https://github.com/luingry/Clicket)** | Record the keyboard and mouse once and replay it with one key, exactly as you did it. |
| **[Kiwindow](https://github.com/luingry/Kiwindow)** | Save where every window sits across your monitors and put them all back with one click, reopening what is closed. |
| **[Pomegrid](https://github.com/luingry/Pomegrid)** | The size of every folder in File Explorer, a map of what takes the space, and search on every disk. |
| **[Winput LAN](https://github.com/luingry/WinputLan)** | One mouse and keyboard for several PCs on your local network. |
| **[Cachalot](https://github.com/luingry/Cachalot)** | Paste a link, get the file: videos, music, photos, galleries and torrents from more than 1,800 sites. |
| **[AQ Tracker](https://github.com/luingry/aq-tracker)** | Codex and Claude quotas always in sight, in a floating widget. |
| **[PadTide](https://github.com/luingry/padtide)** | The battery of your GameSir Nova 2 Lite, always in sight. |
| **[Basilisk Battery](https://github.com/luingry/razer-bzlskv3pro-battery-tracker)** | The battery of your Razer Basilisk V3 Pro, in the notification area. |

New modules show up in the list automatically as soon as they're published.

## Getting started

1. Download and run the installer, `SwissTechKnife-<version>-setup.exe`.
2. Open SwissTechKnife and go to **Modules**.
3. Point at the module you want and click **Install**, or click its card to read about it first. Once it is enabled, clicking the card opens it.
4. It appears in the sidebar under **Your modules**. Click it to open.

Use the switch on a module's card to **enable or disable** it without uninstalling. If a module has options, they're in the **Settings** tab of its window, and the **Release notes** tab shows what changed in each version.

## Settings

Click the gear at the bottom of the sidebar:

- **Language:** English (default) or Português (Brasil). The change applies instantly.
- **Check for updates:** right away (default, new versions show up seconds after they come out), daily, weekly, monthly or never. You can also check by hand, in Settings or next to the version in the title bar. Modules have their own check button when the option isn't "right away"; otherwise it only shows up when there's an update.
- **Install updates automatically:** new versions of SwissTechKnife and of your enabled modules are installed as they come out. Each module has the same option in its own **Settings** tab, in case you want it different there.
- **Start with Windows:** SwissTechKnife opens on its own when you sign in.
- **Hide to the notification area on close:** closing the window keeps your modules running. To quit for good, right-click the icon near the clock and choose **Exit**.
- **Hide module icons in the notification area:** removes every module icon from near the clock. Right-click the SwissTechKnife icon instead: installed modules are listed there with their icons, grouped into active and inactive; click one to open it, or flip its switch to enable or disable it.

## Updates

SwissTechKnife and its modules update from inside the app. When a new version is available you see what changed and choose when to update; everything else is automatic.

If you'd rather not be asked, turn on **Install updates automatically**. A module is never updated while you have it open or while it is disabled, and SwissTechKnife waits until you aren't using its window before it closes and reopens. A green dot next to a version means it was updated on its own: open the module, or click the version, to see everything that changed since the one you had.

Click the version number next to the title to see what's new in the version you're running, or the arrows button beside it to check for a new SwissTechKnife right away. When there is one, its button takes that place. The icon near the clock is always there while SwissTechKnife runs.

## Privacy and security

- Everything runs on your computer. The app only goes online to check for new modules and updates, and to download them.
- Every module and update is verified before it's installed: if the downloaded file isn't exactly the one that was published, it's rejected and nothing changes.
- Uninstalling a module removes its files right away. Its preferences are kept, in case you install it again.

## Requirements

Windows 10 or 11, 64-bit.

## For developers

- [Development, builds and releases](docs/DEVELOPMENT.md)
- [Building a module](docs/MODULES.md)
- [Design system](docs/DESIGN_SYSTEM.md)
