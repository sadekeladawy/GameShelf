using GameShelf.Core.Models;

namespace GameShelf.Core.Interfaces;

public interface IGameRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Game>> GetAllGamesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Game>> QueryGamesAsync(LibraryFilter filter, CancellationToken cancellationToken = default);
    Task<Game?> GetByIdAsync(string id, CancellationToken cancellationToken = default);
    Task<Game?> FindMatchingGameAsync(
        GamePlatform platform,
        string? platformGameId,
        string? executablePath,
        string? installDirectory,
        CancellationToken cancellationToken = default);
    Task UpsertGameAsync(Game game, CancellationToken cancellationToken = default);
    Task UpsertGamesAsync(IEnumerable<Game> games, CancellationToken cancellationToken = default);
    Task DeleteGameAsync(string id, CancellationToken cancellationToken = default);
    Task SetFavoriteAsync(string id, bool isFavorite, CancellationToken cancellationToken = default);
    Task RecordPlaySessionAsync(string id, DateTime playedUtc, long durationSeconds, CancellationToken cancellationToken = default);
    Task UpdateArtworkAsync(
        string id,
        string? coverPath,
        string? backgroundPath,
        string? iconPath,
        int? releaseYear,
        CancellationToken cancellationToken = default);
    Task UpdateArtworkMetadataAsync(
        string id,
        string? coverPath,
        CoverKind coverKind,
        string? backgroundPath,
        string? iconPath,
        int iconPixelWidth,
        int iconPixelHeight,
        string? generatedCoverSignature,
        DateTime? artworkLastFailedUtc,
        int? releaseYear,
        CancellationToken cancellationToken = default);
    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);
    Task SetSettingAsync(string key, string? value, CancellationToken cancellationToken = default);
    Task<int> GetGameCountAsync(CancellationToken cancellationToken = default);

    // v1.4.0 Collections
    Task<IReadOnlyList<GameCollection>> GetAllCollectionsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CollectionMembership>> GetAllCollectionMembershipsAsync(CancellationToken cancellationToken = default);
    Task UpsertCollectionAsync(GameCollection collection, CancellationToken cancellationToken = default);
    Task DeleteCollectionAsync(string collectionId, CancellationToken cancellationToken = default);
    Task ReorderCollectionsAsync(IReadOnlyList<string> orderedCollectionIds, CancellationToken cancellationToken = default);
    Task AddGamesToCollectionAsync(string collectionId, IEnumerable<string> gameIds, CancellationToken cancellationToken = default);
    Task RemoveGamesFromCollectionAsync(string collectionId, IEnumerable<string> gameIds, CancellationToken cancellationToken = default);
    Task<bool> CollectionNameExistsAsync(string name, string? excludeCollectionId = null, CancellationToken cancellationToken = default);

    // v1.4.0 Play Sessions & Stats
    Task<PlaySession> StartPlaySessionAsync(string gameId, DateTime startedAtUtc, string launchSource, CancellationToken cancellationToken = default);
    Task UpdatePlaySessionHeartbeatAsync(string sessionId, DateTime heartbeatUtc, CancellationToken cancellationToken = default);
    Task CompletePlaySessionAsync(string sessionId, DateTime endedAtUtc, long durationSeconds, CancellationToken cancellationToken = default);
    Task DeletePlaySessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlaySession>> GetOpenPlaySessionsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlaySession>> GetPlaySessionsAsync(DateTime? sinceUtc = null, string? gameId = null, CancellationToken cancellationToken = default);
    Task ResetPlaytimeHistoryAsync(CancellationToken cancellationToken = default);

    // v1.5.0 Resume Notes & Ambient Color
    Task UpdateAmbientColorAsync(string gameId, string? ambientColorHex, CancellationToken cancellationToken = default);
    Task SetSuppressResumeNotePromptAsync(string gameId, bool suppress, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameNote>> GetNotesForGameAsync(string gameId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameNote>> GetAllNotesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, GameNote>> GetLatestNotesByGameAsync(CancellationToken cancellationToken = default);
    Task UpsertGameNoteAsync(GameNote note, CancellationToken cancellationToken = default);
    Task DeleteGameNoteAsync(string noteId, CancellationToken cancellationToken = default);

    // v1.6.0 Fit my time, Crash Doctor & Per-game overrides
    Task SetGameTypicalSessionMinutesAsync(string gameId, int? minutes, CancellationToken cancellationToken = default);
    Task SetGameTypicalSessionRangeAsync(string gameId, int? minMinutes, int? maxMinutes, CancellationToken cancellationToken = default);
    Task SetGameRunAsAdministratorAsync(string gameId, bool runAsAdmin, CancellationToken cancellationToken = default);
    Task SetSuppressCrashDoctorAsync(string gameId, bool suppress, CancellationToken cancellationToken = default);
    Task InsertCrashReportAsync(CrashReport report, int maxPerGame = 20, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CrashReport>> GetCrashReportsForGameAsync(string gameId, int limit = 20, CancellationToken cancellationToken = default);
    Task ClearCrashReportsForGameAsync(string gameId, CancellationToken cancellationToken = default);

    // v1.6.4 Cached online game metadata (game_meta)
    Task<IReadOnlyDictionary<string, GameMeta>> GetAllGameMetaAsync(CancellationToken cancellationToken = default);
    Task<GameMeta?> GetGameMetaAsync(string gameId, CancellationToken cancellationToken = default);
    Task UpsertGameMetaAsync(GameMeta meta, CancellationToken cancellationToken = default);
    Task DeleteGameMetaAsync(string gameId, CancellationToken cancellationToken = default);
    Task ClearAllGameMetaAsync(CancellationToken cancellationToken = default);

    // v1.6.5 Imported playtime & manual playtime overrides
    Task ApplyImportedPlaytimeAsync(
        string gameId,
        long importedPlaytimeSeconds,
        long resultingTotalPlaytimeSeconds,
        string? importedSource,
        DateTime importedAtUtc,
        DateTime? importedLastPlayedUtc,
        DateTime? syncAnchorUtc,
        bool unlockManualOverride = false,
        CancellationToken cancellationToken = default);

    Task SetManualPlaytimeAsync(
        string gameId,
        long totalPlaytimeSeconds,
        DateTime? lastPlayedUtc = null,
        bool updateLastPlayed = false,
        CancellationToken cancellationToken = default);

    Task ResetPlaytimeLockAsync(string gameId, CancellationToken cancellationToken = default);

    // v1.6.5 Hide-to-tray per-game override
    Task SetGameHideOnLaunchOverrideAsync(string gameId, HideOnLaunchOverride mode, CancellationToken cancellationToken = default);

    // v2.0.0 Backlog Compass, Storage Radar, Save Vault, Memory Gallery, Living Shelf & Launch Rituals
    Task SetGameCompletionAsync(string gameId, CompletionStatus status, int? playQueueOrder = null, bool updateQueueOrder = false, CancellationToken cancellationToken = default);
    Task SetGameArchivedAsync(string gameId, bool isArchived, CancellationToken cancellationToken = default);
    Task ReorderPlayQueueAsync(IReadOnlyList<string> orderedGameIds, CancellationToken cancellationToken = default);
    Task SetGameSaveFolderAsync(string gameId, string? saveFolderPath, CancellationToken cancellationToken = default);
    Task SetGameInstalledSizeAsync(string gameId, long? installedSizeBytes, DateTime? scannedUtc, CancellationToken cancellationToken = default);
    Task SetGameThemeAudioPathAsync(string gameId, string? audioPath, CancellationToken cancellationToken = default);
    Task SetGameManualMoodTagsAsync(string gameId, string? manualMoodTagsJson, CancellationToken cancellationToken = default);
    Task SetGameLaunchRitualAsync(string gameId, string? launchRitualJson, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SaveSnapshot>> GetSaveSnapshotsForGameAsync(string gameId, CancellationToken cancellationToken = default);
    Task<SaveSnapshot?> GetSaveSnapshotByIdAsync(string snapshotId, CancellationToken cancellationToken = default);
    Task UpsertSaveSnapshotAsync(SaveSnapshot snapshot, CancellationToken cancellationToken = default);
    Task SetSaveSnapshotPinAndLabelAsync(string snapshotId, bool isPinned, string? label, CancellationToken cancellationToken = default);
    Task DeleteSaveSnapshotAsync(string snapshotId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameScreenshotEntry>> GetScreenshotsForGameAsync(string gameId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameScreenshotEntry>> GetAllFavoriteScreenshotsAsync(CancellationToken cancellationToken = default);
    Task UpsertGameScreenshotAsync(GameScreenshotEntry entry, CancellationToken cancellationToken = default);
    Task SetScreenshotFavoriteAsync(string screenshotId, bool isFavorite, CancellationToken cancellationToken = default);
    Task DeleteGameScreenshotAsync(string screenshotId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ActiveRitualState>> GetAllActiveRitualStatesAsync(CancellationToken cancellationToken = default);
    Task<ActiveRitualState?> GetActiveRitualStateAsync(string gameId, CancellationToken cancellationToken = default);
    Task UpsertActiveRitualStateAsync(ActiveRitualState state, CancellationToken cancellationToken = default);
    Task DeleteActiveRitualStateAsync(string gameId, CancellationToken cancellationToken = default);

    // v2.1.0 Personal Game Wiki & Session Health Pulse
    Task<GameWikiEntry?> GetGameWikiEntryAsync(string gameId, CancellationToken cancellationToken = default);
    Task UpsertGameWikiNotesAsync(string gameId, string markdownNotes, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameWikiChecklistItem>> GetWikiChecklistAsync(string gameId, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, List<GameWikiChecklistItem>>> GetAllUncheckedWikiChecklistItemsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlySet<string>> GetGameIdsWithWikiNotesAsync(CancellationToken cancellationToken = default);
    Task UpsertWikiChecklistItemAsync(GameWikiChecklistItem item, CancellationToken cancellationToken = default);
    Task SetWikiChecklistCompletedAsync(string itemId, bool isCompleted, CancellationToken cancellationToken = default);
    Task ReorderWikiChecklistAsync(string gameId, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default);
    Task DeleteWikiChecklistItemAsync(string itemId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameWikiLink>> GetWikiLinksAsync(string gameId, CancellationToken cancellationToken = default);
    Task UpsertWikiLinkAsync(GameWikiLink link, CancellationToken cancellationToken = default);
    Task DeleteWikiLinkAsync(string linkId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GameWikiImage>> GetWikiImagesAsync(string gameId, CancellationToken cancellationToken = default);
    Task<GameWikiImage?> GetWikiImageByIdAsync(string imageId, CancellationToken cancellationToken = default);
    Task UpsertWikiImageAsync(GameWikiImage image, CancellationToken cancellationToken = default);
    Task DeleteWikiImageAsync(string imageId, CancellationToken cancellationToken = default);
    Task UpdatePlaySessionHealthAsync(string sessionId, long peakGameRamBytes, long avgGameRamBytes, int peakSystemRamPercent, bool hadMemoryPressure, CancellationToken cancellationToken = default);
    Task<GameRamFootprintStats> GetGameRamFootprintAsync(string gameId, CancellationToken cancellationToken = default);

    /// <summary>Releases SQLite page cache memory and clears pooled connections during deep tray hibernation.</summary>
    Task ShrinkMemoryAsync(CancellationToken cancellationToken = default);
}

public interface IMemoryHibernationParticipant
{
    string ParticipantName { get; }
    void OnEnterTrayHibernation();
    void OnExitTrayHibernation();
}

public interface IMemoryHibernationCoordinator : IDisposable
{
    bool IsHibernated { get; }
    MemoryHibernationMetrics LastMetrics { get; }
    void RegisterParticipant(IMemoryHibernationParticipant participant);
    void UnregisterParticipant(IMemoryHibernationParticipant participant);
    Task EnterHibernationAsync(bool runImmediateTrimForTests = false);
    void ExitHibernation();
}

public interface IPowerPlanProvider
{
    IReadOnlyList<PowerPlanInfo> GetPowerPlans();
    Guid? GetActivePowerPlanGuid();
    bool SetActivePowerPlan(Guid schemeGuid);
}

public interface IAudioDeviceProvider
{
    IReadOnlyList<AudioOutputDeviceInfo> GetPlaybackDevices();
    string? GetDefaultPlaybackDeviceId();
    bool SetDefaultPlaybackDevice(string deviceId);
}

public interface ISaveVaultService
{
    IReadOnlyList<SaveFolderSuggestion> DetectSaveFolders(Game game, IEnumerable<string>? overrideSteamRoots = null);
    Task<SaveSnapshotResult> CreateSnapshotAsync(
        Game game,
        AppSettings settings,
        string? sessionId = null,
        string? label = null,
        bool isPinned = false,
        bool forceEvenIfUnchanged = false,
        CancellationToken cancellationToken = default);
    Task<SaveRestoreResult> RestoreSnapshotAsync(
        Game game,
        SaveSnapshot snapshot,
        AppSettings settings,
        CancellationToken cancellationToken = default);
    Task DeleteSnapshotAsync(SaveSnapshot snapshot, CancellationToken cancellationToken = default);
}

public interface IGameRitualService
{
    bool IsQuietModeActive { get; }
    Task<bool> ExecutePreLaunchRitualAsync(Game game, CancellationToken cancellationToken = default);
    Task<PreLaunchRitualResult> ExecutePreLaunchRitualAsync(Game game, AppSettings settings, CancellationToken cancellationToken = default);
    Task ExecutePostExitRitualAsync(string gameId, CancellationToken cancellationToken = default);
    Task<int> RecoverCrashedRitualsOnStartupAsync(CancellationToken cancellationToken = default);
}

// ==================== v2.2.0 FOCUS SWEEP INTERFACES ====================

public interface IRunningProcessSnapshotProvider
{
    int CurrentSessionId { get; }
    int CurrentProcessId { get; }
    IReadOnlyList<RunningProcessSnapshot> CaptureSnapshot();
}

public interface IProcessTerminationController
{
    bool TryRequestGracefulClose(int processId);
    bool HasProcessExited(int processId);
    bool HasVisibleMainWindow(int processId);
    bool TryTerminateBackgroundProcess(int processId);
}

public interface IBackgroundAppSweeperService
{
    bool ShouldRunSweep(AppSettings settings, GameLaunchRitual? ritual = null);
    BackgroundSweepPreview BuildPreview(AppSettings settings, Game? targetGame = null, GameLaunchRitual? ritual = null);
    Task<BackgroundSweepExecutionResult> ExecuteSweepAsync(
        Game targetGame,
        AppSettings settings,
        GameLaunchRitual? ritual = null,
        CancellationToken cancellationToken = default);
}

public interface IStorageRadarService
{
    Task<StorageRadarReport> BuildCachedReportAsync(IReadOnlyList<Game> games, CancellationToken cancellationToken = default);
    Task<StorageRadarReport> ScanInstalledGamesAsync(
        IReadOnlyList<Game> games,
        IProgress<(int Completed, int Total, string CurrentGameTitle)>? progress = null,
        CancellationToken cancellationToken = default);
    bool LaunchOfficialUninstaller(Game game);
}

public interface IMemoryGalleryService
{
    Task<IReadOnlyList<GameScreenshotEntry>> ScanAndIndexScreenshotsAsync(
        Game game,
        IReadOnlyList<PlaySession> sessions,
        IReadOnlyList<GameNote> notes,
        CancellationToken cancellationToken = default);
    Task<GameScreenshotEntry?> ImportScreenshotAsync(string gameId, string sourceFilePath, CancellationToken cancellationToken = default);
}

public interface IThemeAudioService : IMemoryHibernationParticipant, IDisposable
{
    bool IsPlaying { get; }
    bool IsMuted { get; }
    string? CurrentTrackPath { get; }
    void PlayForGame(string? audioFilePath, AppSettings settings);
    void StopAndClose();
    void SetMuted(bool muted);
    void UpdateSettings(AppSettings settings);
}

public interface IDiscordRpcService : IDisposable
{
    bool IsConnected { get; }
    string? ActiveGameId { get; }
    Task SetPlayingAsync(Game game, AppSettings settings, DateTime startedUtc, CancellationToken cancellationToken = default);
    Task ClearAndDisconnectAsync(CancellationToken cancellationToken = default);
}

public interface IXInputControllerService : IMemoryHibernationParticipant, IDisposable
{
    bool IsPolling { get; }
    bool IsAnyControllerConnected { get; }
    ControllerBatteryInfo CurrentBattery { get; }
    event EventHandler<GamepadInputEventArgs>? InputReceived;
    event EventHandler<ControllerBatteryInfo>? ConnectionOrBatteryChanged;
    void SetForegroundActive(bool isForegroundWindowActive, bool isAnyGameRunning, bool featureEnabled);
    void NotifyDeviceChange() { }
    void PausePolling();
}

// ==================== v2.1.0 SERVICE INTERFACES ====================

public interface IGameWikiService
{
    Task<GameWikiBundle> LoadWikiAsync(string gameId, CancellationToken cancellationToken = default);
    Task SaveNotesAsync(string gameId, string markdownNotes, CancellationToken cancellationToken = default);
    Task<GameWikiChecklistItem> AddChecklistItemAsync(string gameId, string text, CancellationToken cancellationToken = default);
    Task ToggleChecklistItemAsync(string itemId, bool isCompleted, CancellationToken cancellationToken = default);
    Task MoveChecklistItemAsync(string gameId, string itemId, int delta, CancellationToken cancellationToken = default);
    Task DeleteChecklistItemAsync(string itemId, CancellationToken cancellationToken = default);
    bool TryValidateWebUrl(string? rawUrl, out string normalizedUrl, out string? error);
    Task<GameWikiLink> AddLinkAsync(string gameId, string label, string url, string category, CancellationToken cancellationToken = default);
    Task DeleteLinkAsync(string linkId, CancellationToken cancellationToken = default);
    Task<GameWikiImage> ImportImageFromFileAsync(string gameId, string sourceFilePath, string? label = null, CancellationToken cancellationToken = default);
    Task<GameWikiImage> ImportImageFromPngBytesAsync(string gameId, byte[] pngBytes, string? label = null, CancellationToken cancellationToken = default);
    Task DeleteImageAsync(string imageId, CancellationToken cancellationToken = default);
    WelcomeBackSummary? BuildWelcomeBackSummary(
        Game game,
        GameNote? latestNote,
        IReadOnlyList<GameWikiChecklistItem>? uncheckedItems,
        bool hasWikiNotes,
        AppSettings settings,
        DateTime? nowUtc = null);
}

public interface IMemorySampler
{
    SystemMemorySample? SampleSystemMemory();
    long SampleGameMemoryBytes(int? primaryProcessId, string? installDirectory, string? executablePath);
}

public interface ISessionHealthMonitorService : IDisposable
{
    bool IsMonitoring { get; }
    int ActiveSessionCount { get; }
    void StartMonitoring(Game game, string? sessionId, int? primaryProcessId = null);
    SessionHealthSummary? GetCurrentSummary(string gameId);
    SessionHealthSummary? StopMonitoring(string gameId);
    void SampleNowForTesting(string gameId);
}

public interface IPhoneCompanionServer : IMemoryHibernationParticipant, IDisposable
{
    PhoneCompanionStatus Status { get; }
    event EventHandler<PhoneCompanionStatus>? StatusChanged;
    void ConfigureBridge(PhoneCompanionHostBridge bridge);
    Task ApplySettingsAsync(AppSettings settings, bool isAnyGameRunning, bool isHibernatedInTray, CancellationToken cancellationToken = default);
    void NotifyRunningGamesChanged(bool isAnyGameRunning);
    string RegeneratePin();
    void DisconnectAllDevices();
    Task StopAsync();
}

public interface IWindowTrayService
{
    bool IsMainWindowVisible { get; }
    bool IsTrayIconVisible { get; }
    bool IsInTaskbar { get; }
    Task<bool> HideForGameAsync(bool animate = true);
    void RestoreFromTray();
    void EnsureTrayIconVisible();
    void CloseQuickLaunchOverlayWithoutActivatingMain();
}

public interface IExternalGameTrackerService : IDisposable
{
    event EventHandler<string>? ExternalGameStarted;
    event EventHandler<GameSessionEndedEventArgs>? ExternalGameEnded;

    bool IsRunning { get; }
    bool IsGameTrackedExternally(string gameId);
    IReadOnlyCollection<string> GetExternallyTrackedGameIds();
    void ApplySettings(AppSettings settings);
    void UpdateLibrarySnapshot(IEnumerable<Game> games);
    void Stop();
}

public interface IGameMetaService : IDisposable
{
    GameInfoServiceStatus ServiceStatus { get; }
    string ServiceStatusText { get; }
    bool IsRefreshing { get; }
    event EventHandler<GameInfoServiceStatus>? ServiceStatusChanged;
    event EventHandler<GameMeta>? GameMetaUpdated;

    Task<GameMeta?> FetchGameMetaAsync(Game game, AppSettings settings, bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task RefreshLibraryMetadataAsync(IReadOnlyList<Game> games, AppSettings settings, bool forceRefresh = false, CancellationToken cancellationToken = default);
    void CancelBackgroundRefresh();
}

public interface IExecutableDetector
{
    IReadOnlyList<ExecutableCandidate> DetectCandidates(string gameDirectory, string? expectedGameTitle = null);
    DetectionConfidence EvaluateConfidence(IReadOnlyList<ExecutableCandidate> candidates, out string? reviewReason);
    bool HasStrongGameIndicators(string gameDirectory);
}

public interface IDiscoveryLogger
{
    string LogFilePath { get; }
    void BeginRun(string runLabel);
    void LogInfo(string detector, string message);
    void LogFound(string detector, string title, string installPath, string? exePath);
    void LogSkipped(string detector, string target, string reason);
    void LogError(string detector, string message, Exception? ex = null);
    IReadOnlyList<DiscoverySkippedItem> GetCurrentRunSkipped();
}

public interface IDiscoveryProvider
{
    string Name { get; }
    string SourceName { get; }
    int Priority { get; }

    Task<IReadOnlyList<DiscoveredGame>> DiscoverAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default);

    IReadOnlyList<WatchTarget> GetWatchTargets(AppSettings settings) => Array.Empty<WatchTarget>();
}

public sealed record WatchTarget(string DirectoryPath, string Filter, string ProviderName, bool WatchDirectoriesOnly = false);

public interface IGameDiscoveryOrchestrator
{
    DiscoveryReport? LastReport { get; }

    Task<ScanResult> ScanAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool isIncremental = false);

    Task<ScanResult> ScanProviderAsync(
        string providerName,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Game>> CommitReviewedGamesAsync(
        IEnumerable<DiscoveredGame> approvedGames,
        CancellationToken cancellationToken = default);

    IReadOnlyList<WatchTarget> CollectWatchTargets(AppSettings settings);
}

public interface ILibraryWatcherService : IDisposable
{
    event EventHandler<WatchedChangeEventArgs>? ChangeDetected;
    bool IsWatching { get; }
    IReadOnlyList<string> WatchedPaths { get; }
    void Start(AppSettings settings);
    void Stop();
    void RefreshTargets(AppSettings settings);
}

public sealed class WatchedChangeEventArgs : EventArgs
{
    public required string ProviderName { get; init; }
    public required string ChangedPath { get; init; }
}

public interface IGameLauncherService : IDisposable
{
    event EventHandler<string>? GameStarted;
    event EventHandler<GameSessionEndedEventArgs>? GameEnded;
    event EventHandler<GameSessionHeartbeatEventArgs>? SessionHeartbeat;

    bool IsGameRunning(string gameId);
    bool IsLaunchPending(string gameId) => false;
    IReadOnlyCollection<string> GetRunningGameIds();
    Task<LaunchResult> LaunchAsync(Game game, AppSettings settings, LaunchSource launchSource = LaunchSource.MainWindow, CancellationToken cancellationToken = default);
    Task<int> RecoverOrphanedSessionsAsync(CancellationToken cancellationToken = default);
}

public sealed class GameSessionHeartbeatEventArgs : EventArgs
{
    public required string GameId { get; init; }
    public string? SessionId { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required DateTime HeartbeatUtc { get; init; }
    public long EffectiveElapsedSeconds { get; init; }
}

public sealed class GameSessionEndedEventArgs : EventArgs
{
    public bool LaunchTimedOut { get; init; }
    public required string GameId { get; init; }
    public string? SessionId { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required DateTime EndedUtc { get; init; }
    public long EffectiveDurationSeconds { get; init; }
    public long RawDurationSeconds { get; init; }
    public bool WasRecorded { get; init; }
    public int? ExitCode { get; init; }
    public bool ExitCodeAvailable { get; init; }
    public bool LaunchedViaUri { get; init; }
    public string? ExecutablePath { get; init; }
    public string? WorkingDirectory { get; init; }
    public long DurationSeconds => EffectiveDurationSeconds > 0
        ? EffectiveDurationSeconds
        : (RawDurationSeconds > 0 ? RawDurationSeconds : Math.Max(0, (long)(EndedUtc - StartedUtc).TotalSeconds));
}

public interface ICrashEventLogReader
{
    CrashEventLogHit? QueryApplicationCrash(string executableFileName, DateTime windowStartUtc, DateTime windowEndUtc);
}

public enum ArtworkServiceStatus
{
    Connected,
    Unavailable
}

public sealed record ArtworkSearchCandidate(int Id, string Name, int? ReleaseYear);

public sealed record ArtworkGridCandidate(
    string Url,
    int Width,
    int Height,
    string? Mime,
    int Score,
    int Upvotes,
    int Downvotes,
    bool IsNsfw,
    bool IsHumor,
    bool IsEpilepsy);

public sealed record ArtworkHeroCandidate(
    string Url,
    int Score,
    int Upvotes,
    bool IsNsfw,
    bool IsHumor,
    bool IsEpilepsy);

public interface IArtworkProvider
{
    string ModeName { get; }
    ArtworkServiceStatus Status { get; }
    bool IsAvailable { get; }
    event EventHandler<ArtworkServiceStatus>? StatusChanged;

    Task<ArtworkSearchCandidate?> FindGameBySteamAppIdAsync(string steamAppId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ArtworkSearchCandidate>> SearchGamesAsync(string term, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ArtworkGridCandidate>> GetGridsAsync(int providerGameId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ArtworkHeroCandidate>> GetHeroesAsync(int providerGameId, CancellationToken cancellationToken = default);
}

public interface IArtworkService
{
    ArtworkServiceStatus ArtworkServiceStatus { get; }
    bool IsArtworkProviderAvailable { get; }
    event EventHandler<ArtworkServiceStatus>? ArtworkServiceStatusChanged;

    Task<ArtworkResult> FetchArtworkAsync(Game game, AppSettings settings, bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task<ArtworkResult> RegenerateGeneratedCoverAsync(Game game, AppSettings settings, bool forceRegenerate = true, CancellationToken cancellationToken = default);
    Task<ArtworkResult> ResetToAutomaticCoverAsync(Game game, AppSettings settings, CancellationToken cancellationToken = default);
    Task<string> ImportCustomCoverAsync(string gameId, string sourceFilePath, CancellationToken cancellationToken = default);
    Task<string> ImportCustomBackgroundAsync(string gameId, string sourceFilePath, CancellationToken cancellationToken = default);
    Task<long> ClearCacheAsync(bool resetDatabasePaths = true, CancellationToken cancellationToken = default);
    Task<string?> ExtractExecutableIconAsync(string gameId, string executablePath, CancellationToken cancellationToken = default);
}

public interface IIconExtractor
{
    bool TryExtractIconToPng(string executablePath, string outputPngPath);
    ExtractedIconInfo? ExtractBestIconToPng(IconExtractionRequest request, string outputPngPath);
}

public interface IGeneratedCoverRenderer
{
    Task<string?> RenderCoverPngAsync(GeneratedCoverRequest request, CancellationToken cancellationToken = default);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    event EventHandler<AppSettings>? SettingsChanged;
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
