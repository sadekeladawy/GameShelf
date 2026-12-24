using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using GameShelf.Core.Services.PlaytimeImport;
using GameShelf.Core.Utilities;

namespace GameShelf.App.ViewModels;

public sealed record GameSessionEntryViewModel(
    string EntryId,
    bool IsImportedBaseline,
    string Label,
    string? SubLabel,
    string DurationText)
{
    public bool HasSubLabel => !string.IsNullOrWhiteSpace(SubLabel);
}

public sealed partial class MainViewModel : ObservableObject, IMemoryHibernationParticipant, IDisposable
{
    private const string InitialScanDoneKey = "HasCompletedInitialScan";

    private readonly IGameRepository _repository;
    private readonly IGameDiscoveryOrchestrator _discoveryOrchestrator;
    private readonly ILibraryWatcherService _watcherService;
    private readonly IDiscoveryLogger _discoveryLogger;
    private readonly IGameLauncherService _launcherService;
    private readonly IArtworkService _artworkService;
    private readonly ArtworkQueueService _artworkQueue;
    private readonly ImageCacheService _imageCache;
    private readonly ISettingsService _settingsService;
    private readonly IDialogService _dialogService;
    private readonly PlaytimeStatsService _playtimeStatsService;
    private readonly GameNotesService _notesService;
    private readonly AmbientColorController _ambientController;
    private readonly bool _ownsAmbientController;
    private readonly FitMyTimeService _fitMyTimeService;
    private readonly IGameMetaService _gameMetaService;
    private readonly bool _ownsGameMetaService;
    private readonly PlayBudgetService _playBudgetService;
    private readonly CrashDoctorService _crashDoctorService;
    private readonly PlaytimeImportService _playtimeImportService;
    private readonly IExternalGameTrackerService _externalGameTracker;
    private readonly bool _ownsExternalGameTracker;
    private readonly ISaveVaultService _saveVaultService;
    private readonly IGameRitualService _ritualService;
    private readonly IPowerPlanProvider _powerPlanProvider;
    private readonly IAudioDeviceProvider _audioDeviceProvider;
    private readonly IMemoryGalleryService _memoryGalleryService;
    private readonly IThemeAudioService _themeAudioService;
    private readonly bool _ownsThemeAudioService;
    private readonly IDiscordRpcService _discordRpcService;
    private readonly bool _ownsDiscordRpcService;
    private readonly IGameWikiService _wikiService;
    private readonly ISessionHealthMonitorService _sessionHealthMonitor;
    private readonly bool _ownsSessionHealthMonitor;
    private readonly IPhoneCompanionServer _phoneCompanionServer;
    private readonly bool _ownsPhoneCompanionServer;
    private readonly Dictionary<string, DateTime> _runningGameStartedUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sessionSaveSnapshotMap = new(StringComparer.OrdinalIgnoreCase);
    private IWindowTrayService? _windowTrayService;
    private readonly List<string> _recentLaunchLogs = new();
    private bool _isSyncingHideOverrideOption;
    private bool _isSyncingCompletionOption;
    private CancellationTokenSource? _postExitSyncCts;
    private CancellationTokenSource? _ambientBackfillCts;

    public string ParticipantName => "MainViewModel";

    private readonly List<GameCardViewModel> _allGames = new();
    private readonly Dictionary<string, GameCardViewModel> _gamesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GameCollection> _collections = new();
    private readonly Dictionary<string, HashSet<string>> _collectionToGames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _gameToCollections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GameNote> _latestNotesByGame = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GameMeta> _gameMetaById = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PlaySession> _cachedSessions = new();
    private readonly Queue<PendingResumeNotePrompt> _resumePromptQueue = new();
    private readonly HashSet<string> _multiSelectedGameIds = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastClickedGameId;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _toastCts;
    private NavigationSection? _sectionBeforeSearch;

    public SettingsViewModel Settings { get; }
    public StatsViewModel Stats { get; }
    public QuickLaunchSearchEngine QuickLaunchSearch { get; }
    public GameNotesService NotesService => _notesService;
    public AmbientColorController Ambient => _ambientController;
    public ResumeNotePromptViewModel ResumeNotePrompt { get; } = new();
    public FitMyTimePanelViewModel FitMyTime { get; } = new();
    public PlayBudgetReminderViewModel PlayBudgetReminder { get; } = new();
    public CrashDoctorCardViewModel CrashDoctorCard { get; } = new();
    public FitMyTimeService FitMyTimeService => _fitMyTimeService;
    public PlayBudgetService PlayBudgetService => _playBudgetService;
    public CrashDoctorService CrashDoctorService => _crashDoctorService;
    public IReadOnlyList<GameCollection> UserCollections => _collections;
    public IReadOnlyDictionary<string, GameNote> LatestNotesByGame => _latestNotesByGame;
    public int PendingResumePromptQueueCount => _resumePromptQueue.Count;

    public Func<bool>? IsMainWindowVisibleProvider { get; set; }
    public Func<bool>? IsFullscreenExclusiveProvider { get; set; }

    public ObservableCollection<GameCardViewModel> FilteredGames { get; } = new();
    public ObservableCollection<GameCardViewModel> ResumeGames { get; } = new();
    public ObservableCollection<GameCardViewModel> UpNextQueueGames { get; } = new();
    public ObservableCollection<CollectionChipViewModel> CollectionChips { get; } = new();
    public ObservableCollection<PinnedCollectionRowViewModel> PinnedHomeCollections { get; } = new();
    public ObservableCollection<PlaytimeBarItemViewModel> SelectedGameLast7Days { get; } = new();
    public ObservableCollection<GameSessionEntryViewModel> SelectedGameSessionEntries { get; } = new();
    public ObservableCollection<GameNoteItemViewModel> SelectedGameNotes { get; } = new();
    public ObservableCollection<CrashIncidentItemViewModel> SelectedGameCrashReports { get; } = new();
    public ObservableCollection<SaveSnapshotItemViewModel> SelectedGameSnapshots { get; } = new();
    public ObservableCollection<SaveFolderSuggestion> DetectedSaveFolders { get; } = new();
    public ObservableCollection<CompanionAppItemViewModel> SelectedGameCompanionApps { get; } = new();
    public ObservableCollection<GalleryScreenshotItemViewModel> SelectedGameScreenshots { get; } = new();
    public ObservableCollection<NamedOption<string?>> AvailablePowerPlanOptions { get; } = new();
    public ObservableCollection<NamedOption<string?>> AvailableAudioDeviceOptions { get; } = new();
    public ObservableCollection<string> SelectedGameSweepExceptions { get; } = new();

    public IReadOnlyList<NamedOption<BackgroundSweepOverride>> GameSweepOverrideOptions { get; } =
    [
        new("Use global Focus Sweep setting", BackgroundSweepOverride.UseGlobal),
        new("Always disable for this game", BackgroundSweepOverride.ForceDisable),
        new("Always enable for this game", BackgroundSweepOverride.ForceEnable)
    ];

    [ObservableProperty] private bool _isSaveVaultBusy;
    [ObservableProperty] private bool _isGalleryScanning;
    [ObservableProperty] private string _newSnapshotLabelText = string.Empty;
    [ObservableProperty] private bool _selectedGameRitualEnabled;
    [ObservableProperty] private bool _selectedGameRitualQuietMode;
    [ObservableProperty] private NamedOption<string?>? _selectedRitualPowerPlan;
    [ObservableProperty] private NamedOption<string?>? _selectedRitualAudioDevice;
    [ObservableProperty] private NamedOption<BackgroundSweepOverride>? _selectedRitualSweepOverride;
    [ObservableProperty] private string _newSelectedGameSweepExceptionText = string.Empty;
    private bool _isSyncingRitualUi;

    public bool SelectedGameHasSnapshots => SelectedGameSnapshots.Count > 0;
    public bool HasDetectedSaveFolders => DetectedSaveFolders.Count > 0;
    public bool SelectedGameHasCompanionApps => SelectedGameCompanionApps.Count > 0;
    public bool SelectedGameHasScreenshots => SelectedGameScreenshots.Count > 0;
    public bool SelectedGameHasSweepExceptions => SelectedGameSweepExceptions.Count > 0;
    public ISaveVaultService SaveVaultService => _saveVaultService;
    public IGameRitualService RitualService => _ritualService;
    public IMemoryGalleryService MemoryGalleryService => _memoryGalleryService;
    public IThemeAudioService ThemeAudioService => _themeAudioService;
    public IDiscordRpcService DiscordRpcService => _discordRpcService;
    public IGameWikiService WikiService => _wikiService;
    public ISessionHealthMonitorService SessionHealthMonitor => _sessionHealthMonitor;
    public IPhoneCompanionServer PhoneCompanionServer => _phoneCompanionServer;
    public GameWikiPanelViewModel SelectedGameWiki { get; }
    public DecisionRouletteViewModel DecisionRoulette { get; } = new();

    public event EventHandler<GameCardViewModel?>? OpenCompanionPopoutRequested;
    public event EventHandler<GameCardViewModel>? ActiveGameChangedForCompanion;
    public event EventHandler<string>? ExternalWikiChanged;

    public bool ShowThemeAudioDockButton => _settingsService.Current.EnableThemeAudio;
    public bool ShowControllerDockButton => _settingsService.Current.EnableControllerNavigation;
    public IReadOnlyList<GameCardViewModel> AllGamesSnapshot => _allGames;
    public bool IsAnyGameRunning => _launcherService.GetRunningGameIds().Count > 0 || _externalGameTracker.GetExternallyTrackedGameIds().Count > 0;
    public bool IsThemeAudioMuted => _themeAudioService.IsMuted;
    public string ThemeAudioMuteGlyph => _themeAudioService.IsMuted ? "\uE74F" : "\uE767";
    public string ThemeAudioMuteTooltip => _themeAudioService.IsMuted ? "Unmute theme audio" : "Mute theme audio";

    public event EventHandler? RunningStateChanged;

    public event EventHandler? CollectionFilterChanged;
    public event EventHandler<PendingResumeNotePrompt>? TrayResumeNotePromptRequested;
    public event EventHandler<PlayBudgetReminderEvent>? TrayPlayBudgetReminderRequested;

    // Preserved collections for backwards compatibility with any tests or callers
    public ObservableCollection<GameCardViewModel> HomeRecentlyPlayed { get; } = new();
    public ObservableCollection<GameCardViewModel> HomeFavorites { get; } = new();
    public ObservableCollection<GameCardViewModel> HomeRecentlyAdded { get; } = new();

    public IReadOnlyList<NamedOption<GamePlatform?>> PlatformFilterOptions { get; } =
    [
        new("All Sources", null),
        new("Steam", GamePlatform.Steam),
        new("Epic", GamePlatform.Epic),
        new("GOG", GamePlatform.Gog),
        new("EA", GamePlatform.Ea),
        new("Ubisoft", GamePlatform.Ubisoft),
        new("Xbox", GamePlatform.Xbox),
        new("Battle.net", GamePlatform.BattleNet),
        new("Rockstar", GamePlatform.Rockstar),
        new("Folder Scan", GamePlatform.Custom),
        new("Manual", GamePlatform.Manual)
    ];

    public IReadOnlyList<NamedOption<GameSortOption>> SortOptions { get; } =
    [
        new("A–Z", GameSortOption.TitleAscending),
        new("Recently played", GameSortOption.RecentlyPlayed),
        new("Playtime", GameSortOption.MostPlayed),
        new("Recently added", GameSortOption.RecentlyAdded),
        new("Z–A", GameSortOption.TitleDescending)
    ];

    public IReadOnlyList<LaunchMethod> GameLaunchMethods { get; } = Enum.GetValues<LaunchMethod>();

    public IReadOnlyList<NamedOption<HideOnLaunchOverride>> HideOnLaunchOverrideOptions { get; } =
    [
        new("Use global setting", HideOnLaunchOverride.Default),
        new("Always", HideOnLaunchOverride.Always),
        new("Never", HideOnLaunchOverride.Never)
    ];

    public IReadOnlyList<NamedOption<CompletionStatus>> CompletionStatusOptions { get; } =
    [
        new("Not set", CompletionStatus.Unset),
        new("Playing now", CompletionStatus.PlayingNow),
        new("Up next", CompletionStatus.UpNext),
        new("On hold", CompletionStatus.OnHold),
        new("Beaten", CompletionStatus.Beaten),
        new("100% completed", CompletionStatus.Completed100),
        new("Endless", CompletionStatus.Endless),
        new("Dropped", CompletionStatus.Dropped)
    ];

    public IReadOnlyList<string> RecentLaunchLogEntries => _recentLaunchLogs;

    [ObservableProperty] private NavigationSection _selectedSection = NavigationSection.Home;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private NamedOption<GamePlatform?> _selectedPlatformFilter;
    [ObservableProperty] private NamedOption<GameSortOption> _selectedSortOption;
    [ObservableProperty] private GameCardViewModel? _selectedGame;
    [ObservableProperty] private GameCardViewModel? _heroGame;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private bool _isDragOver;

    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _scanStageText = string.Empty;
    [ObservableProperty] private string _scanDetailText = string.Empty;
    [ObservableProperty] private string _scanPillText = "Scanning for games…";
    [ObservableProperty] private double _scanProgressPercent;
    [ObservableProperty] private bool _isScanIndeterminate = true;

    [ObservableProperty] private bool _isArtworkBusy;
    [ObservableProperty] private int _artworkTotalCount;
    [ObservableProperty] private string _artworkProgressText = string.Empty;
    [ObservableProperty] private double _artworkProgressPercent;
    private AccentColorPreset _lastAppliedAccent = AccentColorPreset.Coral;

    [ObservableProperty] private string? _statusBannerText;
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private int _needsAttentionCount;

    [ObservableProperty] private int _totalGamesCount;
    [ObservableProperty] private int _recentlyPlayedCount;
    [ObservableProperty] private int _favoritesCount;
    [ObservableProperty] private int _installedCount;
    [ObservableProperty] private string _totalPlaytimeSummary = "0 hrs";

    [ObservableProperty] private double _cardWidth = 190;
    [ObservableProperty] private double _cardHeight = 322;

    // v1.4.0 Collections, Multi-select & Details Playtime
    [ObservableProperty] private string _activeCollectionChipId = CollectionChipViewModel.AllId;
    [ObservableProperty] private string _selectedGamePlaytimeTotal = "0 min";
    [ObservableProperty] private string _selectedGameSessionCountText = "0 sessions";
    [ObservableProperty] private string _selectedGameFirstPlayedText = "Not played yet";
    [ObservableProperty] private bool _selectedGameHasPlaytimeData;

    // v1.5.0 Manual Journal Entry & Screenshot Lightbox
    [ObservableProperty] private string _newManualNoteText = string.Empty;
    [ObservableProperty] private string? _newManualNoteScreenshotPath;
    [ObservableProperty] private byte[]? _newManualNotePastedBytes;
    [ObservableProperty] private string? _expandedScreenshotPath;

    // v1.6.0 / v1.6.4 I have time, Play budget Home indicator, and Details Troubleshooting
    [ObservableProperty] private string _homePlayBudgetText = string.Empty;
    [ObservableProperty] private double _homePlayBudgetFraction;
    [ObservableProperty] private string _selectedGameTypicalMinutesText = string.Empty;
    [ObservableProperty] private string _selectedGameTypicalMaxMinutesText = string.Empty;

    // v1.6.5 One-time playtime import prompt & Details session entries
    [ObservableProperty] private bool _showPlaytimeImportPrompt;
    [ObservableProperty] private NamedOption<HideOnLaunchOverride>? _selectedGameHideOnLaunchOption;
    [ObservableProperty] private NamedOption<CompletionStatus>? _selectedGameCompletionOption;
    [ObservableProperty] private bool _isUpNextQueueExpanded = true;
    public bool HasUpNextQueue => IsHomeView && !_prefs.Hidden.Contains("Up next") && UpNextQueueGames.Count > 0;
    public bool SelectedGameHasSessionEntries => SelectedGameSessionEntries.Count > 0;
    public PlaytimeImportService PlaytimeImportService => _playtimeImportService;
    public IExternalGameTrackerService ExternalGameTracker => _externalGameTracker;

