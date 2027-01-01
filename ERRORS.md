# Resolved errors

## 2027-01-01 — A release took 4 to 8 minutes to show up in running apps

- Symptom: after a module release was published, apps offered it minutes later although they checked every 2 minutes and every check succeeded.
- Cause: three waits in a row. The Worker polled the module repositories once a minute and the workflow took 18 s more (16 to 84 s measured over 18 releases); `raw.githubusercontent.com/…/main/…` is cached for 5 minutes (`max-age=300`); then up to 2 minutes until the app's next check.
- Solution: nobody polls any more. GitHub webhooks tell the Worker about releases and catalog pushes, and it tells the connected apps (`UpdateListener`), which read the catalog by commit. Details: `docs/DEVELOPMENT.md`, *Catalog*.
- Avoid: a query string does not get around the cache of raw.githubusercontent.com (`?t=…` was still a `HIT`); only the address of a commit does. After reading a commit, do not go back to the `main` address for 10 minutes: it may still serve the older file and take the update away again.

## 2026-12-28 — The host grew to 730 MB private, 150 threads and 12,000 handles in two days

- Symptom: memory, threads and handles only went up; another 860 MB of Frameboise screenshots stayed mapped. The host alone, in a fresh profile, uses 66 MB in the notification area and 105 MB once its window was opened, so the host was not the cause.
- Cause: the process has one finalizer thread, shared by every module, and it was hung. Tamarillo (up to 0.7.1) tried the HEIC encoder through WPF at each start; the codec failed without leaving its lock, and the finalizer waited for that lock forever. Nothing with a finalizer (bitmaps, handles, threads, COM objects) was released any more, in any module. Details: `ERRORS.md` in the Tamarillo repository.
- Solution: Tamarillo no longer tries it, and has a test for it. Rule added to `docs/MODULES.md`, *Rules*.
- How to recognize it: threads that pile up in `GC.WaitForPendingFinalizers`, and one thread that `GetThreadWaitChain` shows on `CritSec: Abandoned`.
- Tried without gain: collecting and compacting after the window hides (102 MB before and after; the managed heap is only 8 MB).

## 2026-12-28 — One module could keep the whole app from starting, and a bad module update had no way back (0.8.2)

- Symptom: a module whose exception escaped on a background thread (or that crashed in native code) ended the host, again on every start. An update that failed to start left the module broken until the next release.
- Cause: modules share the host's process, and nothing remembered how the last starts ended. `ModuleManager.InstallAsync` deleted the replaced version before the new one had started.
- Solution: `StartGuard` journals each start for its first 60 s; after three crashes the module they point to is turned off (or, when none can be named, no module starts that time). `InstalledModule.Previous` keeps the replaced version until `TryActivate` succeeds; if it fails, `GoBack` restores it and `FailedVersion` keeps `RepairMissingAsync` from installing the failed one again.
- Avoid: only delete the old version of something after the new one has proven itself. An end without a recorded exception is not a crash by itself (Task Manager, power loss): it counts only in the middle of an activation or when Windows logged event 1000 for that process id.
- Related traps: on .NET Framework `Directory.Delete(path, recursive: true)` fails on a folder that contains a junction; delete the junction by itself first. Code loaded with `Assembly.LoadFrom` stays locked until exit even when its `Initialize` failed. A repair may install into the folder name of the version whose files went missing, so "is the old version still there?" has to be asked before installing; `StateStore.DeleteOrQueue` also refuses a folder that holds an installed version.

## 2026-12-24 — "Check for updates" keeps failing for 10 minutes although GitHub is reachable (0.6.3, 0.7.0)

- Symptom: every check ended after 60 s with `[Catalog] … No answer from raw.githubusercontent.com within 60 s.`, without the `[Network] … using IPv4` line. `netstat` showed the host in `SYN_SENT` to one dead IPv6 address after another, never trying IPv4. It worked again by itself 10 minutes after the first failure.
- Cause: `Ipv4Fallback` gave IPv4 a single second to answer. Missing it once counted as "nothing to switch to", and that answer was reused for 10 minutes, so every retry repeated the dead route. What delayed that one probe was not recorded (IPv4 answered 55 of 55 probes afterwards).
- Solution: IPv4 only has to answer before IPv6, not within a second (up to 8 s, so a lost packet is sent again), and a failed or timed-out request forgets the remembered route, so the next check probes again.
- Avoid: never keep a negative or inconclusive network answer after a request that relied on it failed.

## 2026-12-24 — Every module lost its own icon; update checks stopped

