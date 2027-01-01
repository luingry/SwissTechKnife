using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using SwissTechKnife.Core;
using SwissTechKnife.Infrastructure;
using SwissTechKnife.Sdk;

namespace SwissTechKnife.ViewModels
{
    /// <summary>
    /// SwissTechKnife's own update: the notice in Settings, the confirmation popup and the
    /// download → verify → installer → exit flow. The installer relaunches the app when it is done.
    /// </summary>
    public sealed class HostUpdateViewModel : ObservableObject
    {
        private const string Source = "HostUpdate";
        // A record younger than this with only the "started" signal means the installer may still be running.
        private static readonly TimeSpan InstallerGrace = TimeSpan.FromMinutes(10);
        private readonly HostUpdater _updater;
        private readonly string _runningVersion;
        private readonly SettingsStore _settings;
        private readonly Action<string, NotificationKind> _notify;
        private readonly Action<bool> _exitForUpdate;
        private HostRelease _release;
        private Uri _catalogSource;
        private string _announcedVersion;
        private bool _isConfirmOpen;
        private bool _isCurrentNotes;
        private bool _isBusy;
        private double _progress;
        private string _busyText;
        private string _error;

        public HostUpdateViewModel(HostUpdater updater, string runningVersion, SettingsStore settings, Action<string, NotificationKind> notify, Action<bool> exitForUpdate)
        {
            _updater = updater;
            _runningVersion = runningVersion;
            _settings = settings;
            _notify = notify;
            _exitForUpdate = exitForUpdate;
            RequestCommand = new RelayCommand(_ => ShowUpdate(), _ => IsAvailable && !_isBusy);
            CancelCommand = new RelayCommand(_ => IsConfirmOpen = false);
            ConfirmCommand = new AsyncCommand(_ => UpdateAsync(automatic: false, mayRestart: null), _ => IsAvailable && !_isBusy, ReportUnexpected);
        }

        public ICommand RequestCommand { get; }

        public ICommand CancelCommand { get; }

        public ICommand ConfirmCommand { get; }

        public bool IsAvailable => HostUpdate.IsOffered(_release, _runningVersion);

        public string CurrentVersionText => "v" + _runningVersion;

        public string LatestVersionText => IsAvailable ? "v" + VersionText.ParseOrZero(_release.Version) : null;

        /// <summary>Language changed: every computed text is read again.</summary>
        public void RefreshText() => OnAllPropertiesChanged();

        /// <summary>The title bar badge: an update is offered and not being installed yet.</summary>
        public bool ShowBadge => IsAvailable && !_isBusy;

        public string BadgeText => IsAvailable ? Strings.Format("VersionAvailable", VersionText.ParseOrZero(_release.Version)) : null;

        public string SizeText => IsAvailable && _release.Size > 0 ? ModuleItem.FormatSize(_release.Size) : null;

        public IReadOnlyList<ReleaseNoteView> Notes => _isCurrentNotes
            ? HostUpdate.NotesOf(_release, _runningVersion).Select(n => new ReleaseNoteView(n, true)).ToList()
            : HostUpdate.NotesFor(_release, _runningVersion).Select(n => new ReleaseNoteView(n, false)).ToList();

        public bool HasNotes => Notes.Count > 0;

        /// <summary>True while the popup shows the running version's notes (nothing to confirm).</summary>
        public bool IsCurrentNotes => _isCurrentNotes;

        public bool IsUpdateConfirm => !_isCurrentNotes;

        /// <summary>The popup: release notes, plus Cancel/Update when it confirms an update.</summary>
        public bool IsConfirmOpen
        {
            get => _isConfirmOpen;
            set => Set(ref _isConfirmOpen, value && (IsAvailable || _isCurrentNotes));
        }

        /// <summary>Opens the update confirmation (release notes + install) when a newer version is offered.</summary>
        public void ShowUpdate()
        {
            if (!IsAvailable || _isBusy)
            {
                return;
            }
            SetMode(currentNotes: false);
            IsConfirmOpen = true;
        }

