# Writing a module

Modules live in their own repositories. A module is a .NET Framework 4.8 WPF class library that implements `SwissTechKnife.Sdk.IModule`, packaged as a zip with a `module.json`, and listed in the host catalog.

## 1. Project

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net48</TargetFramework>
    <UseWPF>true</UseWPF>
    <AssemblyName>SmoothMice.Module</AssemblyName>
    <DebugType>embedded</DebugType>
  </PropertyGroup>
  <ItemGroup>
    <!-- Compile-only: the host provides the one shared copy at runtime. -->
    <Reference Include="SwissTechKnife.Sdk" HintPath="lib\SwissTechKnife.Sdk.dll" Private="false" />
    <None Include="module.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

Copy `SwissTechKnife.Sdk.dll` from a host build (or `dotnet pack src/SwissTechKnife.Sdk` and reference the package). SDK 1.x only grows additively.

## 2. Entry point

```csharp
public sealed class SmoothMiceModule : IBackgroundModule
{
    private IModuleContext _context;
    public void Initialize(IModuleContext context) => _context = context; // cheap, never block
    public void Start() { /* install hooks */ }                         // activation: startup only
    public void Stop() { /* remove hooks */ }
    public FrameworkElement CreateView() => new SettingsView(_context);  // created on first open, kept alive
    public void Dispose() { }
}
```

`IModuleContext` gives: `DataDirectory` (settings that survive updates), `InstallDirectory` (read-only), `Dispatcher`, `Log`, `Notify(...)` (host toast) and `ShowModulePage()`.
Implement `IModuleViewLifecycle` on the view (or its DataContext) to pause timers while hidden.

### Settings

If the module offers customization, implement `IModuleSettings.CreateSettingsView()` and set `"settings": true` in `module.json`. The host then shows a **Settings** tab next to **Description** in the module's details dialog (enabled modules only). Changes apply immediately; persist them under `DataDirectory`. See the Tamarillo module (github.com/luingry/Tamarillo).

Every enabled module has the Settings tab, because the host adds its own options at the top (see below); the module's view follows them.

### Notification-area icon

The Settings tab of every enabled module has a **Show icon in the notification area** switch (stored as `trayIcon` in the host state; on by default for a fresh install, kept across updates). When on, the host shows the module's icon (its tile, as in the app) in the notification area: left click opens the module page, double click opens the module's dedicated window (see below), right click opens a menu with **Open &lt;module&gt;** followed by the module's own commands. Implement `IModuleTrayMenu.CreateTrayMenuItems()` to provide them: it runs on the UI thread every time the menu opens (return new `MenuItem`/`Separator` instances each time; an on-demand module is activated for it). Never add an Exit/Close item: the module's enable switch in the host is what stops it, and disabling the module removes its icon. While any module icon is shown, closing the host window keeps the process running.

The host setting **Hide module icons in the notification area** (`hideModuleTrayIcons` in `settings.json`) overrides every module's switch without changing it: no module icon is shown, and the host icon's menu lists all installed modules (tile icon, name, enable switch) grouped into *Active* and *Inactive*. Clicking an active module opens its dedicated window, or its page when it has none; clicking an inactive one shows its details. `IModuleTrayMenu` items are not shown in that mode.

A module whose icon should say something (a battery level, a count) implements `IModuleTrayIcon` (0.7.0): `CreateTrayImage(size)` returns the image at that pixel size (null = the tile), `TrayToolTip` one line of up to 63 characters, and raising `TrayIconChanged` on the UI thread makes the host read both again. The switch, clicks and menu stay the host's. The interface is found on the running instance, so use it with `activation: startup`; before the module starts, the tile is shown.

If the module has a dedicated window of its own (besides its page in the host), implement `IModuleWindow.ShowWindow()` and set `"window": true` in `module.json`. Double-clicking the module's notification-area icon then calls `ShowWindow` (on the UI thread; an on-demand module is activated for it) instead of opening the host: create the window if needed, show it and bring it to the front. A single click still opens the module page, once the double-click time has passed. Modules without a window keep the immediate single-click behavior.

## 3. module.json