- Symptom: after a restart all modules showed the vector icon instead of their own image, and "Check for updates" stayed disabled. `host.log` said nothing at startup; the hourly check logged `UI thread exception` / `TaskCanceledException` from `CatalogClient.ReadAllAsync`.
- Cause: `raw.githubusercontent.com` publishes four IPv6 addresses and none answered from this network (IPv4 and other IPv6 hosts did). .NET Framework tries addresses one by one, about 20 s each, so the 60 s `HttpClient` timeout ran out before IPv4. That timeout arrives as `TaskCanceledException`, which `catch … when (!(ex is OperationCanceledException))` let through: no fallback to the saved catalog, state stuck on Loading, and no icons, because they load after the catalog.
- Solution: `CatalogClient.GetAsync` turns a timeout into `HttpRequestException` (only a real cancellation passes through); `Ipv4Fallback` probes both families and skips IPv6 for a host that only answers over IPv4; the first live load shows the saved catalog and cached icons before touching the network.
- Avoid: `HttpClient` timeouts are `OperationCanceledException`; check `cancellationToken.IsCancellationRequested` before treating one as a cancellation. `curl` working proves nothing here (it races IPv4 and IPv6): reproduce with .NET Framework's `HttpClient`.

## 2026-12-04 — Store: switching between Available and Installed tabs didn't update the module list

- Symptom: clicking between the Available and Installed tabs left the previous tab's modules on screen; switching to All and then to either tab updated the list.
- Cause: `ShellViewModel.Tab` called `RefreshLists()` → `_storeView.Refresh()` inside `using (_storeView.DeferRefresh())`. In WPF, `CollectionView.Refresh()` throws `InvalidOperationException` while refresh is deferred, which the `RadioButton.IsChecked` two-way binding silently swallowed. Switching to or from `All` still refreshed on `Dispose()` because `ApplyStoreSections()` mutated `GroupDescriptions` (marking the view dirty); switching between `Available` and `Installed` left `GroupDescriptions` unchanged, so `Dispose()` was a no-op and `RefreshEmptyState()` was skipped too.
- Solution: dropped `DeferRefresh()` in `ShellViewModel.Tab`. `ApplyStoreSections()` returns whether `GroupDescriptions` changed (which already refreshes `_storeView` once with the new filter); otherwise `RefreshIfChanged` refreshes `_storeView`, and `RefreshEmptyState()` runs after.
- Avoid: never call `CollectionView.Refresh()` inside its own `DeferRefresh()` block — mutate `GroupDescriptions`/`SortDescriptions`/`Filter` inside `DeferRefresh()`, or refresh outside it.

## 2026-11-24 — Catalog worker: /releases/latest misses module packages

- Symptom: the first seed of `tools/catalog-worker` recorded `luingry/smoothmice` with no package, so a new SmoothMice module release would never have dispatched the catalog sync.
- Cause: SmoothMice publishes app releases (`vX`) alongside module releases (`module-vX`). `GET /releases/latest` returns the newest app release, which has no `smooth-mice-x.y.z.zip` asset.
- Solution: poll `/releases?per_page=10` (still with ETags) and take the highest-versioned uploaded `<id>-<x.y.z>.zip` asset, the same rule as `newestRelease()` in `scripts/sync-catalog.mjs`. Never rely on "latest release" to find a module package.

## 2026-10-30 — winput-lan won't start: Windows Defender quarantined its app

- Symptom: the module stayed stopped. `host.log`: `Could not start Winput LAN` (`Win32Exception`: the file contains a virus or potentially unwanted software), then `Winput LAN executable not found: ...\modules\winput-lan\0.5.0\app\WinputLan.Hosted.exe` on every start.
- Cause: Defender flagged `WinputLan.Hosted.exe` as `Trojan:Win32/Bearfoos.A!ml` (cloud ML heuristic, false positive) at process start and quarantined both the package copy and the module's `data\winput-lan\runtime` copy. Not a host bug: `RepairMissingAsync` only checks the entry assembly, which was untouched (and a reinstall would just be quarantined again).
- Solution: WinputLan module 0.5.1 (WinputLan repo; details in its ERRORS.md) adds a `Blocked` state with restore instructions, falls back to whichever copy survived, and restarts by itself once the file is restored. On an affected machine: restore the file in Windows Security > Protection history (needs admin), or install 0.5.1.
- Diagnose: read the real `host.log` through a WMI-created process (see the 2026-10-23 entry), then `Get-MpThreatDetection` / `Get-MpThreat` (no admin needed) for the threat name and files.

## 2026-10-26 — Scrolling inside the host window jumped or overshot with SmoothMice running

