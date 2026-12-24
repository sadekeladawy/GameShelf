namespace GameShelf.Core.Models;

// ==================== FEATURE 1: SAVE VAULT ("TIME MACHINE") ====================

public sealed class SaveSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public string? SessionId { get; set; }
    public string ZipPath { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public string? Label { get; set; }
    public bool IsPreRestoreBackup { get; set; }
}

public sealed record SaveFolderSuggestion(
    string FolderPath,
    string SourceLabel,
    int FileCount,
    DateTime? LastModifiedUtc);

public sealed record SaveSnapshotResult(
    bool Created,
    bool SkippedUnchanged,
    SaveSnapshot? Snapshot,
    string? Message = null);

public sealed record SaveRestoreResult(
    bool Success,
    string? SafetyBackupZipPath,
    int RestoredFileCount,
    string? ErrorMessage = null);

// ==================== FEATURE 2: GAME DAY RITUALS ====================

public sealed class CompanionAppConfig
{
    public string ExecutablePath { get; set; } = string.Empty;
    public string? Arguments { get; set; }
    public int LaunchDelayMs { get; set; }
    public bool CloseOnGameExit { get; set; } = true;

    public CompanionAppConfig Clone() => new()
    {
        ExecutablePath = ExecutablePath,
        Arguments = Arguments,
        LaunchDelayMs = LaunchDelayMs,
        CloseOnGameExit = CloseOnGameExit
    };
}

public sealed class GameLaunchRitual
{
    public bool IsEnabled { get; set; }
    public List<CompanionAppConfig> CompanionApps { get; set; } = new();
    public string? PowerPlanGuid { get; set; }
    public string? PowerPlanName { get; set; }
    public string? AudioOutputDeviceId { get; set; }
    public string? AudioOutputDeviceName { get; set; }
    public bool EnableFocusQuietMode { get; set; }
    public List<string> CloseAppsBeforeLaunch { get; set; } = new();
    public bool RelaunchClosedAppsOnExit { get; set; }
    // v2.2.0 Per-game Focus Sweep overrides (JSON-serialized, backward-compatible with Schema v11)
    public BackgroundSweepOverride BackgroundSweepOverride { get; set; } = BackgroundSweepOverride.UseGlobal;
    public List<string> AdditionalSweepExceptions { get; set; } = new();

    public bool HasAnyAction =>
        IsEnabled &&
        (CompanionApps.Count > 0 ||
         !string.IsNullOrWhiteSpace(PowerPlanGuid) ||
         !string.IsNullOrWhiteSpace(AudioOutputDeviceId) ||
         EnableFocusQuietMode ||
         CloseAppsBeforeLaunch.Count > 0);

    public bool HasAnySweepConfig =>
        BackgroundSweepOverride != BackgroundSweepOverride.UseGlobal ||
        AdditionalSweepExceptions.Count > 0;
}

public sealed class ActiveRitualState
{
    public string GameId { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public string? PreviousPowerPlanGuid { get; set; }
    public string? PreviousAudioDeviceId { get; set; }
    public List<int> LaunchedCompanionPids { get; set; } = new();
    public List<string> ClosedProcessPaths { get; set; } = new();
    public bool QuietModeActive { get; set; }
}

public sealed record PowerPlanInfo(Guid Guid, string Name, bool IsActive);

public sealed record AudioOutputDeviceInfo(string Id, string Name, bool IsDefault);

// ==================== FEATURE 3: BACKLOG COMPASS ====================

public sealed record StoryProgressInfo(
    double Fraction,
    int Percent,
    double PlayedHours,
    double TargetHours,
    double RemainingHours,
    string SummaryText,
    bool IsAlmostDone);

// ==================== FEATURE 4: COUCH / CONTROLLER MODE ====================

public enum GamepadAction
{
    None = 0,
    Up = 1,
    Down = 2,
    Left = 3,
    Right = 4,
    ConfirmA = 5,
    BackB = 6,
    DetailsOrFavoriteX = 7,
    SearchOrFitY = 8,
    PrevTabLB = 9,
    NextTabRB = 10,
    QuickPlayStart = 11
}

public enum ControllerBatteryLevel
{
    Unknown = 0,
    Wired = 1,
    Empty = 2,
    Low = 3,
    Medium = 4,
    Full = 5
}

public sealed record ControllerBatteryInfo(
    bool IsConnected,
    int SlotIndex,
    ControllerBatteryLevel Level,
    string DisplayText)
{
    public bool IsPlayStation { get; init; }
}

public sealed class GamepadInputEventArgs : EventArgs
{
    public required GamepadAction Action { get; init; }
    public int ControllerSlot { get; init; }
    public bool IsRepeat { get; init; }
}

// ==================== FEATURE 5: MEMORY GALLERY & WRAPPED ====================

public sealed class GameScreenshotEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public string SourceLabel { get; set; } = "Screenshot";
    public bool IsFavorite { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record WrappedTopGameEntry(
    int Rank,
    string GameId,
    string Title,
    string? CoverImagePath,
    long DurationSeconds,
    string DurationText);

public sealed record WrappedSummaryData(
    WrappedPeriod Period,
    string PeriodTitle,
    string DateRangeSubtitle,
    long TotalSeconds,
    string TotalHoursText,
    int SessionCount,
    int GamesPlayedCount,
    int LongestStreakDays,
    int GamesBeatenCount,
    IReadOnlyList<WrappedTopGameEntry> TopGames,
    string? FeaturedScreenshotPath,
    string? FeaturedGameTitle);

// ==================== FEATURE 6: STORAGE RADAR ====================

public sealed record DriveFootprintInfo(
    string DriveRoot,
    string VolumeLabel,
    long TotalBytes,
    long FreeBytes,
    long UsedBytes,
    long GameShelfBytes,
    int InstalledGameCount,
    double UsedFraction,
    double GameShelfFraction);

public sealed record GameStorageRow(
    string GameId,
    string Title,
    string DriveRoot,
    string InstallDirectory,
    string? CoverImagePath,
    long SizeBytes,
    DateTime? SizeScannedUtc,
    DateTime? LastPlayedUtc,
    CompletionStatus CompletionStatus,
    bool IsArchived,
    bool IsSpaceSaverCandidate,
    string? SpaceSaverReason);

public sealed record StorageSpaceInsight(
    int CandidateGameCount,
    long ReclaimableBytes,
    string Headline,
    string DetailText);

public sealed record StorageRadarReport(
    IReadOnlyList<DriveFootprintInfo> Drives,
    IReadOnlyList<GameStorageRow> Games,
    StorageSpaceInsight? PrimaryInsight,
    long TotalLibraryBytes,
    int ScannedGameCount,
    int UnscannedGameCount);

// ==================== DEEP TRAY HIBERNATION TELEMETRY ====================

public sealed record MemoryHibernationMetrics(
    bool IsHibernated,
    int LiveTrackedImagesDetached,
    int ParticipantsHibernated,
    long WorkingSetBeforeBytes,
    long WorkingSetAfterBytes,
    DateTime? LastHibernatedUtc);
