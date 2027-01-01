using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SwissTechKnife.Core;
using SwissTechKnife.Infrastructure;
using SwissTechKnife.Modules;
using SwissTechKnife.Sdk;

namespace SwissTechKnife.ViewModels
{
    public enum StoreTab
    {
        All,
        Available,
        Installed,
    }

    public enum DialogTab
    {
        Description,
        Notes,
        Settings,
    }

    public enum CatalogState
    {
        Loading,
        Ready,
        Offline,
        Failed,
    }

    public sealed class ShellViewModel : ObservableObject
    {
        private const string Source = "Shell";
        private readonly ModuleManager _manager;
        private readonly Func<Uri> _catalogUri;
        private readonly Action _restart;
        private readonly ListCollectionView _storeView;
        private readonly ListCollectionView _sidebarView;
        private readonly DispatcherTimer _searchDebounce;
        private string _searchText = string.Empty;
        private string _appliedSearch = string.Empty;
        private StoreTab _tab = StoreTab.All;
        private bool _isStoreActive = true;
        private ModuleItem _currentModule;
        private bool _reopenAfterReload;
        private bool _reloadSettingsAfterReload;
        private FrameworkElement _currentPage;
        private ModuleItem _selectedModule;
        private CatalogState _catalogState = CatalogState.Loading;
        private DialogTab _dialogTab;
        private ModuleItem _pendingUpdate;
        private FrameworkElement _settingsPage;
        private string _settingsError;
        private readonly SettingsStore _settings;
        private readonly DispatcherTimer _updateTimer;
        private readonly UpdateListener _listener;
        private bool _backgroundCheckFailing;
        private bool _isChecking;
        /// <summary>A catalog was announced and not fetched yet.</summary>
        private bool _announced;
        private bool _isSettingsActive;
        private string _storeSignature;
        private string _sidebarSignature;
        private readonly StartGuard _guard;
        private ModuleItem _turnedOff;
        /// <summary>The window counts as not in use this long after the user turned to another one.</summary>
        private static readonly TimeSpan InactiveLimit = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan AutoInstallRetry = TimeSpan.FromMinutes(30);
        private readonly Dictionary<string, DateTime> _autoInstallNotBefore = new Dictionary<string, DateTime>();
        private bool _isAutoInstalling;
        private bool _windowShown;
        private DateTime? _inactiveSinceUtc;
        private UpdatedNotice _updated;