        /// <summary>The same popup with the running version's notes only (click on the version number).</summary>
        public void ShowCurrentNotes()
        {
            SetMode(currentNotes: true);
            IsConfirmOpen = true;
        }

        /// <summary>Updated on its own and not looked at yet: the green dot in the version button.</summary>
        public bool WasUpdated => AutoUpdate.IsUnseen(_settings.Current.UpdatedFrom, _runningVersion);

        /// <summary>What those updates brought, or null.</summary>
        public UpdatedNotice UpdatedNotice() => WasUpdated
            ? new UpdatedNotice(null, "SwissTechKnife", _settings.Current.UpdatedFrom, _runningVersion, _release?.ReleaseNotes)
            : null;

        public void MarkUpdateSeen()
        {
            _settings.Current.UpdatedFrom = null;
            _settings.Save();
            OnPropertyChanged(nameof(WasUpdated));
        }

        /// <summary>The offered version may be installed without asking. One that was tried and is still offered is left to the user.</summary>
        public bool UpdatesOnItsOwn => _settings.Current.AutoInstallUpdates && IsAvailable
            && (_settings.Current.AutoUpdateTried == null || VersionText.IsNewer(_release.Version, _settings.Current.AutoUpdateTried));

        private void SetMode(bool currentNotes)
        {
            _isCurrentNotes = currentNotes;
            OnPropertyChanged(nameof(IsCurrentNotes));
            OnPropertyChanged(nameof(IsUpdateConfirm));
            OnPropertyChanged(nameof(Notes));
            OnPropertyChanged(nameof(HasNotes));
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (Set(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(ShowBadge));
                    OnPropertyChanged(nameof(IsProgressIndeterminate));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public double Progress
        {
            get => _progress;
            private set
            {
                if (Set(ref _progress, value))
                {
                    OnPropertyChanged(nameof(IsProgressIndeterminate));
                }
            }
        }

        /// <summary>Downloaded and now waiting for UAC / the installer: no measurable progress left.</summary>
        public bool IsProgressIndeterminate => _isBusy && _progress >= 1;

        public string BusyText
        {
            get => _busyText;
            private set => Set(ref _busyText, value);
        }

        public string Error
        {
            get => _error;
            private set
            {
                if (Set(ref _error, value))
                {
                    OnPropertyChanged(nameof(HasError));
                    OnPropertyChanged(nameof(ShowNotice));
                }
            }
        }

        public bool HasError => _error != null;

        /// <summary>The notice in Settings: an update is offered, or the last attempt needs explaining.</summary>
        public bool ShowNotice => IsAvailable || HasError;

        /// <summary>Takes the host entry of a freshly loaded catalog. Returns true the first time a version is offered.</summary>
        public bool SetRelease(HostRelease release, Uri catalogSource)
        {
            if (_isBusy)
            {
                return false;
            }
            _release = release;
            _catalogSource = catalogSource;
            if (!IsAvailable && !_isCurrentNotes)
            {
                IsConfirmOpen = false;
            }
            OnAllPropertiesChanged();
            CommandManager.InvalidateRequerySuggested();
            if (IsAvailable && _announcedVersion != _release.Version)
            {
                _announcedVersion = _release.Version;
                return true;
            }
            return false;
        }

        /// <summary>Reports how the last update attempt ended (the installer relaunches the app either way).</summary>
        public async Task ReportPreviousAttemptAsync()
        {
            PendingHostUpdate pending = await Task.Run(() => _updater.ReadPending());
            if (pending == null)
            {
                return;
            }
            switch (HostUpdate.Evaluate(pending, _runningVersion))
            {
                case HostUpdateOutcome.Succeeded:
                    Log.Info(Source, $"Updated {pending.FromVersion} → {pending.ToVersion}");
                    if (pending.Automatic)
                    {
                        _settings.Current.UpdatedFrom = AutoUpdate.UpdatedFrom(_settings.Current.UpdatedFrom, pending.FromVersion, automatic: true);
                        _settings.Save();
                        OnPropertyChanged(nameof(WasUpdated));
                    }
                    await Task.Run(() => _updater.Finish(pending, succeeded: true));
                    _notify(Strings.Format("HostUpdated", pending.ToVersion), NotificationKind.Success);
                    break;
                case HostUpdateOutcome.Failed:
                    DateTime? started = UpdateSchedule.ParseUtc(pending.StartedUtc);
                    if (pending.Signal == "started" && started != null && DateTime.UtcNow - started.Value < InstallerGrace)
                    {
                        // Opened by hand while the installer still runs: it relaunches the app when done.
                        return;
                    }
                    Log.Warn(Source, $"Update to {pending.ToVersion} did not complete (signal: {pending.Signal ?? "none"}); log: {pending.Log}");
                    await Task.Run(() => _updater.Finish(pending, succeeded: false));
                    Error = Strings.Format("HostUpdateIncomplete", pending.ToVersion, pending.Log);
                    _notify(Strings.Get("HostUpdateIncompleteToast"), NotificationKind.Error);
                    break;
            }
        }

        /// <summary>
        /// Downloads and installs without asking, which closes the app. Stops before that when <paramref name="mayRestart"/>
        /// says the user came back meanwhile. False when it failed and is worth another try later.
        /// </summary>
        public Task<bool> UpdateAutomaticallyAsync(Func<bool> mayRestart) => UpdateAsync(automatic: true, mayRestart: mayRestart);

        private async Task<bool> UpdateAsync(bool automatic, Func<bool> mayRestart)
        {
            HostRelease release = _release;
            if (_isBusy || !HostUpdate.IsOffered(release, _runningVersion) || (!automatic && _isCurrentNotes))
            {
                IsConfirmOpen = false;
                return true;
            }
            IsConfirmOpen = false;
            Error = null;
            Progress = 0;
            BusyText = Strings.Get("DownloadingUpdate");
            IsBusy = true;
            bool exiting = false;
            try
            {
                if (!CatalogClient.TryResolve(_catalogSource, release.Installer, out Uri installerUri))
                {
                    throw new HostUpdateException(Strings.Get("AddressNotSecure"));
                }
                var progress = new Progress<double>(value => Progress = value);
                string installer = await _updater.DownloadAsync(release, installerUri, progress, CancellationToken.None);

                if (automatic)
                {
                    if (!mayRestart())
                    {
                        return true; // The verified download stays for the next time.
                    }
                    // Saved first: a version that fails to install must not be tried again at every start.
                    _settings.Current.AutoUpdateTried = release.Version;
                    _settings.Save();
                }
                Progress = 1;
                BusyText = Strings.Get("WaitingForPermission");
                var (result, exitCode) = await _updater.StartInstallerAsync(installer, release, _runningVersion, SingleInstance.MutexName,
                    Process.GetCurrentProcess().MainModule.FileName, CancellationToken.None, automatic);
                if (result == InstallerStartResult.Exited)
                {
                    Error = Strings.Format("InstallerCanceled", exitCode);
                    _notify(Strings.Get("HostUpdateCanceledToast"), NotificationKind.Warning);
                    return true;
                }

                BusyText = Strings.Get("InstallingHost");
                exiting = true;
                Log.Info(Source, "Installer running; exiting for the update to " + release.Version);
                _exitForUpdate(automatic);
                return true;
            }
            catch (HostUpdateException ex) when (automatic)
            {
                Log.Warn(Source, "Automatic update failed: " + ex.Message);
                return false;
            }
            catch (HostUpdateException ex)
            {
                Error = ex.Message;
                _notify(Strings.Get("HostUpdateFailedToast"), NotificationKind.Error);
                return true;
            }
            finally
            {
                if (!exiting)
                {
                    IsBusy = false;
                }
            }
        }

        private void ReportUnexpected(Exception ex)
        {
            Log.Error(Source, "Host update failed", ex);
            IsBusy = false;
            Error = Strings.Format("HostUpdateFailed", ex.Message);
            _notify(Strings.Get("HostUpdateFailedToast"), NotificationKind.Error);
        }
    }
}
