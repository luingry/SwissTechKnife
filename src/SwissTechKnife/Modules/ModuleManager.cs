using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SwissTechKnife.Core;
using SwissTechKnife.ViewModels;

namespace SwissTechKnife.Modules
{
    /// <summary>
    /// Merges catalog and install state into <see cref="Items"/> and performs install, update, enable,
    /// disable and uninstall. UI-thread only (file and network work is awaited off-thread).
    /// </summary>
    public sealed class ModuleManager
    {
        private const string Source = "Modules";
        private readonly HostPaths _paths;
        private readonly StateStore _state;
        private readonly CatalogClient _catalog;
        private readonly PackageInstaller _installer;
        private readonly ModuleRuntime _runtime;
        private readonly IconCache _icons;
        private readonly StartGuard _guard;

        public ModuleManager(HostPaths paths, StateStore state, CatalogClient catalog, PackageInstaller installer, ModuleRuntime runtime, StartGuard guard)
        {
            _guard = guard;
            _paths = paths;
            _state = state;
            _catalog = catalog;
            _installer = installer;
            _runtime = runtime;
            _icons = new IconCache(paths);
        }

        public ObservableCollection<ModuleItem> Items { get; } = new ObservableCollection<ModuleItem>();

        public CatalogResult LastCatalog { get; private set; }

        /// <summary>Raised after any change that can move an item between lists.</summary>
        public event EventHandler Changed;

        /// <summary>Raised before an update replaces a loaded module's code: release its views.</summary>
        public event EventHandler<ModuleItem> Reloading;

        /// <summary>Raised after an update replaced a loaded module's code (the new version may be active).</summary>
        public event EventHandler<ModuleItem> Reloaded;

        /// <summary>An update did not start and the version before it is back; the argument is the message for the user.</summary>
        public event Action<string> WentBack;

        /// <summary>The modules were left stopped after repeated crashes, until <see cref="ActivateStartupModules"/>.</summary>
        public bool IsPaused { get; set; }

        public ModuleRuntime Runtime => _runtime;

        /// <summary>Assigned to every item; the shell owns enable/disable (navigation, notices).</summary>
        public Action<ModuleItem, bool> ToggleHandler { get; set; }

        /// <summary>Set by the shell, for every item: <see cref="ModuleItem.ChecksRightAway"/>.</summary>
        public Func<bool> ChecksRightAway { get; set; }

        /// <summary>Set by the shell: the SwissTechKnife setting, for modules whose own switch was not touched.</summary>
        public Func<bool> AutoUpdateDefault { get; set; }

        /// <summary>Assigned to every item: the module's own "install updates automatically" switch.</summary>
        public Action<ModuleItem, bool> AutoUpdateHandler { get; set; }

        public ModuleItem Find(string id) => Items.FirstOrDefault(i => i.Id == id);

        /// <summary>Shows installed modules immediately (works offline, before the catalog arrives).</summary>
        public void LoadInstalled()
        {
            foreach (InstalledModule installed in _state.Modules)
            {
                GetOrAdd(installed.Id).Installed = installed;
            }
            RaiseChanged();
        }

        public void ActivateStartupModules()
        {
            IsPaused = false;
            foreach (ModuleItem item in Items.Where(i => i.IsEnabled && i.StartsWithHost).ToList())
            {
                TryActivate(item);
            }
        }

        /// <summary>
        /// Loads the catalog. The first live load of a session shows the saved catalog and its icons right away, so a slow
        /// or failing network never leaves the modules without them.
        /// </summary>
        /// <param name="live">False = use the saved catalog (no network) because an update check is not due.</param>
        public async Task RefreshCatalogAsync(Uri catalogUri, bool live, CancellationToken cancellationToken)
        {
            if (live && LastCatalog == null)
            {
                CatalogResult saved = await _catalog.TryLoadSavedAsync(catalogUri, cancellationToken);
                if (saved != null)
                {
                    ApplyCatalog(saved, refreshIcons: false);
                }
            }
            CatalogResult result = live
                ? await _catalog.LoadAsync(catalogUri, cancellationToken)
                : await _catalog.LoadCachedAsync(catalogUri, cancellationToken);
            ApplyCatalog(result, refreshIcons: result.Error == null);
        }

        /// <summary>
        /// Periodic check. False when the catalog did not change: nothing is touched, so it costs no UI work.
        /// Throws when the source is unreachable, leaving the modules as they are.
        /// </summary>
        public async Task<bool> CheckCatalogAsync(Uri catalogUri, CancellationToken cancellationToken)
        {
            CatalogResult result = await _catalog.CheckAsync(catalogUri, cancellationToken);
            if (result == null)
            {
                return false;
            }
            ApplyCatalog(result, refreshIcons: true);
            return true;
        }

