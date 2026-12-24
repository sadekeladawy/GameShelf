using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Controls;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.Core.Data;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed record NamedOption<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

public sealed record AccentOption(string Label, AccentColorPreset Preset, Brush SwatchBrush);

public sealed record DetectedSourceSummary(string SourceName, int GameCount, string StatusText);

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsService _settingsService;
    private readonly IArtworkService _artworkService;
    private readonly ImageCacheService _imageCache;
    private readonly IDialogService _dialogService;
    private readonly IDiscoveryLogger _discoveryLogger;
    private Game? _sweepGame;
    public event Action? SweepRequested;
    public string SweepContext => _sweepGame==null?"Preview all apps":"Preview for "+_sweepGame.Title;
    public void OpenSweep(Game? game)
    {
        _sweepGame=game;
        OnPropertyChanged(nameof(SweepContext));
        IsSweepPreviewExpanded=true;
        SweepRequested?.Invoke();
        _=RefreshSweepPreviewAsync();
    }
    private readonly AppPaths _paths;
    public AppPaths Paths => _paths;
    [ObservableProperty] private bool _strictTimeLimit;
    [ObservableProperty] private string _sweepAllowList = "";
    partial void OnStrictTimeLimitChanged(bool value) => _ = SaveSettingsAsync();

    [ObservableProperty] private bool _checkForUpdates = true;
    partial void OnCheckForUpdatesChanged(bool value) => _ = SaveSettingsAsync();
    [ObservableProperty] private string _updateStatus = "";
    [ObservableProperty] private bool _hasUpdate;
    [ObservableProperty] private bool _isCheckingForUpdates;
    public event EventHandler? CheckForUpdatesRequested;
    public event EventHandler? OpenUpdateRequested;
    [RelayCommand] private void CheckForUpdatesNow() => CheckForUpdatesRequested?.Invoke(this, EventArgs.Empty);
    [RelayCommand] private void OpenUpdate() => OpenUpdateRequested?.Invoke(this, EventArgs.Empty);
    partial void OnSweepAllowListChanged(string value) => _ = SaveSettingsAsync();
    private readonly IGameMetaService? _gameMetaService;
    private readonly IBackgroundAppSweeperService _backgroundAppSweeper;

    private bool _suppressAutoSave;

    public ObservableCollection<string> ScanDirectories { get; } = new();
    public ObservableCollection<string> ExcludedDirectories { get; } = new();
    public ObservableCollection<DetectedSourceSummary> DetectedSources { get; } = new();
    public ObservableCollection<SteamAccountOption> SteamAccounts { get; } = new();

    // v2.2.0 Focus Sweep (Background App Sweeper)
    public ObservableCollection<string> BackgroundSweepExceptions { get; } = new();
    public ObservableCollection<QuickSweepExceptionChipViewModel> QuickSweepExceptionChips { get; } = new();
    public ObservableCollection<SweepPreviewAppItemViewModel> SweepPreviewWillClose { get; } = new();
    public ObservableCollection<SweepPreviewAppItemViewModel> SweepPreviewProtected { get; } = new();

    public IReadOnlyList<NamedOption<BackgroundSweepMode>> BackgroundSweepModeOptions { get; } =
    [
        new("Ask apps to close (default)", BackgroundSweepMode.SafeGracefulOnly),
        new("Force close hidden background apps", BackgroundSweepMode.IncludeTrayBackgroundApps)
    ];

    public IReadOnlyList<NamedOption<WindowBackdropMode>> BackdropOptions { get; } =
    [
        new("Acrylic (Default)", WindowBackdropMode.Acrylic),
        new("Mica", WindowBackdropMode.Mica),
        new("Solid", WindowBackdropMode.SolidFallback)
    ];

    public IReadOnlyList<AccentOption> AccentOptions { get; } =
    [
        new("Coral", AccentColorPreset.Coral, CreateFrozenBrush(0xFF, 0x8A, 0x5C)),
        new("Aurora Green", AccentColorPreset.AuroraGreen, CreateFrozenBrush(0x52, 0xD1, 0x9A)),
        new("Ocean Blue", AccentColorPreset.OceanBlue, CreateFrozenBrush(0x58, 0xA6, 0xFF)),
        new("Violet", AccentColorPreset.Violet, CreateFrozenBrush(0xB0, 0x84, 0xF5))
    ];

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public IReadOnlyList<NamedOption<CoverCardSize>> CardSizeOptions { get; } =
    [
        new("Compact", CoverCardSize.Compact),
        new("Medium (Default)", CoverCardSize.Medium),
        new("Large", CoverCardSize.Large)
    ];

    public IReadOnlyList<NamedOption<LaunchMethod>> LaunchMethodOptions { get; } =
    [
        new("Auto (Prefer launcher)", LaunchMethod.Auto),
        new("Direct executable", LaunchMethod.DirectExecutable)
    ];

    public IReadOnlyList<NamedOption<int>> MinResumeNoteMinutesOptions { get; } =
    [
        new("1 minute", 1),
        new("2 minutes", 2),
        new("5 minutes (Default)", 5),
        new("10 minutes", 10),
        new("15 minutes", 15),
        new("30 minutes", 30)
    ];

    public IReadOnlyList<NamedOption<int>> DefaultSessionFallbackOptions { get; } =
    [
        new("20 minutes", 20),
        new("30 minutes", 30),
        new("45 minutes (Default)", 45),
        new("1 hour", 60),
        new("1.5 hours", 90),
        new("2 hours", 120)
    ];

    public IReadOnlyList<NamedOption<int>> WeekStartDayOptions { get; } =
    [
        new($"System default ({System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek})", -1),
        new("Monday", (int)DayOfWeek.Monday),
        new("Sunday", (int)DayOfWeek.Sunday),
        new("Saturday", (int)DayOfWeek.Saturday)
    ];

    public IReadOnlyList<NamedOption<double>> DailyLimitOptions { get; } =
    [
        new("No daily limit", 0.0),
        new("1 hour / day", 1.0),
        new("2 hours / day", 2.0),
        new("3 hours / day", 3.0),
        new("4 hours / day", 4.0),
        new("6 hours / day", 6.0)
    ];

    public IReadOnlyList<NamedOption<PlayBudgetNotificationStyle>> BudgetNotificationOptions { get; } =
    [
        new("Toast & pill (Default)", PlayBudgetNotificationStyle.Toast),
        new("In-app pill only", PlayBudgetNotificationStyle.PillOnly),
        new("Silent (progress indicator only)", PlayBudgetNotificationStyle.Silent)
    ];

    [ObservableProperty] private bool _enableAutomaticScanning = true;
    [ObservableProperty] private bool _enableSteamScan = true;
    [ObservableProperty] private bool _enableEpicScan = true;
    [ObservableProperty] private bool _enableGogScan = true;
    [ObservableProperty] private bool _enableEaScan = true;
    [ObservableProperty] private bool _enableUbisoftScan = true;
    [ObservableProperty] private bool _enableXboxScan = true;
    [ObservableProperty] private bool _enableBattleNetRockstarScan = true;
    [ObservableProperty] private bool _enableUninstallRegistryScan = true;
    [ObservableProperty] private bool _enableGenericFolderScan = true;

    [ObservableProperty] private bool _preferLocalSteamArtwork = true;
    [ObservableProperty] private bool _autoFetchArtwork = true;
    [ObservableProperty] private string _artworkServiceStatusText = "Artwork service: Connected";
    [ObservableProperty] private bool _isArtworkServiceConnected = true;

    [ObservableProperty] private NamedOption<WindowBackdropMode>? _selectedBackdropOption;
    [ObservableProperty] private int _transparencyPercent = 70;
    [ObservableProperty] private bool _enableAnimations = true;
    [ObservableProperty] private AccentColorPreset _selectedAccentPreset = AccentColorPreset.Coral;
    [ObservableProperty] private string _backdropStatusText = "Windows 11 Acrylic active";
    [ObservableProperty] private NamedOption<CoverCardSize>? _selectedCardSizeOption;
    [ObservableProperty] private NamedOption<LaunchMethod>? _selectedLaunchMethodOption;
    [ObservableProperty] private bool _minimizeOnGameLaunch;
    [ObservableProperty] private bool _hideToTrayOnGameLaunch = true;
    private bool _hideToTrayOnGameLaunchUserSet;

    // v1.4.0 Quick launch, Tray, Collections, Stats
    [ObservableProperty] private bool _enableQuickLaunchHotkey = true;
    [ObservableProperty] private int _quickLaunchHotkeyModifiers = GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt;
    [ObservableProperty] private int _quickLaunchHotkeyKey = 0x47; // 'G'
    [ObservableProperty] private string? _hotkeyErrorMessage;
    [ObservableProperty] private string _hotkeyStatusText = "Active (Ctrl + Alt + G)";
    [ObservableProperty] private bool _keepRunningInTray = true;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _showSmartCollections = true;

    // v1.5.0 Resume Notes & Ambient Mode
    [ObservableProperty] private bool _enableResumeNotePrompt = true;
    [ObservableProperty] private NamedOption<int>? _selectedMinNoteMinutesOption;
    [ObservableProperty] private bool _pinLatestNoteOnHero = true;
    [ObservableProperty] private bool _enableAmbientColor = true;
    [ObservableProperty] private int _ambientIntensityPercent = 55;
    [ObservableProperty] private bool _ambientInstantFallbackWhenReducedMotion;

    // v1.6.0 / v1.6.4 I have time, Play budget & Crash Doctor
    [ObservableProperty] private bool _enableFitMyTimeHomeChip = true;
    [ObservableProperty] private bool _useOnlineGameInfo = true;
    [ObservableProperty] private NamedOption<int>? _selectedDefaultSessionFallbackOption;
    [ObservableProperty] private string _gameInfoServiceStatusText = "Game info service: Partial (Steam only)";
    [ObservableProperty] private bool _isGameInfoServiceConnected;
    [ObservableProperty] private bool _isGameInfoServicePartial = true;
    [ObservableProperty] private string _gameInfoCoverageText = "0 from your play  ·  0 from game info  ·  0 rough guess";
    [ObservableProperty] private bool _isRefreshingGameInfo;

    [ObservableProperty] private bool _enablePlayBudget;
    [ObservableProperty] private int _playBudgetWeeklyHours = 15;
    [ObservableProperty] private NamedOption<int>? _selectedWeekStartDayOption;
    [ObservableProperty] private NamedOption<double>? _selectedDailyLimitOption;
    [ObservableProperty] private NamedOption<PlayBudgetNotificationStyle>? _selectedBudgetNotificationOption;
    [ObservableProperty] private bool _playBudgetKeepRemindingHourly;
    [ObservableProperty] private bool _playBudgetShowStopPointHint = true;
    [ObservableProperty] private string _playBudgetSnoozeStatusText = string.Empty;

    [ObservableProperty] private bool _enableCrashDoctor = true;
    [ObservableProperty] private bool _showGameSourceLabels;

    // v1.6.5 Import existing playtime & optional external tracking
    [ObservableProperty] private bool _importSteamEnabled = true;
    [ObservableProperty] private bool _steamImportFound;
    [ObservableProperty] private string _steamImportStatusText = "Checking…";
    [ObservableProperty] private string _steamImportMatchText = "0 games matched";
    [ObservableProperty] private string? _steamImportDetailText;
    [ObservableProperty] private SteamAccountOption? _selectedSteamAccount;
    public bool HasMultipleSteamAccounts => SteamAccounts.Count > 1;
    public bool HasSteamImportDetail => !string.IsNullOrWhiteSpace(SteamImportDetailText);

    [ObservableProperty] private bool _importGogGalaxyEnabled = true;
    [ObservableProperty] private bool _gogImportFound;
    [ObservableProperty] private string _gogImportStatusText = "Not found";
    [ObservableProperty] private string _gogImportMatchText = "0 games matched";
    [ObservableProperty] private string? _gogImportDetailText;
    public bool HasGogImportDetail => !string.IsNullOrWhiteSpace(GogImportDetailText);

    [ObservableProperty] private bool _importPlayniteEnabled;
    [ObservableProperty] private bool _playniteImportFound;
    [ObservableProperty] private string _playniteImportStatusText = "Not found";
    [ObservableProperty] private string _playniteImportMatchText = "0 games matched";
    [ObservableProperty] private string? _playniteImportDetailText;
    [ObservableProperty] private string? _playniteDataPath;
    public bool HasPlayniteImportDetail => !string.IsNullOrWhiteSpace(PlayniteImportDetailText);

    [ObservableProperty] private bool _importWindowsHistoryEnabled;
    [ObservableProperty] private bool _windowsHistoryImportFound;
    [ObservableProperty] private string _windowsHistoryImportStatusText = "Not found";
    [ObservableProperty] private string _windowsHistoryImportMatchText = "0 games matched";
    public string WindowsHistoryNoticeText => GameShelf.Core.Services.PlaytimeImport.WindowsUserAssistImporter.HonestyNotice;

    [ObservableProperty] private bool _isPlaytimeImportBusy;

    // v2.0.0 Save Vault, Controller/Couch Mode, Theme Audio & Discord Rich Presence
    public IReadOnlyList<NamedOption<int>> SaveVaultRetentionOptions { get; } =
    [
        new("Keep last 3 auto-snapshots", 3),
        new("Keep last 5 auto-snapshots", 5),
        new("Keep last 10 auto-snapshots", 10),
        new("Keep last 20 auto-snapshots", 20)
    ];

    [ObservableProperty] private bool _enableAutoSaveSnapshots = true;
    [ObservableProperty] private bool _saveVaultSnapshotPreLaunch;
    [ObservableProperty] private string _saveVaultCustomRootPath = string.Empty;
    [ObservableProperty] private NamedOption<int>? _selectedSaveVaultRetentionOption;

    [ObservableProperty] private bool _enableControllerNavigation = true;
    [ObservableProperty] private bool _enableCouchModeHotkey = true;
    [ObservableProperty] private int _couchModeHotkeyModifiers = GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt;
    [ObservableProperty] private int _couchModeHotkeyKey = 0x43; // 'C'

    [ObservableProperty] private bool _enableThemeAudio;
    [ObservableProperty] private int _themeAudioMaxVolumePercent = 20;
    [ObservableProperty] private bool _themeAudioMuted;

    [ObservableProperty] private bool _enableDiscordRichPresence;
    [ObservableProperty] private string _discordClientIdOverride = string.Empty;

    // v2.1.0 Companion Wiki, Welcome Back, Session Health Pulse & LAN Phone Companion
    public IReadOnlyList<NamedOption<int>> WelcomeBackDaysOptions { get; } =
    [
        new("7 days away", 7),
        new("14 days away (Default)", 14),
        new("30 days away", 30),
        new("60 days away", 60)
    ];

    [ObservableProperty] private bool _enableWelcomeBackCard = true;
    [ObservableProperty] private NamedOption<int>? _selectedWelcomeBackDaysOption;
    [ObservableProperty] private bool _enableCompanionPopoutHotkey = true;
    [ObservableProperty] private int _companionPopoutHotkeyModifiers = GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt;
    [ObservableProperty] private int _companionPopoutHotkeyKey = 0x57; // 'W'
    [ObservableProperty] private bool _enableSessionHealthPulse = true;

    [ObservableProperty] private bool _enablePhoneCompanion;
    [ObservableProperty] private string _phoneCompanionPortText = "47821";
    [ObservableProperty] private bool _keepPhoneCompanionActiveWhileGaming = true;
    [ObservableProperty] private bool _pausePhoneCompanionWhenIdleInTray = true;

    [ObservableProperty] private bool _isPhoneCompanionRunning;
    [ObservableProperty] private string _phoneCompanionStatusText = "Off (0 RAM, 0 open sockets)";
    [ObservableProperty] private string _phoneCompanionUrl = string.Empty;
    [ObservableProperty] private string _phoneCompanionPinDisplay = string.Empty;
    [ObservableProperty] private string _phoneCompanionConnectedText = "0 devices connected";
    [ObservableProperty] private string _phoneCompanionErrorText = string.Empty;
    [ObservableProperty] private BitmapSource? _phoneCompanionQrBitmap;
    private string? _lastPairingUrl;

    // v2.2.0 Smart Background App Sweeper ("Focus Sweep")
    [ObservableProperty] private bool _enableBackgroundAppSweep;
    [ObservableProperty] private NamedOption<BackgroundSweepMode>? _selectedBackgroundSweepModeOption;
    [ObservableProperty] private bool _protectHardwareAndGpuApps = true;
    [ObservableProperty] private string _newSweepExceptionText = string.Empty;
    [ObservableProperty] private bool _isSweepPreviewExpanded;
    [ObservableProperty] private bool _isSweepProtectedExpanded;
    [ObservableProperty] private bool _isRefreshingSweepPreview;
    [ObservableProperty] private string _sweepPreviewSummaryText = "Expand or click Refresh Running Apps to preview what Focus Sweep will close.";

    public bool HasSweepExceptions => BackgroundSweepExceptions.Count > 0;
    public bool HasSweepPreviewWillClose => SweepPreviewWillClose.Count > 0;
    public bool HasSweepPreviewProtected => SweepPreviewProtected.Count > 0;
    public string SweepPreviewToggleLabel => IsSweepPreviewExpanded ? "Hide Preview" : "Preview Sweep Right Now";
    public string SweepProtectedToggleLabel => IsSweepProtectedExpanded
        ? $"Hide Protected / Exceptions ({SweepPreviewProtected.Count})"
        : $"Show Protected / Exceptions ({SweepPreviewProtected.Count})";
    public string SweepModeHelpText => SelectedBackgroundSweepModeOption?.Value == BackgroundSweepMode.IncludeTrayBackgroundApps
        ? "Sends a polite close first, then closes hidden tray/background user apps. Never force-kills any app with an open visible window."
        : "Sends a polite close request (WM_CLOSE) only. Any app prompting to save unsaved work or staying in the tray is left untouched.";

    public string CompanionPopoutHotkeyLabel => GlobalHotkeyService.FormatHotkey(CompanionPopoutHotkeyModifiers, CompanionPopoutHotkeyKey);
    public bool HasPhoneCompanionError => !string.IsNullOrWhiteSpace(PhoneCompanionErrorText);
    public bool ShowPhoneCompanionPairingCard => EnablePhoneCompanion && IsPhoneCompanionRunning;

    public event EventHandler? PhoneCompanionSettingsChanged;
    public event EventHandler? RegeneratePhonePinRequested;
    public event EventHandler? DisconnectAllPhoneDevicesRequested;
    public event EventHandler? WelcomeBackSettingsChanged;

    public string SaveVaultEffectiveRootDisplay => !string.IsNullOrWhiteSpace(SaveVaultCustomRootPath)
        ? SaveVaultCustomRootPath
        : _paths.SaveVaultDirectory;
    public bool HasCustomSaveVaultRoot => !string.IsNullOrWhiteSpace(SaveVaultCustomRootPath);
    public string ThemeAudioVolumeLabel => $"{Math.Clamp(ThemeAudioMaxVolumePercent, 5, 100)}%";
    public string CouchModeHotkeyLabel => GlobalHotkeyService.FormatHotkey(CouchModeHotkeyModifiers, CouchModeHotkeyKey);
    [ObservableProperty] private string _playtimeImportUpdatedText = string.Empty;
    public bool HasPlaytimeImportUpdatedText => !string.IsNullOrWhiteSpace(PlaytimeImportUpdatedText);

    [ObservableProperty] private bool _trackExternalGameLaunches;
    [ObservableProperty] private bool _promptResumeNoteForExternalSessions;
    [ObservableProperty] private string _steamWebApiKey = string.Empty;
    [ObservableProperty] private string _steamWebApiSteamId = string.Empty;
    [ObservableProperty] private string _steamWebApiStatusText = string.Empty;
    public bool HasSteamWebApiStatus => !string.IsNullOrWhiteSpace(SteamWebApiStatusText);

    public string PlayBudgetWeeklyHoursLabel => $"{PlayBudgetWeeklyHours}h / week";
    public bool HasPlayBudgetSnoozeStatus => !string.IsNullOrWhiteSpace(PlayBudgetSnoozeStatusText);

    public string AmbientIntensityLabel => $"{AmbientIntensityPercent}%";
    public string AmbientStatusNote
    {
        get
        {
            if (!EnableAmbientColor)
            {
                return "Off — window uses your default theme tint.";
            }

            bool animOn = AnimationHelper.ShouldAnimate;
            bool transOn = WindowThemeHelper.IsWindowsTransparencyEnabled() &&
                           SelectedBackdropOption?.Value != WindowBackdropMode.SolidFallback;

            if (!animOn || !transOn)
            {
                return AmbientInstantFallbackWhenReducedMotion
                    ? "Reduced-motion / opaque mode active: switching colors instantly at lower intensity"
                    : "Paused automatically while Animations or Windows transparency effects are off";
            }

            return "Active — gently tints the window from hovered or selected game covers";
        }
    }

    public string TransparencyLabel => $"{TransparencyPercent}%";
    public bool IsTransparencySliderEnabled =>
        SelectedBackdropOption?.Value != WindowBackdropMode.SolidFallback &&
        WindowThemeHelper.IsWindowsTransparencyEnabled();

    [ObservableProperty] private string _databasePath = string.Empty;
    [ObservableProperty] private string _discoveryLogPath = string.Empty;
    [ObservableProperty] private string _watcherStatusText = "Inactive";
    [ObservableProperty] private string _cacheSizeText = "0 B";
    [ObservableProperty] private string _artworkSummaryText = "0 real covers · 0 generated covers";
    [ObservableProperty] private string? _maintenanceMessage;
    [ObservableProperty] private bool _isClearingCache;

    public string AppVersion { get; }
    public string RuntimeInfo { get; }

    public event EventHandler? RescanRequested;
    public event EventHandler? FetchMissingArtworkRequested;
    public event EventHandler? RefreshAllArtworkRequested;
    public event EventHandler? RegenerateCoversRequested;
    public event EventHandler? CacheCleared;
    public event EventHandler? OpenDiscoveryReportRequested;
    public event EventHandler? HotkeySettingsChanged;
    public event EventHandler? ExportStatsCsvRequested;
    public event EventHandler? ExportJournalMarkdownRequested;
    public event EventHandler? ResetPlaytimeHistoryRequested;
    public event EventHandler? RefreshGameInfoRequested;
    public event EventHandler? PreviewPlaytimeImportRequested;
    public event EventHandler? ImportPlaytimeNowRequested;
    public event EventHandler? RefreshPlaytimeSourcesRequested;

    public SettingsViewModel(
        ISettingsService settingsService,
        IArtworkService artworkService,
        ImageCacheService imageCache,
        IDialogService dialogService,
        IDiscoveryLogger discoveryLogger,
        AppPaths paths,
        IGameMetaService? gameMetaService = null,
        IBackgroundAppSweeperService? backgroundAppSweeper = null)
    {
        _settingsService = settingsService;
        _artworkService = artworkService;
        _imageCache = imageCache;
        _dialogService = dialogService;
        _discoveryLogger = discoveryLogger;
        _paths = paths;
        _gameMetaService = gameMetaService;
        _backgroundAppSweeper = backgroundAppSweeper ?? new BackgroundAppSweeperService();

        foreach (var label in BackgroundAppSweeperService.CommonQuickExceptions)
        {
            QuickSweepExceptionChips.Add(new QuickSweepExceptionChipViewModel(label));
        }

        DatabasePath = _paths.DatabasePath;
        DiscoveryLogPath = _discoveryLogger.LogFilePath;

        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString(3)
            ?? "1.6.5";
        int plusIdx = infoVer.IndexOf('+');
        AppVersion = plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        RuntimeInfo = $".NET {Environment.Version} ({(Environment.Is64BitProcess ? "x64" : "x86")})";

        _artworkService.ArtworkServiceStatusChanged += OnArtworkServiceStatusChanged;
        RefreshArtworkServiceStatus();

        if (_gameMetaService is not null)
        {
            _gameMetaService.ServiceStatusChanged += OnGameInfoServiceStatusChanged;
            ApplyGameInfoServiceStatus(_gameMetaService.ServiceStatus);
        }
    }

    private void OnGameInfoServiceStatusChanged(object? sender, GameInfoServiceStatus status)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyGameInfoServiceStatus(status);
        }
        else
        {
            dispatcher.BeginInvoke(() => ApplyGameInfoServiceStatus(status));
        }
    }

    public void RefreshGameInfoServiceStatus()
    {
        if (_gameMetaService is not null)
        {
            ApplyGameInfoServiceStatus(_gameMetaService.ServiceStatus);
        }
        else
        {
            ApplyGameInfoServiceStatus(UseOnlineGameInfo ? GameInfoServiceStatus.PartialSteamOnly : GameInfoServiceStatus.Offline);
        }
    }

    public void ApplyGameInfoServiceStatus(GameInfoServiceStatus status)
    {
        IsGameInfoServiceConnected = status == GameInfoServiceStatus.Connected;
        IsGameInfoServicePartial = status == GameInfoServiceStatus.PartialSteamOnly;
        GameInfoServiceStatusText = status switch
        {
            GameInfoServiceStatus.Connected => "Game info service: Connected",
            GameInfoServiceStatus.PartialSteamOnly => "Game info service: Partial (Steam only)",
            _ => "Game info service: Offline"
        };
    }

    public void UpdateGameInfoCoverage(FitMyTimeSourceCoverage coverage)
    {
        GameInfoCoverageText = coverage.SummaryText;
    }

    [RelayCommand]
    private void RefreshGameInfo()
    {
        RefreshGameInfoRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnArtworkServiceStatusChanged(object? sender, ArtworkServiceStatus status)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyArtworkServiceStatus(status);
        }
        else
        {
            dispatcher.BeginInvoke(() => ApplyArtworkServiceStatus(status));
        }
    }

    public void RefreshArtworkServiceStatus()
    {
        ApplyArtworkServiceStatus(_artworkService.ArtworkServiceStatus);
    }

    private void ApplyArtworkServiceStatus(ArtworkServiceStatus status)
    {
        bool connected = status == ArtworkServiceStatus.Connected;
        IsArtworkServiceConnected = connected;
        ArtworkServiceStatusText = connected
            ? "Artwork service: Connected"
            : "Artwork service: Unavailable (using offline covers)";
    }

    public void Dispose()
    {
        _artworkService.ArtworkServiceStatusChanged -= OnArtworkServiceStatusChanged;
        if (_gameMetaService is not null)
        {
            _gameMetaService.ServiceStatusChanged -= OnGameInfoServiceStatusChanged;
        }
    }

    public void LoadFromCurrent()
    {
        _suppressAutoSave = true;
        try
        {
            var s = _settingsService.Current;

            ScanDirectories.Clear();
            foreach (var dir in s.ScanDirectories) ScanDirectories.Add(dir);

            ExcludedDirectories.Clear();
            foreach (var dir in s.ExcludedDirectories) ExcludedDirectories.Add(dir);

            StrictTimeLimit=s.StrictTimeLimit;
            CheckForUpdates = s.CheckForUpdates;
            SweepAllowList=s.SweepAllowList;
            EnableAutomaticScanning = s.EnableAutomaticScanning;
            EnableSteamScan = s.EnableSteamScan;
            EnableEpicScan = s.EnableEpicScan;
            EnableGogScan = s.EnableGogScan;
            EnableEaScan = s.EnableEaScan;
            EnableUbisoftScan = s.EnableUbisoftScan;
            EnableXboxScan = s.EnableXboxScan;
            EnableBattleNetRockstarScan = s.EnableBattleNetRockstarScan;
            EnableUninstallRegistryScan = s.EnableUninstallRegistryScan;
            EnableGenericFolderScan = s.EnableGenericFolderScan;

            PreferLocalSteamArtwork = s.PreferLocalSteamArtwork;
            AutoFetchArtwork = s.AutoFetchArtwork;
            RefreshArtworkServiceStatus();

            SelectedBackdropOption = BackdropOptions.FirstOrDefault(o => o.Value == s.BackdropMode) ?? BackdropOptions[0];
            TransparencyPercent = Math.Clamp(s.TransparencyPercent, 0, 100);
            EnableAnimations = s.EnableAnimations;
            SelectedAccentPreset = s.AccentPreset;
            BackdropStatusText = WindowThemeHelper.ActiveBackdropStatusText;
            OnPropertyChanged(nameof(TransparencyLabel));
            OnPropertyChanged(nameof(IsTransparencySliderEnabled));

            SelectedCardSizeOption = CardSizeOptions.FirstOrDefault(o => o.Value == s.CardSize) ?? CardSizeOptions[1];
            SelectedLaunchMethodOption = LaunchMethodOptions.FirstOrDefault(o => o.Value == s.DefaultPlatformLaunchMethod)
                ?? LaunchMethodOptions[0];
            MinimizeOnGameLaunch = s.MinimizeOnGameLaunch;
            HideToTrayOnGameLaunch = s.HideToTrayOnGameLaunch;
            _hideToTrayOnGameLaunchUserSet = s.HideToTrayOnGameLaunchUserSet;

            EnableQuickLaunchHotkey = s.EnableQuickLaunchHotkey;
            QuickLaunchHotkeyModifiers = s.QuickLaunchHotkeyModifiers;
            QuickLaunchHotkeyKey = s.QuickLaunchHotkeyKey;
            KeepRunningInTray = s.KeepRunningInTray;
            StartWithWindows = s.StartWithWindows || StartupRegistryHelper.IsStartWithWindowsEnabled();
            ShowSmartCollections = s.ShowSmartCollections;

            EnableResumeNotePrompt = s.EnableResumeNotePrompt;
            SelectedMinNoteMinutesOption = MinResumeNoteMinutesOptions.FirstOrDefault(o => o.Value == s.ResumeNoteMinSessionMinutes)
                ?? MinResumeNoteMinutesOptions[2];
            PinLatestNoteOnHero = s.PinLatestNoteOnHero;
            EnableAmbientColor = s.EnableAmbientColor;
            AmbientIntensityPercent = Math.Clamp(s.AmbientIntensityPercent, 0, 100);
            AmbientInstantFallbackWhenReducedMotion = s.AmbientInstantFallbackWhenReducedMotion;
            OnPropertyChanged(nameof(AmbientIntensityLabel));
            OnPropertyChanged(nameof(AmbientStatusNote));

            // v1.6.0 / v1.6.4
            EnableFitMyTimeHomeChip = s.EnableFitMyTimeHomeChip;
            UseOnlineGameInfo = s.UseOnlineGameInfo;
            SelectedDefaultSessionFallbackOption = DefaultSessionFallbackOptions.FirstOrDefault(o => o.Value == s.FitMyTimeDefaultSessionMinutes)
                ?? DefaultSessionFallbackOptions[2];
            RefreshGameInfoServiceStatus();

            EnablePlayBudget = s.EnablePlayBudget;
            PlayBudgetWeeklyHours = Math.Clamp((int)Math.Round(s.PlayBudgetWeeklyHours), 1, 80);
            SelectedWeekStartDayOption = WeekStartDayOptions.FirstOrDefault(o => o.Value == s.PlayBudgetWeekStartDay)
                ?? WeekStartDayOptions[0];
            double dailyVal = s.PlayBudgetDailyLimitHours ?? 0.0;
            SelectedDailyLimitOption = DailyLimitOptions.FirstOrDefault(o => Math.Abs(o.Value - dailyVal) < 0.05)
                ?? DailyLimitOptions[0];
            SelectedBudgetNotificationOption = BudgetNotificationOptions.FirstOrDefault(o => o.Value == s.PlayBudgetNotificationStyle)
                ?? BudgetNotificationOptions[0];
            PlayBudgetKeepRemindingHourly = s.PlayBudgetKeepRemindingHourly;
            PlayBudgetShowStopPointHint = s.PlayBudgetShowStopPointHint;
            EnableCrashDoctor = s.EnableCrashDoctor;
            ShowGameSourceLabels = s.ShowGameSourceLabels;

            // v1.6.5
            ImportSteamEnabled = s.ImportSteamEnabled;
            ImportGogGalaxyEnabled = s.ImportGogGalaxyEnabled;
            ImportPlayniteEnabled = s.ImportPlayniteEnabled;
            PlayniteDataPath = s.PlayniteDataPath;
            ImportWindowsHistoryEnabled = s.ImportWindowsHistoryEnabled;
            TrackExternalGameLaunches = s.TrackExternalGameLaunches;
            PromptResumeNoteForExternalSessions = s.PromptResumeNoteForExternalSessions;
            SteamWebApiKey = s.SteamWebApiKey ?? string.Empty;
            SteamWebApiSteamId = s.SteamWebApiSteamId ?? string.Empty;
            SteamWebApiStatusText = !string.IsNullOrWhiteSpace(SteamWebApiKey) && !string.IsNullOrWhiteSpace(SteamWebApiSteamId)
                ? "Fallback configured"
                : string.Empty;
            OnPropertyChanged(nameof(HasSteamWebApiStatus));

            // v2.0.0
            EnableAutoSaveSnapshots = s.EnableAutoSaveSnapshots;
            SaveVaultSnapshotPreLaunch = s.SaveVaultSnapshotPreLaunch;
            SaveVaultCustomRootPath = s.SaveVaultCustomRootPath ?? string.Empty;
            SelectedSaveVaultRetentionOption = SaveVaultRetentionOptions.FirstOrDefault(o => o.Value == s.SaveVaultMaxAutoSnapshotsPerGame)
                ?? SaveVaultRetentionOptions[1];
            EnableControllerNavigation = s.EnableControllerNavigation;
            EnableCouchModeHotkey = s.EnableCouchModeHotkey;
            CouchModeHotkeyModifiers = s.CouchModeHotkeyModifiers;
            CouchModeHotkeyKey = s.CouchModeHotkeyKey;
            EnableThemeAudio = s.EnableThemeAudio;
            ThemeAudioMaxVolumePercent = Math.Clamp(s.ThemeAudioMaxVolumePercent, 5, 100);
            ThemeAudioMuted = s.ThemeAudioMuted;
            EnableDiscordRichPresence = s.EnableDiscordRichPresence;
            DiscordClientIdOverride = s.DiscordClientIdOverride ?? string.Empty;

            // v2.1.0
            EnableWelcomeBackCard = s.EnableWelcomeBackCard;
            SelectedWelcomeBackDaysOption = WelcomeBackDaysOptions.FirstOrDefault(o => o.Value == s.WelcomeBackDaysThreshold)
                ?? WelcomeBackDaysOptions[1];
            EnableCompanionPopoutHotkey = s.EnableCompanionPopoutHotkey;
            CompanionPopoutHotkeyModifiers = s.CompanionPopoutHotkeyModifiers;
            CompanionPopoutHotkeyKey = s.CompanionPopoutHotkeyKey;
            EnableSessionHealthPulse = s.EnableSessionHealthPulse;
            EnablePhoneCompanion = s.EnablePhoneCompanion;
            PhoneCompanionPortText = s.PhoneCompanionPort.ToString();
            KeepPhoneCompanionActiveWhileGaming = s.KeepPhoneCompanionActiveWhileGaming;
            PausePhoneCompanionWhenIdleInTray = s.PausePhoneCompanionWhenIdleInTray;

            // v2.2.0 Focus Sweep
            EnableBackgroundAppSweep = s.EnableBackgroundAppSweep;
            SelectedBackgroundSweepModeOption = BackgroundSweepModeOptions.FirstOrDefault(o => o.Value == s.BackgroundSweepMode)
                ?? BackgroundSweepModeOptions[0];
            ProtectHardwareAndGpuApps = s.ProtectHardwareAndGpuApps;
            BackgroundSweepExceptions.Clear();
            foreach (var ex in s.BackgroundSweepExceptions ?? AppSettings.CreateDefaultBackgroundSweepExceptions())
            {
                if (!string.IsNullOrWhiteSpace(ex) &&
                    !BackgroundSweepExceptions.Any(e => string.Equals(e, ex.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    BackgroundSweepExceptions.Add(ex.Trim());
                }
            }
            SyncQuickSweepExceptionChips();
            OnPropertyChanged(nameof(HasSweepExceptions));
            OnPropertyChanged(nameof(SweepModeHelpText));

            OnPropertyChanged(nameof(CompanionPopoutHotkeyLabel));
            OnPropertyChanged(nameof(ShowPhoneCompanionPairingCard));
            OnPropertyChanged(nameof(SaveVaultEffectiveRootDisplay));
            OnPropertyChanged(nameof(HasCustomSaveVaultRoot));
            OnPropertyChanged(nameof(ThemeAudioVolumeLabel));
            OnPropertyChanged(nameof(CouchModeHotkeyLabel));

            RefreshPlayBudgetStatusText();
            OnPropertyChanged(nameof(PlayBudgetWeeklyHoursLabel));

            HotkeyStatusText = EnableQuickLaunchHotkey
                ? $"Active ({GlobalHotkeyService.FormatHotkey(QuickLaunchHotkeyModifiers, QuickLaunchHotkeyKey)})"
                : "Disabled";

            RefreshCacheSize();
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    public void RefreshBackdropStatus()
    {
        BackdropStatusText = WindowThemeHelper.ActiveBackdropStatusText;
        OnPropertyChanged(nameof(IsTransparencySliderEnabled));
        OnPropertyChanged(nameof(AmbientStatusNote));
    }

    public void UpdateHotkeyStatus(bool enabled, bool isRegistered, string displayText, string? errorMessage)
    {
        HotkeyErrorMessage = errorMessage;
        if (!enabled)
        {
            HotkeyStatusText = "Global hotkey disabled";
        }
        else if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            HotkeyStatusText = $"Unavailable ({displayText})";
        }
        else if (isRegistered)
        {
            HotkeyStatusText = $"Active ({displayText})";
        }
        else
        {
            HotkeyStatusText = $"Ready ({displayText})";
        }
    }

    public void UpdateSourceSummary(IEnumerable<GameCardViewModel> allGames, int watchedFolderCount, bool isWatching)
    {
        var counts = allGames
            .GroupBy(static g => g.PlatformLabel, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var orderedSources = new[]
        {
            "Steam", "Epic", "GOG", "EA", "Ubisoft", "Xbox",
            "Battle.net", "Rockstar", "Uninstall Registry", "Folder scan", "Manual"
        };

        DetectedSources.Clear();
        foreach (var source in orderedSources)
        {
            counts.TryGetValue(source, out int count);
            var status = count > 0
                ? $"{count} {(count == 1 ? "game" : "games")}"
                : "No games detected";
            DetectedSources.Add(new DetectedSourceSummary(source, count, status));
        }

        WatcherStatusText = isWatching
            ? $"Live monitoring active on {watchedFolderCount} targeted location(s)"
            : (EnableAutomaticScanning ? "Ready (no watchable library roots found yet)" : "Disabled");

        UpdateArtworkSummary(allGames);
    }

    public void UpdateArtworkSummary(IEnumerable<GameCardViewModel> allGames)
    {
        int realCount = 0;
        int generatedCount = 0;
        int customCount = 0;

        foreach (var g in allGames)
        {
            if (g.IsCustomCover && g.HasCover) customCount++;
            else if (g.HasRealCover) realCount++;
            else if (g.HasGeneratedCover) generatedCount++;
        }

        string realLabel = $"{realCount} {(realCount == 1 ? "real cover" : "real covers")}";
        string genLabel = $"{generatedCount} {(generatedCount == 1 ? "generated cover" : "generated covers")}";
        ArtworkSummaryText = customCount > 0
            ? $"{realLabel}  ·  {genLabel}  ·  {customCount} {(customCount == 1 ? "custom cover" : "custom covers")}"
            : $"{realLabel}  ·  {genLabel}";
    }

    public void RefreshCacheSize()
    {
        long bytes = _paths.CalculateCacheSizeBytes();
        CacheSizeText = GameFormatting.FormatBytes(bytes);
    }

    partial void OnEnableAutomaticScanningChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableSteamScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableEpicScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableGogScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableEaScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableUbisoftScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableXboxScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableBattleNetRockstarScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableUninstallRegistryScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableGenericFolderScanChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnPreferLocalSteamArtworkChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnAutoFetchArtworkChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnMinimizeOnGameLaunchChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnHideToTrayOnGameLaunchChanged(bool value)
    {
        if (!_suppressAutoSave)
        {
            _hideToTrayOnGameLaunchUserSet = true;
        }
        _ = SaveSettingsAsync();
    }
    partial void OnSelectedLaunchMethodOptionChanged(NamedOption<LaunchMethod>? value) => _ = SaveSettingsAsync();
    partial void OnSelectedCardSizeOptionChanged(NamedOption<CoverCardSize>? value) => _ = SaveSettingsAsync();

    // v1.6.0 / v1.6.4 auto-save hooks
    partial void OnEnableFitMyTimeHomeChipChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnUseOnlineGameInfoChanged(bool value)
    {
        if (_gameMetaService is GameMetaService gms)
        {
            gms.UpdateOnlinePreference(value);
        }
        RefreshGameInfoServiceStatus();
        _ = SaveSettingsAsync();
    }
    partial void OnSelectedDefaultSessionFallbackOptionChanged(NamedOption<int>? value) => _ = SaveSettingsAsync();
    partial void OnEnablePlayBudgetChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnPlayBudgetWeeklyHoursChanged(int value)
    {
        OnPropertyChanged(nameof(PlayBudgetWeeklyHoursLabel));
        _ = SaveSettingsAsync();
    }
    partial void OnSelectedWeekStartDayOptionChanged(NamedOption<int>? value) => _ = SaveSettingsAsync();
    partial void OnSelectedDailyLimitOptionChanged(NamedOption<double>? value) => _ = SaveSettingsAsync();
    partial void OnSelectedBudgetNotificationOptionChanged(NamedOption<PlayBudgetNotificationStyle>? value) => _ = SaveSettingsAsync();
    partial void OnPlayBudgetKeepRemindingHourlyChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnPlayBudgetShowStopPointHintChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableCrashDoctorChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnShowGameSourceLabelsChanged(bool value) => _ = SaveSettingsAsync();

    // v1.6.5 auto-save hooks & playtime import helpers
    partial void OnImportSteamEnabledChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnImportGogGalaxyEnabledChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnImportPlayniteEnabledChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnImportWindowsHistoryEnabledChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnTrackExternalGameLaunchesChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnPromptResumeNoteForExternalSessionsChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnSteamImportDetailTextChanged(string? value) => OnPropertyChanged(nameof(HasSteamImportDetail));
    partial void OnGogImportDetailTextChanged(string? value) => OnPropertyChanged(nameof(HasGogImportDetail));
    partial void OnPlayniteImportDetailTextChanged(string? value) => OnPropertyChanged(nameof(HasPlayniteImportDetail));
    partial void OnPlaytimeImportUpdatedTextChanged(string value) => OnPropertyChanged(nameof(HasPlaytimeImportUpdatedText));
    partial void OnSteamWebApiStatusTextChanged(string value) => OnPropertyChanged(nameof(HasSteamWebApiStatus));

    partial void OnSelectedSteamAccountChanged(SteamAccountOption? value)
    {
        if (_suppressAutoSave || value is null) return;
        _ = SaveSettingsAsync();
        RefreshPlaytimeSourcesRequested?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyPlaytimeSourceProbes(IReadOnlyList<PlaytimeSourceProbeResult> probes)
    {
        _suppressAutoSave = true;
        try
        {
            foreach (var p in probes)
            {
                string matchText = FormatMatchedCount(p.MatchedGameCount, p.TotalFoundSeconds, p.IsEstimate);
                switch (p.SourceKind)
                {
                    case PlaytimeImportSourceKind.Steam:
                        SteamImportFound = p.IsFound;
                        SteamImportStatusText = p.StatusText;
                        SteamImportMatchText = matchText;
                        SteamImportDetailText = p.ErrorMessage ?? p.DetailMessage;

                        SteamAccounts.Clear();
                        foreach (var acc in p.SteamAccounts) SteamAccounts.Add(acc);
                        SelectedSteamAccount = SteamAccounts.FirstOrDefault(a =>
                            string.Equals(a.AccountId3, p.SelectedSteamAccountId, StringComparison.OrdinalIgnoreCase))
                            ?? SteamAccounts.FirstOrDefault();
                        OnPropertyChanged(nameof(HasMultipleSteamAccounts));
                        break;

                    case PlaytimeImportSourceKind.GogGalaxy:
                        GogImportFound = p.IsFound;
                        GogImportStatusText = p.StatusText;
                        GogImportMatchText = matchText;
                        GogImportDetailText = p.ErrorMessage ?? (p.IsFound ? p.DetailMessage : null);
                        break;

                    case PlaytimeImportSourceKind.Playnite:
                        PlayniteImportFound = p.IsFound;
                        PlayniteImportStatusText = p.StatusText;
                        PlayniteImportMatchText = matchText;
                        PlayniteImportDetailText = p.ErrorMessage ?? (p.IsFound ? p.DetailMessage : null);
                        break;

                    case PlaytimeImportSourceKind.WindowsHistory:
                        WindowsHistoryImportFound = p.IsFound;
                        WindowsHistoryImportStatusText = p.StatusText;
                        WindowsHistoryImportMatchText = matchText;
                        break;
                }
            }
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    public void MarkPlaytimeImportUpdated(string statusText)
    {
        PlaytimeImportUpdatedText = statusText;
    }

    private static string FormatMatchedCount(int count, long totalSeconds, bool isEstimate)
    {
        if (count <= 0) return "0 games matched";
        string gamesWord = count == 1 ? "1 game matched" : $"{count} games matched";
        if (totalSeconds > 0)
        {
            string dur = PlaytimeStatsService.FormatCompactDuration(totalSeconds);
            return isEstimate ? $"{gamesWord} · ~{dur} (Estimate)" : $"{gamesWord} · {dur}";
        }
        return gamesWord;
    }

    [RelayCommand]
    private void PreviewPlaytimeImport()
    {
        PreviewPlaytimeImportRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ImportPlaytimeNow()
    {
        ImportPlaytimeNowRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RefreshPlaytimeSources()
    {
        RefreshPlaytimeSourcesRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task BrowsePlayniteFolderAsync()
    {
        var folder = _dialogService.PickFolder("Select Playnite Data Folder (contains library\\games.db)");
        if (string.IsNullOrWhiteSpace(folder)) return;
        PlayniteDataPath = folder;
        ImportPlayniteEnabled = true;
        await SaveSettingsAsync();
        RefreshPlaytimeSourcesRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task ConfigureSteamWebApiAsync()
    {
        var result = _dialogService.ShowSteamWebApiDialog(SteamWebApiKey, SteamWebApiSteamId);
        if (result is null) return;

        SteamWebApiKey = result.ApiKey ?? string.Empty;
        SteamWebApiSteamId = result.SteamId ?? string.Empty;
        await SaveSettingsAsync();
        SteamWebApiStatusText = !string.IsNullOrWhiteSpace(SteamWebApiKey) && !string.IsNullOrWhiteSpace(SteamWebApiSteamId)
            ? "Fallback configured"
            : "Not configured";
        RefreshPlaytimeSourcesRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task ClearSteamWebApiAsync()
    {
        SteamWebApiKey = string.Empty;
        SteamWebApiSteamId = string.Empty;
        await SaveSettingsAsync();
        SteamWebApiStatusText = "Cleared";
    }

    public void RefreshPlayBudgetStatusText()
    {
        var s = _settingsService.Current;
        var parts = new List<string>();
        if (s.PlayBudgetSnoozedUntilUtc.HasValue && s.PlayBudgetSnoozedUntilUtc.Value > DateTime.UtcNow)
        {
            parts.Add($"Snoozed until {s.PlayBudgetSnoozedUntilUtc.Value.ToLocalTime():h:mm tt}");
        }
        var (_, _, weekKey) = GameShelf.Core.Services.PlayBudgetService.GetWeekBoundsLocal(
            DateTime.Now,
            GameShelf.Core.Services.PlayBudgetService.ResolveWeekStartDay(s.PlayBudgetWeekStartDay));
        if (string.Equals(s.PlayBudgetDisabledForWeekKey, weekKey, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("Paused for this week");
        }
        PlayBudgetSnoozeStatusText = string.Join("  ·  ", parts);
        OnPropertyChanged(nameof(HasPlayBudgetSnoozeStatus));
    }

    [RelayCommand]
    private async Task ResumePlayBudgetRemindersAsync()
    {
        _settingsService.Current.PlayBudgetSnoozedUntilUtc = null;
        _settingsService.Current.PlayBudgetDisabledForWeekKey = null;
        await _settingsService.SaveAsync(_settingsService.Current);
        RefreshPlayBudgetStatusText();
    }

    partial void OnEnableQuickLaunchHotkeyChanged(bool value)
    {
        if (!_suppressAutoSave)
        {
            _ = SaveSettingsAsync();
            HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnQuickLaunchHotkeyModifiersChanged(int value)
    {
        if (!_suppressAutoSave)
        {
            _ = SaveSettingsAsync();
            HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnQuickLaunchHotkeyKeyChanged(int value)
    {
        if (!_suppressAutoSave)
        {
            _ = SaveSettingsAsync();
            HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnKeepRunningInTrayChanged(bool value) => _ = SaveSettingsAsync();

    // v2.0.0 auto-save hooks & Save Vault folder picker
    partial void OnEnableAutoSaveSnapshotsChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnSaveVaultSnapshotPreLaunchChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnSelectedSaveVaultRetentionOptionChanged(NamedOption<int>? value) => _ = SaveSettingsAsync();
    partial void OnSaveVaultCustomRootPathChanged(string value)
    {
        OnPropertyChanged(nameof(SaveVaultEffectiveRootDisplay));
        OnPropertyChanged(nameof(HasCustomSaveVaultRoot));
        _ = SaveSettingsAsync();
    }
    partial void OnEnableControllerNavigationChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableCouchModeHotkeyChanged(bool value)
    {
        _ = SaveSettingsAsync();
        if (!_suppressAutoSave) HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
    }
    partial void OnEnableThemeAudioChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnThemeAudioMaxVolumePercentChanged(int value)
    {
        OnPropertyChanged(nameof(ThemeAudioVolumeLabel));
        _ = SaveSettingsAsync();
    }
    partial void OnThemeAudioMutedChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableDiscordRichPresenceChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnDiscordClientIdOverrideChanged(string value) => _ = SaveSettingsAsync();

    // v2.1.0 auto-save & Phone Companion QR hooks
    partial void OnEnableWelcomeBackCardChanged(bool value)
    {
        _ = SaveSettingsAsync();
        if (!_suppressAutoSave) WelcomeBackSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedWelcomeBackDaysOptionChanged(NamedOption<int>? value)
    {
        _ = SaveSettingsAsync();
        if (!_suppressAutoSave) WelcomeBackSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnEnableCompanionPopoutHotkeyChanged(bool value)
    {
        _ = SaveSettingsAsync();
        if (!_suppressAutoSave) HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnEnableSessionHealthPulseChanged(bool value) => _ = SaveSettingsAsync();

    partial void OnEnablePhoneCompanionChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPhoneCompanionPairingCard));
        if (!value) ReleaseQrBitmap();
        if (!_suppressAutoSave)
        {
            _ = SaveAndNotifyPhoneCompanionAsync();
        }
    }

    partial void OnKeepPhoneCompanionActiveWhileGamingChanged(bool value)
    {
        if (!_suppressAutoSave) _ = SaveAndNotifyPhoneCompanionAsync();
    }

    partial void OnPausePhoneCompanionWhenIdleInTrayChanged(bool value)
    {
        if (!_suppressAutoSave) _ = SaveAndNotifyPhoneCompanionAsync();
    }

    [RelayCommand]
    private async Task ApplyPhoneCompanionPortAsync()
    {
        if (!int.TryParse((PhoneCompanionPortText ?? string.Empty).Trim(), out int port) || port < 1024 || port > 65535)
        {
            PhoneCompanionErrorText = "Choose a TCP port between 1024 and 65535 (default 47821).";
            OnPropertyChanged(nameof(HasPhoneCompanionError));
            return;
        }
        PhoneCompanionErrorText = string.Empty;
        OnPropertyChanged(nameof(HasPhoneCompanionError));
        await SaveAndNotifyPhoneCompanionAsync();
    }

    private async Task SaveAndNotifyPhoneCompanionAsync()
    {
        await SaveSettingsAsync();
        PhoneCompanionSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RegeneratePhonePin() => RegeneratePhonePinRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void DisconnectAllPhoneDevices() => DisconnectAllPhoneDevicesRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void CopyPhoneCompanionUrl()
    {
        if (string.IsNullOrWhiteSpace(PhoneCompanionUrl)) return;
        try
        {
            System.Windows.Clipboard.SetText(PhoneCompanionUrl);
            MaintenanceMessage = $"Copied {PhoneCompanionUrl} to clipboard";
        }
        catch { }
    }

    public void UpdatePhoneCompanionStatus(PhoneCompanionStatus status, bool allowRenderQr)
    {
        IsPhoneCompanionRunning = status.IsRunning;
        PhoneCompanionUrl = status.LocalUrl ?? string.Empty;
        PhoneCompanionPinDisplay = status.PairingPin.Length == 6
            ? $"{status.PairingPin[..3]} {status.PairingPin[3..]}"
            : status.PairingPin;
        PhoneCompanionConnectedText = status.ConnectedDeviceCount == 1
            ? "1 phone connected"
            : $"{status.ConnectedDeviceCount} phones connected";
        PhoneCompanionErrorText = status.LastError ?? string.Empty;
        _lastPairingUrl = status.PairingUrl;

        if (!EnablePhoneCompanion)
        {
            PhoneCompanionStatusText = "Off (0 RAM, 0 open sockets)";
        }
        else if (status.IsRunning)
        {
            PhoneCompanionStatusText = $"Active on LAN · {status.LocalUrl}";
        }
        else if (status.IsPausedInTray)
        {
            PhoneCompanionStatusText = "Paused in tray (0 open sockets while idle)";
        }
        else if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            PhoneCompanionStatusText = "Could not start listener";
        }
        else
        {
            PhoneCompanionStatusText = "Starting…";
        }

        if (allowRenderQr && status.IsRunning && !string.IsNullOrWhiteSpace(status.PairingUrl))
        {
            PhoneCompanionQrBitmap = QrCodeBitmapHelper.RenderQrBitmap(status.PairingUrl, pixelsPerModule: 6, quietZoneModules: 3);
        }
        else if (!allowRenderQr || !status.IsRunning)
        {
            PhoneCompanionQrBitmap = null;
        }

        OnPropertyChanged(nameof(HasPhoneCompanionError));
        OnPropertyChanged(nameof(ShowPhoneCompanionPairingCard));
    }

    public void EnsureQrBitmapIfVisible(bool isSettingsVisible)
    {
        if (!isSettingsVisible || !EnablePhoneCompanion || !IsPhoneCompanionRunning || string.IsNullOrWhiteSpace(_lastPairingUrl))
        {
            ReleaseQrBitmap();
            return;
        }

        if (PhoneCompanionQrBitmap is null)
        {
            PhoneCompanionQrBitmap = QrCodeBitmapHelper.RenderQrBitmap(_lastPairingUrl, pixelsPerModule: 6, quietZoneModules: 3);
        }
    }

    public void ReleaseQrBitmap()
    {
        PhoneCompanionQrBitmap = null;
    }

    [RelayCommand]
    private void BrowseSaveVaultRoot()
    {
        var picked = _dialogService.PickFolder("Choose Save Vault folder (e.g. OneDrive or Google Drive)");
        if (!string.IsNullOrWhiteSpace(picked))
        {
            SaveVaultCustomRootPath = picked;
        }
    }

    [RelayCommand]
    private void ResetSaveVaultRoot()
    {
        SaveVaultCustomRootPath = string.Empty;
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_suppressAutoSave) return;
        bool ok = StartupRegistryHelper.SetStartWithWindows(value);
        if (!ok && value)
        {
            MaintenanceMessage = "Could not update Windows startup registry entry.";
        }
        _ = SaveSettingsAsync();
    }

    partial void OnShowSmartCollectionsChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnEnableResumeNotePromptChanged(bool value) => _ = SaveSettingsAsync();
    partial void OnSelectedMinNoteMinutesOptionChanged(NamedOption<int>? value) => _ = SaveSettingsAsync();
    partial void OnPinLatestNoteOnHeroChanged(bool value) => _ = SaveSettingsAsync();

    partial void OnEnableAmbientColorChanged(bool value)
    {
        OnPropertyChanged(nameof(AmbientStatusNote));
        _ = SaveSettingsAsync();
    }

    partial void OnAmbientIntensityPercentChanged(int value)
    {
        OnPropertyChanged(nameof(AmbientIntensityLabel));
        _ = SaveSettingsAsync();
    }

    partial void OnAmbientInstantFallbackWhenReducedMotionChanged(bool value)
    {
        OnPropertyChanged(nameof(AmbientStatusNote));
        _ = SaveSettingsAsync();
    }

    partial void OnSelectedBackdropOptionChanged(NamedOption<WindowBackdropMode>? value)
    {
        if (value is not null)
        {
            WindowThemeHelper.ApplyBackdropSettings(value.Value, TransparencyPercent);
            BackdropStatusText = WindowThemeHelper.ActiveBackdropStatusText;
            OnPropertyChanged(nameof(IsTransparencySliderEnabled));
        }
        _ = SaveSettingsAsync();
    }

    partial void OnTransparencyPercentChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        OnPropertyChanged(nameof(TransparencyLabel));
        WindowThemeHelper.ApplyTransparencyPercent(clamped);
        _ = SaveSettingsAsync();
    }

    partial void OnEnableAnimationsChanged(bool value)
    {
        AnimationHelper.UserAnimationsEnabled = value;
        OnPropertyChanged(nameof(AmbientStatusNote));
        _ = SaveSettingsAsync();
    }

    partial void OnSelectedAccentPresetChanged(AccentColorPreset value)
    {
        WindowThemeHelper.ApplyAccentPreset(value);
        _ = SaveSettingsAsync();
    }

    [RelayCommand]
    private void SelectAccent(AccentColorPreset preset)
    {
        SelectedAccentPreset = preset;
    }

    [RelayCommand]
    private async Task AddScanDirectoryAsync()
    {
        var folder = _dialogService.PickFolder("Add Custom Game Scan Folder");
        if (string.IsNullOrWhiteSpace(folder)) return;

        if (!ScanDirectories.Any(d => string.Equals(d, folder, StringComparison.OrdinalIgnoreCase)))
        {
            ScanDirectories.Add(folder);
            await SaveSettingsAsync();
        }
    }

    [RelayCommand]
    private async Task RemoveScanDirectoryAsync(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        if (ScanDirectories.Remove(directory)) await SaveSettingsAsync();
    }

    [RelayCommand]
    private async Task AddExcludedDirectoryAsync()
    {
        var folder = _dialogService.PickFolder("Add Excluded Directory");
        if (string.IsNullOrWhiteSpace(folder)) return;

        if (!ExcludedDirectories.Any(d => string.Equals(d, folder, StringComparison.OrdinalIgnoreCase)))
        {
            ExcludedDirectories.Add(folder);
            await SaveSettingsAsync();
        }
    }

    [RelayCommand]
    private async Task RemoveExcludedDirectoryAsync(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        if (ExcludedDirectories.Remove(directory)) await SaveSettingsAsync();
    }

    [RelayCommand]
    private async Task ResetExcludedDirectoriesAsync()
    {
        ExcludedDirectories.Clear();
        foreach (var dir in AppSettings.CreateDefaultExcludedDirectories()) ExcludedDirectories.Add(dir);
        await SaveSettingsAsync();
    }

    [RelayCommand]
    private void FetchMissingArtwork()
    {
        FetchMissingArtworkRequested?.Invoke(this, EventArgs.Empty);
        MaintenanceMessage = "Background artwork refresh started for games missing covers.";
    }

    [RelayCommand]
    private void RefreshAllArtwork()
    {
        RefreshAllArtworkRequested?.Invoke(this, EventArgs.Empty);
        MaintenanceMessage = "Refreshing artwork for all games (custom covers preserved).";
    }

    [RelayCommand]
    private void RegenerateCovers()
    {
        RegenerateCoversRequested?.Invoke(this, EventArgs.Empty);
        MaintenanceMessage = "Regenerating covers in the background…";
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        _paths.EnsureDirectoriesExist();
        _dialogService.OpenFolderInExplorer(_paths.DataDirectory);
    }

    [RelayCommand]
    private void ViewDiscoveryReport()
    {
        OpenDiscoveryReportRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ExportDiscoveryLog()
    {
        if (!File.Exists(_discoveryLogger.LogFilePath))
        {
            MaintenanceMessage = "No discovery log has been written yet. Run a scan first.";
            return;
        }

        var dest = _dialogService.PickSaveLogPath($"GameShelf_discovery_{DateTime.Now:yyyyMMdd_HHmm}.log");
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            File.Copy(_discoveryLogger.LogFilePath, dest, overwrite: true);
            MaintenanceMessage = $"Exported discovery log to {dest}";
        }
        catch (Exception ex)
        {
            MaintenanceMessage = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        bool confirmed = _dialogService.ShowConfirmDialog(
            "Clear Artwork Cache",
            "Remove all locally cached game covers, backgrounds, and extracted icons? Your game library and playtime data will remain intact.",
            "Clear Cache",
            isDanger: false);

        if (!confirmed) return;

        IsClearingCache = true;
        try
        {
            _imageCache.Clear();
            long freed = await _artworkService.ClearCacheAsync(resetDatabasePaths: true);
            RefreshCacheSize();
            MaintenanceMessage = $"Cleared artwork cache ({GameFormatting.FormatBytes(freed)} freed).";
            CacheCleared?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            IsClearingCache = false;
        }
    }

    [RelayCommand]
    private void RescanLibrary()
    {
        RescanRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ExportStatsCsv()
    {
        ExportStatsCsvRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ExportJournalMarkdown()
    {
        ExportJournalMarkdownRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ResetPlaytimeHistory()
    {
        bool confirmed = _dialogService.ShowConfirmDialog(
            "Reset Playtime History",
            "Delete all recorded play sessions and reset total playtime to zero across your entire library?\n\nYour games, collections, favorites, and covers will NOT be affected.",
            "Reset History",
            isDanger: true);

        if (!confirmed) return;
        ResetPlaytimeHistoryRequested?.Invoke(this, EventArgs.Empty);
    }

    public void NotifyHotkeyChangedFromControl()
    {
        if (_suppressAutoSave) return;
        _ = SaveSettingsAsync();
        HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SaveSettingsAsync()
    {
        if (_suppressAutoSave) return;

        var updated = new AppSettings
        {
            ScanDirectories = ScanDirectories.ToList(),
            ExcludedDirectories = ExcludedDirectories.ToList(),
            EnableAutomaticScanning = EnableAutomaticScanning,
            StrictTimeLimit=StrictTimeLimit,
            CheckForUpdates = CheckForUpdates,
            SweepAllowList=SweepAllowList,
            AutoScanOnStartup = EnableAutomaticScanning,
            EnableSteamScan = EnableSteamScan,
            EnableEpicScan = EnableEpicScan,
            EnableGogScan = EnableGogScan,
            EnableEaScan = EnableEaScan,
            EnableUbisoftScan = EnableUbisoftScan,
            EnableXboxScan = EnableXboxScan,
            EnableBattleNetRockstarScan = EnableBattleNetRockstarScan,
            EnableUninstallRegistryScan = EnableUninstallRegistryScan,
            EnableGenericFolderScan = EnableGenericFolderScan,
            PreferLocalSteamArtwork = PreferLocalSteamArtwork,
            AutoFetchArtwork = AutoFetchArtwork,
            ThemeMode = AppThemeMode.DarkCharcoal,
            BackdropMode = SelectedBackdropOption?.Value ?? WindowBackdropMode.Acrylic,
            TransparencyPercent = Math.Clamp(TransparencyPercent, 0, 100),
            EnableAnimations = EnableAnimations,
            AccentPreset = SelectedAccentPreset,
            CardSize = SelectedCardSizeOption?.Value ?? CoverCardSize.Medium,
            DefaultPlatformLaunchMethod = SelectedLaunchMethodOption?.Value ?? LaunchMethod.Auto,
            MinimizeOnGameLaunch = MinimizeOnGameLaunch,
            HideToTrayOnGameLaunch = HideToTrayOnGameLaunch,
            HideToTrayOnGameLaunchUserSet = _hideToTrayOnGameLaunchUserSet,
            EnableQuickLaunchHotkey = EnableQuickLaunchHotkey,
            QuickLaunchHotkeyModifiers = QuickLaunchHotkeyModifiers,
            QuickLaunchHotkeyKey = QuickLaunchHotkeyKey,
            KeepRunningInTray = KeepRunningInTray,
            StartWithWindows = StartWithWindows,
            ShowSmartCollections = ShowSmartCollections,
            EnableResumeNotePrompt = EnableResumeNotePrompt,
            ResumeNoteMinSessionMinutes = SelectedMinNoteMinutesOption?.Value ?? 5,
            PinLatestNoteOnHero = PinLatestNoteOnHero,
            EnableAmbientColor = EnableAmbientColor,
            AmbientIntensityPercent = Math.Clamp(AmbientIntensityPercent, 0, 100),
            AmbientInstantFallbackWhenReducedMotion = AmbientInstantFallbackWhenReducedMotion,
            EnableFitMyTimeHomeChip = EnableFitMyTimeHomeChip,
            UseOnlineGameInfo = UseOnlineGameInfo,
            FitMyTimeDefaultSessionMinutes = SelectedDefaultSessionFallbackOption?.Value ?? 45,
            EnablePlayBudget = EnablePlayBudget,
            PlayBudgetWeeklyHours = Math.Clamp(PlayBudgetWeeklyHours, 1, 80),
            PlayBudgetWeekStartDay = SelectedWeekStartDayOption?.Value ?? -1,
            PlayBudgetDailyLimitHours = (SelectedDailyLimitOption?.Value ?? 0.0) > 0.0 ? SelectedDailyLimitOption!.Value : null,
            PlayBudgetNotificationStyle = SelectedBudgetNotificationOption?.Value ?? PlayBudgetNotificationStyle.Toast,
            PlayBudgetKeepRemindingHourly = PlayBudgetKeepRemindingHourly,
            PlayBudgetShowStopPointHint = PlayBudgetShowStopPointHint,
            PlayBudgetSnoozedUntilUtc = _settingsService.Current.PlayBudgetSnoozedUntilUtc,
            PlayBudgetDisabledForWeekKey = _settingsService.Current.PlayBudgetDisabledForWeekKey,
            EnableCrashDoctor = EnableCrashDoctor,
            ShowGameSourceLabels = ShowGameSourceLabels,
            ImportSteamEnabled = ImportSteamEnabled,
            ImportSteamAccountId = SelectedSteamAccount?.AccountId3 ?? _settingsService.Current.ImportSteamAccountId,
            SteamWebApiKey = string.IsNullOrWhiteSpace(SteamWebApiKey) ? null : SteamWebApiKey.Trim(),
            SteamWebApiSteamId = string.IsNullOrWhiteSpace(SteamWebApiSteamId) ? null : SteamWebApiSteamId.Trim(),
            ImportGogGalaxyEnabled = ImportGogGalaxyEnabled,
            ImportPlayniteEnabled = ImportPlayniteEnabled,
            PlayniteDataPath = string.IsNullOrWhiteSpace(PlayniteDataPath) ? null : PlayniteDataPath.Trim(),
            ImportWindowsHistoryEnabled = ImportWindowsHistoryEnabled,
            HasSeenPlaytimeImportPrompt = _settingsService.Current.HasSeenPlaytimeImportPrompt,
            TrackExternalGameLaunches = TrackExternalGameLaunches,
            PromptResumeNoteForExternalSessions = PromptResumeNoteForExternalSessions,
            EnableAutoSaveSnapshots = EnableAutoSaveSnapshots,
            SaveVaultSnapshotPreLaunch = SaveVaultSnapshotPreLaunch,
            SaveVaultCustomRootPath = string.IsNullOrWhiteSpace(SaveVaultCustomRootPath) ? null : SaveVaultCustomRootPath.Trim(),
            SaveVaultMaxAutoSnapshotsPerGame = SelectedSaveVaultRetentionOption?.Value ?? 5,
            EnableControllerNavigation = EnableControllerNavigation,
            EnableCouchModeHotkey = EnableCouchModeHotkey,
            CouchModeHotkeyModifiers = CouchModeHotkeyModifiers,
            CouchModeHotkeyKey = CouchModeHotkeyKey,
            EnableThemeAudio = EnableThemeAudio,
            ThemeAudioMaxVolumePercent = Math.Clamp(ThemeAudioMaxVolumePercent, 5, 100),
            ThemeAudioMuted = ThemeAudioMuted,
            EnableDiscordRichPresence = EnableDiscordRichPresence,
            DiscordClientIdOverride = string.IsNullOrWhiteSpace(DiscordClientIdOverride) ? null : DiscordClientIdOverride.Trim(),
            EnableWelcomeBackCard = EnableWelcomeBackCard,
            WelcomeBackDaysThreshold = SelectedWelcomeBackDaysOption?.Value ?? 14,
            EnableCompanionPopoutHotkey = EnableCompanionPopoutHotkey,
            CompanionPopoutHotkeyModifiers = CompanionPopoutHotkeyModifiers,
            CompanionPopoutHotkeyKey = CompanionPopoutHotkeyKey,
            EnableSessionHealthPulse = EnableSessionHealthPulse,
            EnablePhoneCompanion = EnablePhoneCompanion,
            PhoneCompanionPort = int.TryParse((PhoneCompanionPortText ?? string.Empty).Trim(), out int p) && p is >= 1024 and <= 65535 ? p : 47821,
            KeepPhoneCompanionActiveWhileGaming = KeepPhoneCompanionActiveWhileGaming,
            PausePhoneCompanionWhenIdleInTray = PausePhoneCompanionWhenIdleInTray,
            EnableBackgroundAppSweep = EnableBackgroundAppSweep,
            BackgroundSweepMode = SelectedBackgroundSweepModeOption?.Value ?? BackgroundSweepMode.SafeGracefulOnly,
            RelaunchSweptAppsOnExit = false,
            ProtectHardwareAndGpuApps = ProtectHardwareAndGpuApps,
            BackgroundSweepExceptions = BackgroundSweepExceptions.ToList()
        };

        await _settingsService.SaveAsync(updated);
    }

    // ==================== v2.2.0 FOCUS SWEEP COMMANDS & ON-DEMAND PREVIEW ====================

    partial void OnEnableBackgroundAppSweepChanged(bool value) => _ = SaveSettingsAsync();

    partial void OnSelectedBackgroundSweepModeOptionChanged(NamedOption<BackgroundSweepMode>? value)
    {
        OnPropertyChanged(nameof(SweepModeHelpText));
        _ = SaveSettingsAsync();
    }

    partial void OnProtectHardwareAndGpuAppsChanged(bool value)
    {
        _ = SaveSettingsAsync();
        if (!_suppressAutoSave && IsSweepPreviewExpanded)
        {
            _ = RefreshSweepPreviewAsync();
        }
    }

    partial void OnIsSweepPreviewExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(SweepPreviewToggleLabel));
    }

    partial void OnIsSweepProtectedExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(SweepProtectedToggleLabel));
    }

    private void SyncQuickSweepExceptionChips()
    {
        foreach (var chip in QuickSweepExceptionChips)
        {
            chip.IsActive = BackgroundSweepExceptions.Any(e =>
                string.Equals(e, chip.Label, StringComparison.OrdinalIgnoreCase));
        }
    }

    [RelayCommand]
    private async Task ToggleQuickSweepExceptionAsync(QuickSweepExceptionChipViewModel? chip)
    {
        if (chip is null) return;

        var existing = BackgroundSweepExceptions.FirstOrDefault(e =>
            string.Equals(e, chip.Label, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            BackgroundSweepExceptions.Remove(existing);
        }
        else
        {
            BackgroundSweepExceptions.Add(chip.Label);
        }

        SyncQuickSweepExceptionChips();
        OnPropertyChanged(nameof(HasSweepExceptions));
        await SaveSettingsAsync();

        if (IsSweepPreviewExpanded)
        {
            await RefreshSweepPreviewAsync();
        }
    }

    [RelayCommand]
    private async Task AddSweepExceptionAsync()
    {
        var raw = (NewSweepExceptionText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        bool addedAny = false;
        foreach (var token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(token)) continue;
            if (!BackgroundSweepExceptions.Any(e => string.Equals(e, token, StringComparison.OrdinalIgnoreCase)))
            {
                BackgroundSweepExceptions.Add(token);
                addedAny = true;
            }
        }

        NewSweepExceptionText = string.Empty;
        if (!addedAny) return;

        SyncQuickSweepExceptionChips();
        OnPropertyChanged(nameof(HasSweepExceptions));
        await SaveSettingsAsync();

        if (IsSweepPreviewExpanded)
        {
            await RefreshSweepPreviewAsync();
        }
    }

    [RelayCommand]
    private async Task BrowseSweepExceptionExeAsync()
    {
        var picked = _dialogService.PickExecutableFile();
        if (string.IsNullOrWhiteSpace(picked)) return;

        var clean = picked.Trim();
        if (!BackgroundSweepExceptions.Any(e => string.Equals(e, clean, StringComparison.OrdinalIgnoreCase)))
        {
            BackgroundSweepExceptions.Add(clean);
            SyncQuickSweepExceptionChips();
            OnPropertyChanged(nameof(HasSweepExceptions));
            await SaveSettingsAsync();

            if (IsSweepPreviewExpanded)
            {
                await RefreshSweepPreviewAsync();
            }
        }
    }

    [RelayCommand]
    private async Task RemoveSweepExceptionAsync(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        var existing = BackgroundSweepExceptions.FirstOrDefault(e =>
            string.Equals(e, entry, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;

        BackgroundSweepExceptions.Remove(existing);
        SyncQuickSweepExceptionChips();
        OnPropertyChanged(nameof(HasSweepExceptions));
        await SaveSettingsAsync();

        if (IsSweepPreviewExpanded)
        {
            await RefreshSweepPreviewAsync();
        }
    }

    [RelayCommand]
    private async Task ToggleSweepPreviewAsync()
    {
        IsSweepPreviewExpanded = !IsSweepPreviewExpanded;
        if (IsSweepPreviewExpanded)
        {
            await RefreshSweepPreviewAsync();
        }
        else
        {
            ClearSweepPreview();
        }
    }

    [RelayCommand]
    private void ToggleSweepProtected()
    {
        IsSweepProtectedExpanded = !IsSweepProtectedExpanded;
    }

    [RelayCommand]
    public async Task RefreshSweepPreviewAsync()
    {
        if (IsRefreshingSweepPreview) return;
        IsRefreshingSweepPreview = true;
        try
        {
            var previewSettings = new AppSettings
            {
                SweepAllowList=SweepAllowList,
                EnableBackgroundAppSweep = true,
                BackgroundSweepMode = SelectedBackgroundSweepModeOption?.Value ?? BackgroundSweepMode.SafeGracefulOnly,
                RelaunchSweptAppsOnExit = false,
                ProtectHardwareAndGpuApps = ProtectHardwareAndGpuApps,
                BackgroundSweepExceptions = BackgroundSweepExceptions.ToList()
            };

            var preview = await Task.Run(() => _backgroundAppSweeper.BuildPreview(previewSettings,_sweepGame,GameRitualService.ParseRitual(_sweepGame?.LaunchRitualJson)));

            SweepPreviewWillClose.Clear();
            foreach (var g in preview.WillClose)
            {
                SweepPreviewWillClose.Add(new SweepPreviewAppItemViewModel(g));
            }

            SweepPreviewProtected.Clear();
            foreach (var g in preview.Protected)
            {
                SweepPreviewProtected.Add(new SweepPreviewAppItemViewModel(g));
            }

            SweepPreviewSummaryText = preview.WillCloseCount > 0
                ? $"{preview.WillCloseCount} {(preview.WillCloseCount == 1 ? "app" : "apps")} will close  ·  ~{GameFormatting.FormatBytes(preview.EstimatedRamToFreeBytes)} RAM freed"
                : "No non-essential background apps would close right now.";

            OnPropertyChanged(nameof(HasSweepPreviewWillClose));
            OnPropertyChanged(nameof(HasSweepPreviewProtected));
            OnPropertyChanged(nameof(SweepProtectedToggleLabel));
        }
        finally
        {
            IsRefreshingSweepPreview = false;
        }
    }

    [RelayCommand]
    private async Task KeepAppFromPreviewAsync(SweepPreviewAppItemViewModel? item)
    {
        if (item is null) return;
        var token = item.KeepToken.Trim();
        if (string.IsNullOrWhiteSpace(token)) return;

        if (!BackgroundSweepExceptions.Any(e => string.Equals(e, token, StringComparison.OrdinalIgnoreCase)))
        {
            BackgroundSweepExceptions.Add(token);
            SyncQuickSweepExceptionChips();
            OnPropertyChanged(nameof(HasSweepExceptions));
            await SaveSettingsAsync();
        }

        await RefreshSweepPreviewAsync();
    }

    [RelayCommand]
    private async Task RemoveExceptionFromPreviewAsync(SweepPreviewAppItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.MatchedUserException)) return;
        await RemoveSweepExceptionAsync(item.MatchedUserException);
    }

    /// <summary>Releases transient process-snapshot rows when leaving Settings or entering Deep Tray Hibernation.</summary>
    public void ClearSweepPreview()
    {
        if (SweepPreviewWillClose.Count == 0 && SweepPreviewProtected.Count == 0) return;
        SweepPreviewWillClose.Clear();
        SweepPreviewProtected.Clear();
        OnPropertyChanged(nameof(HasSweepPreviewWillClose));
        OnPropertyChanged(nameof(HasSweepPreviewProtected));
        OnPropertyChanged(nameof(SweepProtectedToggleLabel));
    }
}