- Symptom: with the SmoothMice module active, the mouse wheel in the SwissTechKnife window scrolled in big jumps / far past the intended distance.
- Cause: WPF's `ScrollViewer` scrolls a fixed step per `WM_MOUSEWHEEL` message (48 px, or `WheelScrollLines` items in item mode) and ignores `MouseWheelEventArgs.Delta`. SmoothMice, like any high-resolution wheel or precision touchpad, sends many small deltas (e.g. 7 of 120); each one scrolled the full step. Measured: 17 messages of -7 (about one notch) moved 816 px instead of 48 px.
- Solution: `Infrastructure/WheelScrolling` registers a class handler on `ScrollViewer` (installed in `App.OnStartup`) that scales the scroll with `Delta / 120`: exact pixels in pixel mode (accumulated on the requested offset, since `VerticalOffset` is stale until layout), and a carried remainder in item mode. Whole-notch deltas still use WPF's own path. Verified by raising `MouseWheelEvent` on a `ScrollViewer` with the built assembly: 17 x -7 now moves 47.6 px.
- Avoid: never assume WPF scroll controls honour the wheel delta; any new custom scroll control must handle fractional deltas itself.
- Update 2026-12-26: it came back in Frameboise, whose development host is a process of its own without the host's `WheelScrolling`. The class moved to the SDK and the theme's `ScrollViewer` style turns it on, so whatever merges `Theme.xaml` has it. The rule for handlers written by hand is in `docs/MODULES.md`, *Mouse wheel*; a test scrolls with the theme alone.


## 2026-10-23 — Module won't start: `Could not find a part of the path '...\modules\aq-tracker\0.31.0\AqTracker.Module.dll'` although the file is there

