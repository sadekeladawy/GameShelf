namespace GameShelf.Core.Models;

public enum PlayBudgetNotificationStyle
{
    Toast = 0,
    PillOnly = 1,
    Silent = 2
}

public enum CrashConfidence
{
    Possible = 0,
    Likely = 1,
    High = 2
}

public enum CrashActionKind
{
    RunAsAdministrator = 0,
    UnblockFile = 1,
    OpenOfficialLink = 2,
    VerifySteamFiles = 3,
    OpenInstallFolder = 4,
    LocateExecutable = 5,
    Dismiss = 6,
    OpenLaunchRitual = 7,
    OpenFocusSweepSettings = 8
}

public enum SessionEstimateSource
{
    RoughGuess = 0,
    GameInfo = 1,
    YourPlay = 2,
    ManualOverride = 3
}

public enum SessionEstimateConfidence
{
    Possible = 0,
    Likely = 1,
    High = 2
}

public enum GameInfoServiceStatus
{
    Connected = 0,
    PartialSteamOnly = 1,
    Offline = 2
}

public sealed class GameMeta
{
    public string GameId { get; set; } = string.Empty;
    public List<string> Genres { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public List<string> Modes { get; set; } = new();
    public int? TimeToBeatFastSeconds { get; set; }
    public int? TimeToBeatNormalSeconds { get; set; }
    public int? TimeToBeatFullSeconds { get; set; }
    public int? EstSessionMinMinutes { get; set; }
    public int? EstSessionMaxMinutes { get; set; }
    /// <summary>Source tag: "steam", "igdb", "steam+igdb", "failed", or "".</summary>
    public string MetaSource { get; set; } = string.Empty;
    public DateTime FetchedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsFailureRecord => string.Equals(MetaSource, "failed", StringComparison.OrdinalIgnoreCase);

    public bool HasUsableOnlineEstimate =>
        !IsFailureRecord &&
        !string.IsNullOrWhiteSpace(MetaSource) &&
        EstSessionMinMinutes is > 0 &&
        EstSessionMaxMinutes is > 0;
}

public sealed record FitMyTimeSourceCoverage(
    int YourPlayCount,
    int GameInfoCount,
    int RoughGuessCount,
    int ManualOverrideCount = 0)
{
    public string SummaryText =>
        $"{YourPlayCount + ManualOverrideCount} from your play  ·  {GameInfoCount} from game info  ·  {RoughGuessCount} rough guess";
}

public sealed record FitMyTimeSuggestion(
    Game Game,
    double Score,
    int EstimatedSessionMinutes,
    int? P25Minutes,
    int? P75Minutes,
    int SessionCount,
    bool HasSufficientData,
    bool UsesManualOverride,
    bool UsuallyPlaysLonger,
    string PrimaryReason,
    string? SecondaryReason,
    string? LatestNoteText,
    string? BadgeText,
    SessionEstimateSource EstimateSource = SessionEstimateSource.RoughGuess,
    SessionEstimateConfidence EstimateConfidence = SessionEstimateConfidence.Possible,
    int EstimatedMinMinutes = 30,
    int EstimatedMaxMinutes = 60,
    string SourceLabel = "Rough guess");

public sealed record FitMyTimeResult(
    int RequestedMinutes,
    IReadOnlyList<FitMyTimeSuggestion> Suggestions,
    bool HasAnySessionHistory,
    bool UsedGlobalFallback,
    int GlobalMedianMinutes,
    string? GuidanceMessage);

public sealed record PlayBudgetProgress(
    bool IsEnabled,
    bool IsTurnedOffThisWeek,
    bool IsSnoozed,
    string WeekKey,
    DateTime WeekStartLocal,
    DateTime WeekEndLocal,
    double WeeklyPlayedHours,
    double WeeklyTargetHours,
    double WeeklyFraction,
    double? DailyPlayedHours,
    double? DailyLimitHours,
    double? DailyFraction,
    string SummaryText,
    string ShortHomeText,
    string RemainingText);

public sealed record PlayBudgetReminderEvent(
    string WeekKey,
    string ThresholdKey,
    int ThresholdPercent,
    string Headline,
    string Message,
    string? StopPointHint,
    double WeeklyPlayedHours,
    double WeeklyTargetHours,
    bool IsDailyLimit);

public sealed record CrashEventLogHit(
    int EventId,
    string ProviderName,
    DateTime TimeCreatedUtc,
    string? FaultingApplicationPath,
    string? FaultingModuleName,
    string? ExceptionCodeHex,
    string RawSummary);

public sealed record CrashActionSuggestion(
    string Label,
    CrashActionKind Kind,
    string? TargetUrlOrParam = null,
    string? Explanation = null);

public sealed record CrashCauseAssessment(
    string DiagnosisKey,
    string Title,
    string PlainExplanation,
    CrashConfidence Confidence,
    IReadOnlyList<CrashActionSuggestion> Actions);

public sealed class CrashIncidentDetails
{
    public string GameTitle { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public long SessionSeconds { get; set; }
    public bool LaunchedViaUri { get; set; }
    public string? LaunchFailureError { get; set; }
    public int? LaunchFailureWin32Code { get; set; }
    public int? EventId { get; set; }
    public DateTime? EventTimeUtc { get; set; }
    public string? FaultingApplicationPath { get; set; }
    public string? EventLogSummary { get; set; }
    public bool ExecutableExists { get; set; } = true;
    public bool WorkingDirectoryExists { get; set; } = true;
    public bool RequiresElevation { get; set; }
    public bool LauncherIsElevated { get; set; }
    public bool HasZoneIdentifier { get; set; }
    public string? BitnessHint { get; set; }
    public List<string> MissingRuntimeDlls { get; set; } = new();
    public long? FreeDiskSpaceBytes { get; set; }
    public string? DriveName { get; set; }
    // v2.1.0 Session Health Pulse telemetry captured during the crashed session
    public long? PeakGameRamBytes { get; set; }
    public long? AvgGameRamBytes { get; set; }
    public int? PeakSystemRamPercent { get; set; }
    public int? LastSystemRamPercent { get; set; }
    public bool HadMemoryPressure { get; set; }
    public string PrimaryTitle { get; set; } = string.Empty;
    public string PlainSummary { get; set; } = string.Empty;
    public List<CrashCauseAssessment> AllCauses { get; set; } = new();
    public List<CrashActionSuggestion> RecommendedActions { get; set; } = new();
}

public sealed class CrashReport
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
    public int? ExitCode { get; set; }
    public string? FaultingModule { get; set; }
    public string? ExceptionCode { get; set; }
    public string DiagnosisKey { get; set; } = "unknown_crash";
    public CrashConfidence Confidence { get; set; } = CrashConfidence.Possible;
    public string DetailsJson { get; set; } = "{}";
}