        /// <summary>The update service named the commit that holds the current catalog. False when it was already known.</summary>
        public bool AnnounceCatalog(string commit) => _catalog.Announce(commit);

        private void ApplyCatalog(CatalogResult result, bool refreshIcons)
        {
            LastCatalog = result;
            var listed = new System.Collections.Generic.HashSet<string>(result.Catalog.Modules.Select(m => m.Id));
            foreach (CatalogEntry entry in result.Catalog.Modules)
            {
                GetOrAdd(entry.Id).CatalogEntry = entry;
            }
            // Modules that left the catalog stay visible only while installed.
            foreach (ModuleItem item in Items.Where(i => !listed.Contains(i.Id)).ToList())
            {
                if (item.IsInstalled)
                {
                    item.CatalogEntry = null;
                }
                else
                {
                    Items.Remove(item);
                }
            }
            Sort();
            RaiseChanged();
            _ = LoadIconsAsync(result.Source, refreshIcons);
        }

        /// <summary>Loads module icon images in the background; tiles keep the vector icon until they arrive.</summary>
        private async Task LoadIconsAsync(Uri catalogUri, bool refresh)
        {
            // All at once: an icon that still has to be downloaded must not hold back the cached ones.
            await Task.WhenAll(Items.Where(i => i.IconImage == null).Select(i => LoadIconAsync(i, catalogUri)).ToList());
            if (!refresh)
            {
                return;
            }
            // Then pick up icons that changed in the catalog since they were cached.
            foreach (ModuleItem item in Items.ToList())
            {
                if (string.IsNullOrWhiteSpace(item.IconImageUrl) || !CatalogClient.TryResolve(catalogUri, item.IconImageUrl, out Uri uri))
                {
                    continue;
                }
                System.Windows.Media.ImageSource fresh = await _icons.RefreshAsync(uri, CancellationToken.None);
                if (fresh != null)
                {
                    item.IconImage = fresh;
                }
            }
        }

        private async Task LoadIconAsync(ModuleItem item, Uri catalogUri)
        {
            if (string.IsNullOrWhiteSpace(item.IconImageUrl) || !CatalogClient.TryResolve(catalogUri, item.IconImageUrl, out Uri uri))
            {
                return;
            }
            System.Windows.Media.ImageSource image = await _icons.GetAsync(uri, CancellationToken.None);
            if (image != null)
            {
                item.IconImage = image;
            }
        }

