# Development

Windows host for modular apps: the user picks which modules to install, enable, disable or remove; every module runs inside the same lightweight host and shares one design system.

- **Stack:** WPF on .NET Framework 4.8 (ships with Windows: no runtime to bundle). Host binaries ≈ 250 KB, installer ≈ 2.5 MB.
- **Startup:** first paint before any disk/network work, multicore JIT profile, ngen at install.
- **Reliability:** SHA-256-verified packages, staged installs, atomic state writes with `.bak` fallback, offline catalog cache, single instance, faulty modules are contained and reported, a failed module update goes back to the version before, and a module that keeps crashing the app at startup is turned off (`StartGuard`, journal in `start-guard.txt`).

## Layout

| Path | What |
|---|---|
| `src/SwissTechKnife` | Host app (shell, store, module runtime, settings, self-update UI) |
| `src/SwissTechKnife.Sdk` | Module contract + design system (`Theme/`) referenced by module repos |
| `src/SwissTechKnife.Core` | Catalog, install state, package installer, host updater (no UI) |
| `samples/` | Sample modules used to exercise the host |
| `catalog/catalog.json` | Published module catalog (+ `icons/`) |
| `assets/brand` | Logo rasters generated from `src/SwissTechKnife/Theme/Brand.xaml` |
| `docs/` | [Design system](DESIGN_SYSTEM.md) · [Writing a module](MODULES.md) |

## Build

```powershell
powershell -File scripts/build.ps1              # feed + build + tests
node --test scripts/sync-catalog.test.mjs       # catalog sync script
powershell -File scripts/build.ps1 -Installer   # + artifacts/installer/SwissTechKnife-<ver>-setup.exe (Inno Setup 6)
powershell -File scripts/render-brand.ps1       # after editing the logo
```

Run: `src/SwissTechKnife/bin/Release/net48/SwissTechKnife.exe`.

User data lives in `%LOCALAPPDATA%\SwissTechKnife` (`modules/`, `data/<module>/`, `state.json`, `settings.json`, `logs/host.log`).
`STK_HOME=<folder>` runs the app with an isolated profile (and its own single-instance mutex) for testing. `STK_FRAMEDIAG=1` logs animation frame gaps.

## Localization

The host UI ships in English (default) and Brazilian Portuguese; users pick the language in Settings and the whole UI switches immediately (saved as `language` in `settings.json`).

- Every string lives in `src/SwissTechKnife.Core/Strings.cs`, one table per language. Add each key to both tables: the tests fail on a missing translation, and a missing key falls back to English at runtime.
- XAML: `Text="{infra:Loc Key}"` (a one-way binding, so it works in setters and follows language changes).
- Code: `Strings.Get("Key")` / `Strings.Format("Key", args)`. Text a view model builds in code must be raised again on `Strings.LanguageChanged`.
- Catalog text (names, taglines, descriptions, release notes) is English only.

## Catalog

The app reads the published `catalog/catalog.json` of this repository (raw GitHub URL), cached for offline use. Before anything is cached, the copy bundled next to the exe (`feed/catalog.json`, written by `scripts/pack-modules.ps1`) is the fallback. Override with `"catalog"` in `settings.json` or the `STK_CATALOG` environment variable (path or https URL).

The catalog, packages, installers and icons are only fetched over https. A catalog on this computer (a path, or `http://localhost`) may also name local files and `http://localhost` addresses. Downloads stop at the catalog's `size`, and at 512 MB in any case.

Pushing `catalog/catalog.json` is what announces new modules and updates. Running apps do not ask for it, they are told:

1. A module's release reaches the Worker in `tools/catalog-worker` through a GitHub webhook, and it starts the **Sync catalog** workflow, which commits the catalog.
2. The push reaches the same Worker, which sends the commit to every connected app (`UpdateListener`, one idle WebSocket per app).
3. The app reads the catalog from that commit's raw address. The address of `main` is not used for 10 minutes after an announcement: GitHub may serve its previous file for 5 minutes.

Checks with the catalog's ETag remain as a safety net: hourly while connected, every 2 minutes while not. All of this is the default, **Right away**; with any other frequency in Settings, or another catalog, the app keeps no connection and only checks when due.

The Worker only names a commit. It could name one from a fork of this repository (GitHub serves those under the same address), so whoever controls the Worker controls the catalog: protect the Cloudflare account and `WEBHOOK_SECRET` like write access to `main`.

## Self-update

The catalog's `"host"` entry advertises the latest SwissTechKnife:

```json
"host": {
  "version": "0.4.0",
  "installer": "https://github.com/luingry/SwissTechKnife/releases/download/v0.4.0/SwissTechKnife-0.4.0-setup.exe",
  "sha256": "<64 hex>",
  "size": 2461961,
  "releaseNotes": [ { "version": "0.4.0", "date": "2026-10-20", "notes": [ "..." ] } ]
}
```

When a check finds a newer version, a toast and a badge in the title bar say so, and Settings shows a notice. Clicking the badge, or *Update* in Settings, shows the notes, downloads the installer to `%LOCALAPPDATA%\SwissTechKnife\downloads`, verifies SHA-256 (again right before running it) and starts it with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /STKUPDATE …`. The installer (`[Code]` in `installer/SwissTechKnife.iss`) writes a signal file once it runs elevated, the app then exits, the installer waits for the app's mutex, installs, and relaunches the app (success or failure). The next start reads `downloads/host-update.json` and reports the outcome; on failure the installer log path is shown.

### Automatic updates

With **Install updates automatically** on (`autoInstallUpdates` in `settings.json`), `ShellViewModel.AutoInstallAsync` installs what a check found, modules first and SwissTechKnife last. The rules live in `AutoUpdate` (Core):

- A module follows the setting until its own switch differs from it (`autoUpdate` in `state.json`). Disabled modules and versions that failed to start on this PC are skipped.
- A module whose page or details are open waits, and SwissTechKnife waits until its window is hidden, minimized or inactive for 5 minutes. What waits is looked at again every 2 minutes; a failed download after 30.
- SwissTechKnife tries each version on its own only once (`autoUpdateTried`), so an installer that fails or a declined Windows prompt cannot loop. It comes back the way it was: hidden, minimized or without taking the focus (`reopenAs`).
- `updatedFrom` keeps the version before the automatic updates not seen yet. It is the green dot; the popup shows the notes of every version since then and clears it.

## Releasing

1. Bump `<Version>` in `Directory.Build.props` and commit.
2. `powershell -File scripts/publish-host.ps1 -Notes "Nota 1.", "Nota 2."` builds the installer, creates the GitHub release `v<version>`, checks the served file's hash, deletes the releases past the 3 most recent ([Releases kept](MODULES.md#releases-kept)) and writes the catalog `"host"` entry.
3. Module packages whose catalog `package` is a local file name: upload them to the release (`gh release upload`) and set the absolute URL, `sha256` and `size` in `catalog/catalog.json`.
4. Commit and push `catalog/catalog.json`: running apps show the update within seconds.

`powershell -File scripts/test-host-update.ps1` runs an end-to-end update from a local feed (per-user test install, no UAC).