    public bool SelectedGameHasNotes => SelectedGameNotes.Count > 0;
    public bool SelectedGameHasCrashReports => SelectedGameCrashReports.Count > 0;
    public int PendingResumePromptCount => _resumePromptQueue.Count;
    public bool PinLatestNoteOnHero => _settingsService.Current.PinLatestNoteOnHero;
    public bool ShowHeroPinnedNote => PinLatestNoteOnHero && HeroGame?.HasLatestNote == true;
    public bool ShowFitMyTimeHomeChip => IsHomeView && HasAnyGames && _settingsService.Current.EnableFitMyTimeHomeChip;
    public bool ShowHomePlayBudgetIndicator => IsHomeView && _settingsService.Current.EnablePlayBudget && !string.IsNullOrWhiteSpace(HomePlayBudgetText);
    public bool ShowHomeTopRow => IsHomeView && !_prefs.Hidden.Contains("Time picker") && (ShowFitMyTimeHomeChip || ShowHomePlayBudgetIndicator);
    public bool ShowHomeTopSpacer => IsHomeView && !ShowHomeTopRow;
    public bool ShowPageTitleHeader => !IsHomeView && !IsSettingsView && !IsStatsView;
    public bool HasNewManualNoteAttachment =>
        (!string.IsNullOrWhiteSpace(NewManualNoteScreenshotPath) && File.Exists(NewManualNoteScreenshotPath)) ||
        NewManualNotePastedBytes is { Length: > 0 };
    public bool CanAddManualNote => !string.IsNullOrWhiteSpace(NewManualNoteText) || HasNewManualNoteAttachment;
    public bool IsScreenshotLightboxOpen => !string.IsNullOrWhiteSpace(ExpandedScreenshotPath) && File.Exists(ExpandedScreenshotPath);

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool IsHomeView => SelectedSection == NavigationSection.Home && !IsSearchActive;
    public bool IsSettingsView => SelectedSection == NavigationSection.Settings && !IsSearchActive;
    public bool IsStatsView => SelectedSection == NavigationSection.Stats && !IsSearchActive;
    public bool IsLibraryView => !IsHomeView && !IsSettingsView && !IsStatsView;
    public bool IsLibrarySubTabsVisible =>
        !IsSettingsView &&
        !IsStatsView &&
        !IsSearchActive &&
        SelectedSection is NavigationSection.AllGames or NavigationSection.Installed or NavigationSection.RecentlyPlayed or NavigationSection.NeverPlayed or NavigationSection.NeedsAttention;

    [ObservableProperty] private bool _showGameSourceLabels;
    public bool ShowSourceFilterDropdown => IsLibrarySubTabsVisible && ShowGameSourceLabels;
    public double CardFooterHeight => ShowGameSourceLabels ? 48.0 : 32.0;

    public bool IsHomeDockActive => SelectedSection == NavigationSection.Home && !IsSearchActive;
    public bool IsLibraryDockActive =>
        !IsSearchActive &&
        SelectedSection is NavigationSection.AllGames or NavigationSection.Installed or NavigationSection.RecentlyPlayed or NavigationSection.NeverPlayed or NavigationSection.NeedsAttention;
    public bool IsFavoritesDockActive => SelectedSection == NavigationSection.Favorites && !IsSearchActive;
    public bool IsStatsDockActive => SelectedSection == NavigationSection.Stats && !IsSearchActive;
    public bool IsSettingsDockActive => SelectedSection == NavigationSection.Settings && !IsSearchActive;

    public bool IsDetailsOpen => SelectedGame is not null && !IsSettingsView && !IsStatsView;
    public bool HasAnyGames => TotalGamesCount > 0;
    public bool HasHeroGame => HeroGame is not null;
    public bool ShowHeroSection => IsHomeView && !_prefs.Hidden.Contains("Spotlight") && HasHeroGame;
    public bool HasPinnedHomeCollections => IsHomeView && !_prefs.Hidden.Contains("Collections") && PinnedHomeCollections.Count > 0;
    public bool HasResumeGames => ResumeGames.Count > 0 && !_prefs.Hidden.Contains("Resume");
    public bool HasHomeRecentlyPlayed => HomeRecentlyPlayed.Count > 0;
    public bool HasHomeFavorites => HomeFavorites.Count > 0;
    public bool HasNeedsAttention => NeedsAttentionCount > 0;
    public bool HasStatusBanner => !string.IsNullOrWhiteSpace(StatusBannerText);
    public bool ShowArtworkProgressPill => IsArtworkBusy && !IsScanning && ArtworkTotalCount > 2;

    public CollectionChipViewModel? ActiveCollectionChip =>
        CollectionChips.FirstOrDefault(c => string.Equals(c.Id, ActiveCollectionChipId, StringComparison.OrdinalIgnoreCase));
    public bool IsViewingUserCollection => IsLibrarySubTabsVisible && ActiveCollectionChip?.IsUserCollection == true;
    public string? ActiveUserCollectionId => IsViewingUserCollection ? ActiveCollectionChip?.Id : null;
    public string ActiveUserCollectionName => ActiveCollectionChip?.Name ?? string.Empty;

    public int MultiSelectedCount => _multiSelectedGameIds.Count;
    public bool HasMultiSelection => _multiSelectedGameIds.Count > 1;
    public string MultiSelectionBannerText => $"{_multiSelectedGameIds.Count} games selected";

    public bool ShowFirstScanEmptyState => !IsSettingsView && !IsStatsView && !IsLoading && IsScanning && !HasAnyGames;
    public bool ShowEmptyLibraryState => !IsSettingsView && !IsStatsView && !IsLoading && !IsScanning && !HasAnyGames;
    public bool ShowNoSearchMatchesState => !IsSettingsView && !IsStatsView && !IsLoading && HasAnyGames && IsSearchActive && FilteredGames.Count == 0;
    public bool ShowNoFavoritesState => !IsSettingsView && !IsStatsView && !IsLoading && HasAnyGames && !IsSearchActive && SelectedSection == NavigationSection.Favorites && FilteredGames.Count == 0;
    public bool ShowEmptyUserCollectionState => !IsSettingsView && !IsStatsView && !IsLoading && HasAnyGames && !IsSearchActive && IsViewingUserCollection && FilteredGames.Count == 0;
    public bool ShowNonGridHeader => !IsHomeView && !IsSettingsView && !IsStatsView;
    public bool ShowEmptyFilterState => !IsSettingsView && !IsStatsView && !IsLoading && HasAnyGames && !IsSearchActive && !ShowEmptyUserCollectionState && SelectedSection != NavigationSection.Home && SelectedSection != NavigationSection.Favorites && FilteredGames.Count == 0;

    public bool ShowGamesGrid =>
        !IsSettingsView &&
        !IsStatsView &&
        !IsLoading &&
        HasAnyGames &&
        !ShowNoSearchMatchesState &&
        !ShowNoFavoritesState &&
        !ShowEmptyUserCollectionState &&
        !ShowEmptyFilterState;

    public bool HasActiveFilters => IsSearchActive || SelectedPlatformFilter.Value.HasValue;

    public string HeroEyebrowText =>
        HeroGame?.HasPlayHistory == true ? "Pick up where you left off" : "Ready to play";

    public string SectionTitle
    {
        get
        {
            if (IsSearchActive) return "Search results";
            return SelectedSection switch
            {
                NavigationSection.Home => string.Empty,
                NavigationSection.Favorites => "Favorites",
                NavigationSection.Stats => "Playtime stats",
                NavigationSection.Settings => "Settings",
                _ => IsViewingUserCollection ? ActiveUserCollectionName : "Your library"
            };
        }
    }

    public string SectionSubtitle
    {
        get
        {
            if (IsSearchActive)
            {
                int n = FilteredGames.Count;
                return $"{n} {(n == 1 ? "game" : "games")} matching \"{SearchQuery.Trim()}\"";
            }

            return SelectedSection switch
            {
                NavigationSection.Home => string.Empty,
                NavigationSection.Favorites => $"{FavoritesCount} {(FavoritesCount == 1 ? "favorite" : "favorites")}",
                NavigationSection.Stats => "Your local sessions, streaks, and most-played games",
                NavigationSection.NeedsAttention => $"{NeedsAttentionCount} {(NeedsAttentionCount == 1 ? "game needs" : "games need")} executable confirmation",
                NavigationSection.Settings => "Appearance, Quick launch, collections, stats, and discovery",
                _ => $"{FilteredGames.Count} {(FilteredGames.Count == 1 ? "game" : "games")}"
            };
        }
    }

    public MainViewModel(
        IGameRepository repository,
        IGameDiscoveryOrchestrator discoveryOrchestrator,
        ILibraryWatcherService watcherService,
        IDiscoveryLogger discoveryLogger,
        IGameLauncherService launcherService,
        IArtworkService artworkService,
        ArtworkQueueService artworkQueue,
        ImageCacheService imageCache,
        ISettingsService settingsService,
        IDialogService dialogService,
        SettingsViewModel settingsViewModel,
        QuickLaunchSearchEngine? quickLaunchSearchEngine = null,
        PlaytimeStatsService? playtimeStatsService = null,
        StatsViewModel? statsViewModel = null,
        GameNotesService? gameNotesService = null,
        AmbientColorController? ambientController = null,
        FitMyTimeService? fitMyTimeService = null,
        PlayBudgetService? playBudgetService = null,
        CrashDoctorService? crashDoctorService = null,
        IGameMetaService? gameMetaService = null,
        PlaytimeImportService? playtimeImportService = null,
        IExternalGameTrackerService? externalGameTracker = null,
        IWindowTrayService? windowTrayService = null,
        ISaveVaultService? saveVaultService = null,
        IGameRitualService? ritualService = null,
        IPowerPlanProvider? powerPlanProvider = null,
        IAudioDeviceProvider? audioDeviceProvider = null,
        IMemoryGalleryService? memoryGalleryService = null,
        IThemeAudioService? themeAudioService = null,
        IDiscordRpcService? discordRpcService = null,
        IGameWikiService? wikiService = null,
        ISessionHealthMonitorService? sessionHealthMonitor = null,
        IPhoneCompanionServer? phoneCompanionServer = null,
        IModManagerService? modManager = null,
        IUpdateService? updateService = null)
    {
        _modManager = modManager ?? new ModManagerService(settingsViewModel.Paths);
        _updateService = updateService;
        _repository = repository;
        _discoveryOrchestrator = discoveryOrchestrator;
        _watcherService = watcherService;
        _discoveryLogger = discoveryLogger;
        _launcherService = launcherService;
        _artworkService = artworkService;
        _artworkQueue = artworkQueue;
        _imageCache = imageCache;
        _settingsService = settingsService;
        _dialogService = dialogService;
        Settings = settingsViewModel;
        _playtimeStatsService = playtimeStatsService ?? new PlaytimeStatsService();
        QuickLaunchSearch = quickLaunchSearchEngine ?? new QuickLaunchSearchEngine();
        _playBudgetService = playBudgetService ?? new PlayBudgetService();
        Stats = statsViewModel ?? new StatsViewModel(repository, _playtimeStatsService, settingsService, _playBudgetService);
        _notesService = gameNotesService ?? new GameNotesService(new Core.Data.AppPaths(), repository);
        _ownsAmbientController = ambientController is null;
        _ambientController = ambientController ?? new AmbientColorController();
        _fitMyTimeService = fitMyTimeService ?? new FitMyTimeService();
        _ownsGameMetaService = gameMetaService is null;
        _gameMetaService = gameMetaService ?? new GameMetaService(repository);
        _crashDoctorService = crashDoctorService ?? new CrashDoctorService(
            repository,
            new WindowsEventLogCrashReader(),
            WindowsEventLogCrashReader.IsCurrentProcessElevated);
        _playtimeImportService = playtimeImportService ?? new PlaytimeImportService(repository, logger: discoveryLogger);
        _ownsExternalGameTracker = externalGameTracker is null;
        _externalGameTracker = externalGameTracker ?? new ExternalGameTrackerService(repository, launcherService, discoveryLogger);
        _windowTrayService = windowTrayService;
        _saveVaultService = saveVaultService ?? new SaveVaultService(new Core.Data.AppPaths(), repository);
        _powerPlanProvider = powerPlanProvider ?? new WindowsPowerPlanHelper();
        _audioDeviceProvider = audioDeviceProvider ?? new WindowsAudioDeviceHelper();
        _ritualService = ritualService ?? new GameRitualService(
            repository,
            _powerPlanProvider,
            _audioDeviceProvider,
            discoveryLogger,
            backgroundSweeper: new BackgroundAppSweeperService());
        _memoryGalleryService = memoryGalleryService ?? new MemoryGalleryService(repository);
        _ownsThemeAudioService = themeAudioService is null;
        _themeAudioService = themeAudioService ?? new ThemeAudioService();
        _ownsDiscordRpcService = discordRpcService is null;
        _discordRpcService = discordRpcService ?? new DiscordRpcService(discoveryLogger);
        _wikiService = wikiService ?? new GameWikiService(repository, new Core.Data.AppPaths());
        _ownsSessionHealthMonitor = sessionHealthMonitor is null;
        _sessionHealthMonitor = sessionHealthMonitor ?? new SessionHealthMonitorService();
        _ownsPhoneCompanionServer = phoneCompanionServer is null;
        _phoneCompanionServer = phoneCompanionServer ?? new PhoneCompanionServer(repository, _wikiService, _notesService);
        _phoneCompanionServer.StatusChanged += OnPhoneCompanionStatusChanged;
        ConfigurePhoneCompanionBridge(enterCouchModeAsync: null);
        SelectedGameWiki = new GameWikiPanelViewModel(_wikiService, dialogService);
        SelectedGameWiki.ImageZoomRequested += (_, path) => OpenScreenshotLightboxCommand.Execute(path);
        SelectedGameWiki.WikiMutated += (_, gameId) =>
        {
            _ = RefreshWelcomeBackForGameAsync(gameId);
            ExternalWikiChanged?.Invoke(this, gameId);
        };

        _selectedPlatformFilter = PlatformFilterOptions[0];
        _selectedSortOption = SortOptions[0];

        _launcherService.GameStarted += OnGameStarted;
        _launcherService.GameEnded += OnGameEnded;
        _launcherService.SessionHeartbeat += OnGameSessionHeartbeat;
        _artworkQueue.ArtworkUpdated += OnArtworkUpdated;
        _artworkQueue.ProgressChanged += OnArtworkProgressChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
        _watcherService.ChangeDetected += OnWatchedChangeDetected;
        _gameMetaService.GameMetaUpdated += OnGameMetaUpdated;
        _gameMetaService.ServiceStatusChanged += OnGameMetaServiceStatusChanged;

        Settings.RescanRequested += (_, _) => _ = ScanGamesAsync();
        Settings.CheckForUpdatesRequested += (_, _) => _ = CheckForUpdatesNowAsync();
        Settings.OpenUpdateRequested += (_, _) => OpenUpdatePage();
        Settings.FetchMissingArtworkRequested += (_, _) => QueueMissingArtwork();
        Settings.RefreshAllArtworkRequested += (_, _) => RefreshAllArtwork();
        Settings.RegenerateCoversRequested += (_, _) => RegenerateAllGeneratedCovers();
        Settings.CacheCleared += (_, _) => _ = ReloadLibraryAsync();
        Settings.OpenDiscoveryReportRequested += (_, _) => OpenDiscoveryReport();
        Settings.ExportStatsCsvRequested += (_, _) => _ = ExportPlaytimeCsvAsync();
        Settings.ExportJournalMarkdownRequested += (_, _) => _ = ExportJournalMarkdownAsync();
        Settings.ResetPlaytimeHistoryRequested += (_, _) => _ = ResetPlaytimeHistoryAsync();
        Settings.RefreshGameInfoRequested += (_, _) => _ = RefreshGameMetadataAsync(forceRefresh: true, showFeedbackToast: true);
        Settings.PreviewPlaytimeImportRequested += (_, _) => _ = PreviewPlaytimeImportAsync();
        Settings.ImportPlaytimeNowRequested += (_, _) => _ = ImportPlaytimeNowAsync();
        Settings.RefreshPlaytimeSourcesRequested += (_, _) => _ = RefreshPlaytimeSourcesAsync();
        Settings.PhoneCompanionSettingsChanged += (_, _) => _ = SyncPhoneCompanionServerAsync();
        Settings.RegeneratePhonePinRequested += (_, _) => _phoneCompanionServer.RegeneratePin();
        Settings.DisconnectAllPhoneDevicesRequested += (_, _) =>
        {
            _phoneCompanionServer.DisconnectAllDevices();
            ShowToast("Disconnected all Phone Companion devices");
        };
        Settings.WelcomeBackSettingsChanged += (_, _) => _ = RefreshAllWelcomeBackSummariesAsync();
        _externalGameTracker.ExternalGameStarted += OnExternalGameStarted;
        _externalGameTracker.ExternalGameEnded += OnExternalGameEnded;
        Stats.OpenGameRequested += (_, gameId) => OpenGameDetailsById(gameId);
        Stats.OpenFolderRequested += (_, gameId) => OpenInstallFolderById(gameId);
        Stats.ArchiveGameRequested += (_, gameId) => _ = DispatchAsync(() =>
        {
            if (_gamesById.TryGetValue(gameId, out var c))
            {
                c.Model.IsArchived = true;
                c.IsArchived = true;
                UpdateCountersAndHomeSections();
                RebuildCollectionChips();
                ApplyFilterAndSort();
            }
        });
    }