        public ShellViewModel(ModuleManager manager, Func<Uri> catalogUri, Action restart, string hostVersion, SettingsStore settings, string exePath, Action<bool> applyTray, HostUpdater hostUpdater, Action<bool> exitForUpdate, StartGuard guard)
        {
            _guard = guard;
            _settings = settings;
            var hostUpdate = new HostUpdateViewModel(hostUpdater, hostVersion, settings, Notify, exitForUpdate);
            Settings = new SettingsViewModel(settings, exePath, applyTray, () => ReloadCatalogAsync(force: true, announce: true), Notify, hostUpdate);
            // A regular look at the schedule; the check itself only runs when the chosen frequency is due.
            _updateTimer = new DispatcherTimer(UpdateSchedule.FrequentInterval, DispatcherPriority.Background, async (s, e) =>
            {
                await CheckIfNeededAsync();
                await AutoInstallAsync(); // What had to wait for the user to be done with it.
            }, Dispatcher.CurrentDispatcher);
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _listener = new UpdateListener(UpdateListener.DefaultEndpoint, commit => dispatcher.BeginInvoke(new Action(() => OnCatalogAnnounced(commit)), DispatcherPriority.Background));
            Settings.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.UpdateFrequency))
                {
                    ListenForUpdates();
                    foreach (ModuleItem item in _manager.Items)
                    {
                        item.RefreshUpdateButton();
                    }
                }
                else if (e.PropertyName == nameof(SettingsViewModel.AutoInstallUpdates))
                {
                    foreach (ModuleItem item in _manager.Items)
                    {
                        item.RefreshInstallsUpdates();
                    }
                    AfterAnimation.Run(() => _ = AutoInstallAsync());
                }
            };
            _manager = manager;
            _catalogUri = catalogUri;
            _restart = restart;
            HostVersion = "v" + hostVersion;

            // Installed modules come first; within each group the catalog order is kept.
            _storeView = new ListCollectionView(manager.Items) { Filter = StoreFilter, CustomSort = new InstalledFirstComparer(manager.Items) };
            ApplyStoreSections();
            _sidebarView = new ListCollectionView(manager.Items) { Filter = o => ((ModuleItem)o).IsEnabled };
            _searchDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(140), DispatcherPriority.Input, (s, e) => ApplySearch(), Dispatcher.CurrentDispatcher);
            _searchDebounce.Stop();
            manager.Changed += (s, e) =>
            {
                RefreshLists();
                RefreshStartNotice();
            };
            manager.WentBack += message => Notify(message, NotificationKind.Error);
            manager.ToggleHandler = SetEnabled;
            manager.ChecksRightAway = () => Settings.ChecksRightAway;
            manager.AutoUpdateDefault = () => Settings.AutoInstallUpdates;
            manager.AutoUpdateHandler = (item, on) =>
            {
                _manager.SetAutoUpdate(item, on);
                _ = AutoInstallAsync();
            };
            manager.Reloading += OnModuleReloading;
            manager.Reloaded += OnModuleReloaded;

            ShowStoreCommand = new RelayCommand(_ => ShowStore());
            ShowSettingsCommand = new RelayCommand(_ => ShowSettings());
            ShowTabCommand = new RelayCommand(p => { Tab = (StoreTab)p; ShowStore(); });
            OpenDetailsCommand = new RelayCommand(p => SelectedModule = p as ModuleItem, p => p is ModuleItem);
            OpenCardCommand = new RelayCommand(p => OpenCard((ModuleItem)p), p => p is ModuleItem);
            OpenNotesCommand = new RelayCommand(p => OpenNotes((ModuleItem)p), p => p is ModuleItem);
            OpenHostNotesCommand = new RelayCommand(_ => OpenHostNotes());
            CloseUpdatedCommand = new RelayCommand(_ => Updated = null);
            OpenModuleSettingsCommand = new RelayCommand(p => { SelectedModule = (ModuleItem)p; IsSettingsTab = true; }, p => p is ModuleItem m && m.HasSettings);
            CloseDetailsCommand = new RelayCommand(_ => SelectedModule = null);
            InstallCommand = new AsyncCommand(p => InstallAsync((ModuleItem)p), p => p is ModuleItem m && !m.IsBusy && (m.CanInstall || m.HasUpdate), ex => ReportError(ex));
            UninstallCommand = new RelayCommand(p => Uninstall((ModuleItem)p), p => p is ModuleItem m && m.IsInstalled && !m.IsBusy);
            EnableCommand = new RelayCommand(p => SetEnabled((ModuleItem)p, true), p => p is ModuleItem m && m.IsInstalled && !m.IsEnabled && !m.IsBusy);
            DisableCommand = new RelayCommand(p => SetEnabled((ModuleItem)p, false), p => p is ModuleItem m && m.IsEnabled && !m.IsBusy);
            OpenModuleCommand = new RelayCommand(p => OpenModule((ModuleItem)p), p => p is ModuleItem m && m.IsEnabled);
            Strings.LanguageChanged += (s, e) => OnLanguageChanged();
            ReloadCatalogCommand = new AsyncCommand(_ => ReloadCatalogAsync(), _ => CatalogState != CatalogState.Loading, ex => ReportError(ex));
            CheckHostUpdateCommand = new AsyncCommand(_ => ReloadCatalogAsync(force: true, announce: true, openHostUpdate: true),
                _ => CatalogState != CatalogState.Loading && !Settings.HostUpdate.IsBusy, ex => ReportError(ex));
            RestartCommand = new RelayCommand(_ => _restart());
            StartNoticeCommand = new RelayCommand(_ => ActOnStartNotice());
            DismissStartNoticeCommand = new RelayCommand(_ => DismissStartNotice());
            DismissToastCommand = new RelayCommand(p => DismissToast(p as Toast));
            RetryPageCommand = new RelayCommand(_ => RetryPage(), _ => _currentModule != null);
            CheckModuleUpdateCommand = new AsyncCommand(p => CheckModuleUpdateAsync((ModuleItem)p),
                p => p is ModuleItem m && m.IsInstalled && !m.IsBusy && CatalogState != CatalogState.Loading, ex => ReportError(ex));
            RequestUpdateCommand = new RelayCommand(p => PendingUpdate = (ModuleItem)p, p => p is ModuleItem m && m.HasUpdate && !m.IsBusy);
            CancelUpdateCommand = new RelayCommand(_ => PendingUpdate = null);
            ConfirmUpdateCommand = new AsyncCommand(async _ =>
            {
                ModuleItem item = PendingUpdate;
                PendingUpdate = null;
                if (item != null)
                {
                    await InstallAsync(item);
                }
            }, _ => PendingUpdate != null, ex => ReportError(ex));
        }

        public string HostVersion { get; }

        public ICollectionView StoreItems => _storeView;

        public ICollectionView SidebarItems => _sidebarView;

        public ObservableCollection<Toast> Toasts { get; } = new ObservableCollection<Toast>();

        public ICommand ShowStoreCommand { get; }
        public ICommand ShowSettingsCommand { get; }

        public SettingsViewModel Settings { get; }
        public ICommand ShowTabCommand { get; }
        public ICommand OpenDetailsCommand { get; }

        /// <summary>Click on a store card: an enabled module opens, as from the sidebar; any other one shows its details.</summary>
        public ICommand OpenCardCommand { get; }

        /// <summary>Version link: what an automatic update brought, else the details dialog on its Release notes tab (Description when there are none).</summary>
        public ICommand OpenNotesCommand { get; }

        /// <summary>Title-bar version: what an automatic update brought, else the running version's notes.</summary>
        public ICommand OpenHostNotesCommand { get; }
        public ICommand CloseUpdatedCommand { get; }

        /// <summary>Module page gear: the details dialog on its Settings tab.</summary>
        public ICommand OpenModuleSettingsCommand { get; }
        public ICommand CloseDetailsCommand { get; }
        public ICommand InstallCommand { get; }
        public ICommand UninstallCommand { get; }
        public ICommand EnableCommand { get; }
        public ICommand DisableCommand { get; }
        public ICommand OpenModuleCommand { get; }
        public ICommand ReloadCatalogCommand { get; }

        /// <summary>Title-bar "Check for updates": a live catalog check; a newer SwissTechKnife opens its confirmation.</summary>
        public ICommand CheckHostUpdateCommand { get; }

        /// <summary>Per-module "Check for updates": a live catalog check; a newer version opens its confirmation.</summary>
        public ICommand CheckModuleUpdateCommand { get; }
        public ICommand RestartCommand { get; }
        public ICommand DismissToastCommand { get; }

        /// <summary>Turns the module of <see cref="StartNotice"/> on again, or starts the modules left stopped.</summary>
        public ICommand StartNoticeCommand { get; }
        public ICommand DismissStartNoticeCommand { get; }
        public ICommand RetryPageCommand { get; }
        public ICommand RequestUpdateCommand { get; }
        public ICommand CancelUpdateCommand { get; }
        public ICommand ConfirmUpdateCommand { get; }

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (Set(ref _searchText, value ?? string.Empty))
                {
                    _searchDebounce.Stop();
                    _searchDebounce.Start();
                }
            }
        }

        public StoreTab Tab
        {
            get => _tab;
            set
            {
                if (Set(ref _tab, value))
                {
                    OnPropertyChanged(nameof(IsAllTab));
                    OnPropertyChanged(nameof(IsAvailableTab));
                    OnPropertyChanged(nameof(IsInstalledTab));
                    // Changing GroupDescriptions already refreshes _storeView with the new filter;
                    // only refresh explicitly when staying on a flat tab (Available <-> Installed).
                    if (ApplyStoreSections())
                    {
                        _storeSignature = StoreSignature();
                    }
                    else
                    {
                        RefreshIfChanged(_storeView, StoreFilter, ref _storeSignature, StoreKey);
                    }
                    RefreshEmptyState();
                }
            }
        }

        public bool IsAllTab
        {
            get => _tab == StoreTab.All;
            set
            {
                if (value)
                {
                    Tab = StoreTab.All;
                }
            }
        }

        public bool IsAvailableTab
        {
            get => _tab == StoreTab.Available;
            set
            {
                if (value)
                {
                    Tab = StoreTab.Available;
                }
            }
        }

        public bool IsInstalledTab
        {
            get => _tab == StoreTab.Installed;
            set
            {
                if (value)
                {
                    Tab = StoreTab.Installed;
                }
            }
        }

        public int AllCount => _manager.Items.Count;

        public int AvailableCount => _manager.Items.Count(i => !i.IsInstalled);

        public int InstalledCount => _manager.Items.Count(i => i.IsInstalled);

        public int UpdateCount => _manager.Items.Count(i => i.HasUpdate);

        public bool HasUpdates => UpdateCount > 0;

        public bool HasSidebarModules => _manager.Items.Any(i => i.IsEnabled);

        public bool IsStoreActive
        {
            get => _isStoreActive;
            private set
            {
                if (Set(ref _isStoreActive, value))
                {
                    OnPropertyChanged(nameof(IsModulePageActive));
                }
            }
        }

        public bool IsSettingsActive
        {
            get => _isSettingsActive;
            private set
            {
                if (Set(ref _isSettingsActive, value))
                {
                    OnPropertyChanged(nameof(IsModulePageActive));
                }
            }
        }

        public bool IsModulePageActive => !_isStoreActive && !_isSettingsActive;

        /// <summary>Module whose page is shown (sidebar selection).</summary>
        public ModuleItem CurrentModule
        {
            get => _currentModule;
            set
            {
                if (value == null)
                {
                    if (_currentModule != null && IsModulePageActive)
                    {
                        // The sidebar list cleared its selection (item filtered out): fall back to the store.
                        ShowStore();
                    }
                    return;
                }
                OpenModule(value);
            }
        }

        public FrameworkElement CurrentPage
        {
            get => _currentPage;
            private set => Set(ref _currentPage, value);
        }

        /// <summary>Module shown in the details dialog (null = closed).</summary>
        public ModuleItem SelectedModule
        {
            get => _selectedModule;
            set
            {
                if (_selectedModule != null)
                {
                    _selectedModule.ConfirmingUninstall = false;
                    if (!_selectedModule.IsBusy)
                    {
                        _selectedModule.Error = null;
                    }
                }
                if (Set(ref _selectedModule, value))
                {
                    PendingUpdate = null;
                    ShowDescriptionTab();
                    OnPropertyChanged(nameof(IsDialogOpen));
                }
            }
        }

        public bool IsDialogOpen => _selectedModule != null;

        /// <summary>Dialog tab: Description (default), Release notes, Settings (modules with settings).</summary>
        public DialogTab DialogTab
        {
            get => _dialogTab;
            private set
            {
                if (Set(ref _dialogTab, value))
                {
                    OnPropertyChanged(nameof(IsDescriptionTab));
                    OnPropertyChanged(nameof(IsNotesTab));
                    OnPropertyChanged(nameof(IsSettingsTab));
                }
            }
        }

        public bool IsDescriptionTab
        {
            get => _dialogTab == DialogTab.Description;
            set
            {
                if (value)
                {
                    DialogTab = DialogTab.Description;
                }
            }
        }

        public bool IsNotesTab
        {
            get => _dialogTab == DialogTab.Notes;
            set
            {
                if (value && _selectedModule?.HasReleaseNotes == true)
                {
                    DialogTab = DialogTab.Notes;
                    MarkSeen(_selectedModule);
                }
            }
        }

        public bool IsSettingsTab
        {
            get => _dialogTab == DialogTab.Settings;
            set
            {
                if (value && _dialogTab != DialogTab.Settings && _selectedModule?.HasSettings == true)
                {
                    LoadSettingsPage(_selectedModule);
                    DialogTab = DialogTab.Settings;
                }
            }
        }

        /// <summary>Module whose update is waiting for confirmation (popup over the details dialog).</summary>
        public ModuleItem PendingUpdate
        {
            get => _pendingUpdate;
            private set
            {
                if (Set(ref _pendingUpdate, value))
                {
                    OnPropertyChanged(nameof(IsUpdateConfirmOpen));
                }
            }
        }

        public bool IsUpdateConfirmOpen => _pendingUpdate != null;

        /// <summary>Popup over everything else: what an automatic update brought. Null = closed.</summary>
        public UpdatedNotice Updated
        {
            get => _updated;
            private set
            {
                if (Set(ref _updated, value))
                {
                    OnPropertyChanged(nameof(IsUpdatedOpen));
                }
            }
        }

        public bool IsUpdatedOpen => _updated != null;

        /// <summary>Closes the topmost overlay (Esc): what was updated, the update confirmation, then the dialog.</summary>
        public void CloseTopOverlay()
        {
            if (IsUpdatedOpen)
            {
                Updated = null;
            }
            else if (IsUpdateConfirmOpen)
            {
                PendingUpdate = null;
            }
            else
            {
                SelectedModule = null;
            }
        }

        public FrameworkElement SettingsPage
        {
            get => _settingsPage;
            private set => Set(ref _settingsPage, value);
        }

        public string SettingsError
        {
            get => _settingsError;
            private set => Set(ref _settingsError, value);
        }

        public CatalogState CatalogState
        {
            get => _catalogState;
            private set
            {
                if (Set(ref _catalogState, value))
                {
                    OnPropertyChanged(nameof(IsCatalogLoading));
                    OnPropertyChanged(nameof(HasCatalogNotice));
                    OnPropertyChanged(nameof(CatalogMessage));
                    RefreshEmptyState();
                }
            }
        }

        public bool IsCatalogLoading => _catalogState == CatalogState.Loading;

        public bool HasCatalogNotice => _catalogState == CatalogState.Offline || _catalogState == CatalogState.Failed;

        public string CatalogMessage =>
            _catalogState == CatalogState.Offline ? Strings.Get("CatalogOffline")
            : _catalogState == CatalogState.Failed ? Strings.Get("CatalogFailed")
            : null;

        /// <summary>What was done about repeated crashes: a module turned off, or no module started this time. Null = nothing.</summary>
        public string StartNotice =>
            _turnedOff != null ? Strings.Format("ModuleTurnedOff", _turnedOff.Name, StartGuard.Threshold)
            : _manager.IsPaused ? Strings.Format("ModulesNotStarted", StartGuard.Threshold)
            : null;

        public bool HasStartNotice => StartNotice != null;

        public string StartNoticeAction => Strings.Get(_turnedOff != null ? "EnableModule" : "StartModules");

        /// <summary>The modules are still stopped, so that notice stays; the other one is only information.</summary>
        public bool CanDismissStartNotice => _turnedOff != null;

        public void ShowStartNotice(StartVerdict verdict)
        {
            _turnedOff = verdict.TurnedOff == null ? null : _manager.Find(verdict.TurnedOff);
            RaiseStartNotice();
        }

        private void ActOnStartNotice()
        {
            if (_turnedOff != null)
            {
                SetEnabled(_turnedOff, true); // The notice goes with it, see RefreshStartNotice.
            }
            else if (_manager.IsPaused)
            {
                _guard.Watch();
                _manager.ActivateStartupModules();
                RaiseStartNotice();
            }
        }

        private void DismissStartNotice()
        {
            _turnedOff = null;
            RaiseStartNotice();
            _ = Task.Run(() => _guard.ForgetTurnedOff());
        }

        /// <summary>The module was turned on or uninstalled, here or anywhere else.</summary>
        private void RefreshStartNotice()
        {
            if (_turnedOff != null && (_turnedOff.IsEnabled || !_turnedOff.IsInstalled))
            {
                DismissStartNotice();
            }
        }

        private void RaiseStartNotice()
        {
            OnPropertyChanged(nameof(StartNotice));
            OnPropertyChanged(nameof(HasStartNotice));
            OnPropertyChanged(nameof(StartNoticeAction));
            OnPropertyChanged(nameof(CanDismissStartNotice));
        }

        public bool IsListEmpty => !IsCatalogLoading && _storeView.IsEmpty;

        public bool ShowSkeletons => IsCatalogLoading && _storeView.IsEmpty;

        public string EmptyIcon { get; private set; }

        public string EmptyTitle { get; private set; }

        public string EmptyText { get; private set; }

        public bool EmptyOffersAvailable { get; private set; }

        /// <summary>
        /// Loads the catalog. A remote catalog is fetched only when <paramref name="force"/> is set or the update
        /// frequency is due; otherwise the saved copy is used. A local (bundled) catalog is always read.
        /// With <paramref name="openHostUpdate"/>, a newer SwissTechKnife opens its confirmation instead of a toast.
        /// </summary>
        public async Task ReloadCatalogAsync(bool force = false, bool announce = false, bool openHostUpdate = false)
        {
            HostSettings settings = _settings.Current;
            Uri uri = _catalogUri();
            bool live = force || uri.IsFile || UpdateSchedule.IsDue(settings.UpdateFrequency, settings.LastUpdateCheckUtc, DateTime.UtcNow);
            int updatesBefore = AnnouncedUpdates;
            HashSet<string> offeredBefore = OfferedModules();
            // Checks count from when they start, so the next timer tick finds the schedule due.
            DateTime startedUtc = DateTime.UtcNow;
            _updateTimer.Stop();
            CatalogState = CatalogState.Loading;
            try
            {
                await _manager.RefreshCatalogAsync(uri, live, CancellationToken.None);
            }
            catch
            {
                CatalogState = CatalogState.Failed; // never stuck on "loading", which also disables checking again
                throw;
            }
            finally
            {
                _updateTimer.Start();
            }
            CatalogResult result = _manager.LastCatalog;
            if (live && result.Error == null)
            {
                settings.LastUpdateCheckUtc = UpdateSchedule.FormatUtc(startedUtc);
                _settings.Save();
            }
            Settings.Refresh();
            if (result.Error == null)
            {
                CatalogState = CatalogState.Ready;
            }
            else if (result.FromCache)
            {
                CatalogState = CatalogState.Offline;
            }
            else
            {
                CatalogState = CatalogState.Failed;
            }
            bool hostOffered = await ApplyLoadedCatalogAsync();
            if (openHostUpdate && Settings.HostUpdate.IsAvailable)
            {
                Settings.HostUpdate.ShowUpdate();
            }
            else if ((hostOffered && !Settings.HostUpdate.UpdatesOnItsOwn) || (announce && force && Settings.HostUpdate.IsAvailable))
            {
                // The first check that finds a new SwissTechKnife says so, startup included; "Check now" repeats it.
                NotifyHostUpdate();
            }
            if (announce && result.Error == null)
            {
                if (!AnnounceModules(updatesBefore, offeredBefore) && force)
                {
                    if (UpdateCount > 0)
                    {
                        NotifyModuleUpdates(UpdateCount);
                    }
                    else if (!Settings.HostUpdate.IsAvailable)
                    {
                        Notify(Strings.Get("AllUpToDate"), NotificationKind.Info);
                    }
                }
            }
            else if (announce && force)
            {
                Notify(Strings.Get("UpdateCheckFailed"), NotificationKind.Warning);
            }
            _ = AutoInstallAsync();
            if (_announced)
            {
                await CheckIfNeededAsync(); // It arrived while this load ran.
            }
        }

        /// <summary>
        /// Lets the update service announce new versions. Only for the published catalog, and only when the user wants to
        /// hear right away: any other frequency keeps no connection.
        /// </summary>
        public void ListenForUpdates() => _listener.Listen(
            UpdateSchedule.Normalize(_settings.Current.UpdateFrequency) == UpdateSchedule.Frequent
            && _catalogUri().AbsoluteUri == CatalogClient.DefaultCatalogUrl);

        private async void OnCatalogAnnounced(string commit)
        {
            if (_manager.AnnounceCatalog(commit))
            {
                _announced = true;
                await CheckIfNeededAsync();
            }
        }

        /// <summary>Checks in the background when a catalog was announced or the schedule is due; a failed check waits for the next timer tick.</summary>
        private async Task CheckIfNeededAsync()
        {
            if (_isChecking)
            {
                return; // The running loop sees what was announced meanwhile.
            }
            _isChecking = true;
            try
            {
                while (!IsCatalogLoading && (_announced || UpdateSchedule.IsDue(_settings.Current.UpdateFrequency, _settings.Current.LastUpdateCheckUtc, DateTime.UtcNow, _listener.IsConnected)))
                {
                    bool announced = _announced;
                    _announced = false;
                    if (!await CheckInBackgroundAsync())
                    {
                        _announced |= announced;
                        return;
                    }
                }
            }
            finally
            {
                _isChecking = false;
            }
        }

        /// <summary>
        /// The check while the app runs. It is silent: no loading state, and a failure (false) leaves everything as it
        /// is until the next try. Only a catalog that changed reaches the lists.
        /// </summary>
        private async Task<bool> CheckInBackgroundAsync()
        {
            int updatesBefore = AnnouncedUpdates;
            HashSet<string> offeredBefore = OfferedModules();
            DateTime startedUtc = DateTime.UtcNow;
            _updateTimer.Stop();
            try
            {
                bool changed = await _manager.CheckCatalogAsync(_catalogUri(), CancellationToken.None);
                _backgroundCheckFailing = false;
                HostSettings settings = _settings.Current;
                settings.LastUpdateCheckUtc = UpdateSchedule.FormatUtc(startedUtc);
                if (UpdateSchedule.Interval(settings.UpdateFrequency) > UpdateSchedule.FrequentInterval)
                {
                    _settings.Save(); // Checks this frequent are not worth a disk write: the next start checks anyway.
                }
                Settings.RefreshLastCheck();
                if (!changed || IsCatalogLoading)
                {
                    return true; // A check the user started meanwhile reports for both.
                }
                CatalogState = CatalogState.Ready;
                if (await ApplyLoadedCatalogAsync() && !Settings.HostUpdate.UpdatesOnItsOwn)
                {
                    NotifyHostUpdate();
                }
                AnnounceModules(updatesBefore, offeredBefore);
                _ = AutoInstallAsync();
                return true;
            }
            catch (Exception ex)
            {
                // Offline for hours must not fill the log.
                if (!_backgroundCheckFailing)
                {
                    _backgroundCheckFailing = true;
                    Log.Warn(Source, "Scheduled update check failed; trying again every few minutes: " + ex.Message);
                }
                return false;
            }
            finally
            {
                _updateTimer.Start();
            }
        }

        /// <summary>Modules the current catalog can install; null before there is one, when every module would count as new.</summary>
        private HashSet<string> OfferedModules()
        {
            Catalog catalog = _manager.LastCatalog?.Catalog;
            return catalog == null || catalog.Modules.Count == 0
                ? null
                : new HashSet<string>(catalog.Modules.Where(m => m.IsAvailable).Select(m => m.Id));
        }

        private void NotifyHostUpdate() => Notify(Strings.Format("HostUpdateToast", Settings.HostUpdate.LatestVersionText), NotificationKind.Success);

        /// <summary>Updates waiting for the user. The ones that install on their own are told by the green dot instead.</summary>
        private int AnnouncedUpdates => _manager.Items.Count(i => i.HasUpdate && !i.UpdatesOnItsOwn);

        private void NotifyModuleUpdates(int updates) =>
            Notify(updates == 1 ? Strings.Get("ModuleUpdatesOne") : Strings.Format("ModuleUpdatesMany", updates), NotificationKind.Success);

        /// <summary>Says which modules are new or have a newer version since before the check. False when none are.</summary>
        private bool AnnounceModules(int updatesBefore, HashSet<string> offeredBefore)
        {
            int updates = AnnouncedUpdates;
            bool newUpdates = updates > updatesBefore;
            if (newUpdates)
            {
                NotifyModuleUpdates(updates);
            }
            List<ModuleItem> added = offeredBefore == null
                ? new List<ModuleItem>()
                : _manager.Items.Where(i => !i.IsInstalled && i.CatalogEntry != null && i.CatalogEntry.IsAvailable && !offeredBefore.Contains(i.Id)).ToList();
            if (added.Count > 0)
            {
                Notify(added.Count == 1 ? Strings.Format("NewModulesOne", added[0].Name) : Strings.Format("NewModulesMany", added.Count), NotificationKind.Success);
            }
            return newUpdates || added.Count > 0;
        }

        /// <summary>Brings the lists and SwissTechKnife's own update in line with the manager's catalog. True the first time a new SwissTechKnife is offered.</summary>
        private async Task<bool> ApplyLoadedCatalogAsync()
        {
            RefreshLists();
            foreach (ModuleItem repaired in await _manager.RepairMissingAsync())
            {
                Notify(Strings.Format("ModuleRepaired", repaired.Name), NotificationKind.Success);
                if (ReferenceEquals(repaired, _currentModule) && IsModulePageActive && CurrentPage == null)
                {
                    RetryPage();
                }
            }
            CatalogResult catalog = _manager.LastCatalog;
            return Settings.HostUpdate.SetRelease(catalog.Catalog.Host, catalog.Source);
        }

        /// <summary>Told by the window. Hidden, minimized or left alone for a while, nothing on it is being used.</summary>
        public void WindowChanged(bool shown, bool active)
        {
            _windowShown = shown;
            _inactiveSinceUtc = active ? (DateTime?)null : _inactiveSinceUtc ?? DateTime.UtcNow;
            if (shown && active && IsModulePageActive && _currentModule != null)
            {
                ShowUpdated(_currentModule); // Updated behind its own page while the window was away.
            }
        }

        private bool IsWindowInUse => _windowShown && (_inactiveSinceUtc == null || DateTime.UtcNow - _inactiveSinceUtc.Value < InactiveLimit);

        /// <summary>Its page or its details are what the user is looking at.</summary>
        private bool IsInUse(ModuleItem item) =>
            IsWindowInUse && (ReferenceEquals(item, _selectedModule) || (IsModulePageActive && ReferenceEquals(item, _currentModule)));

        /// <summary>
        /// Installs, without asking, the updates the user allowed: the modules one by one and SwissTechKnife last, which
        /// restarts the app. What is being used waits for the next timer tick; a failure waits longer.
        /// </summary>
        private async Task AutoInstallAsync()
        {
            if (_isAutoInstalling)
            {
                return;
            }
            _isAutoInstalling = true;
            try
            {
                foreach (ModuleItem item in _manager.Items.Where(i => i.UpdatesOnItsOwn).ToList())
                {
                    // Asked again for each one: things change while the others install.
                    if (_manager.IsPaused || item.IsBusy || !item.UpdatesOnItsOwn || IsInUse(item) || MustWait(item.Id))
                    {
                        continue;
                    }
                    try
                    {
                        await _manager.InstallAsync(item, automatic: true);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Source, "Automatic update of " + item.Id + " failed; trying again later: " + ex.Message);
                        _autoInstallNotBefore[item.Id] = DateTime.UtcNow + AutoInstallRetry;
                    }
                }
                HostUpdateViewModel host = Settings.HostUpdate;
                if (host.UpdatesOnItsOwn && !host.IsConfirmOpen && MayRestart() && !MustWait(string.Empty)
                    && !await host.UpdateAutomaticallyAsync(MayRestart))
                {
                    _autoInstallNotBefore[string.Empty] = DateTime.UtcNow + AutoInstallRetry;
                }
            }
            catch (Exception ex)
            {
                Log.Error(Source, "Automatic update failed", ex);
                _autoInstallNotBefore[string.Empty] = DateTime.UtcNow + AutoInstallRetry;
            }
            finally
            {
                _isAutoInstalling = false;
            }
        }

        private bool MayRestart() => !IsWindowInUse && !_manager.Items.Any(i => i.IsBusy);

        private bool MustWait(string id) => _autoInstallNotBefore.TryGetValue(id, out DateTime notBefore) && DateTime.UtcNow < notBefore;

        private void OpenNotes(ModuleItem item)
        {
            if (!ShowUpdated(item))
            {
                SelectedModule = item;
                IsNotesTab = true;
            }
        }

        private void OpenHostNotes()
        {
            UpdatedNotice notice = Settings.HostUpdate.UpdatedNotice();
            if (notice == null)
            {
                Settings.HostUpdate.ShowCurrentNotes();
                return;
            }
            Updated = notice;
            AfterAnimation.Run(Settings.HostUpdate.MarkUpdateSeen);
        }

        /// <summary>Shows what the module's automatic updates brought, which also clears its green dot. False when there is nothing to show.</summary>
        private bool ShowUpdated(ModuleItem item)
        {
            UpdatedNotice notice = item.UpdatedNotice();
            if (notice == null)
            {
                return false;
            }
            Updated = notice;
            MarkSeen(item);
            return true;
        }

        private void MarkSeen(ModuleItem item)
        {
            if (item.WasUpdated)
            {
                AfterAnimation.Run(() => _manager.MarkUpdateSeen(item));
            }
        }

        private async Task CheckModuleUpdateAsync(ModuleItem item)
        {
            item.IsCheckingUpdate = true;
            try
            {
                await ReloadCatalogAsync(force: true);
            }
            finally
            {
                item.IsCheckingUpdate = false;
            }
            if (item.IsBusy)
            {
                return; // Already installing on its own.
            }
            if (item.HasUpdate)
            {
                // The confirmation lives over the details dialog, so the dialog opens first.
                SelectedModule = item;
                PendingUpdate = item;
            }
            else if (_manager.LastCatalog.Error != null)
            {
                Notify(Strings.Get("UpdateCheckFailed"), NotificationKind.Warning);
            }
            else
            {
                Notify(Strings.Format("ModuleUpToDate", item.Name), NotificationKind.Info);
            }
        }

        public void Notify(string message, NotificationKind kind)
        {
            var toast = new Toast(message, kind);
            Toasts.Add(toast);
            while (Toasts.Count > 3)
            {
                Toasts.RemoveAt(0);
            }
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(kind == NotificationKind.Error ? 6 : 3.5) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                DismissToast(toast);
            };
            timer.Start();
        }

        public void ShowModule(string id)
        {
            ModuleItem item = _manager.Find(id);
            if (item != null)
            {
                OpenModule(item);
            }
        }

        /// <summary>Shows a module's details (where it can be enabled), e.g. for a disabled module picked in the tray menu.</summary>
        public void ShowDetails(string id)
        {
            ModuleItem item = _manager.Find(id);
            if (item != null)
            {
                SelectedModule = item;
            }
        }

        private void DismissToast(Toast toast)
        {
            if (toast == null || toast.IsClosing)
            {
                return;
            }
            toast.IsClosing = true;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                Toasts.Remove(toast);
            };
            timer.Start();
        }

        private void ShowStore()
        {
            NotifyPageHidden();
            _currentModule = null;
            OnPropertyChanged(nameof(CurrentModule));
            CurrentPage = null;
            IsSettingsActive = false;
            IsStoreActive = true;
        }

        private void ShowSettings()
        {
            if (IsSettingsActive)
            {
                return;
            }
            NotifyPageHidden();
            _currentModule = null;
            OnPropertyChanged(nameof(CurrentModule));
            CurrentPage = null;
            Settings.Refresh();
            IsStoreActive = false;
            IsSettingsActive = true;
        }

        private void OpenCard(ModuleItem item)
        {
            if (item.IsEnabled)
            {
                OpenModule(item);
            }
            else
            {
                SelectedModule = item;
            }
        }

        /// <summary>The user opens the module: its page and, after an automatic update, what changed.</summary>
        private void OpenModule(ModuleItem item)
        {
            if (item == null || !item.IsEnabled)
            {
                return;
            }
            OpenPage(item);
            ShowUpdated(item); // After the page: a new version that does not start goes back to the one before.
        }

        private void OpenPage(ModuleItem item)
        {
            SelectedModule = null;
            if (ReferenceEquals(item, _currentModule) && IsModulePageActive)
            {
                return;
            }
            NotifyPageHidden();
            _currentModule = item;
            OnPropertyChanged(nameof(CurrentModule));
            IsSettingsActive = false;
            IsStoreActive = false;

            FrameworkElement page = null;
            if (_manager.TryActivate(item))
            {
                try
                {
                    page = _manager.Runtime.GetView(item.Id);
                    item.PageError = null;
                }
                catch (Exception ex)
                {
                    Log.Error(Source, "CreateView failed for " + item.Id, ex);
                    item.PageError = Strings.Format("PageFailed", ex.Message);
                }
            }
            CurrentPage = page;
            NotifyPageShown();
        }

        private void ShowDescriptionTab() => DialogTab = DialogTab.Description;

        /// <summary>Activates the module if needed and asks it for its settings view.</summary>
        private void LoadSettingsPage(ModuleItem item)
        {
            SettingsError = null;
            FrameworkElement page = null;
            if (!item.HasModuleSettings)
            {
                // Host options only: the module is not loaded just to open the tab.
            }
            else if (_manager.TryActivate(item))
            {
                try
                {
                    page = _manager.Runtime.GetSettingsView(item.Id);
                    if (page == null)
                    {
                        SettingsError = Strings.Get("NoSettingsInVersion");
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(Source, "CreateSettingsView failed for " + item.Id, ex);
                    SettingsError = Strings.Format("SettingsOpenFailed", ex.Message);
                }
            }
            else
            {
                SettingsError = item.PageError;
            }
            SettingsPage = page;
        }

        private void RetryPage()
        {
            ModuleItem item = _currentModule;
            if (item == null)
            {
                return;
            }
            _manager.Runtime.Deactivate(item.Id);
            _currentModule = null;
            IsStoreActive = true;
            OpenPage(item);
        }

        private async Task InstallAsync(ModuleItem item)
        {
            bool update = item.IsInstalled;
            try
            {
                if (!await _manager.InstallAsync(item))
                {
                    return; // Went back to the version before, which WentBack already reported.
                }
                if (item.RestartRequired)
                {
                    Notify(Strings.Format("ModuleUpdatedRestart", item.Name), NotificationKind.Info);
                }
                else
                {
                    Notify(Strings.Format(update ? "ModuleUpdated" : "ModuleInstalled", item.Name), NotificationKind.Success);
                }
            }
            catch (ModuleInstallException ex)
            {
                item.Error = ex.Message;
                Notify(Strings.Format("InstallFailed", item.Name), NotificationKind.Error);
            }
        }

        /// <summary>Detaches the views of a module whose code an update is about to replace.</summary>
        private void OnModuleReloading(object sender, ModuleItem item)
        {
            if (ReferenceEquals(_currentModule, item) && IsModulePageActive)
            {
                NotifyPageHidden();
                CurrentPage = null;
                _reopenAfterReload = true;
            }
            if (ReferenceEquals(_selectedModule, item) && SettingsPage != null)
            {
                SettingsPage = null;
                _reloadSettingsAfterReload = true;
            }
        }

        /// <summary>Shows the new version's views where the old ones were.</summary>
        private void OnModuleReloaded(object sender, ModuleItem item)
        {
            if (_reopenAfterReload)
            {
                _reopenAfterReload = false;
                if (ReferenceEquals(_currentModule, item) && IsModulePageActive)
                {
                    _currentModule = null;
                    OpenPage(item);
                }
            }
            if (_reloadSettingsAfterReload)
            {
                _reloadSettingsAfterReload = false;
                if (ReferenceEquals(_selectedModule, item) && IsSettingsTab)
                {
                    LoadSettingsPage(item);
                }
            }
        }

        private void Uninstall(ModuleItem item)
        {
            if (!item.ConfirmingUninstall)
            {
                item.ConfirmingUninstall = true;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    item.ConfirmingUninstall = false;
                };
                timer.Start();
                return;
            }
            item.ConfirmingUninstall = false;
            if (ReferenceEquals(_currentModule, item))
            {
                ShowStore();
            }
            if (ReferenceEquals(_selectedModule, item))
            {
                ShowDescriptionTab();
                SettingsPage = null;
            }
            _manager.Uninstall(item);
            Notify(Strings.Format("ModuleUninstalled", item.Name), NotificationKind.Success);
        }

        private void SetEnabled(ModuleItem item, bool enabled)
        {
            if (!enabled && ReferenceEquals(_currentModule, item))
            {
                ShowStore();
            }
            if (!enabled && ReferenceEquals(_selectedModule, item))
            {
                ShowDescriptionTab();
                SettingsPage = null;
            }
            _manager.SetEnabled(item, enabled);
            if (enabled)
            {
                _ = AutoInstallAsync();
            }
        }

        private void NotifyPageHidden()
        {
            if (IsModulePageActive && PageLifecycle is IModuleViewLifecycle lifecycle)
            {
                SafeLifecycle(lifecycle.OnViewHidden);
            }
        }

        private void NotifyPageShown()
        {
            if (PageLifecycle is IModuleViewLifecycle lifecycle)
            {
                SafeLifecycle(lifecycle.OnViewShown);
            }
        }

        /// <summary>The page itself, or its view model, may opt into show/hide callbacks.</summary>
        private IModuleViewLifecycle PageLifecycle => _currentPage as IModuleViewLifecycle ?? _currentPage?.DataContext as IModuleViewLifecycle;

        private static void SafeLifecycle(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error(Source, "Module view lifecycle callback failed", ex);
            }
        }

        private void ApplySearch()
        {
            _searchDebounce.Stop();
            _appliedSearch = _searchText.Trim();
            RefreshLists();
        }

        private bool StoreFilter(object obj)
        {
            var item = (ModuleItem)obj;
            bool inTab = _tab == StoreTab.All || (_tab == StoreTab.Installed ? item.IsInstalled : !item.IsInstalled);
            return inTab && item.Matches(_appliedSearch);
        }

        /// <summary>The All tab splits the list into Installed and Available sections; the other tabs are one list.</summary>
        private bool ApplyStoreSections()
        {
            bool sectioned = _tab == StoreTab.All;
            if (sectioned == (_storeView.GroupDescriptions.Count > 0))
            {
                return false;
            }
            if (sectioned)
            {
                _storeView.GroupDescriptions.Add(new StoreSectionGroup());
            }
            else
            {
                _storeView.GroupDescriptions.Clear();
            }
            return true;
        }

        private static string StoreKey(ModuleItem item) => (item.IsInstalled ? "+" : "-") + item.Id;

        private string StoreSignature() => string.Join("|", _manager.Items.Where(i => StoreFilter(i)).Select(StoreKey));

        private void RefreshLists()
        {
            // Refresh a view only when its membership changed: a refresh regenerates every card,
            // which is visible (entry animations) and costly when, say, a switch just toggled.
            // The store signature carries the install state too: in the All tab installing moves a card up.
            RefreshIfChanged(_storeView, StoreFilter, ref _storeSignature, StoreKey);
            RefreshIfChanged(_sidebarView, o => ((ModuleItem)o).IsEnabled, ref _sidebarSignature, i => i.Id);
            OnPropertyChanged(nameof(AllCount));
            OnPropertyChanged(nameof(AvailableCount));
            OnPropertyChanged(nameof(InstalledCount));
            OnPropertyChanged(nameof(UpdateCount));
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(HasSidebarModules));
            RefreshEmptyState();
        }

        private void RefreshIfChanged(ListCollectionView view, Predicate<object> filter, ref string signature, Func<ModuleItem, string> key)
        {
            string current = string.Join("|", _manager.Items.Where(i => filter(i)).Select(key));
            if (current != signature)
            {
                signature = current;
                view.Refresh();
            }
        }

        private void RefreshEmptyState()
        {
            EmptyOffersAvailable = false;
            if (!string.IsNullOrEmpty(_appliedSearch))
            {
                EmptyIcon = "";
                EmptyTitle = Strings.Get("EmptySearchTitle");
                EmptyText = Strings.Format("EmptySearchText", _appliedSearch);
            }
            else if (_tab == StoreTab.Installed)
            {
                EmptyIcon = "";
                EmptyTitle = Strings.Get("EmptyInstalledTitle");
                EmptyText = Strings.Get("EmptyInstalledText");
                EmptyOffersAvailable = AvailableCount > 0;
            }
            else if (_catalogState == CatalogState.Failed)
            {
                EmptyIcon = "";
                EmptyTitle = Strings.Get("EmptyFailedTitle");
                EmptyText = Strings.Get("EmptyFailedText");
            }
            else if (_tab == StoreTab.All)
            {
                EmptyIcon = "";
                EmptyTitle = Strings.Get("EmptyCatalogTitle");
                EmptyText = Strings.Get("EmptyCatalogText");
            }
            else
            {
                EmptyIcon = "";
                EmptyTitle = Strings.Get("EmptyAllTitle");
                EmptyText = Strings.Get("EmptyAllText");
            }
            OnPropertyChanged(nameof(EmptyIcon));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(EmptyOffersAvailable));
            OnPropertyChanged(nameof(IsListEmpty));
            OnPropertyChanged(nameof(ShowSkeletons));
        }

        /// <summary>Re-reads every text the view models build in code; XAML text follows on its own.</summary>
        private void OnLanguageChanged()
        {
            Settings.HostUpdate.RefreshText();
            OnPropertyChanged(nameof(CatalogMessage));
            RaiseStartNotice();
            RefreshEmptyState();
            foreach (ModuleItem item in _manager.Items)
            {
                item.RefreshText();
            }
        }

        private void ReportError(Exception ex)
        {
            Log.Error(Source, "Command failed", ex);
            Notify(Strings.Format("SomethingWentWrong", ex.Message), NotificationKind.Error);
        }
    }

    /// <summary>Store section of a module: <see cref="StoreTab.Installed"/> or <see cref="StoreTab.Available"/>.</summary>
    internal sealed class StoreSectionGroup : GroupDescription
    {
        public override object GroupNameFromItem(object item, int level, System.Globalization.CultureInfo culture) =>
            ((ModuleItem)item).IsInstalled ? StoreTab.Installed : StoreTab.Available;
    }

    /// <summary>Installed modules before available ones; ties keep the source (catalog) order, so the sort is stable.</summary>
    internal sealed class InstalledFirstComparer : System.Collections.IComparer
    {
        private readonly System.Collections.Generic.IList<ModuleItem> _source;

        public InstalledFirstComparer(System.Collections.Generic.IList<ModuleItem> source)
        {
            _source = source;
        }

        public int Compare(object x, object y)
        {
            var a = (ModuleItem)x;
            var b = (ModuleItem)y;
            if (a.IsInstalled != b.IsInstalled)
            {
                return a.IsInstalled ? -1 : 1;
            }
            return _source.IndexOf(a).CompareTo(_source.IndexOf(b));
        }
    }

    public sealed class Toast : ObservableObject
    {
        private bool _isClosing;

        public Toast(string message, NotificationKind kind)
        {
            Message = message;
            Kind = kind;
        }

        public string Message { get; }

        public NotificationKind Kind { get; }

        public string Icon
        {
            get
            {
                switch (Kind)
                {
                    case NotificationKind.Success: return "";
                    case NotificationKind.Warning: return "";
                    case NotificationKind.Error: return "";
                    default: return "";
                }
            }
        }

        public bool IsClosing
        {
            get => _isClosing;
            set => Set(ref _isClosing, value);
        }
    }
}