```json
{
  "id": "smooth-mice",
  "version": "3.0.0",
  "entryAssembly": "SmoothMice.Module.dll",
  "entryType": "SmoothMice.Module.SmoothMiceModule",
  "sdkVersion": 1,
  "activation": "startup",
  "loadMode": "memory"
}
```

| Field | Values |
|---|---|
| `activation` | `onDemand` (default): created when the page is first opened. `startup`: created with the host; `IBackgroundModule.Start` is called. |
| `settings` | `true` when the entry type implements `IModuleSettings` (shows the Settings tab without loading the module first). |
| `window` | `true` when the entry type implements `IModuleWindow` (double-clicking the tray icon opens the module's own window). |
| `loadMode` | `memory` (default): assemblies are read into memory, files are never locked, uninstall/update apply at once. An update of a loaded module stops and disposes the old instance, loads the new version side by side (the old code stays mapped, unused, until exit) and recreates the instance and its open page without restarting the host. `file`: `Assembly.LoadFrom`, for code that needs `Assembly.Location` or native side-by-side DLLs (WebView2). File changes then apply after a restart. |

The replaced version stays on disk until the new one has started once. If `Initialize` or `Start` of the new version throws, the host puts the previous version back on the same `DataDirectory` (at once, or after a restart when the new version is `file`), tells the user, and does not install that version again by itself; the user still can. So the previous version must be able to read what a newer one wrote before failing.

## 4. Package and catalog

Zip the build output (no `SwissTechKnife.Sdk.dll`), `module.json` at the root. Publish it (e.g. GitHub release asset) and add/update the entry in the host's `catalog/catalog.json`:

```json
{
  "id": "smooth-mice", "name": "SmoothMice", "tagline": "…", "description": "…",
  "version": "3.0.0",
  "icon": "<24×24 stroke path>", "accent": "#F2A65A",
  "iconImage": "icons/smooth-mice.png", "iconBackground": "#ECE6DD",
  "package": "https://github.com/luingry/SmoothMice/releases/download/v3.0.0/smooth-mice-3.0.0.zip",
  "sha256": "<lowercase hex>", "size": 123456
}
```

### Automatic catalog updates

After the first entry is in the catalog, run `npm run webhooks` in `tools/catalog-worker` once, so GitHub announces the module's releases right away. From then on new versions reach every install on their own: the module repository only publishes a GitHub release with a `<id>-<x.y.z>.zip` asset (any tag name; the module repositories do it from CI when the version changes on `main`). The **Sync catalog** workflow (`.github/workflows/sync-catalog.yml`, started by `tools/catalog-worker`, with a 15-minute cron as a fallback) runs `scripts/sync-catalog.mjs`, which reads the releases of each module's GitHub `homepage` (this repository for a module without one), and for a newer version checks the package's `module.json` (same id and version) and commits `version`, `package`, `sha256`, `size` and a release-notes entry to `main`. What is published stays: a file that changed under its version and URL, or a newest release older than the catalog version, is refused with an error (publish a new version; `--allow-downgrade=<id>` accepts an older one on purpose). The repository must be public so installs can download the package.

Release notes for the catalog come from an optional `releaseNotes` list in the package's `module.json`, same shape as the catalog's without the date (`[{ "version": "1.2.0", "notes": ["…"] }]`, English, one sentence per change; the host ignores the field). Only the entry for the released version is used; without one, the bullet lines of the GitHub release body are.

`releaseNotes` is a list of `{ "version", "date": "yyyy-MM-dd", "notes": ["…"] }` (English, one sentence per change): the details dialog shows them in **Release notes** (up to the current version, marked **Current**), and the update confirmation shows the versions being installed. `iconImage` (put it in `catalog/icons/`) is the module's own icon and replaces the vector `icon` once loaded; it is cached for offline use and refreshed once per session. It must be a 256×256, fully opaque, full-bleed square (rule and tool in `docs/DESIGN_SYSTEM.md`, *Icons*): the host fills the whole tile with it and rounds the corners, so a margin or a plate of its own shows as a border. `iconBackground` is its edge color. An entry without `package`/`sha256` shows as **Coming soon**. The host verifies SHA-256, extracts into a staging folder, validates `module.json` (id, version, entry, SDK) and only then swaps it in. A newer catalog `version` shows **Update available**. `minHostVersion` (optional, `x.y.z`) is the oldest SwissTechKnife that can run that package, e.g. when it implements a newer SDK interface such as `IModuleWindow` (0.5.1): older hosts (from 0.5.2) show **Requires SwissTechKnife x.y.z** and do not install, update or repair it. The sync workflow keeps the field as it is, so set it by hand in `catalog/catalog.json` when a module starts needing a newer host.

### Releases kept

Only the **3 most recent releases** stay available on GitHub, in this repository and in every module's. `scripts/prune-releases.ps1` is the one implementation of the rule:

- It runs only after a release was published. A module's release workflow ends with a job of its own, so a failed cleanup never undoes or blocks a release, and the next one tries again:

  ```yaml
  prune:
    needs: release   # the job that publishes
    runs-on: ubuntu-latest
    permissions:
      contents: write
    steps:
      - uses: luingry/SwissTechKnife/.github/actions/prune-releases@main
  ```

  The host's releases are published from a PC, so `scripts/publish-host.ps1` calls the script itself.
- Three releases always have a place among the 3: the newest, the one GitHub marks as **Latest** (`releases/latest` feeds the apps' own update checks and the README links) and the one the published catalog downloads from (it can lag behind a new release). The most recent others fill what is left. A repository with two kinds of release, such as SmoothMice (`vX` and `module-vX`), still keeps 3 in total.
- Deleting a release deletes its files and notes for good. **Git tags stay**, so the source of every version can still be built.
- Drafts are neither counted nor deleted. A published pre-release counts like any other release.
- Nothing may link to a fixed version's download, except the catalog: READMEs and update checks use `releases/latest`.

`powershell -File scripts/prune-releases.ps1 -Repo <owner>/<repo>` lists what would be deleted, and deletes only with `-Apply`. `scripts/test-prune-releases.ps1` checks the rule against a fake `gh`.

## 5. Rules

- Use only design-system keys (`docs/DESIGN_SYSTEM.md`); no native-looking controls, no hard-coded colors.
- Updates can install on their own, at any moment the module's page is not open, even while it works in the background: save state as it changes and make `Dispose` safe halfway through a job.
- The module shares the host process: never block the UI thread, never call `Environment.Exit`, catch your own background exceptions, release hooks/handles in `Stop`/`Dispose`. `Dispose` must leave nothing running (timers, threads, windows, static event handlers, child processes): an update disposes the instance and starts the new version in the same process.
- An exception that escapes on a background thread, or a native crash, ends the host. After three of those within a minute of starting, the next start turns off the module they point to (its settings are kept) and tells the user.
- Do not bundle another copy of the SDK or of WPF/.NET assemblies.
- The finalizer thread is shared too: if it hangs, no module's bitmaps, handles or threads are released any more. Do not save through a third-party WIC encoder (`BitmapEncoder.Create` with a container such as HEIF) in the host process without testing that `GC.Collect` + `GC.WaitForPendingFinalizers` still returns afterwards; the Store's HEIF encoder hangs it (`ERRORS.md`, 2026-12-28).
- Single-instance, tray icon, auto-start and updates belong to the host: remove them from the app when converting it. While any `IBackgroundModule` is active, closing the host window keeps the process in the notification area (a one-time hint explains why), so hooks and shortcuts keep working.
- Local testing from a module's own repository: build its package to `<repo>/artifacts/<id>-<version>.zip` next to this repo; `scripts/pack-modules.ps1` adds it to the local feed for a catalog entry with that id and version.

### Mouse wheel (required)

SmoothMice, touchpads and high-resolution wheels turn one notch (120) into dozens of messages with a small `Delta`. Code that moves one step per message jumps far past the target. Every module, and its development host or standalone app, must follow the delta:

- **`ScrollViewer`** (and `ListBox`, `ComboBox`, `TextBox`...): nothing to write. Merging `Theme/Theme.xaml` of the current SDK turns on `WheelScrolling` for the whole process. Refresh the module's `lib/SwissTechKnife.Sdk.dll` before starting. An app without the theme calls `WheelScrolling.Install()` at startup. In a module package, do not call it: the host already did, and older hosts do not have it.
- **Continuous handlers** (zoom, pan, resize): in proportion, e.g. `Math.Pow(step, e.Delta / 120.0)`. Never only the sign of `Delta`.
- **Step handlers** (next item, one more pixel): add up the whole `Delta` as an integer, act once per 120, keep the remainder, and drop it when the direction changes:

```csharp
if (Math.Sign(e.Delta) != Math.Sign(_wheel)) _wheel = 0;
_wheel += e.Delta;
int notches = _wheel / 120;
_wheel -= notches * 120;
```

- **Test it**: 15 messages of 8 must do exactly what one of 120 does.

## 6. README

Every module repository uses the same README, written for the person who will use the tool. [Kiwindow](https://github.com/luingry/Kiwindow) is the reference. In this order:

1. Centered header: logo (112 px), name, one bold sentence with the benefit and one plain sentence below it.
2. Badges, `flat-square`: release (in the module's accent color), SwissTechKnife module, Windows, runtime, interface language, license when there is one.
3. Navigation line: download or install, how it works, SwissTechKnife module, for developers.
4. A current screenshot, with made-up data and an `alt` that describes it.
5. **Why**: the problem in two or three sentences, then the benefits as short bullets.
6. **Getting started**: numbered steps from the download to the first result.
7. **How it works**: a "You want to… | Do this" table, then one section per feature that needs it.
8. **SwissTechKnife module** (when there is also a standalone app), **Where your data lives**, **Good to know**, **Requirements**.
9. **For developers**: the few commands to build and links to `docs/` and `ERRORS.md`. Anything longer goes to `docs/DEVELOPMENT.md`.
10. **License**.

`README.md` is in English. When there is a Portuguese version, it is `README.pt-BR.md`, each links to the other in the navigation line, and both change together.

Use the names shown in the interface, in bold; when the interface is only in Portuguese, keep its names and explain them where they are not obvious. When a change makes the README or its screenshot wrong, update them in the same change.

## Conversion notes

| App | Notes |
|---|---|
| SmoothMice | `activation: startup` + `IBackgroundModule` for the `WH_MOUSE_LL` hook and scroll worker. Its settings move to `DataDirectory`. The host's single-instance guard replaces the app's. Its own WPF theme is replaced by the SDK theme. |
| Winput LAN | Same supervised-process design as SmoothMice (`--hosted`), so WebView2 lives only in the child process and the module keeps `loadMode: memory`. No UAC on host start: the module launches an elevated scheduled task only when the user enabled admin control (one UAC on that click; the elevated copy lives in Program Files) and asks for the firewall rule on request. Details: `docs/SWISSTECHKNIFE.md` in its repository. Uninstalling the module cannot remove the task, the Program Files copy or the firewall rules (needs elevation; the SDK has no uninstall hook). |
| VDGET | Module lives in `vd-get/stk`. The native page replaces `index.html`; the unchanged Python backend (`servidor.py`, `sniffer.py`) ships under `backend/` and runs hidden in a kill-on-close job, configured by `VDGET_*` environment variables (port, idle exit, data folder). `activation: onDemand`: started when the page opens, closes itself after 3 idle minutes. Needs Python 3 on the machine. |
| AQ Tracker | Supervised process (`--hosted`): keeps SQLite, System.Text.Json 8 and the Codex app-server out of the host. Data in the module folder (copied once from `%APPDATA%\AqTracker`); the Claude token file stays shared with the standalone app because refresh tokens rotate. The module page replaces the tray menu. |
| Basilisk Battery | Lives in `razer-bzlskv3pro-battery-tracker/module`: a C# port of the native tray app's HID protocol and icon, in-process (`activation: startup`, `loadMode: memory`). One background thread sleeps between reads (30 s); device and resume events wake it. First user of `IModuleTrayIcon` for the live percentage. |
| Frameboise | Lives in `Frameboise`: a module from the start (`activation: startup`, `loadMode: memory`), with a Rust `frameboise-engine.exe` in the package that runs only while it records or reads text. |
| Pomegrid | The module is one page that opens `Pomegrid.exe`, the same window as the standalone app (`activation: onDemand`). A Windows service keeps the sizes and a DLL in File Explorer shows them; both go to Program Files when the user turns them on in that window. `Dispose` closes the window so its files are free. Removing the module leaves the service: it is removed in the settings of Pomegrid. |