    public async Task InitializeAsync(bool allowAutoScan = true)
    {
        IsLoading = true;
        try
        {
            await _repository.InitializeAsync();
            if (File.Exists(Path.Combine(Settings.Paths.DataDirectory, "pending-restore.json")))
                GameShelf.Core.Services.SaveVaultService.RecoverPendingRestore(Settings.Paths, await _repository.GetAllGamesAsync());
            await _launcherService.RecoverOrphanedSessionsAsync();
            await _ritualService.RecoverCrashedRitualsOnStartupAsync();
            var loadedSettings = await _settingsService.LoadAsync();
            _watchKey = WatchKey(loadedSettings);
            _searchKey = SearchKey(loadedSettings);
            Settings.LoadFromCurrent();
            ApplyVisualSettings(loadedSettings);

            await LoadPreferencesAsync();
            await ReloadLibraryAsync();
            _externalGameTracker.ApplySettings(loadedSettings);
            await SyncPhoneCompanionServerAsync();

            if (allowAutoScan) _ = WatchForUpdatesAsync();

            if (allowAutoScan && _allGames.Count > 0)
            {
                _ = RunStartupPlaytimeImportProbeAndRefreshAsync();
            }

            if (allowAutoScan && loadedSettings.UseOnlineGameInfo && _allGames.Count > 0)
            {
                _ = RefreshGameMetadataAsync(forceRefresh: false, showFeedbackToast: false);
            }

            if (allowAutoScan && loadedSettings.EnableAutomaticScanning)
            {
                var initialDone = await _repository.GetSettingAsync(InitialScanDoneKey);
                bool isFirstLaunch = !string.Equals(initialDone, "true", StringComparison.OrdinalIgnoreCase);

                _ = RunStartupDiscoveryAndWatchersAsync(isFirstLaunch);
            }
        }
        finally
        {
            IsLoading = false;
            NotifyViewStateProperties();
        }
    }

    private async Task RunStartupDiscoveryAndWatchersAsync(bool isFirstLaunch)
    {
        try
        {
            await RunDiscoveryInternalAsync(
                isIncremental: !isFirstLaunch,
                providerName: null,
                showQuietOnNoChanges: !isFirstLaunch,
                fromLiveWatcher: false);

            if (isFirstLaunch)
            {
                await _repository.SetSettingAsync(InitialScanDoneKey, "true");
            }

            if (_settingsService.Current.EnableAutomaticScanning)
            {
                _watcherService.Start(_settingsService.Current);
                await DispatchAsync(UpdateSettingsSourceSummary);
            }
        }
        catch (Exception ex)
        {
            _discoveryLogger.LogError("Startup", "Automatic startup discovery failed", ex);
        }
    }

    public async Task ReloadLibraryAsync()
    {
        var games = await _repository.GetAllGamesAsync();
        var runningIds = _launcherService.GetRunningGameIds();
        var previousSelectedId = SelectedGame?.Id;

        _allGames.Clear();
        _gamesById.Clear();
        _multiSelectedGameIds.Clear();

        foreach (var game in games)
        {
            var vm = new GameCardViewModel(game, runningIds.Contains(game.Id))
            {
                ShowSourceLabel = ShowGameSourceLabels
            };
            ApplyProgress(vm);
            vm.IsStarting = _launcherService.IsLaunchPending(game.Id);
            _allGames.Add(vm);
            _gamesById[game.Id] = vm;
        }

        await ReloadCollectionsInternalAsync();
        await ReloadLatestNotesInternalAsync();
        await ReloadCachedSessionsInternalAsync();
        await ReloadGameMetaInternalAsync();

        UpdateCountersAndHomeSections();
        RefreshPlayBudgetProgress();
        ApplyFilterAndSort();
        UpdateSettingsSourceSummary();
        UpdateGameInfoCoverageSummary();
        RebuildQuickLaunchIndex();
        _externalGameTracker.UpdateLibrarySnapshot(_allGames.Select(static g => g.Model));
        UpdateIdleAmbientColor();

        if (!string.IsNullOrWhiteSpace(previousSelectedId) && _gamesById.TryGetValue(previousSelectedId, out var restored))
        {
            SelectedGame = restored;
            _ = RefreshSelectedGamePlaytimeAsync(restored);
            _ = RefreshSelectedGameNotesAsync(restored);
            _ = RefreshSelectedGameCrashReportsAsync(restored);
        }
        else if (SelectedGame is not null && !_gamesById.ContainsKey(SelectedGame.Id))
        {
            SelectedGame = null;
        }

        if (IsStatsView)
        {
            _ = Stats.RefreshAsync();
        }

        QueueMissingArtwork();
        _ = BackfillMissingAmbientColorsAsync();
        NotifyViewStateProperties();
    }

    public async Task ReloadCollectionsAsync()
    {
        await ReloadCollectionsInternalAsync();
        UpdateCountersAndHomeSections();
        ApplyFilterAndSort();
        RebuildQuickLaunchIndex();
        NotifyViewStateProperties();
    }