- Symptom: after a host self-update, aq-tracker failed on every start with `DirectoryNotFoundException`, yet the DLL was visible in `%LOCALAPPDATA%\SwissTechKnife` from a terminal.
- Cause: the Claude desktop app is an MSIX package, so every process started from it (agent shells, and any STK launched from them, plus its installer and relaunch) sees `%LOCALAPPDATA%` through package file virtualization: writes land in `%LOCALAPPDATA%\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\SwissTechKnife`. aq-tracker was installed by such an STK, so its files existed only in that virtual store. The STK that the 0.4.7 update relaunched ran outside the package, read the real profile, and found no module folder. From inside the package the shell showed the merged view, which hid the gap (the real `host.log` was invisible too).
- Solution: copied the module folder from the package's `LocalCache` into the real profile with a process started outside the package (`Invoke-CimMethod Win32_Process Create` + robocopy), then restarted STK the same way.
- Avoid: never launch the installed STK from a Claude session shell (`Start-Process`, `explorer.exe <exe>` both inherit the package); use `Win32_Process.Create` via WMI, or an isolated `STK_HOME` under `D:\`. To read the real profile from an agent shell, run the read through a WMI-created process too.
- 2026-10-26 recurrence (kiwindow 1.0.0, tamarillo 0.2.0): their folders were gone from the real profile and from `LocalCache`. On 10-24 an STK ran inside the container with the stale private `state.json` (no kiwindow; tamarillo 0.4.0 from dev work). Its startup `CollectGarbage` saw the merged `modules` folder and deleted every version folder that the stale state didn't list. Those deletes reached the real profile.
- Hardening: `CollectGarbage` skips the orphan-folder sweep when `state.json` is missing or `FileRedirection.IsRedirected` finds it resolved elsewhere (`GetFinalPathNameByHandle`). `GetCurrentPackageFullName` doesn't detect this case: these processes have no package identity. After each catalog load, `ModuleManager.RepairMissingAsync` reinstalls any installed module whose entry assembly is missing.

## 2026-10-23 — Store: empty state ("No modules yet" / "All installed") drawn over the module list

- Symptom: after switching store tabs, the empty-state panel sometimes stayed visible on top of the All tab's cards.
- Cause: the `Tab` setter ran `RefreshLists()` (which calls `RefreshEmptyState()`) inside `_storeView.DeferRefresh()`. While deferred, `ListCollectionView.IsEmpty` still reflects the previous filter, so `IsListEmpty` came from the old tab (e.g. an empty Available tab) and was never re-raised after the refresh landed.
- Solution: call `RefreshEmptyState()` again after the `using (DeferRefresh())` block. Never read `IsEmpty`/`Count` of a view inside its own `DeferRefresh` scope.

## 2026-10-19 — Host self-update design: avoid the micesmooth OTA failures

- Context: micesmooth's OTA (D:\Dev\micesmooth\ERRORS.md, 2026-10-01) lost the installer exit code (`%%ERRORLEVEL%%` in a .bat) and skipped waits (`timeout.exe` without a console / GNU `timeout` first in PATH), so setup ran while the app still held its files.
- Solution here: no batch file at all. The app starts the Inno installer directly (shell execute, so Inno raises UAC itself and `ExecAsOriginalUser` relaunches non-elevated). The installer's `[Code]` writes `/STKSIGNAL` = `started` only in the instance that installs (`IsAdmin` on the admin build: with UAC a non-elevated instance may run first), the app exits only after seeing it, and `InitializeSetup` polls the app's single-instance mutex (`/STKMUTEX`, up to 60 s, then 1 s for process teardown) before any file is replaced; `/CLOSEAPPLICATIONS` is the fallback. `DeinitializeSetup` writes `ok`/`failed` and relaunches `/STKAPP` either way, so the user is never left without the app. An installer that exits before `started` (UAC declined) is reported with its real exit code while the app keeps running. Downloads retry 3× and the hash is re-checked right before running.
- Testing: `scripts/test-host-update.ps1` runs the whole flow on a per-user `/DTestInstall` build with an isolated `STK_HOME` (which also isolates the single-instance mutex), driving the UI through UI Automation.

## 2026-10-19 — PowerShell 5.1 script fails to parse: `')' ausente na chamada do método` / garbled `→`

- Cause: Windows PowerShell 5.1 reads a `.ps1` without a BOM as ANSI, so UTF-8 characters (`→`, `—`, `ç`) in strings become multi-byte garbage that can break quoting.
- Solution: keep scripts ASCII-only (build non-ASCII UI strings with `[char]0xE7`), or save them as UTF-8 with BOM.
- Related trap: static `[regex]::Replace($s, $pattern, $evaluator, 1)` binds `1` to `RegexOptions` (IgnoreCase), not a count; use `[regex]::Match` + `Substring`, or an instance `Regex.Replace(input, evaluator, count)`.

## 2026-10-19 — Startup crash: `'{DependencyProperty.UnsetValue}' não é um valor válido para a propriedade 'Foreground'` / `Não é possível encontrar o recurso denominado 'Motion.Fast'`

- Symptom: the main window failed to load; the process stayed alive with no window (the exception was swallowed by the dispatcher handler).
- Root cause: theme files were siblings in one `MergedDictionaries` list. A `StaticResource` inside a style/template trigger or storyboard is resolved without the parent chain, so it cannot see keys from a *sibling* merged dictionary (`Tokens.xaml`).
- Solution: every theme file merges `Tokens.xaml` itself; `Shell.xaml` merges the whole `Theme.xaml`; `App.xaml` merges only `Brand.xaml` + `Shell.xaml`. A main-window load failure now shows a message and exits instead of lingering.
- Diagnose: `SwissTechKnife.exe --diag-resources` logs every resource that fails to resolve to `logs/host.log`.

## 2026-10-19 — Sample module projects: `Could not find a part of the path ...\samples\src\...`

- Cause: relative paths in `samples/Directory.Build.props` resolve from each project's folder, not from the props file.
- Solution: prefix with `$(MSBuildThisFileDirectory)`.

## 2026-10-19 — CS0120 on `FileMode` in a module view

- Cause: a control named `FileMode` (`x:Name`) shadowed `System.IO.FileMode`.
- Solution: don't name controls after BCL types (renamed to `FileTab`).

## 2026-10-19 — `XamlReader.Parse` of Brand.xaml: `DrawingGroup.Children` threw

- Cause: a `<StaticResource>` element reused a `DrawingGroup` as a child of another group.
- Solution: share a frozen `DrawingCollection` (`Brand.MarkShapes`) via `Children="{StaticResource ...}"`.

## 2026-10-19 — Status chips rendered as ovals

- Cause: `Radius.Pill` was 999. WPF does not clamp corner radii to half the element size; it scales oversized radii proportionally, which turns a short pill into an ellipse.
- Solution: chips have a fixed height (22) and `Radius.Pill` is half of it (11). Keep any pill radius ≤ half its height.

## 2026-10-19 — Accents corrupted in catalog.json ("animaÃ§Ã£o")

- Cause: editing the catalog through Windows PowerShell 5.1 JSON/text round-trips re-decoded UTF-8 text as ANSI in some steps.
- Solution: repaired with a Latin-1 → UTF-8 re-decode; edit and format JSON with Node (`JSON.parse`/`JSON.stringify(…, null, 2)`) or the app's own serializer, never with PS 5.1 `ConvertTo-Json`.
- Check: count `Ã`/`Â`/U+FFFD in the file (read as UTF-8) before committing.

## 2026-10-19 — Switch knob stuttered when toggled

- Cause: the switch's bound setter ran disk writes (state/settings), list refreshes (all cards regenerated) and module start/stop on the UI thread during the 220 ms knob animation.
- Solution: switches flip their visual state at once and run the real work via `AfterAnimation.Run` (260 ms later); list views refresh only when their membership actually changes.
## 2026-10-19 — Switch knob jumped at the end of the toggle (stutter, part 2)

- Symptom: after deferring the switch side effects, toggling still looked like a stutter. A per-frame trace (`STK_FRAMEDIAG=1`) showed the knob `TranslateTransform.X` stayed at 0 for ~200 ms and then jumped to 16, while the track color faded smoothly.
- Cause: VisualStateManager *generated* transitions (`GeneratedDuration`) do not interpolate properties of Freezable targets such as `TranslateTransform`/`ScaleTransform`; they only apply the new state at the end. Same for button/card press scale and the radio dot.
- Solution: explicit `VisualTransition From/To` storyboards animate the transforms (switch knob slide and press stretch, radio dot, button and card press). Animations also run at the display refresh rate (`FrameRate.MatchDisplay`, 74–75 Hz here) instead of WPF's fixed 60 fps.
- Prevention: any transform in a VSM state needs an explicit transition storyboard; verify motion with `STK_FRAMEDIAG=1` (it logs the knob position per frame and frame gaps).

## 2026-10-20 — Language combo box items read as "[pt-BR, Português (Brasil)]" to UI Automation
- Symptom: the language options showed correctly (`DisplayMemberPath`), but screen readers and UI Automation saw each item as `[pt-BR, Português (Brasil)]`.
- Cause: a `ComboBoxItem`'s accessible name comes from the item's `ToString()`, and the items were `KeyValuePair<string, string>`.
- Solution: bind the combo to small option classes (`LanguageOption`, `FrequencyOption`) whose `ToString()` returns the display text.
- Prevention: never use `KeyValuePair`/tuples as items of a selectable control; give options a class with a meaningful `ToString()`.

## 2026-10-20 — Self-update stuck on "Waiting for Windows permission to install…"
- Symptom: after confirming UAC the progress card stayed at 100 % forever. The installer log showed "App still running after 60 s", then it installed anyway and wrote the `ok` signal, but the old app neither exited nor reported a cancel.
- Cause: `Process.Start` (UseShellExecute + elevation) never returned, so the code never got to polling the signal file. Seen when the app ran inside another app's MSIX package container (launched from the Claude desktop app: the installer log's "Original Setup EXE" pointed into `Packages\Claude_…\LocalCache`).
- Solution: `HostUpdater.StartInstallerAsync` launches on its own background STA thread and polls the signal file while the launch is still pending; the launch result only matters when it fails (UAC declined → canceled) or the installer quits. `App.ExitForUpdate` also ends the process after 15 s if a module hangs the normal exit.
- Prevention: never make the update hand-off depend on a shell call returning; the installer's signal is the source of truth.

## 2026-10-20 — Self-update installer aborted: "Some applications could not be shut down"
- Symptom: the app exited for the update and came back on the old version; the record said `signal: failed`. Installer log: "RestartManager found an application using one of our files: SwissTechKnife", then "Some applications could not be shut down… Defaulting to Abort".
- Cause: the installer only waited for the app's mutex plus a fixed 1 s. The mutex is released in `OnExit`, but the process lives on a little longer (modules and the runtime tearing down). Restart Manager cannot close a process with no window, and with `/SUPPRESSMSGBOXES` the Abort/Retry/Ignore prompt defaults to Abort.
- Solution: `PrepareToInstall` in `installer/SwissTechKnife.iss` (it runs before Restart Manager) waits up to 30 s until `{app}\SwissTechKnife.exe` can be opened for writing, which means no process maps it any more. The app-side 15 s exit watchdog covers a process that never ends.
- Prevention: the installer that runs is the new version's, so installer-side waits fix updates from any older version. Never rely on a fixed sleep for "the process is gone".

## 2027-01-01 — Window position forgotten after exiting while hidden
- Symptom: `settings.json` had `"left": NaN, "top": NaN` and the window opened at the default place again.
- Cause: started in the notification area, the window is never shown, so `Left`/`Top` are still NaN when it closes, and `OnClosing` saved them over the good placement. Rare before; an automatic update of a hidden app does it every time.
- Solution: `MainWindow.OnClosing` keeps the saved placement when the window has no position.
- Prevention: a window that was never shown has no bounds; check before saving them.