        /// <summary>
        /// Installs, or updates to the catalog version. The replaced version stays on disk until the new one has started;
        /// if it does not start, <see cref="WentBack"/> is raised instead. True when the catalog version is in place.
        /// </summary>
        /// <param name="automatic">Nobody asked for it, so the user is shown later what changed.</param>
        public async Task<bool> InstallAsync(ModuleItem item, bool automatic = false)
        {
            CatalogEntry entry = item.CatalogEntry;
            if (entry == null || !entry.IsAvailable || item.NeedsNewerHost || item.IsBusy || LastCatalog == null)
            {
                return false;
            }
            InstalledModule previous = item.Installed;
            item.Error = null;
            item.IsBusy = true;
            item.Progress = 0;
            item.BusyText = Strings.Get(previous == null ? "Installing" : "Updating");
            try
            {
                if (!CatalogClient.TryResolve(LastCatalog.Source, entry.Package, out Uri packageUri))
                {
                    throw new ModuleInstallException(Strings.Get("AddressNotSecure"));
                }
                // The version that last started, unless its files are gone (a repair). Decided before installing: the new
                // files may take over the folder name of the missing ones.
                InstalledModule working = previous?.Previous ?? previous;
                if (working != null && !await Task.Run(() => HasFiles(working)))
                {
                    working = null;
                }
                var progress = new Progress<double>(value => item.Progress = value);
                InstalledModule installed = await _installer.InstallAsync(entry, packageUri, progress, CancellationToken.None);
                if (previous != null)
                {
                    installed.Previous = IsSameFolder(working, installed) ? null : working;
                    installed.Enabled = previous.Enabled;
                    installed.ShowTrayIcon = previous.ShowTrayIcon;
                    installed.AutoUpdate = previous.AutoUpdate;
                    installed.UpdatedFrom = AutoUpdate.UpdatedFrom(previous.UpdatedFrom, previous.Version, automatic);
                }
                else
                {
                    // A fresh install shows its notification-area icon; the user can turn it off in the module's settings.
                    installed.ShowTrayIcon = true;
                }
                _state.Upsert(installed);

                bool codeLoaded = _runtime.LoadedVersion(item.Id) != null;
                bool wasActive = _runtime.IsActive(item.Id);
                bool reload = codeLoaded && !_runtime.HoldsFileLocks(item.Id);
                if (reload)
                {
                    // Memory-loaded code: swap in the new version now (the old assemblies stay mapped, unused).
                    Reloading?.Invoke(this, item);
                    _runtime.Unload(item.Id);
                }
                foreach (InstalledModule old in new[] { previous, previous?.Previous })
                {
                    if (old != null && old != installed.Previous && !IsSameFolder(old, installed))
                    {
                        _state.DeleteOrQueue(_runtime.InstallDirectory(old));
                    }
                }
                item.Installed = installed;
                if (codeLoaded && !reload)
                {
                    item.RestartRequired = true;
                    item.RestartReason = Strings.Format("VersionAfterRestart", installed.Version);
                }
                else
                {
                    item.RestartRequired = false;
                    item.RestartReason = null;
                    if (installed.Enabled && (wasActive || installed.Manifest.StartsWithHost))
                    {
                        TryActivate(item);
                    }
                }
                if (reload)
                {
                    Reloaded?.Invoke(this, item);
                }
                bool inPlace = ReferenceEquals(item.Installed, installed);
                if (inPlace)
                {
                    Log.Info(Source, (previous == null ? "Installed " : "Updated ") + item.Id + " " + installed.Version);
                }
                return inPlace;
            }
            finally
            {
                item.IsBusy = false;
                item.BusyText = null;
                RaiseChanged();
                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>
        /// Reinstalls installed modules whose files are gone (deleted outside SwissTechKnife) from the catalog.
        /// Returns the modules that were restored. An update that failed to start on this PC is left to the user.
        /// </summary>
        public async Task<System.Collections.Generic.List<ModuleItem>> RepairMissingAsync()
        {
            var restored = new System.Collections.Generic.List<ModuleItem>();
            var candidates = Items
                .Where(i => i.IsInstalled && !i.IsBusy && i.CatalogEntry != null && i.CatalogEntry.IsAvailable && !i.CatalogEntry.RequiresNewerHost(App.HostVersionText) && _runtime.LoadedVersion(i.Id) == null)
                .Where(i => i.Installed.FailedVersion == null || VersionText.IsNewer(i.CatalogEntry.Version, i.Installed.FailedVersion))
                .Select(i => new { Item = i, Entry = EntryPath(i.Installed) })
                .ToList();
            if (candidates.Count == 0 || LastCatalog == null || IsPaused)
            {
                return restored;
            }
            var missing = await Task.Run(() => candidates.Where(c => !File.Exists(c.Entry)).Select(c => c.Item).ToList());
            foreach (ModuleItem item in missing)
            {
                Log.Warn(Source, "Files missing for " + item.Id + "; reinstalling");
                try
                {
                    if (await InstallAsync(item))
                    {
                        item.PageError = null;
                        restored.Add(item);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(Source, "Could not reinstall " + item.Id, ex);
                }
            }
            return restored;
        }

        public void Uninstall(ModuleItem item)
        {
            if (!item.IsInstalled || item.IsBusy)
            {
                return;
            }
            bool locked = _runtime.HoldsFileLocks(item.Id);
            _runtime.Deactivate(item.Id);
            _state.Remove(item.Id);
            _state.DeleteOrQueue(_paths.ModuleRoot(item.Id));
            item.Installed = null;
            item.Error = null;
            item.PageError = null;
            item.RestartRequired = locked;
            item.RestartReason = locked ? Strings.Get("FilesRemovedOnRestart") : null;
            if (item.CatalogEntry == null)
            {
                Items.Remove(item);
            }
            Log.Info(Source, "Uninstalled " + item.Id);
            RaiseChanged();
        }

        public void SetEnabled(ModuleItem item, bool enabled)
        {
            if (!item.IsInstalled || item.IsEnabled == enabled)
            {
                return;
            }
            if (!enabled)
            {
                _runtime.Deactivate(item.Id);
            }
            _state.SetEnabled(item.Id, enabled);
            item.Installed = _state.Find(item.Id);
            item.PageError = null;
            if (enabled && item.StartsWithHost)
            {
                TryActivate(item);
            }
            RaiseChanged();
        }

        public void SetTrayIcon(ModuleItem item, bool show)
        {
            if (!item.IsInstalled)
            {
                return;
            }
            _state.SetTrayIcon(item.Id, show);
            item.Installed = _state.Find(item.Id);
            RaiseChanged();
        }

        /// <summary>Back to what SwissTechKnife does means following its setting again.</summary>
        public void SetAutoUpdate(ModuleItem item, bool on)
        {
            if (!item.IsInstalled)
            {
                return;
            }
            _state.SetAutoUpdate(item.Id, on == (AutoUpdateDefault?.Invoke() == true) ? (bool?)null : on);
            item.Installed = _state.Find(item.Id);
        }

        /// <summary>The user looked at what the automatic updates of this module brought.</summary>
        public void MarkUpdateSeen(ModuleItem item)
        {
            if (item.IsInstalled && TrySaveState(() => _state.MarkUpdateSeen(item.Id)))
            {
                item.Installed = _state.Find(item.Id);
            }
        }

        /// <summary>
        /// Creates the module instance if needed; failures are recorded on the item, never thrown. The first start after an
        /// update settles it: the replaced version is deleted, or put back and started if the new one fails.
        /// </summary>
        public bool TryActivate(ModuleItem item)
        {
            if (!item.IsEnabled)
            {
                return false;
            }
            if (_runtime.IsActive(item.Id))
            {
                item.PageError = null;
                return true;
            }
            try
            {
                _guard?.Activating(item.Id);
                try
                {
                    _runtime.Activate(item.Installed);
                }
                finally
                {
                    _guard?.Activated();
                }
                item.PageError = null;
            }
            catch (RestartRequiredException ex)
            {
                item.RestartRequired = true;
                item.RestartReason = ex.Message;
                item.PageError = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                Exception root = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                Log.Error(Source, "Activation failed for " + item.Id + " " + item.Installed.Version, root);
                if (item.Installed.Previous != null && HasFiles(item.Installed.Previous))
                {
                    return GoBack(item);
                }
                item.PageError = Strings.Format("ModuleStartFailed", root.Message);
                return false;
            }
            ConfirmUpdate(item);
            return true;
        }

        /// <summary>
        /// Puts the version before a failed update back and starts it. Code that was loaded from files cannot be replaced
        /// in this process (see <see cref="ModuleRuntime.Unload"/>), so then it comes back with the next start.
        /// </summary>
        private bool GoBack(ModuleItem item)
        {
            InstalledModule failed = item.Installed;
            bool now = _runtime.Unload(item.Id) && !failed.Manifest.LoadsFromFile;
            InstalledModule previous = failed.Previous;
            TrySaveState(() => _state.UndoUpdate(item.Id));
            item.Installed = _state.Find(item.Id);
            DeleteInBackground(failed);
            Log.Warn(Source, $"{item.Id}: {failed.Version} did not start; back to {previous.Version}");

            string message = Strings.Format(now ? "ModuleWentBack" : "ModuleWentBackRestart", item.Name, failed.Version, previous.Version);
            item.Error = message;
            item.RestartRequired = !now;
            item.RestartReason = now ? null : message;
            item.PageError = now ? null : message;
            bool active = now && TryActivate(item);
            WentBack?.Invoke(message);
            RaiseChanged();
            return active;
        }

        private void ConfirmUpdate(ModuleItem item)
        {
            if (item.Installed.Previous == null)
            {
                return;
            }
            InstalledModule replaced = item.Installed.Previous;
            if (TrySaveState(() => _state.ConfirmUpdate(item.Id)))
            {
                DeleteInBackground(replaced);
            }
        }

        /// <summary>A state that can't be saved (the store logs why) must not stop a module; the change stays in memory.</summary>
        private static bool TrySaveState(Action change)
        {
            try
            {
                change();
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private void DeleteInBackground(InstalledModule version)
        {
            string directory = _runtime.InstallDirectory(version);
            _ = Task.Run(() => _state.DeleteOrQueue(directory));
        }

        private bool HasFiles(InstalledModule version) => File.Exists(EntryPath(version));

        private static bool IsSameFolder(InstalledModule a, InstalledModule b) => string.Equals(a?.Folder, b.Folder, StringComparison.OrdinalIgnoreCase);

        private string EntryPath(InstalledModule version) => Path.Combine(_runtime.InstallDirectory(version), version.Manifest.EntryAssembly);

        private ModuleItem GetOrAdd(string id)
        {
            ModuleItem item = Find(id);
            if (item == null)
            {
                item = new ModuleItem(id) { ToggleHandler = ToggleHandler, TrayIconHandler = SetTrayIcon, ChecksRightAway = ChecksRightAway, AutoUpdateHandler = AutoUpdateHandler, AutoUpdateDefault = AutoUpdateDefault };
                Items.Add(item);
            }
            return item;
        }

        private void Sort()
        {
            var ordered = Items.OrderBy(i => i.IsComingSoon).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            for (int target = 0; target < ordered.Count; target++)
            {
                int current = Items.IndexOf(ordered[target]);
                if (current != target)
                {
                    Items.Move(current, target);
                }
            }
        }

        private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