    private async Task ReloadCollectionsInternalAsync()
    {
        var cols = await _repository.GetAllCollectionsAsync();
        var memberships = await _repository.GetAllCollectionMembershipsAsync();

        _collections.Clear();
        _collections.AddRange(cols);

        _collectionToGames.Clear();
        _gameToCollections.Clear();

        foreach (var c in _collections)
        {
            _collectionToGames[c.Id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var m in memberships)
        {
            if (!_gamesById.ContainsKey(m.GameId)) continue;
            if (!_collectionToGames.TryGetValue(m.CollectionId, out var gset)) continue;
            gset.Add(m.GameId);

            if (!_gameToCollections.TryGetValue(m.GameId, out var cset))
            {
                cset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _gameToCollections[m.GameId] = cset;
            }
            cset.Add(m.CollectionId);
        }

        SyncGameCollectionTags();
        RebuildCollectionChips();
        RebuildPinnedHomeCollections();
    }

    private void SyncGameCollectionTags()
    {
        var colById = _collections.ToDictionary(static c => c.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var game in _allGames)
        {
            if (_gameToCollections.TryGetValue(game.Id, out var colIds) && colIds.Count > 0)
            {
                var tags = _collections
                    .Where(c => colIds.Contains(c.Id))
                    .Select(static c => new GameCollectionTagViewModel(
                        c.Id,
                        c.Name,
                        c.IconGlyph,
                        CollectionColorPalette.GetBrush(c.ColorPreset)))
                    .ToList();
                game.UpdateAssignedCollections(tags);
            }
            else
            {
                game.UpdateAssignedCollections(Array.Empty<GameCollectionTagViewModel>());
            }
        }
    }

    private void RebuildCollectionChips()
    {
        var prevId = ActiveCollectionChipId;
        var chips = new List<CollectionChipViewModel>
        {
            new(CollectionChipViewModel.AllId, "All collections", "\uE8F1", CollectionChipKind.All, _allGames.Count)
        };

        for (int i = 0; i < _collections.Count; i++)
        {
            var c = _collections[i];
            int count = _collectionToGames.TryGetValue(c.Id, out var set) ? set.Count : 0;
            var chip = new CollectionChipViewModel(
                c.Id,
                c.Name,
                c.IconGlyph,
                CollectionChipKind.UserCollection,
                count,
                c.ColorPreset,
                c)
            {
                CanMoveLeft = i > 0,
                CanMoveRight = i < _collections.Count - 1
            };
            chips.Add(chip);
        }

        if (_settingsService.Current.ShowSmartCollections)
        {
            var utcNow = DateTime.UtcNow;
            var cutoff14Days = utcNow.AddDays(-14);
            int playingNowCount = _allGames.Count(g => BacklogCompassService.IsPlayingNow(g.Model));
            int upNextCount = _allGames.Count(g => BacklogCompassService.IsInUpNextQueue(g.Model));
            int almostDoneCount = _allGames.Count(g =>
            {
                _gameMetaById.TryGetValue(g.Id, out var meta);
                return BacklogCompassService.IsAlmostDone(g.Model, meta);
            });
            int dustyCount = _allGames.Count(g => BacklogCompassService.IsDustyShelf(g.Model, utcNow));
            int archivedCount = _allGames.Count(static g => g.IsArchived);
            int recentCount = _allGames.Count(g => !g.IsArchived && g.AddedUtc >= cutoff14Days);
            int neverPlayedCount = _allGames.Count(static g => !g.IsArchived && !g.LastPlayedUtc.HasValue && g.TotalPlaytimeSeconds <= 0);
            int notInstalledCount = _allGames.Count(static g => !g.IsInstalled && !g.IsArchived);
            int needsAttentionCount = _allGames.Count(static g => g.NeedsAttention && !g.IsArchived);

            if (playingNowCount > 0)
            {
                chips.Add(new CollectionChipViewModel(
                    CollectionChipViewModel.SmartPlayingNowId,
                    "Playing now",
                    "\uE768",
                    CollectionChipKind.SmartPlayingNow,
                    playingNowCount));
            }

            if (upNextCount > 0)
            {
                chips.Add(new CollectionChipViewModel(
                    CollectionChipViewModel.SmartUpNextId,
                    "Up next",
                    "\uE8FD",
                    CollectionChipKind.SmartUpNext,
                    upNextCount));
            }

            if (almostDoneCount > 0)
            {
                chips.Add(new CollectionChipViewModel(
                    CollectionChipViewModel.SmartAlmostDoneId,
                    "Almost done",
                    "\uE73E",
                    CollectionChipKind.SmartAlmostDone,
                    almostDoneCount));
            }

            if (dustyCount > 0)
            {
                chips.Add(new CollectionChipViewModel(
                    CollectionChipViewModel.SmartDustyShelfId,
                    "Dusty shelf",
                    "\uE823",
                    CollectionChipKind.SmartDustyShelf,
                    dustyCount));
            }

            chips.Add(new CollectionChipViewModel(
                CollectionChipViewModel.SmartRecentlyAddedId,
                "Recently added",
                "\uE823",
                CollectionChipKind.SmartRecentlyAdded,
                recentCount));
            chips.Add(new CollectionChipViewModel(
                CollectionChipViewModel.SmartNeverPlayedId,
                "Never played",
                "\uE7FC",
                CollectionChipKind.SmartNeverPlayed,
                neverPlayedCount));

            if (notInstalledCount > 0)
            {
                chips.Add(new CollectionChipViewModel(
                    CollectionChipViewModel.SmartNotInstalledId,
                    "Not installed",
                    "\uE896",
                    CollectionChipKind.SmartNotInstalled,
                    notInstalledCount));
            }

            if (archivedCount > 0)
            {
                chips.Add(new CollectionChipViewModel(
                    CollectionChipViewModel.SmartArchivedId,
                    "Archived",
                    "\uE7B8",
                    CollectionChipKind.SmartArchived,
                    archivedCount));
            }

        }

        if (_settingsService.Current.ShowSmartCollections && _allGames.Any(g => g.NeedsAttention && !g.IsArchived))
            chips.Add(new CollectionChipViewModel(CollectionChipViewModel.SmartNeedsAttentionId, "Needs attention",
                "\uE7BA", CollectionChipKind.SmartNeedsAttention, _allGames.Count(g => g.NeedsAttention && !g.IsArchived)));
        if (!chips.Any(c => string.Equals(c.Id, prevId, StringComparison.OrdinalIgnoreCase)))
        {
            prevId = CollectionChipViewModel.AllId;
            ActiveCollectionChipId = prevId;
        }

        CollectionChips.Clear();
        foreach (var chip in chips)
        {
            chip.IsSelected = string.Equals(chip.Id, prevId, StringComparison.OrdinalIgnoreCase);
            CollectionChips.Add(chip);
        }
        OnPropertyChanged(nameof(VisibleChips));
    }

    private void RebuildPinnedHomeCollections()
    {
        PinnedHomeCollections.Clear();
        var pinned = _collections.Where(static c => c.PinnedToHome).Take(3);
        foreach (var col in pinned)
        {
            if (!_collectionToGames.TryGetValue(col.Id, out var ids) || ids.Count == 0) continue;

            var rowGames = _allGames
                .Where(g => ids.Contains(g.Id))
                .OrderByDescending(static g => g.LastPlayedUtc.HasValue)
                .ThenByDescending(static g => g.LastPlayedUtc)
                .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();

            if (rowGames.Count > 0)
            {
                PinnedHomeCollections.Add(new PinnedCollectionRowViewModel(col, rowGames, ids.Count));
            }
        }
    }

    public void RebuildQuickLaunchIndex()
    {
        var memberships = new List<CollectionMembership>();
        foreach (var kv in _collectionToGames)
        {
            foreach (var gid in kv.Value)
            {
                memberships.Add(new CollectionMembership(kv.Key, gid, DateTime.UtcNow));
            }
        }

        QuickLaunchSearch.RebuildIndex(
            GroupCopies(_allGames).Select(static g => g.Model),
            _collections,
            memberships,
            _cachedSessions,
            _latestNotesByGame,
            _settingsService.Current,
            _gameMetaById);
    }

    private async Task ReloadGameMetaInternalAsync()
    {
        try
        {
            var metaMap = await _repository.GetAllGameMetaAsync();
            _gameMetaById.Clear();
            foreach (var kv in metaMap) _gameMetaById[kv.Key] = kv.Value;
            RefreshAllCardStoryProgress();
        }
        catch { }
    }

    private void RefreshAllCardStoryProgress()
    {
        foreach (var card in _allGames)
        {
            _gameMetaById.TryGetValue(card.Id, out var meta);
            card.UpdateStoryProgress(meta);
        }
    }

    public void UpdateGameInfoCoverageSummary()
    {
        var coverage = _fitMyTimeService.ComputeSourceCoverage(
            _allGames.Select(static g => g.Model).ToList(),
            _cachedSessions,
            _gameMetaById,
            _settingsService.Current);
        Settings.UpdateGameInfoCoverage(coverage);
        Settings.ApplyGameInfoServiceStatus(_gameMetaService.ServiceStatus);
    }

    public async Task RefreshGameMetadataAsync(bool forceRefresh = false, bool showFeedbackToast = false)
    {
        if (!_settingsService.Current.UseOnlineGameInfo)
        {
            Settings.ApplyGameInfoServiceStatus(GameInfoServiceStatus.Offline);
            if (showFeedbackToast)
            {
                ShowToast("Turn on \"Use online game info\" in Settings to refresh metadata");
            }
            return;
        }

        var snapshot = _allGames.Select(static g => g.Model).ToList();
        if (snapshot.Count == 0) return;

        await DispatchAsync(() => Settings.IsRefreshingGameInfo = true);
        try
        {
            await _gameMetaService.RefreshLibraryMetadataAsync(snapshot, _settingsService.Current, forceRefresh);
            await ReloadGameMetaInternalAsync();
            await DispatchAsync(() =>
            {
                UpdateGameInfoCoverageSummary();
                RebuildQuickLaunchIndex();
                if (FitMyTime.IsOpen || FitMyTime.IsHomeStripOpen)
                {
                    RefreshFitMyTimeSuggestions();
                }
                if (showFeedbackToast)
                {
                    ShowToast("Game info refreshed");
                }
            });
        }
        catch { }
        finally
        {
            await DispatchAsync(() => Settings.IsRefreshingGameInfo = false);
        }
    }

    private void OnGameMetaUpdated(object? sender, GameMeta meta)
    {
        _ = DispatchAsync(() =>
        {
            _gameMetaById[meta.GameId] = meta;
            if (_gamesById.TryGetValue(meta.GameId, out var card))
            {
                card.UpdateStoryProgress(meta);
            }
            UpdateGameInfoCoverageSummary();
            RebuildCollectionChips();
            RebuildQuickLaunchIndex();
            if ((FitMyTime.IsOpen || FitMyTime.IsHomeStripOpen) && !FitMyTime.IsSurpriseHighlightMode)
            {
                RefreshFitMyTimeSuggestions();
            }
        });
    }

    private void OnGameMetaServiceStatusChanged(object? sender, GameInfoServiceStatus status)
    {
        _ = DispatchAsync(() => Settings.ApplyGameInfoServiceStatus(status));
    }

    private async Task ReloadCachedSessionsInternalAsync()
    {
        try
        {
            var sessions = await _repository.GetPlaySessionsAsync(sinceUtc: DateTime.UtcNow.AddDays(-180));
            _cachedSessions.Clear();
            _cachedSessions.AddRange(sessions);
        }
        catch { }
    }

    public bool IsGameInCollection(string gameId, string collectionId) =>
        _collectionToGames.TryGetValue(collectionId, out var set) && set.Contains(gameId);

    public IReadOnlyList<string> GetActionTargetGameIds(GameCardViewModel primaryCard)
    {
        if (_multiSelectedGameIds.Count > 1 && _multiSelectedGameIds.Contains(primaryCard.Id))
        {
            return _multiSelectedGameIds.ToList();
        }
        return [primaryCard.Id];
    }

    public void HandleCardClick(GameCardViewModel card, bool ctrlPressed, bool shiftPressed)
    {
        if (shiftPressed && !string.IsNullOrWhiteSpace(_lastClickedGameId))
        {
            int startIdx = -1;
            int endIdx = -1;
            for (int i = 0; i < FilteredGames.Count; i++)
            {
                if (string.Equals(FilteredGames[i].Id, _lastClickedGameId, StringComparison.OrdinalIgnoreCase)) startIdx = i;
                if (string.Equals(FilteredGames[i].Id, card.Id, StringComparison.OrdinalIgnoreCase)) endIdx = i;
            }

            if (startIdx >= 0 && endIdx >= 0)
            {
                if (!ctrlPressed) ClearMultiSelectionInternal();
                int lo = Math.Min(startIdx, endIdx);
                int hi = Math.Max(startIdx, endIdx);
                for (int i = lo; i <= hi; i++)
                {
                    _multiSelectedGameIds.Add(FilteredGames[i].Id);
                    FilteredGames[i].IsMultiSelected = true;
                }
                if (_multiSelectedGameIds.Count > 1) SelectedGame = null;
                NotifyMultiSelectionProperties();
                return;
            }
        }

        if (ctrlPressed)
        {
            if (_multiSelectedGameIds.Contains(card.Id))
            {
                _multiSelectedGameIds.Remove(card.Id);
                card.IsMultiSelected = false;
            }
            else
            {
                _multiSelectedGameIds.Add(card.Id);
                card.IsMultiSelected = true;
            }

            _lastClickedGameId = card.Id;
            if (_multiSelectedGameIds.Count > 1) SelectedGame = null;
            NotifyMultiSelectionProperties();
            return;
        }

        ClearMultiSelectionInternal();
        _lastClickedGameId = card.Id;
        SelectedGame = card;
        NotifyMultiSelectionProperties();
    }

    [RelayCommand]
    private void ClearMultiSelection()
    {
        ClearMultiSelectionInternal();
        NotifyMultiSelectionProperties();
    }

    private void ClearMultiSelectionInternal()
    {
        if (_multiSelectedGameIds.Count == 0) return;
        foreach (var id in _multiSelectedGameIds)
        {
            if (_gamesById.TryGetValue(id, out var card))
            {
                card.IsMultiSelected = false;
            }
        }
        _multiSelectedGameIds.Clear();
    }

    private void NotifyMultiSelectionProperties()
    {
        OnPropertyChanged(nameof(MultiSelectedCount));
        OnPropertyChanged(nameof(HasMultiSelection));
        OnPropertyChanged(nameof(MultiSelectionBannerText));
    }

    [RelayCommand]
    private void SelectCollectionChip(CollectionChipViewModel? chip)
    {
        if (chip is null) return;
        ActiveCollectionChipId = chip.Id;
        foreach (var c in CollectionChips)
        {
            c.IsSelected = string.Equals(c.Id, chip.Id, StringComparison.OrdinalIgnoreCase);
        }

        if (!IsLibrarySubTabsVisible)
        {
            SelectedSection = NavigationSection.AllGames;
        }
        else
        {
            ApplyFilterAndSort();
        }

        CollectionFilterChanged?.Invoke(this, EventArgs.Empty);
        NotifyViewStateProperties();
    }

    [RelayCommand]
    private void OpenPinnedCollection(string? collectionId)
    {
        if (string.IsNullOrWhiteSpace(collectionId)) return;
        var chip = CollectionChips.FirstOrDefault(c => string.Equals(c.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        if (chip is not null)
        {
            SelectCollectionChip(chip);
        }
    }

    [RelayCommand]
    private async Task CreateCollectionAsync()
    {
        var targetIds = _multiSelectedGameIds.Count > 0 ? _multiSelectedGameIds.ToList() : null;
        await CreateCollectionWithGamesAsync(targetIds);
    }

    public async Task<GameCollection?> CreateCollectionWithGamesAsync(IEnumerable<string>? initialGameIds = null)
    {
        int pinnedCount = _collections.Count(static c => c.PinnedToHome);
        var created = _dialogService.ShowCollectionEditorDialog(
            existing: null,
            isDuplicateName: name => _collections.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            canPinToHome: pinnedCount < 3);

        if (created is null) return null;

        created.SortOrder = _collections.Count;
        created.CreatedAtUtc = DateTime.UtcNow;
        await _repository.UpsertCollectionAsync(created);

        var idsToAdd = initialGameIds?.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (idsToAdd is { Count: > 0 })
        {
            await _repository.AddGamesToCollectionAsync(created.Id, idsToAdd);
            ClearMultiSelectionInternal();
            NotifyMultiSelectionProperties();
        }

        await ReloadCollectionsAsync();
        ShowToast(idsToAdd is { Count: > 0 }
            ? $"Created \"{created.Name}\" with {idsToAdd.Count} {(idsToAdd.Count == 1 ? "game" : "games")}"
            : $"Created collection \"{created.Name}\"");
        return created;
    }

    [RelayCommand]
    private async Task EditCollectionAsync(CollectionChipViewModel? chip)
    {
        var target = chip?.CollectionModel ?? ActiveCollectionChip?.CollectionModel;
        if (target is null) return;

        int otherPinned = _collections.Count(c => c.PinnedToHome && !string.Equals(c.Id, target.Id, StringComparison.OrdinalIgnoreCase));
        var edited = _dialogService.ShowCollectionEditorDialog(
            existing: target,
            isDuplicateName: name => _collections.Any(c =>
                !string.Equals(c.Id, target.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            canPinToHome: otherPinned < 3);

        if (edited is null) return;

        await _repository.UpsertCollectionAsync(edited);
        await ReloadCollectionsAsync();
        ShowToast($"Updated collection \"{edited.Name}\"");
    }

    [RelayCommand]
    private async Task TogglePinCollectionAsync(CollectionChipViewModel? chip)
    {
        var target = chip?.CollectionModel;
        if (target is null) return;

        bool nextPin = !target.PinnedToHome;
        if (nextPin && _collections.Count(static c => c.PinnedToHome) >= 3)
        {
            ShowToast("Home supports up to 3 pinned collections. Unpin one first.");
            return;
        }

        var updated = target.Clone();
        updated.PinnedToHome = nextPin;
        await _repository.UpsertCollectionAsync(updated);
        await ReloadCollectionsAsync();
        ShowToast(nextPin ? $"Pinned \"{updated.Name}\" to Home" : $"Unpinned \"{updated.Name}\" from Home");
    }

    [RelayCommand]
    private async Task MoveCollectionLeftAsync(CollectionChipViewModel? chip)
    {
        if (chip?.CollectionModel is null) return;
        int idx = _collections.FindIndex(c => string.Equals(c.Id, chip.Id, StringComparison.OrdinalIgnoreCase));
        if (idx <= 0) return;

        var ordered = _collections.Select(static c => c.Id).ToList();
        (ordered[idx - 1], ordered[idx]) = (ordered[idx], ordered[idx - 1]);
        await _repository.ReorderCollectionsAsync(ordered);
        await ReloadCollectionsAsync();
    }

    [RelayCommand]
    private async Task MoveCollectionRightAsync(CollectionChipViewModel? chip)
    {
        if (chip?.CollectionModel is null) return;
        int idx = _collections.FindIndex(c => string.Equals(c.Id, chip.Id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx >= _collections.Count - 1) return;

        var ordered = _collections.Select(static c => c.Id).ToList();
        (ordered[idx + 1], ordered[idx]) = (ordered[idx], ordered[idx + 1]);
        await _repository.ReorderCollectionsAsync(ordered);
        await ReloadCollectionsAsync();
    }

    [RelayCommand]
    private async Task DeleteCollectionAsync(CollectionChipViewModel? chip)
    {
        var target = chip?.CollectionModel ?? ActiveCollectionChip?.CollectionModel;
        if (target is null) return;

        bool confirmed = _dialogService.ShowConfirmDialog(
            "Delete Collection",
            $"Delete collection \"{target.Name}\"?\n\nGames inside this collection will remain safely in your library.",
            "Delete",
            isDanger: true);

        if (!confirmed) return;

        await _repository.DeleteCollectionAsync(target.Id);
        if (string.Equals(ActiveCollectionChipId, target.Id, StringComparison.OrdinalIgnoreCase))
        {
            ActiveCollectionChipId = CollectionChipViewModel.AllId;
        }

        await ReloadCollectionsAsync();
        ShowToast($"Deleted collection \"{target.Name}\"");
    }

    [RelayCommand]
    private async Task OpenCollectionGamePickerAsync(CollectionChipViewModel? chip)
    {
        var target = chip?.CollectionModel ?? ActiveCollectionChip?.CollectionModel;
        if (target is null) return;

        var existingSet = _collectionToGames.TryGetValue(target.Id, out var set)
            ? new HashSet<string>(set, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var pickedIds = _dialogService.ShowCollectionGamePickerDialog(
            target.Name,
            _allGames.Select(static g => g.Model).ToList(),
            existingSet);

        if (pickedIds is null) return;

        var pickedSet = new HashSet<string>(pickedIds, StringComparer.OrdinalIgnoreCase);
        var toAdd = pickedSet.Where(id => !existingSet.Contains(id)).ToList();
        var toRemove = existingSet.Where(id => !pickedSet.Contains(id)).ToList();

        if (toAdd.Count > 0) await _repository.AddGamesToCollectionAsync(target.Id, toAdd);
        if (toRemove.Count > 0) await _repository.RemoveGamesFromCollectionAsync(target.Id, toRemove);

        await ReloadCollectionsAsync();
        ShowToast($"Updated \"{target.Name}\" ({pickedSet.Count} {(pickedSet.Count == 1 ? "game" : "games")})");
    }

    public async Task AddGamesToCollectionAsync(string collectionId, IEnumerable<string> gameIds)
    {
        var col = _collections.FirstOrDefault(c => string.Equals(c.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        if (col is null) return;

        var ids = gameIds.Where(id => _gamesById.ContainsKey(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return;

        await _repository.AddGamesToCollectionAsync(collectionId, ids);
        ClearMultiSelectionInternal();
        NotifyMultiSelectionProperties();
        await ReloadCollectionsAsync();
        ShowToast(ids.Count == 1
            ? $"Added \"{_gamesById[ids[0]].Title}\" to {col.Name}"
            : $"Added {ids.Count} games to {col.Name}");
    }

    public async Task RemoveGamesFromCollectionAsync(string collectionId, IEnumerable<string> gameIds)
    {
        var col = _collections.FirstOrDefault(c => string.Equals(c.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        if (col is null) return;

        var ids = gameIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return;

        await _repository.RemoveGamesFromCollectionAsync(collectionId, ids);
        await ReloadCollectionsAsync();
        ShowToast(ids.Count == 1 && _gamesById.TryGetValue(ids[0], out var g)
            ? $"Removed \"{g.Title}\" from {col.Name}"
            : $"Removed {ids.Count} games from {col.Name}");
    }

    public async Task ToggleGamesInCollectionAsync(string collectionId, IEnumerable<string> gameIds)
    {
        var ids = gameIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return;

        bool allIn = ids.All(id => IsGameInCollection(id, collectionId));
        if (allIn)
        {
            await RemoveGamesFromCollectionAsync(collectionId, ids);
        }
        else
        {
            await AddGamesToCollectionAsync(collectionId, ids);
        }
    }

    [RelayCommand]
    private async Task RemoveSelectedGameFromCollectionAsync(string? collectionId)
    {
        if (SelectedGame is null || string.IsNullOrWhiteSpace(collectionId)) return;
        await RemoveGamesFromCollectionAsync(collectionId, [SelectedGame.Id]);
    }

    public void OpenGameDetailsById(string gameId)
    {
        if (_gamesById.TryGetValue(gameId, out var card))
        {
            if (IsSettingsView || IsStatsView)
            {
                SelectedSection = NavigationSection.AllGames;
            }
            SelectedGame = card;
        }
    }

    public void AttachWindowTrayService(IWindowTrayService windowTrayService)
    {
        _windowTrayService = windowTrayService;
    }

    public async Task<LaunchResult> PlayGameByIdAsync(string gameId, LaunchSource source, string? triggerPath = null)
    {
        if (_gamesById.TryGetValue(gameId, out var card))
        {
            return await PlayGameWithSourceAsync(card, source, triggerPath);
        }

        return LaunchResult.Fail("Game not found in library.");
    }

    public Task<LaunchResult> PlayGameFromSourcePathAsync(GameCardViewModel? target, LaunchSource source, string triggerPath) =>
        PlayGameWithSourceAsync(target, source, triggerPath);

    public void OpenInstallFolderById(string gameId)
    {
        if (_gamesById.TryGetValue(gameId, out var card))
        {
            OpenInstallFolder(card);
        }
    }

    public IReadOnlyCollection<string> GetRunningGameIds() => _launcherService.GetRunningGameIds();

    private async Task RefreshSelectedGamePlaytimeAsync(GameCardViewModel? card)
    {
        SelectedGameLast7Days.Clear();
        SelectedGameSessionEntries.Clear();
        if (card is null)
        {
            SelectedGamePlaytimeTotal = "0 min";
            SelectedGameSessionCountText = "0 sessions";
            SelectedGameFirstPlayedText = "Not played yet";
            SelectedGameHasPlaytimeData = false;
            OnPropertyChanged(nameof(SelectedGameHasSessionEntries));
            return;
        }

        try
        {
            var sessions = await _repository.GetPlaySessionsAsync(gameId: card.Id);
            var summary = _playtimeStatsService.BuildGameSummary(card.Model, sessions, DateTime.Now);
            var ramFootprint = await _repository.GetGameRamFootprintAsync(card.Id);
            card.UpdateRamFootprint(ramFootprint);

            SelectedGamePlaytimeTotal = summary.TotalSeconds > 0
                ? PlaytimeStatsService.FormatCompactDuration(summary.TotalSeconds)
                : "0 min";
            SelectedGameSessionCountText = summary.SessionCount == 1
                ? "1 session"
                : $"{summary.SessionCount} sessions";
            SelectedGameFirstPlayedText = summary.FirstPlayedUtc.HasValue
                ? summary.FirstPlayedUtc.Value.ToLocalTime().ToString("MMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture)
                : "Not played yet";
            SelectedGameHasPlaytimeData = summary.TotalSeconds > 0 || summary.SessionCount > 0;

            foreach (var entry in summary.SessionEntries)
            {
                string? subLabel = entry.IsImportedBaseline
                    ? (ShowGameSourceLabels && !string.IsNullOrWhiteSpace(card.ImportedSource)
                        ? $"Before GameShelf · {card.ImportedSource}"
                        : "Before GameShelf")
                    : entry.SourceTag;

                SelectedGameSessionEntries.Add(new GameSessionEntryViewModel(
                    entry.EntryId,
                    entry.IsImportedBaseline,
                    entry.Label,
                    subLabel,
                    PlaytimeStatsService.FormatCompactDuration(entry.DurationSeconds)));
            }
            OnPropertyChanged(nameof(SelectedGameHasSessionEntries));

            long maxSec = Math.Max(600, summary.Last7Days.Max(static d => d.DurationSeconds));
            foreach (var b in summary.Last7Days)
            {
                double h = b.DurationSeconds <= 0 ? 3.0 : Math.Max(6.0, (b.DurationSeconds / (double)maxSec) * 44.0);
                string dur = b.DurationSeconds > 0
                    ? PlaytimeStatsService.FormatCompactDuration(b.DurationSeconds)
                    : "No playtime";
                SelectedGameLast7Days.Add(new PlaytimeBarItemViewModel(
                    b.Label[..Math.Min(2, b.Label.Length)],
                    $"{b.TooltipDate} · {dur}",
                    dur,
                    Math.Round(h, 1),
                    b.IsToday,
                    b.DurationSeconds > 0,
                    ShowAxisLabel: true));
            }
        }
        catch { }
    }

    // ==================== v1.5.0 AMBIENT MODE COORDINATION ====================

    public void NotifyCardHovered(GameCardViewModel? card)
    {
        if (card is null || IsDetailsOpen) return;
        _ambientController.RequestHoverColor(card.AmbientColorHex, isDetailsBoost: false);
    }

    public void NotifyCardHoverLeft()
    {
        _ambientController.RequestHoverLeave(GetIdleAmbientColorHex(), fallbackDetailsBoost: IsDetailsOpen);
    }

    public string? GetIdleAmbientColorHex()
    {
        if (IsDetailsOpen) return SelectedGame?.AmbientColorHex;
        if (IsHomeView) return HeroGame?.AmbientColorHex;
        return null;
    }

    public void UpdateIdleAmbientColor(bool allowAnimation = true)
    {
        _ambientController.SetTargetColorImmediate(GetIdleAmbientColorHex(), isDetailsBoost: IsDetailsOpen, allowAnimation: allowAnimation);
    }

    private async Task BackfillMissingAmbientColorsAsync()
    {
        var needsColor = _allGames
            .Where(static g => string.IsNullOrWhiteSpace(g.AmbientColorHex) && g.HasCover)
            .Select(static g => (g.Id, Path: g.CoverImagePath!))
            .ToList();

        if (needsColor.Count == 0) return;

        SafeCancelAndDispose(ref _ambientBackfillCts);
        var cts = new CancellationTokenSource();
        _ambientBackfillCts = cts;
        var ct = cts.Token;

        await Task.Run(async () =>
        {
            var extractedByPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var updates = new List<(string Id, string Hex)>(needsColor.Count);

            foreach (var (id, path) in needsColor)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    if (!extractedByPath.TryGetValue(path, out var hex))
                    {
                        hex = DominantColorExtractor.ExtractDominantHex(path);
                        extractedByPath[path] = hex;
                    }

                    await _repository.UpdateAmbientColorAsync(id, hex ?? string.Empty, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(hex))
                    {
                        updates.Add((id, hex));
                    }
                }
                catch (OperationCanceledException) { return; }
                catch { }
            }

            if (updates.Count > 0 && !ct.IsCancellationRequested)
            {
                await DispatchAsync(() =>
                {
                    bool refreshIdle = false;
                    foreach (var (id, hex) in updates)
                    {
                        if (_gamesById.TryGetValue(id, out var card))
                        {
                            card.Model.AmbientColorHex = hex;
                            card.AmbientColorHex = hex;
                            if (HeroGame?.Id == id || SelectedGame?.Id == id)
                            {
                                refreshIdle = true;
                            }
                        }
                    }

                    if (refreshIdle) UpdateIdleAmbientColor();
                }).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    [RelayCommand]
    private void Navigate(NavigationSection section)
    {
        // Clear active search when explicitly switching tabs from the dock
        if (IsSearchActive)
        {
            _sectionBeforeSearch = null;
            SearchQuery = string.Empty;
        }

        SelectedSection = section;
        if (section == NavigationSection.RecentlyPlayed && SelectedSortOption.Value == GameSortOption.TitleAscending)
        {
            SelectedSortOption = SortOptions.First(o => o.Value == GameSortOption.RecentlyPlayed);
        }
        else if (section == NavigationSection.Stats)
        {
            SelectedGame = null;
            _ = Stats.RefreshAsync();
        }
        else if (section == NavigationSection.Settings)
        {
            SelectedGame = null;
            Settings.RefreshCacheSize();
            Settings.RefreshBackdropStatus();
            UpdateSettingsSourceSummary();
            if (string.Equals(Settings.SteamImportStatusText, "Checking…", StringComparison.Ordinal))
            {
                _ = RefreshPlaytimeSourcesAsync();
            }
        }
    }

    [RelayCommand]
    private void SelectGame(GameCardViewModel? game) => SelectedGame = game;

    [RelayCommand]
    private void CloseDetails() => SelectedGame = null;

    [RelayCommand]
    private void ClearFilters()
    {
        SearchQuery = string.Empty;
        SelectedPlatformFilter = PlatformFilterOptions[0];
        if (_sectionBeforeSearch.HasValue)
        {
            var prev = _sectionBeforeSearch.Value;
            _sectionBeforeSearch = null;
            SelectedSection = prev;
        }

        ApplyFilterAndSort();
        NotifyViewStateProperties();
    }

    [RelayCommand]
    private void DismissBanner()
    {
        StatusBannerText = null;
        OnPropertyChanged(nameof(HasStatusBanner));
    }

    [RelayCommand]
    private void DismissToast()
    {
        _toastCts?.Cancel();
        IsToastVisible = false;
    }

    [RelayCommand]
    private void OpenDiscoveryReport()
    {
        _dialogService.ShowDiscoveryReportDialog(_discoveryOrchestrator.LastReport, _discoveryLogger.LogFilePath);
    }

    /// <summary>
    /// One-step Add Game flow: opens ONLY a native OpenFileDialog for *.exe / *.lnk with no form.
    /// </summary>
    [RelayCommand]
    private async Task AddGameAsync()
    {
        var pickedFile = _dialogService.PickGameExecutableOrShortcut();
        if (string.IsNullOrWhiteSpace(pickedFile)) return;
        await AddGameFromFileAsync(pickedFile);
    }

    /// <summary>
    /// Shared one-step add pipeline used by both the Add Game button and Drag-and-Drop.
    /// </summary>
    public async Task<GameCardViewModel?> AddGameFromFileAsync(string filePath)
    {
        var resolved = ShortcutResolver.ResolveFile(filePath);
        if (resolved is null)
        {
            _dialogService.ShowAlertDialog(
                "Unsupported File",
                $"Could not resolve an executable from:\n{filePath}\n\nPlease select a .exe file or a .lnk shortcut pointing to a game executable.");
            return null;
        }

        var existingCard = _allGames.FirstOrDefault(g =>
            PathNormalizer.PathsEqual(g.ExecutablePath, resolved.ExecutablePath));

        if (existingCard is not null)
        {
            SelectedGame = existingCard;
            ShowToast($"Already in library: {existingCard.Title}");
            return existingCard;
        }

        var existingInDb = await _repository.FindMatchingGameAsync(
            GamePlatform.Manual,
            null,
            resolved.ExecutablePath,
            null);

        if (existingInDb is not null)
        {
            await ReloadLibraryAsync();
            if (_gamesById.TryGetValue(existingInDb.Id, out var matched))
            {
                SelectedGame = matched;
                ShowToast($"Already in library: {matched.Title}");
                return matched;
            }
        }

        var game = new Game
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = resolved.Title,
            Platform = GamePlatform.Manual,
            DiscoverySource = "Manual",
            InstallDirectory = resolved.WorkingDirectory,
            WorkingDirectory = resolved.WorkingDirectory,
            ExecutablePath = resolved.ExecutablePath,
            LaunchArguments = resolved.Arguments,
            LaunchMethod = LaunchMethod.DirectExecutable,
            IsInstalled = true,
            UserCustomizedExecutable = true,
            AddedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };

        try
        {
            game.IconImagePath = await _artworkService.ExtractExecutableIconAsync(game.Id, game.ExecutablePath);
        }
        catch { }

        await _repository.UpsertGameAsync(game);
        _discoveryLogger.LogFound("Manual", game.Title, game.InstallDirectory, game.ExecutablePath);

        var vm = new GameCardViewModel(game)
        {
            ShowSourceLabel = ShowGameSourceLabels
        };
        _allGames.Add(vm);
        _gamesById[game.Id] = vm;

        UpdateCountersAndHomeSections();
        RebuildCollectionChips();
        ApplyFilterAndSort();
        UpdateSettingsSourceSummary();
        RebuildQuickLaunchIndex();
        SelectedGame = vm;

        _artworkQueue.Enqueue(game);

        ShowToast($"New game added: {game.Title}");
        NotifyViewStateProperties();
        return vm;
    }

    public async Task AddGamesFromDroppedFilesAsync(IEnumerable<string> paths)
    {
        var validPaths = paths
            .Where(static p => !string.IsNullOrWhiteSpace(p) &&
                               (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validPaths.Count == 0) return;

        int added = 0;
        GameCardViewModel? lastCard = null;
        foreach (var path in validPaths)
        {
            var beforeCount = _allGames.Count;
            lastCard = await AddGameFromFileAsync(path);
            if (_allGames.Count > beforeCount) added++;
        }

        if (validPaths.Count > 1)
        {
            ShowToast(added > 0
                ? $"Added {added} {(added == 1 ? "game" : "games")} to your library"
                : "Dropped games were already in your library");
        }

        if (lastCard is not null) SelectedGame = lastCard;
    }

    [RelayCommand]
    private async Task SwitchCandidateExecutableAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card?.SelectedCandidateExecutable is null) return;

        var chosenPath = card.SelectedCandidateExecutable.FullPath;
        if (string.IsNullOrWhiteSpace(chosenPath)) return;

        var updated = card.Model.Clone();
        updated.ExecutablePath = PathNormalizer.NormalizePath(chosenPath);
        updated.UserCustomizedExecutable = true;
        updated.NeedsAttention = false;
        updated.AttentionReason = null;

        try
        {
            var newIcon = await _artworkService.ExtractExecutableIconAsync(updated.Id + "_sw", updated.ExecutablePath);
            if (!string.IsNullOrWhiteSpace(newIcon))
            {
                updated.IconImagePath = newIcon;
                updated.IconPixelWidth = 0;
                updated.IconPixelHeight = 0;
                updated.GeneratedCoverSignature = null;
            }
        }
        catch { }

        await _repository.UpsertGameAsync(updated);
        card.UpdateFrom(updated);
        UpdateCountersAndHomeSections();
        if (SelectedSection == NavigationSection.NeedsAttention) ApplyFilterAndSort();

        if (!updated.UserCustomizedCover && updated.CoverKind != CoverKind.RealCover)
        {
            _artworkQueue.EnqueueRegenerate([updated], forceRegenerate: true);
        }

        ShowToast($"Executable updated to {Path.GetFileName(chosenPath)}");
    }

    [RelayCommand]
    private async Task DismissNeedsAttentionAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var updated = card.Model.Clone();
        updated.NeedsAttention = false;
        updated.AttentionReason = null;
        updated.UserCustomizedExecutable = true;

        await _repository.UpsertGameAsync(updated);
        card.UpdateFrom(updated);
        UpdateCountersAndHomeSections();
        if (SelectedSection == NavigationSection.NeedsAttention) ApplyFilterAndSort();
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        bool newFav = !card.IsFavorite;
        await _repository.SetFavoriteAsync(card.Id, newFav);
        card.Model.IsFavorite = newFav;
        card.IsFavorite = newFav;

        UpdateCountersAndHomeSections();
        if (SelectedSection == NavigationSection.Favorites) ApplyFilterAndSort();
        RebuildQuickLaunchIndex();
    }

    [RelayCommand]
    private async Task EditGameAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var originalCover = card.CoverImagePath;
        var originalTitle = card.Title;
        var originalExe = card.ExecutablePath;
        var edited = _dialogService.ShowEditGameDialog(card.Model);
        if (edited is null) return;

        if (!string.IsNullOrWhiteSpace(edited.CoverImagePath) &&
            !string.Equals(edited.CoverImagePath, originalCover, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(edited.CoverImagePath))
        {
            try
            {
                edited.CoverImagePath = await _artworkService.ImportCustomCoverAsync(edited.Id, edited.CoverImagePath);
                edited.CoverKind = CoverKind.CustomCover;
                edited.UserCustomizedCover = true;
                _imageCache.Invalidate(originalCover);
            }
            catch { }
        }

        bool titleChanged = !string.Equals(edited.Title, originalTitle, StringComparison.Ordinal);
        bool exeChanged = !string.Equals(edited.ExecutablePath, originalExe, StringComparison.OrdinalIgnoreCase);
        if ((titleChanged || exeChanged) && !edited.UserCustomizedCover && edited.CoverKind != CoverKind.RealCover)
        {
            edited.GeneratedCoverSignature = null;
            if (exeChanged)
            {
                edited.IconImagePath = null;
                edited.IconPixelWidth = 0;
                edited.IconPixelHeight = 0;
            }
        }

        await _repository.UpsertGameAsync(edited);
        card.UpdateFrom(edited);
        UpdateCountersAndHomeSections();
        RebuildPinnedHomeCollections();
        ApplyFilterAndSort();
        UpdateSettingsSourceSummary();
        RebuildQuickLaunchIndex();

        if ((titleChanged || exeChanged) && !edited.UserCustomizedCover && edited.CoverKind != CoverKind.RealCover)
        {
            _artworkQueue.EnqueueRegenerate([edited], forceRegenerate: true);
        }
    }

    [RelayCommand]
    private async Task LocateExecutableAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var initialDir = Directory.Exists(card.InstallDirectory) ? card.InstallDirectory : null;
        var picked = _dialogService.PickExecutableFile(initialDir);
        if (string.IsNullOrWhiteSpace(picked)) return;

        var updated = card.Model.Clone();
        updated.ExecutablePath = PathNormalizer.NormalizePath(picked);
        updated.UserCustomizedExecutable = true;
        updated.NeedsAttention = false;
        updated.AttentionReason = null;
        if (string.IsNullOrWhiteSpace(updated.InstallDirectory) || !Directory.Exists(updated.InstallDirectory))
        {
            updated.InstallDirectory = Path.GetDirectoryName(picked) ?? updated.InstallDirectory;
        }
        updated.IsInstalled = true;
        if (!updated.UserCustomizedCover && updated.CoverKind != CoverKind.RealCover)
        {
            updated.IconImagePath = null;
            updated.IconPixelWidth = 0;
            updated.IconPixelHeight = 0;
            updated.GeneratedCoverSignature = null;
        }

        await _repository.UpsertGameAsync(updated);
        card.UpdateFrom(updated);
        UpdateCountersAndHomeSections();

        if (!updated.UserCustomizedCover && updated.CoverKind != CoverKind.RealCover)
        {
            _artworkQueue.EnqueueRegenerate([updated], forceRegenerate: true);
        }

        ShowToast($"Executable updated for {card.Title}");
    }

    [RelayCommand]
    private async Task RemoveGameAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        bool confirmed = _dialogService.ShowConfirmDialog(
            "Remove Game from Library",
            $"Remove '{card.Title}' from GameShelf?\n\nYour original game files on disk will NOT be deleted or modified.",
            "Remove",
            isDanger: true);

        if (!confirmed) return;

        await _repository.DeleteGameAsync(card.Id);
        _allGames.Remove(card);
        _gamesById.Remove(card.Id);
        _multiSelectedGameIds.Remove(card.Id);
        if (SelectedGame?.Id == card.Id) SelectedGame = null;

        await ReloadCollectionsInternalAsync();
        UpdateCountersAndHomeSections();
        ApplyFilterAndSort();
        UpdateSettingsSourceSummary();
        RebuildQuickLaunchIndex();
        NotifyViewStateProperties();
    }

    [RelayCommand]
    private async Task ChangeCoverAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var picked = _dialogService.PickImageFile($"Select Cover for {card.Title}");
        if (string.IsNullOrWhiteSpace(picked)) return;

        try
        {
            var oldPath = card.CoverImagePath;
            var cachedPath = await _artworkService.ImportCustomCoverAsync(card.Id, picked);
            var refreshed = await _repository.GetByIdAsync(card.Id);
            _imageCache.Invalidate(oldPath);
            _imageCache.Invalidate(cachedPath);
            card.Model.UserCustomizedCover = true;
            card.UpdateArtwork(cachedPath, null, null, null, coverKind: CoverKind.CustomCover, forceReloadCover: true, ambientColorHex: refreshed?.AmbientColorHex);
            if (SelectedGame?.Id == card.Id || HeroGame?.Id == card.Id) UpdateIdleAmbientColor();
            UpdateSettingsSourceSummary();
            Settings.RefreshCacheSize();
            ShowToast($"Custom cover saved for {card.Title}");
        }
        catch (Exception ex)
        {
            _dialogService.ShowAlertDialog("Cover Import Failed", ex.Message);
        }
    }

    [RelayCommand]
    private void RefreshArtwork(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        if (card.IsCustomCover)
        {
            ShowToast($"Custom cover kept for {card.Title} — use 'Reset to automatic cover' to replace it");
            return;
        }

        _imageCache.Invalidate(card.CoverImagePath);
        _imageCache.Invalidate(card.BackgroundImagePath);
        _artworkQueue.Enqueue(card.Model, forceRefresh: true);
        ShowToast($"Refreshing artwork for {card.Title}…");
    }

    [RelayCommand]
    private async Task ResetCoverToAutomaticAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var oldPath = card.CoverImagePath;
        _imageCache.Invalidate(oldPath);
        ShowToast($"Restoring automatic cover for {card.Title}…");

        try
        {
            var result = await _artworkService.ResetToAutomaticCoverAsync(card.Model, _settingsService.Current);
            _imageCache.Invalidate(result.CoverImagePath);
            _imageCache.Invalidate(result.BackgroundImagePath);
            card.Model.UserCustomizedCover = false;
            card.IsCustomCover = false;
            card.UpdateArtwork(
                result.CoverImagePath,
                result.BackgroundImagePath,
                result.IconImagePath,
                result.ReleaseYear,
                result.CoverKind,
                result.IconPixelWidth,
                result.IconPixelHeight,
                result.GeneratedCoverSignature,
                result.ArtworkLastFailedUtc,
                forceReloadCover: true,
                ambientColorHex: result.AmbientColorHex);
            if (SelectedGame?.Id == card.Id || HeroGame?.Id == card.Id) UpdateIdleAmbientColor();
            UpdateSettingsSourceSummary();
            Settings.RefreshCacheSize();
        }
        catch
        {
            ShowToast($"Could not reset cover for {card.Title}");
        }
    }

    [RelayCommand]
    private void CancelArtwork()
    {
        _artworkQueue.CancelPending();
        ShowToast("Background cover generation cancelled");
    }

    private void RefreshAllArtwork()
    {
        var targets = _allGames
            .Where(static g => !g.IsCustomCover)
            .Select(static g => g.Model)
            .ToList();

        foreach (var g in _allGames.Where(static x => !x.IsCustomCover))
        {
            _imageCache.Invalidate(g.CoverImagePath);
            _imageCache.Invalidate(g.BackgroundImagePath);
        }

        if (targets.Count > 0)
        {
            _artworkQueue.Enqueue(targets, forceRefresh: true, actionLabel: "Refreshing artwork");
        }
    }

    private void RegenerateAllGeneratedCovers()
    {
        var targets = _allGames
            .Where(static g => !g.IsCustomCover && !g.HasRealCover)
            .Select(static g => g.Model)
            .ToList();

        foreach (var g in _allGames.Where(static x => !x.IsCustomCover && !x.HasRealCover))
        {
            _imageCache.Invalidate(g.CoverImagePath);
        }

        if (targets.Count > 0)
        {
            _artworkQueue.EnqueueRegenerate(targets, forceRegenerate: true);
        }
        else
        {
            ShowToast("All games already have real or custom covers");
        }
    }

    [RelayCommand]
    private void OpenInstallFolder(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var folder = Directory.Exists(card.InstallDirectory)
            ? card.InstallDirectory
            : Path.GetDirectoryName(card.ExecutablePath);

        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            _dialogService.OpenFolderInExplorer(folder);
        }
        else
        {
            _dialogService.ShowAlertDialog("Folder Not Found", $"Directory does not exist:\n{card.InstallDirectory}");
        }
    }

    [RelayCommand]
    private async Task SaveSelectedGameLaunchMethodAsync()
    {
        var card = SelectedGame;
        if (card is null) return;

        var updated = card.Model.Clone();
        updated.LaunchMethod = card.LaunchMethod;
        await _repository.UpsertGameAsync(updated);
        card.UpdateFrom(updated);
        CurrentTarget = TargetKey(card);
    }

    [RelayCommand]
    private Task ScanGamesAsync() =>
        RunDiscoveryInternalAsync(isIncremental: false, providerName: null, showQuietOnNoChanges: false, fromLiveWatcher: false);

    public void ShowToast(string message, int durationMs = 4000)
    {
        _ = DispatchAsync(() =>
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            _toastCts = new CancellationTokenSource();
            var token = _toastCts.Token;

            ToastMessage = message;
            StatusBannerText = message;
            OnPropertyChanged(nameof(HasStatusBanner));
            IsToastVisible = true;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(durationMs, token);
                    if (!token.IsCancellationRequested)
                    {
                        await DispatchAsync(() => IsToastVisible = false);
                    }
                }
                catch (OperationCanceledException) { }
            });
        });
    }

    private async Task RunDiscoveryInternalAsync(
        bool isIncremental,
        string? providerName,
        bool showQuietOnNoChanges,
        bool fromLiveWatcher)
    {
        if (!await _scanLock.WaitAsync(0)) return;

        await DispatchAsync(() =>
        {
            IsScanning = true;
            IsScanIndeterminate = true;
            ScanProgressPercent = 0;
            ScanStageText = ShowGameSourceLabels
                ? (providerName ?? (isIncremental ? "Checking libraries" : "Discovering games"))
                : (isIncremental ? "Checking library" : "Discovering games");
            ScanDetailText = string.Empty;
            ScanPillText = ShowGameSourceLabels && providerName is not null
                ? $"Scanning {providerName}…"
                : "Scanning for games…";
            NotifyViewStateProperties();
        });

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();

        var progress = new Progress<ScanProgress>(p =>
        {
            ScanStageText = p.Stage;
            ScanDetailText = string.IsNullOrWhiteSpace(p.CurrentItem) ? string.Empty : p.CurrentItem;
            IsScanIndeterminate = p.IsIndeterminate;
            ScanProgressPercent = p.PercentComplete;

            if (ShowGameSourceLabels)
            {
                var stageLabel = string.IsNullOrWhiteSpace(p.Stage) ? "libraries" : p.Stage;
                ScanPillText = p.FoundCount > 0
                    ? $"Scanning {stageLabel}… {p.FoundCount} {(p.FoundCount == 1 ? "game" : "games")} found"
                    : $"Scanning {stageLabel}…";
            }
            else
            {
                ScanPillText = p.FoundCount > 0
                    ? $"Scanning library… {p.FoundCount} {(p.FoundCount == 1 ? "game" : "games")} found"
                    : "Scanning for games…";
            }
        });

        try
        {
            var result = providerName is not null
                ? await _discoveryOrchestrator.ScanProviderAsync(providerName, _settingsService.Current, progress, _scanCts.Token)
                : await _discoveryOrchestrator.ScanAsync(_settingsService.Current, progress, _scanCts.Token, isIncremental);

            await DispatchAsync(async () =>
            {
                if (result.WasCancelled)
                {
                    ShowToast("Scan cancelled");
                }
                else
                {
                    bool anyChanges = result.AddedGames.Count > 0 ||
                                      result.UpdatedGames.Count > 0 ||
                                      result.MarkedNotInstalledGames.Count > 0;

                    if (anyChanges || !isIncremental)
                    {
                        await ReloadLibraryAsync();
                    }

                    if (!isIncremental && result.NeedsAttentionGames.Count > 0)
                    {
                        if (_dialogService.ShowConfirmDialog("Scan complete",
                            $"{_allGames.Count(Ready)} games ready · {NeedsAttentionCount} need an executable. Review now?",
                            "Review games")) Navigate(NavigationSection.NeedsAttention);
                    }
                    else if (result.AddedGames.Count == 1)
                    {
                        ShowToast($"New game added: {result.AddedGames[0].Title}");
                    }
                    else if (result.AddedGames.Count > 1 && fromLiveWatcher)
                    {
                        ShowToast($"New game added: {result.AddedGames[0].Title} (+{result.AddedGames.Count - 1} more)");
                    }
                    else if (anyChanges || !showQuietOnNoChanges)
                    {
                        if (result.AddedGames.Count > 0)
                            ShowToast($"Found {result.AddedGames.Count} new {(result.AddedGames.Count == 1 ? "game" : "games")}");
                        else if (result.MarkedNotInstalledGames.Count > 0)
                            ShowToast($"{result.MarkedNotInstalledGames.Count} {(result.MarkedNotInstalledGames.Count == 1 ? "game" : "games")} marked not installed");
                        else
                            ShowToast($"Library up to date · {TotalGamesCount} {(TotalGamesCount == 1 ? "game" : "games")}");
                    }
                }
            });
        }
        catch (Exception ex)
        {
            _discoveryLogger.LogError("MainViewModel", "Discovery error", ex);
            ShowToast($"Scan error: {ex.Message}");
        }
        finally
        {
            await DispatchAsync(() =>
            {
                IsScanning = false;
                NotifyViewStateProperties();
            });
            _scanLock.Release();
        }
    }

    [RelayCommand]
    private void CancelScan()
    {
        try { _scanCts?.Cancel(); } catch { }
    }

    partial void OnSelectedSectionChanged(NavigationSection value)
    {
        ApplyFilterAndSort();
        NotifyViewStateProperties();
        UpdateIdleAmbientColor();
        Settings.EnsureQrBitmapIfVisible(value == NavigationSection.Settings);
        if (value != NavigationSection.Settings)
        {
            Settings.ClearSweepPreview();
        }
    }

    partial void OnSelectedGameChanged(GameCardViewModel? value)
    {
        SyncTarget(value);
        OnPropertyChanged(nameof(IsDetailsOpen));
        NewManualNoteText = string.Empty;
        NewManualNoteScreenshotPath = null;
        NewManualNotePastedBytes = null;
        SelectedGameTypicalMinutesText = value?.ManualTypicalSessionMinutes?.ToString() ?? string.Empty;
        SelectedGameTypicalMaxMinutesText = value?.ManualTypicalSessionMaxMinutes?.ToString() ?? string.Empty;
        SyncSelectedGameHideOverrideOption(value);
        SyncSelectedGameCompletionOption(value);
        NotifyManualNoteProperties();
        _ = RefreshSelectedGamePlaytimeAsync(value);
        _ = RefreshSelectedGameNotesAsync(value);
        _ = RefreshSelectedGameCrashReportsAsync(value);
        _ = RefreshSelectedGameSaveVaultAsync(value);
        ModsStatus = "";
        _ = RefreshSelectedGameModsAsync(value);
        _ = RefreshSelectedGameGalleryAsync(value);
        _ = RefreshSelectedGameWikiAsync(value);
        LoadSelectedGameRitualUi(value);
        UpdateIdleAmbientColor();
        if (value is not null && !string.IsNullOrWhiteSpace(value.ThemeAudioPath))
        {
            _themeAudioService.PlayForGame(value.ThemeAudioPath, _settingsService.Current);
        }
        else
        {
            _themeAudioService.StopAndClose();
        }
    }

    private async Task RefreshHeroSaveAsync(GameCardViewModel card)
    {
        try
        {
            var latest = (await _repository.GetSaveSnapshotsForGameAsync(card.Id)).OrderByDescending(s => s.CreatedAtUtc).FirstOrDefault();
            if (latest != null && latest.ContentHash.StartsWith("sha256:") && File.Exists(latest.ZipPath))
                card.BackupLabel = "Verified at backup · " + latest.CreatedAtUtc.ToLocalTime().ToString("g");
        }
        catch (Exception ex) { _discoveryLogger.LogError("Vault", "Cannot read last backup", ex); }
    }

    partial void OnHeroGameChanged(GameCardViewModel? value)
    {
        OnPropertyChanged(nameof(ShowHeroPinnedNote));
        if (value != null && !string.IsNullOrEmpty(value.SaveFolderPath)) _ = RefreshHeroSaveAsync(value);
        if (IsHomeView && !IsDetailsOpen)
        {
            UpdateIdleAmbientColor();
        }
    }

    partial void OnSelectedPlatformFilterChanged(NamedOption<GamePlatform?> value)
    {
        ApplyFilterAndSort();
        NotifyViewStateProperties();
    }

    partial void OnSelectedSortOptionChanged(NamedOption<GameSortOption> value) => ApplyFilterAndSort();

    partial void OnSearchQueryChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (!_sectionBeforeSearch.HasValue)
            {
                _sectionBeforeSearch = SelectedSection;
            }
        }
        else if (_sectionBeforeSearch.HasValue)
        {
            var prev = _sectionBeforeSearch.Value;
            _sectionBeforeSearch = null;
            if (SelectedSection != prev)
            {
                SelectedSection = prev;
            }
        }

        NotifyViewStateProperties();

        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        var token = _searchDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, token);
                if (!token.IsCancellationRequested)
                {
                    await DispatchAsync(() =>
                    {
                        ApplyFilterAndSort();
                        NotifyViewStateProperties();
                    });
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void ApplyFilterAndSort()
    {
        IEnumerable<GameCardViewModel> query = _allGames;

        // When searching, search across the entire library regardless of the active tab
        if (!IsSearchActive)
        {
            if (SelectedSection is NavigationSection.Installed or NavigationSection.RecentlyPlayed or NavigationSection.NeverPlayed or NavigationSection.NeedsAttention)
                query = ApplyActiveCollectionFilter(query);
            switch (SelectedSection)
            {
                case NavigationSection.Favorites:
                    query = query.Where(static g => g.IsFavorite);
                    break;
                case NavigationSection.Installed:
                    query = query.Where(static g => g.IsInstalled && !g.IsArchived);
                    break;
                case NavigationSection.RecentlyPlayed:
                    query = query.Where(static g => g.LastPlayedUtc.HasValue);
                    break;
                case NavigationSection.NeverPlayed:
                    query = query.Where(static g => !g.IsArchived && !g.LastPlayedUtc.HasValue && g.TotalPlaytimeSeconds <= 0);
                    break;
                case NavigationSection.NeedsAttention:
                    query = query.Where(static g => g.NeedsAttention && !g.IsArchived);
                    break;
                case NavigationSection.AllGames:
                    query = ApplyActiveCollectionFilter(query);
                    break;
            }
        }

        if (SelectedPlatformFilter.Value.HasValue && !IsSearchActive)
        {
            var platform = SelectedPlatformFilter.Value.Value;
            query = query.Where(g => g.Platform == platform);
        }

        if (IsSearchActive)
        {
            var term = SearchQuery.Trim();
            query = query.Where(g =>
                g.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                g.PlatformLabel.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        query = SelectedSortOption.Value switch
        {
            GameSortOption.TitleDescending => query.OrderByDescending(static g => g.Title, StringComparer.OrdinalIgnoreCase),
            GameSortOption.RecentlyPlayed => query
                .OrderByDescending(static g => g.LastPlayedUtc.HasValue)
                .ThenByDescending(static g => g.LastPlayedUtc)
                .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase),
            GameSortOption.MostPlayed => query
                .OrderByDescending(static g => g.TotalPlaytimeSeconds)
                .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase),
            GameSortOption.RecentlyAdded => query
                .OrderByDescending(static g => g.AddedUtc)
                .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
        };

        var materialised = GroupCopies(query).ToList();
        FilteredGames.Clear();
        foreach (var item in materialised) FilteredGames.Add(item);

        OnPropertyChanged(nameof(FilterSummary));
        NotifyViewStateProperties();
    }

    private IEnumerable<GameCardViewModel> ApplyActiveCollectionFilter(IEnumerable<GameCardViewModel> query)
    {
        if (string.IsNullOrWhiteSpace(ActiveCollectionChipId) ||
            string.Equals(ActiveCollectionChipId, CollectionChipViewModel.AllId, StringComparison.OrdinalIgnoreCase))
        {
            return query;
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartPlayingNowId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(static g => BacklogCompassService.IsPlayingNow(g.Model));
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartUpNextId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(static g => BacklogCompassService.IsInUpNextQueue(g.Model))
                .OrderBy(static g => g.PlayQueueOrder ?? int.MaxValue);
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartAlmostDoneId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(g =>
            {
                _gameMetaById.TryGetValue(g.Id, out var meta);
                return BacklogCompassService.IsAlmostDone(g.Model, meta);
            });
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartDustyShelfId, StringComparison.OrdinalIgnoreCase))
        {
            var now = DateTime.UtcNow;
            return query.Where(g => BacklogCompassService.IsDustyShelf(g.Model, now));
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartArchivedId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(static g => g.IsArchived);
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartRecentlyAddedId, StringComparison.OrdinalIgnoreCase))
        {
            var cutoff = DateTime.UtcNow.AddDays(-14);
            return query.Where(g => !g.IsArchived && g.AddedUtc >= cutoff);
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartNeverPlayedId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(static g => !g.IsArchived && !g.LastPlayedUtc.HasValue && g.TotalPlaytimeSeconds <= 0);
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartNotInstalledId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(static g => !g.IsInstalled && !g.IsArchived);
        }

        if (string.Equals(ActiveCollectionChipId, CollectionChipViewModel.SmartNeedsAttentionId, StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(static g => g.NeedsAttention && !g.IsArchived);
        }

        if (_collectionToGames.TryGetValue(ActiveCollectionChipId, out var allowedIds))
        {
            return query.Where(g => allowedIds.Contains(g.Id));
        }

        return query;
    }

    private void UpdateCountersAndHomeSections()
    {
        TotalGamesCount = _allGames.Count;
        RecentlyPlayedCount = _allGames.Count(static g => g.LastPlayedUtc.HasValue);
        FavoritesCount = _allGames.Count(static g => g.IsFavorite);
        InstalledCount = _allGames.Count(static g => g.IsInstalled && !g.IsArchived);
        NeedsAttentionCount = _allGames.Count(static g => g.NeedsAttention && !g.IsArchived);

        long totalSeconds = _allGames.Sum(static g => g.TotalPlaytimeSeconds);
        TotalPlaytimeSummary = totalSeconds <= 0 ? "0 hrs" : GameFormatting.FormatPlaytime(totalSeconds);

        var available = GroupCopies(_allGames.Where(Ready)).ToList();
        var playedOrdered = available
            .Where(static g => g.LastPlayedUtc.HasValue)
            .OrderByDescending(static g => g.LastPlayedUtc)
            .ToList();

        ReplaceCollection(HomeRecentlyPlayed, playedOrdered.Take(8));

        var favoritesOrdered = available
            .Where(static g => g.IsFavorite)
            .OrderBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ReplaceCollection(HomeFavorites, favoritesOrdered.Take(8));

        var recentAdded = available
            .OrderByDescending(static g => g.AddedUtc)
            .ToList();
        ReplaceCollection(HomeRecentlyAdded, recentAdded.Take(12));

        // Hero game: most recently played -> else first favorite -> else most recently added
        HeroGame = playedOrdered.FirstOrDefault()
            ?? favoritesOrdered.FirstOrDefault()
            ?? recentAdded.FirstOrDefault();

        // Compact "Resume" row: up to 4 additional recently played games after HeroGame
        ReplaceCollection(ResumeGames, playedOrdered
            .Where(g => HeroGame is null || !string.Equals(g.Id, HeroGame.Id, StringComparison.OrdinalIgnoreCase))
            .Take(4));

        // v2.0.0 Up Next Play Queue strip
        var orderedQueue = BacklogCompassService.GetOrderedPlayQueue(_allGames.Select(static c => c.Model))
            .Select(m => _gamesById.TryGetValue(m.Id, out var c) ? c : null)
            .Where(static c => c is not null)
            .Cast<GameCardViewModel>()
            .Take(6)
            .ToList();
        ReplaceCollection(UpNextQueueGames, orderedQueue);
        RefreshAllCardStoryProgress();
        OnPropertyChanged(nameof(HasUpNextQueue));

        NotifyViewStateProperties();
    }

    // ==================== v2.0.0 BACKLOG COMPASS & HIBERNATION PARTICIPANT ====================

    private void SyncSelectedGameCompletionOption(GameCardViewModel? card)
    {
        _isSyncingCompletionOption = true;
        try
        {
            var status = card?.CompletionStatus ?? CompletionStatus.Unset;
            SelectedGameCompletionOption = CompletionStatusOptions.FirstOrDefault(o => o.Value == status)
                ?? CompletionStatusOptions[0];
        }
        finally
        {
            _isSyncingCompletionOption = false;
        }
    }

    partial void OnSelectedGameCompletionOptionChanged(NamedOption<CompletionStatus>? value)
    {
        if (_isSyncingCompletionOption || value is null || SelectedGame is null) return;
        if (SelectedGame.CompletionStatus == value.Value) return;
        _ = SetGameCompletionStatusAsync(SelectedGame, value.Value);
    }

    public async Task SetGameCompletionStatusAsync(GameCardViewModel? card, CompletionStatus status)
    {
        if (card is null) return;
        int? nextQueueOrder = card.PlayQueueOrder;
        bool updateQueue = false;
        if (status == CompletionStatus.UpNext && !nextQueueOrder.HasValue)
        {
            nextQueueOrder = UpNextQueueGames.Count + 1;
            updateQueue = true;
        }
        else if (status is CompletionStatus.Beaten or CompletionStatus.Completed100 or CompletionStatus.Dropped && nextQueueOrder.HasValue)
        {
            nextQueueOrder = null;
            updateQueue = true;
        }

        await _repository.SetGameCompletionAsync(card.Id, status, nextQueueOrder, updateQueue);
        if (status is CompletionStatus.Completed100 or CompletionStatus.Beaten)
        {
            var progress = _prefs.Progress.GetValueOrDefault(card.Id) ?? new ProgressEntry(null, "", null);
            _prefs.Progress[card.Id] = progress with { Percent = status == CompletionStatus.Completed100 ? 100 : progress.Percent, Finished = progress.Finished ?? DateTime.Today };
            await SavePreferencesAsync();
            ApplyProgress(card);
            if (SelectedGame == card) LoadProgress(card);
        }
        card.Model.CompletionStatus = status;
        card.CompletionStatus = status;
        if (updateQueue)
        {
            card.Model.PlayQueueOrder = nextQueueOrder;
            card.PlayQueueOrder = nextQueueOrder;
        }

        _gameMetaById.TryGetValue(card.Id, out var meta);
        card.UpdateStoryProgress(meta);
        UpdateCountersAndHomeSections();
        RebuildCollectionChips();
        ApplyFilterAndSort();
    }

    [RelayCommand]
    private async Task ToggleSelectedGameInQueueAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        var orderedIds = BacklogCompassService.GetOrderedPlayQueue(_allGames.Select(static c => c.Model))
            .Select(static g => g.Id)
            .ToList();

        if (card.PlayQueueOrder.HasValue || orderedIds.Contains(card.Id, StringComparer.OrdinalIgnoreCase))
        {
            orderedIds.RemoveAll(id => string.Equals(id, card.Id, StringComparison.OrdinalIgnoreCase));
            await _repository.ReorderPlayQueueAsync(orderedIds);
            if (card.CompletionStatus == CompletionStatus.UpNext)
            {
                await _repository.SetGameCompletionAsync(card.Id, CompletionStatus.Unset, null, updateQueueOrder: true);
                card.Model.CompletionStatus = CompletionStatus.Unset;
                card.CompletionStatus = CompletionStatus.Unset;
            }
            ApplyQueueOrderToCards(orderedIds);
            ShowToast($"Removed {card.Title} from Up Next");
        }
        else
        {
            orderedIds.Add(card.Id);
            await _repository.ReorderPlayQueueAsync(orderedIds);
            ApplyQueueOrderToCards(orderedIds);
            if (card.CompletionStatus == CompletionStatus.Unset)
            {
                card.Model.CompletionStatus = CompletionStatus.UpNext;
                card.CompletionStatus = CompletionStatus.UpNext;
            }
            ShowToast($"Added {card.Title} to Up Next (#{orderedIds.Count})");
        }

        if (SelectedGame?.Id == card.Id) SyncSelectedGameCompletionOption(card);
        UpdateCountersAndHomeSections();
        RebuildCollectionChips();
        ApplyFilterAndSort();
    }

    [RelayCommand]
    private Task MoveQueueGameUpAsync(GameCardViewModel? card) => MoveQueueGameByDeltaAsync(card, -1);

    [RelayCommand]
    private Task MoveQueueGameDownAsync(GameCardViewModel? card) => MoveQueueGameByDeltaAsync(card, +1);

    [RelayCommand]
    private Task RemoveFromQueueAsync(GameCardViewModel? card) => ToggleSelectedGameInQueueAsync(card);

    [RelayCommand]
    private void ToggleUpNextQueueExpanded() => IsUpNextQueueExpanded = !IsUpNextQueueExpanded;

    private async Task MoveQueueGameByDeltaAsync(GameCardViewModel? card, int delta)
    {
        if (card is null) return;
        var current = BacklogCompassService.GetOrderedPlayQueue(_allGames.Select(static c => c.Model))
            .Select(static g => g.Id)
            .ToList();
        var reordered = BacklogCompassService.BuildReorderedQueue(current, card.Id, delta);
        await _repository.ReorderPlayQueueAsync(reordered);
        ApplyQueueOrderToCards(reordered);
        UpdateCountersAndHomeSections();
        ApplyFilterAndSort();
    }

    private void ApplyQueueOrderToCards(IReadOnlyList<string> orderedIds)
    {
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < orderedIds.Count; i++) indexById[orderedIds[i]] = i + 1;

        foreach (var c in _allGames)
        {
            int? order = indexById.TryGetValue(c.Id, out int idx) ? idx : null;
            c.Model.PlayQueueOrder = order;
            c.PlayQueueOrder = order;
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedGameArchivedAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        bool next = !card.IsArchived;
        await _repository.SetGameArchivedAsync(card.Id, next);
        card.Model.IsArchived = next;
        card.IsArchived = next;
        UpdateCountersAndHomeSections();
        RebuildCollectionChips();
        ApplyFilterAndSort();
        ShowToast(next
            ? $"Archived {card.Title} (notes, playtime & saves kept safe)"
            : $"Restored {card.Title} from Archive");
    }

    public void OnEnterTrayHibernation()
    {
        // Close transient UI overlays and release transient memory when entering tray
        _themeAudioService.StopAndClose();
        ExpandedScreenshotPath = null;
        DecisionRoulette.Close();
        FitMyTime.IsOpen = false;
        FitMyTime.CollapseHomeStrip();
        SelectedGameSnapshots.Clear();
        DetectedSaveFolders.Clear();
        SelectedGameCompanionApps.Clear();
        SelectedGameSweepExceptions.Clear();
        SelectedGameScreenshots.Clear();
        SelectedGameWiki.Clear();
        Settings.ReleaseQrBitmap();
        Settings.ClearSweepPreview();
        OnPropertyChanged(nameof(SelectedGameHasSnapshots));
        OnPropertyChanged(nameof(HasDetectedSaveFolders));
        OnPropertyChanged(nameof(SelectedGameHasCompanionApps));
        OnPropertyChanged(nameof(SelectedGameHasSweepExceptions));
        OnPropertyChanged(nameof(SelectedGameHasScreenshots));
    }

    public void OnExitTrayHibernation()
    {
        // Nothing heavy needed on wake; active views re-bind cleanly via LazyImage
    }

    private void UpdateSettingsSourceSummary()
    {
        Settings.UpdateSourceSummary(_allGames, _watcherService.WatchedPaths.Count, _watcherService.IsWatching);
    }

    private void QueueMissingArtwork()
    {
        var settings = _settingsService.Current;
        bool providerAvailable = _artworkService.IsArtworkProviderAvailable;
        var missing = _allGames
            .Where(g => !ArtworkQueueService.IsArtworkAlreadyUpToDate(g.Model, settings, providerAvailable))
            .Select(static g => g.Model)
            .ToList();

        if (missing.Count > 0)
        {
            _artworkQueue.Enqueue(missing, forceRefresh: false, actionLabel: "Preparing covers");
        }
    }

    private void ApplyVisualSettings(AppSettings settings)
    {
        _lastAppliedAccent = settings.AccentPreset;
        AnimationHelper.UserAnimationsEnabled = settings.EnableAnimations;
        WindowThemeHelper.ApplyAccentPreset(settings.AccentPreset);
        WindowThemeHelper.ApplyBackdropSettings(settings.BackdropMode, settings.TransparencyPercent);
        _ambientController.UpdateSettings(settings);
        Settings.RefreshBackdropStatus();

        bool changed = ShowGameSourceLabels != settings.ShowGameSourceLabels;
        ShowGameSourceLabels = settings.ShowGameSourceLabels;
        if (!ShowGameSourceLabels && SelectedPlatformFilter.Value.HasValue)
        {
            SelectedPlatformFilter = PlatformFilterOptions[0];
        }
        if (changed) foreach (var card in _allGames) card.ShowSourceLabel = ShowGameSourceLabels;
        Stats.UpdateShowSourceLabels(ShowGameSourceLabels);
        OnPropertyChanged(nameof(ShowSourceFilterDropdown));
        OnPropertyChanged(nameof(CardFooterHeight));
        OnPropertyChanged(nameof(PinLatestNoteOnHero));
        OnPropertyChanged(nameof(ShowHeroPinnedNote));

        // Maintain crisp 2:3 cover aspect ratio + balanced single-line title (or two lines when source labels are enabled)
        double extraLineHeight = ShowGameSourceLabels ? 16.0 : 0.0;
        (CardWidth, CardHeight) = settings.CardSize switch
        {
            CoverCardSize.Compact => (160.0, 264.0 + extraLineHeight),
            CoverCardSize.Large => (220.0, 352.0 + extraLineHeight),
            _ => (184.0, 300.0 + extraLineHeight)
        };
    }

    private string _searchKey = "";
    private static string SearchKey(AppSettings s) => string.Join("|", s.StrictTimeLimit, s.FitMyTimeDefaultSessionMinutes,
        s.UseOnlineGameInfo, s.ShowSmartCollections, s.ShowGameSourceLabels);
    private string _watchKey = "";
    private static string WatchKey(AppSettings s) => string.Join("|", s.EnableAutomaticScanning, s.EnableSteamScan,
        s.EnableEpicScan, s.EnableGogScan, s.EnableEaScan, s.EnableUbisoftScan, s.EnableXboxScan, s.EnableBattleNetRockstarScan,
        s.EnableUninstallRegistryScan, s.EnableGenericFolderScan, string.Join(";", s.ScanDirectories), string.Join(";", s.ExcludedDirectories));

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        _ = DispatchAsync(() =>
        {
            bool accentChanged = settings.AccentPreset != _lastAppliedAccent;
            bool sourceLabelsChanged = settings.ShowGameSourceLabels != ShowGameSourceLabels;
            ApplyVisualSettings(settings);
            if (_watchKey != WatchKey(settings))
            {
                _watchKey = WatchKey(settings);
                if (settings.EnableAutomaticScanning) _watcherService.RefreshTargets(settings);
                else _watcherService.Stop();
            }

            _externalGameTracker.ApplySettings(settings);
            _themeAudioService.UpdateSettings(settings);
            if (!settings.EnableDiscordRichPresence)
            {
                _ = _discordRpcService.ClearAndDisconnectAsync();
            }
            OnPropertyChanged(nameof(ShowThemeAudioDockButton));
            OnPropertyChanged(nameof(ShowControllerDockButton));
            OnPropertyChanged(nameof(IsThemeAudioMuted));
            OnPropertyChanged(nameof(ThemeAudioMuteGlyph));
            OnPropertyChanged(nameof(ThemeAudioMuteTooltip));
            RunningStateChanged?.Invoke(this, EventArgs.Empty);

            if (_searchKey != SearchKey(settings))
            {
                _searchKey = SearchKey(settings);
                UpdateSettingsSourceSummary();
                UpdateGameInfoCoverageSummary();
                RebuildCollectionChips();
                ApplyFilterAndSort();
                RebuildQuickLaunchIndex();
                if (FitMyTime.IsOpen || FitMyTime.IsHomeStripOpen) RefreshFitMyTimeSuggestions();
            }
            RefreshPlayBudgetProgress();
            if (sourceLabelsChanged) foreach (var g in _allGames) g.NotifyComputedProperties();
            OnPropertyChanged(nameof(ShowFitMyTimeHomeChip));
            OnPropertyChanged(nameof(ShowHomePlayBudgetIndicator));
            OnPropertyChanged(nameof(ShowHomeTopRow));
            OnPropertyChanged(nameof(ShowHomeTopSpacer));
            OnPropertyChanged(nameof(ShowPageTitleHeader));
            if (!settings.EnableFitMyTimeHomeChip && FitMyTime.IsHomeStripOpen)
            {
                FitMyTime.CollapseHomeStrip();
            }

            if (sourceLabelsChanged && SelectedGame is not null)
            {
                _ = RefreshSelectedGamePlaytimeAsync(SelectedGame);
            }

            // Automatically re-generate generated covers when Accent color or source-chip setting changes
            if ((accentChanged || sourceLabelsChanged) && _allGames.Any(static g => !g.IsCustomCover && !g.HasRealCover))
            {
                RegenerateAllGeneratedCovers();
            }
        });
    }

