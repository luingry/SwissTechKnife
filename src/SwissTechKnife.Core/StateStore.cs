using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SwissTechKnife.Core
{
    /// <summary>Installed-module state (state.json). Thread-safe; every mutation is persisted atomically.</summary>
    public sealed class StateStore
    {
        private const string Source = "State";
        private readonly object _gate = new object();
        private readonly HostPaths _paths;
        private HostState _state = new HostState();

        public StateStore(HostPaths paths)
        {
            _paths = paths;
        }

        public void Load()
        {
            HostState loaded = Json.ReadFileOrBackup<HostState>(_paths.StateFile, (file, ex) => Log.Error(Source, "Unreadable state file " + file, ex));
            lock (_gate)
            {
                _state = loaded ?? new HostState();
                _state.Modules = (_state.Modules ?? new List<InstalledModule>())
                    .Where(IsUsable)
                    .GroupBy(m => m.Id)
                    .Select(g => g.Last())
                    .ToList();
                foreach (InstalledModule module in _state.Modules.Where(m => m.Previous != null && (m.Previous.Id != m.Id || !IsUsable(m.Previous))))
                {
                    module.Previous = null;
                }
                _state.PendingDeletes = _state.PendingDeletes ?? new List<string>();
            }
        }

        /// <summary>An entry whose code can only come from its own folder under modules/.</summary>
        private bool IsUsable(InstalledModule module)
        {
            if (module == null || !ModuleId.IsValid(module.Id) || module.Manifest == null)
            {
                return false;
            }
            if (HostPaths.IsPlainName(module.Folder) && HostPaths.IsPlainName(module.Manifest.EntryAssembly) && _paths.IsModuleFolder(FolderOf(module)))
            {
                return true;
            }
            Log.Warn(Source, "Skipped " + module.Id + ": its files are not in the modules folder");
            return false;
        }

        private string FolderOf(InstalledModule module) => Path.Combine(_paths.ModuleRoot(module.Id), module.Folder);

        public IReadOnlyList<InstalledModule> Modules
        {
            get
            {
                lock (_gate)
                {
                    return _state.Modules.ToList();
                }
            }
        }

        public InstalledModule Find(string id)
        {
            lock (_gate)
            {
                return _state.Modules.FirstOrDefault(m => m.Id == id);
            }
        }

        public void Upsert(InstalledModule module)
        {
            lock (_gate)
            {
                _state.Modules.RemoveAll(m => m.Id == module.Id);
                _state.Modules.Add(module);
                SaveLocked();
            }
        }

        public void SetEnabled(string id, bool enabled)
        {
            lock (_gate)
            {
                InstalledModule module = _state.Modules.FirstOrDefault(m => m.Id == id);
                if (module == null || module.Enabled == enabled)
                {
                    return;
                }
                module.Enabled = enabled;
                SaveLocked();
            }
        }

        public void SetTrayIcon(string id, bool show)
        {
            lock (_gate)
            {
                InstalledModule module = _state.Modules.FirstOrDefault(m => m.Id == id);
                if (module == null || module.ShowTrayIcon == show)
                {
                    return;
                }
                module.ShowTrayIcon = show;
                SaveLocked();
            }
        }

        /// <summary>Null follows the SwissTechKnife setting.</summary>
        public void SetAutoUpdate(string id, bool? on)
        {
            lock (_gate)
            {
                InstalledModule module = _state.Modules.FirstOrDefault(m => m.Id == id);
                if (module == null || module.AutoUpdate == on)
                {
                    return;
                }
                module.AutoUpdate = on;
                SaveLocked();
            }
        }

        /// <summary>The user looked at what the automatic updates brought.</summary>
        public void MarkUpdateSeen(string id)
        {
            lock (_gate)
            {
                InstalledModule module = _state.Modules.FirstOrDefault(m => m.Id == id);
                if (module?.UpdatedFrom == null)
                {
                    return;
                }
                module.UpdatedFrom = null;
                if (module.Previous != null)
                {
                    module.Previous.UpdatedFrom = null;
                }
                SaveLocked();
            }
        }

        public InstalledModule Remove(string id)
        {
            lock (_gate)
            {
                InstalledModule module = _state.Modules.FirstOrDefault(m => m.Id == id);
                if (module != null)
                {
                    _state.Modules.Remove(module);
                    SaveLocked();
                }
                return module;
            }
        }

        /// <summary>The installed version started: returns the one it replaced, no longer needed, or null.</summary>
        public InstalledModule ConfirmUpdate(string id)
        {
            lock (_gate)
            {
                InstalledModule module = _state.Modules.FirstOrDefault(m => m.Id == id);
                InstalledModule previous = module?.Previous;
                if (previous != null)
                {
                    module.Previous = null;
                    SaveLocked();
                }
                return previous;
            }
        }

        /// <summary>Puts the replaced version back, with the user's current switches, and remembers which update failed.</summary>
        public InstalledModule UndoUpdate(string id)
        {
            lock (_gate)
            {
                int index = _state.Modules.FindIndex(m => m.Id == id);
                InstalledModule failed = _state.Modules[index];
                InstalledModule previous = failed.Previous;
                previous.Enabled = failed.Enabled;
                previous.ShowTrayIcon = failed.ShowTrayIcon;
                previous.AutoUpdate = failed.AutoUpdate;
                previous.FailedVersion = failed.Version;
                _state.Modules[index] = previous;
                SaveLocked();
                return previous;
            }
        }

        /// <summary>
        /// Deletes a module folder now, or queues it for the next start if a file is locked. A folder that holds an installed
        /// version, or the one to go back to, is left alone: change the state first, then delete.
        /// </summary>
        public void DeleteOrQueue(string directory)
        {
            if (!_paths.IsModuleFolder(directory))
            {
                Log.Warn(Source, "Not deleting " + directory + ": it is not a folder of its own under modules");
                return;
            }
            if (HoldsInstalled(directory, InstalledFolders()))
            {
                Log.Warn(Source, "Not deleting " + directory + ": it holds an installed version");
                return;
            }
            if (TryDelete(directory))
            {
                return;
            }
            lock (_gate)
            {
                if (!_state.PendingDeletes.Contains(directory))
                {
                    _state.PendingDeletes.Add(directory);
                    SaveLocked();
                }
            }
        }

        /// <summary>Startup cleanup: queued deletes, orphan version folders and interrupted staging folders.</summary>
        public void CollectGarbage()
        {
            lock (_gate)
            {
                int before = _state.PendingDeletes.Count;
                HashSet<string> keep = InstalledFolders();
                // Only folders under modules/, and never one holding a version installed since it was queued
                // (the sweep below clears what is left around it).
                _state.PendingDeletes.RemoveAll(d => !_paths.IsModuleFolder(d) || HoldsInstalled(d, keep) || TryDelete(d));
                if (_state.PendingDeletes.Count != before)
                {
                    SaveLocked();
                }
            }
            if (!Directory.Exists(_paths.Modules))
            {
                return;
            }
            if (!File.Exists(_paths.StateFile) || FileRedirection.IsRedirected(_paths.StateFile))
            {
                // Inside another app's container this state can be a stale private copy while the modules folder shows
                // the real one: the sweep would delete modules installed outside it. Without a state there is nothing
                // to tell orphans from.
                Log.Warn(Source, "State file missing or redirected; skipping the orphan folder sweep");
            }
            else
            {
                SweepOrphanFolders();
            }
            foreach (string file in Directory.EnumerateFiles(_paths.Downloads))
            {
                if (HostUpdater.OwnsDownload(Path.GetFileName(file)))
                {
                    // The self-update record and installer must survive the restart they cause; HostUpdater cleans them.
                    continue;
                }
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        /// <summary>Installed versions, and the ones kept to go back to.</summary>
        private HashSet<string> InstalledFolders() => new HashSet<string>(
            Modules.SelectMany(m => new[] { m, m.Previous }).Where(m => m != null).Select(m => Path.GetFullPath(FolderOf(m))),
            StringComparer.OrdinalIgnoreCase);

        private static bool HoldsInstalled(string directory, HashSet<string> installed)
        {
            string parent = Path.GetFullPath(directory).TrimEnd('\\') + "\\";
            return installed.Any(folder => (folder + "\\").StartsWith(parent, StringComparison.OrdinalIgnoreCase));
        }

        private void SweepOrphanFolders()
        {
            HashSet<string> keep = InstalledFolders();
            foreach (string moduleRoot in Directory.EnumerateDirectories(_paths.Modules))
            {
                foreach (string folder in Directory.EnumerateDirectories(moduleRoot))
                {
                    if (!keep.Contains(Path.GetFullPath(folder)) && _paths.IsModuleFolder(folder))
                    {
                        TryDelete(folder);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(moduleRoot).Any())
                {
                    TryDelete(moduleRoot);
                }
            }
        }

        private void SaveLocked()
        {
            try
            {
                Json.WriteFileAtomic(_paths.StateFile, _state);
            }
            catch (Exception ex)
            {
                Log.Error(Source, "Could not save state", ex);
                throw;
            }
        }

        internal static bool TryDelete(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>User settings (settings.json).</summary>
    public sealed class SettingsStore
    {
        private readonly HostPaths _paths;

        public SettingsStore(HostPaths paths)
        {
            _paths = paths;
        }

        public HostSettings Current { get; private set; } = new HostSettings();

        public void Load()
        {
            Current = Json.ReadFileOrBackup<HostSettings>(_paths.SettingsFile, (file, ex) => Log.Error("Settings", "Unreadable settings " + file, ex)) ?? new HostSettings();
        }

        public void Save()
        {
            try
            {
                Json.WriteFileAtomic(_paths.SettingsFile, Current);
            }
            catch (Exception ex)
            {
                Log.Error("Settings", "Could not save settings", ex);
            }
        }
    }
}