    private void OnWatchedChangeDetected(object? sender, WatchedChangeEventArgs e)
    {
        if (!_settingsService.Current.EnableAutomaticScanning) return;
        _ = RunDiscoveryInternalAsync(
            isIncremental: true,
            providerName: e.ProviderName,
            showQuietOnNoChanges: true,
            fromLiveWatcher: true);
    }

    private void OnArtworkUpdated(object? sender, ArtworkUpdatedEventArgs e)
    {
        _ = DispatchAsync(() =>
        {
            if (e.CoverChanged)
            {
                _imageCache.Invalidate(e.CoverImagePath);
            }
            if (!string.IsNullOrWhiteSpace(e.BackgroundImagePath))
            {
                _imageCache.Invalidate(e.BackgroundImagePath);
            }

            if (_gamesById.TryGetValue(e.GameId, out var vm))
            {
                vm.UpdateArtwork(
                    e.CoverImagePath,
                    e.BackgroundImagePath,
                    e.IconImagePath,
                    e.ReleaseYear,
                    e.CoverKind,
                    e.IconPixelWidth,
                    e.IconPixelHeight,
                    e.GeneratedCoverSignature,
                    e.ArtworkLastFailedUtc,
                    forceReloadCover: e.CoverChanged,
                    ambientColorHex: e.AmbientColorHex);
                if (HeroGame?.Id == e.GameId || SelectedGame?.Id == e.GameId)
                {
                    UpdateIdleAmbientColor();
                }
            }

            Settings.UpdateArtworkSummary(_allGames);
        });
    }

    private void OnArtworkProgressChanged(object? sender, ArtworkProgressEventArgs e)
    {
        _ = DispatchAsync(() =>
        {
            ArtworkTotalCount = e.TotalCount;
            ArtworkProgressPercent = e.PercentComplete;
            ArtworkProgressText = e.StatusText;
            IsArtworkBusy = e.IsBusy;
            OnPropertyChanged(nameof(ShowArtworkProgressPill));

            if (!e.IsBusy)
            {
                Settings.UpdateArtworkSummary(_allGames);
                Settings.RefreshCacheSize();
            }
        });
    }

    public void ConfigurePhoneCompanionBridge(Func<Task<bool>>? enterCouchModeAsync)
    {
        _phoneCompanionServer.ConfigureBridge(new PhoneCompanionHostBridge
        {
            GetRunningContextAsync = async () =>
            {
                var runningId = _launcherService.GetRunningGameIds().FirstOrDefault()
                    ?? _externalGameTracker.GetExternallyTrackedGameIds().FirstOrDefault();
                if (string.IsNullOrWhiteSpace(runningId)) return null;

                var game = await _repository.GetByIdAsync(runningId).ConfigureAwait(false);
                if (game is null) return null;

                var wiki = await _wikiService.LoadWikiAsync(runningId).ConfigureAwait(false);
                _latestNotesByGame.TryGetValue(runningId, out var latestNote);
                var startedUtc = _runningGameStartedUtc.TryGetValue(runningId, out var st) ? st : DateTime.UtcNow;
                long elapsed = Math.Max(0, (long)(DateTime.UtcNow - startedUtc).TotalSeconds);
                var liveHealth = _sessionHealthMonitor.GetCurrentSummary(runningId);

                return new PhoneCompanionRunningContext(
                    game.Id,
                    game.Title,
                    startedUtc,
                    elapsed,
                    liveHealth,
                    latestNote?.NoteText,
                    wiki);
            },
            LaunchGameAsync = async gameId =>
            {
                bool ok = false;
                await DispatchAsync(async () =>
                {
                    var res = await PlayGameByIdAsync(gameId, LaunchSource.MainWindow, "Phone companion");
                    ok = res.Success;
                });
                return ok;
            },
            EnterCouchModeAsync = enterCouchModeAsync,
            TriggerSaveSnapshotAsync = async gameId =>
            {
                var game = await _repository.GetByIdAsync(gameId).ConfigureAwait(false);
                if (game is null) return (false, "Game not found.");
                if (string.IsNullOrWhiteSpace(game.SaveFolderPath))
                {
                    return (false, "Link a save folder in GameShelf Details → Save Vault first.");
                }
                var res = await _saveVaultService.CreateSnapshotAsync(
                    game,
                    _settingsService.Current,
                    label: "Phone companion snapshot",
                    forceEvenIfUnchanged: true).ConfigureAwait(false);
                return (res.Created, res.Created ? "Save Vault snapshot created!" : (res.Message ?? "Snapshot skipped."));
            },
            OnWikiChanged = gameId => _ = DispatchAsync(async () =>
            {
                await RefreshWelcomeBackForGameAsync(gameId);
                if (SelectedGame is not null && string.Equals(SelectedGame.Id, gameId, StringComparison.OrdinalIgnoreCase))
                {
                    await RefreshSelectedGameWikiAsync(SelectedGame);
                }
                ExternalWikiChanged?.Invoke(this, gameId);
            }),
            OnNoteAdded = gameId => _ = DispatchAsync(async () =>
            {
                await ReloadLatestNotesInternalAsync();
                if (SelectedGame is not null && string.Equals(SelectedGame.Id, gameId, StringComparison.OrdinalIgnoreCase))
                {
                    await RefreshSelectedGameNotesAsync(SelectedGame);
                }
            })
        });
    }

    public async Task SyncPhoneCompanionServerAsync()
    {
        bool hibernated = IsMainWindowVisibleProvider is not null && !IsMainWindowVisibleProvider();
        await _phoneCompanionServer.ApplySettingsAsync(
            _settingsService.Current,
            isAnyGameRunning: IsAnyGameRunning,
            isHibernatedInTray: hibernated);
        await DispatchAsync(() => Settings.UpdatePhoneCompanionStatus(_phoneCompanionServer.Status, allowRenderQr: IsSettingsView));
    }

    private void OnPhoneCompanionStatusChanged(object? sender, PhoneCompanionStatus status)
    {
        _ = DispatchAsync(() => Settings.UpdatePhoneCompanionStatus(status, allowRenderQr: IsSettingsView));
    }

    public CouchModeHostCallbacks BuildCouchModeCallbacks() => new()
    {
        LoadWikiAsync = async gameId =>
        {
            var entry = await _repository.GetGameWikiEntryAsync(gameId).ConfigureAwait(false);
            var checklist = await _repository.GetWikiChecklistAsync(gameId).ConfigureAwait(false);
            var links = await _repository.GetWikiLinksAsync(gameId).ConfigureAwait(false);
            var images = await _repository.GetWikiImagesAsync(gameId).ConfigureAwait(false);
            return new GameWikiBundle
            {
                GameId = gameId,
                MarkdownNotes = entry?.MarkdownNotes ?? string.Empty,
                NotesUpdatedAtUtc = entry?.UpdatedAtUtc,
                Checklist = checklist.ToList(),
                Links = links.ToList(),
                Images = images.ToList()
            };
        },
        ToggleWikiChecklistAsync = async (gameId, itemId, isCompleted) =>
        {
            await _repository.SetWikiChecklistCompletedAsync(itemId, isCompleted).ConfigureAwait(false);
            await RefreshWelcomeBackForGameAsync(gameId).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                if (SelectedGame is not null && string.Equals(SelectedGame.Id, gameId, StringComparison.OrdinalIgnoreCase))
                {
                    _ = RefreshSelectedGameWikiAsync(SelectedGame);
                }
                ExternalWikiChanged?.Invoke(this, gameId);
            });
        },
        TakeSaveSnapshotAsync = async card =>
        {
            if (string.IsNullOrWhiteSpace(card.SaveFolderPath))
            {
                return "No save folder linked yet. Set one in Details → Save Vault.";
            }
            var res = await _saveVaultService.CreateSnapshotAsync(
                card.Model,
                _settingsService.Current,
                label: "Couch snapshot",
                forceEvenIfUnchanged: true).ConfigureAwait(false);
            return res.Created ? "Save Vault snapshot created!" : (res.Message ?? "Snapshot skipped.");
        },
        SetCompletionStatusAsync = async (card, status) =>
        {
            await _repository.SetGameCompletionAsync(card.Id, status).ConfigureAwait(false);
            await DispatchAsync(() =>
            {
                card.CompletionStatus = status;
                card.Model.CompletionStatus = status;
                UpdateCountersAndHomeSections();
            });
        },
        GetTimeMoodSuggestions = (minutes, mood) =>
        {
            var memberships = new List<CollectionMembership>();
            foreach (var kv in _collectionToGames)
            {
                foreach (var gid in kv.Value) memberships.Add(new CollectionMembership(kv.Key, gid, DateTime.UtcNow));
            }

            var res = _fitMyTimeService.SuggestGames(
                minutes,
                _allGames.Select(static g => g.Model).ToList(),
                _cachedSessions,
                memberships,
                _latestNotesByGame,
                _settingsService.Current,
                DateTime.UtcNow,
                maxResults: 4,
                gameMetaById: _gameMetaById,
                mood: mood ?? GameMood.Any,
                localNow: DateTime.Now);

            return res.Suggestions.Select(s => new CouchTimePickItem
            {
                GameId = s.Game.Id,
                Title = s.Game.Title,
                Reason = s.PrimaryReason,
                CoverImagePath = s.Game.CoverImagePath
            }).ToList();
        },
        SpinRoulette = (minutes, mood, sourceGames) =>
        {
            var memberships = new List<CollectionMembership>();
            foreach (var kv in _collectionToGames)
            {
                foreach (var gid in kv.Value) memberships.Add(new CollectionMembership(kv.Key, gid, DateTime.UtcNow));
            }
            var res = _fitMyTimeService.SuggestGames(
                minutes,
                sourceGames.Select(static g => g.Model).ToList(),
                _cachedSessions,
                memberships,
                _latestNotesByGame,
                _settingsService.Current,
                DateTime.UtcNow,
                maxResults: 8,
                gameMetaById: _gameMetaById,
                mood: mood ?? GameMood.Any,
                localNow: DateTime.Now);

            if (res.Suggestions.Count == 0) return null;
            var picked = res.Suggestions[Random.Shared.Next(res.Suggestions.Count)];
            return sourceGames.FirstOrDefault(g => string.Equals(g.Id, picked.Game.Id, StringComparison.OrdinalIgnoreCase));
        }
    };

    private void NotifyViewStateProperties()
    {
        OnPropertyChanged(nameof(IsSearchActive));
        OnPropertyChanged(nameof(IsHomeView));
        OnPropertyChanged(nameof(IsSettingsView));
        OnPropertyChanged(nameof(IsStatsView));
        OnPropertyChanged(nameof(IsLibraryView));
        OnPropertyChanged(nameof(IsLibrarySubTabsVisible));
        OnPropertyChanged(nameof(ShowSourceFilterDropdown));
        OnPropertyChanged(nameof(IsHomeDockActive));
        OnPropertyChanged(nameof(IsLibraryDockActive));
        OnPropertyChanged(nameof(IsFavoritesDockActive));
        OnPropertyChanged(nameof(IsStatsDockActive));
        OnPropertyChanged(nameof(IsSettingsDockActive));
        OnPropertyChanged(nameof(IsDetailsOpen));
        OnPropertyChanged(nameof(HasAnyGames));
        OnPropertyChanged(nameof(HasHeroGame));
        OnPropertyChanged(nameof(ShowHeroSection));
        OnPropertyChanged(nameof(ShowHeroPinnedNote));
        OnPropertyChanged(nameof(PinLatestNoteOnHero));
        OnPropertyChanged(nameof(ShowFitMyTimeHomeChip));
        OnPropertyChanged(nameof(ShowHomePlayBudgetIndicator));
        OnPropertyChanged(nameof(ShowHomeTopRow));
        OnPropertyChanged(nameof(ShowHomeTopSpacer));
        OnPropertyChanged(nameof(ShowPageTitleHeader));
        OnPropertyChanged(nameof(HasPinnedHomeCollections));
        OnPropertyChanged(nameof(HasUpNextQueue));
        OnPropertyChanged(nameof(HasResumeGames));
        OnPropertyChanged(nameof(HeroEyebrowText));
        OnPropertyChanged(nameof(HasHomeRecentlyPlayed));
        OnPropertyChanged(nameof(HasHomeFavorites));
        OnPropertyChanged(nameof(HasNeedsAttention));
        OnPropertyChanged(nameof(ActiveCollectionChip));
        OnPropertyChanged(nameof(IsViewingUserCollection));
        OnPropertyChanged(nameof(ActiveUserCollectionId));
        OnPropertyChanged(nameof(ActiveUserCollectionName));
        OnPropertyChanged(nameof(ShowArtworkProgressPill));
        OnPropertyChanged(nameof(SectionTitle));
        OnPropertyChanged(nameof(SectionSubtitle));
        OnPropertyChanged(nameof(ShowFirstScanEmptyState));
        OnPropertyChanged(nameof(ShowEmptyLibraryState));
        OnPropertyChanged(nameof(ShowNoSearchMatchesState));
        OnPropertyChanged(nameof(ShowNoFavoritesState));
        OnPropertyChanged(nameof(ShowEmptyUserCollectionState));
        OnPropertyChanged(nameof(ShowNonGridHeader));
        OnPropertyChanged(nameof(ShowEmptyFilterState));
        OnPropertyChanged(nameof(ShowGamesGrid));
        OnPropertyChanged(nameof(HasActiveFilters));
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    private static Task DispatchAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action).Task;
    }

    private static Task DispatchAsync(Func<Task> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return action();
        }

        return dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private static void SafeCancelAndDispose(ref CancellationTokenSource? cts)
    {
        var local = Interlocked.Exchange(ref cts, null);
        if (local is null) return;
        try { local.Cancel(); } catch { }
        try { local.Dispose(); } catch { }
    }

    public void Dispose()
    {
        _launcherService.GameStarted -= OnGameStarted;
        _launcherService.GameEnded -= OnGameEnded;
        _launcherService.SessionHeartbeat -= OnGameSessionHeartbeat;
        _artworkQueue.ArtworkUpdated -= OnArtworkUpdated;
        _artworkQueue.ProgressChanged -= OnArtworkProgressChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _watcherService.ChangeDetected -= OnWatchedChangeDetected;
        _gameMetaService.GameMetaUpdated -= OnGameMetaUpdated;
        _gameMetaService.ServiceStatusChanged -= OnGameMetaServiceStatusChanged;
        _externalGameTracker.ExternalGameStarted -= OnExternalGameStarted;
        _externalGameTracker.ExternalGameEnded -= OnExternalGameEnded;
        _watcherService.Stop();
        _externalGameTracker.Stop();
        _updateCts.Cancel();
        _updateCts.Dispose();
        SafeCancelAndDispose(ref _scanCts);
        SafeCancelAndDispose(ref _searchDebounceCts);
        SafeCancelAndDispose(ref _toastCts);
        SafeCancelAndDispose(ref _postExitSyncCts);
        SafeCancelAndDispose(ref _ambientBackfillCts);
        Settings.Dispose();
        if (_ownsExternalGameTracker) _externalGameTracker.Dispose();
        if (_ownsGameMetaService) _gameMetaService.Dispose();
        if (_ownsAmbientController) _ambientController.Dispose();
        if (_ownsThemeAudioService) _themeAudioService.Dispose();
        _phoneCompanionServer.StatusChanged -= OnPhoneCompanionStatusChanged;
        if (_ownsDiscordRpcService) _discordRpcService.Dispose();
        if (_ownsSessionHealthMonitor) _sessionHealthMonitor.Dispose();
        if (_ownsPhoneCompanionServer) _phoneCompanionServer.Dispose();
        try { _scanLock.Dispose(); } catch { }
    }
}
