namespace GameShelf.Core.Models;

// ==================== v2.2.0 SMART BACKGROUND APP SWEEPER ("FOCUS SWEEP") ====================

public enum BackgroundSweepMode
{
    /// <summary>Sends WM_CLOSE only. Leaves apps open if they prompt for unsaved work or hide in tray.</summary>
    SafeGracefulOnly = 0,

    /// <summary>Sends WM_CLOSE first; then closes remaining non-windowed user tray/background processes. Still NEVER force-kills any process with a visible window.</summary>
    IncludeTrayBackgroundApps = 1
}

public enum BackgroundSweepOverride
{
    UseGlobal = 0,
    ForceDisable = 1,
    ForceEnable = 2
}

public enum SweepProtectionStatus
{
    WillClose = 0,
    ProtectedSystem = 1,
    ProtectedHardware = 2,
    ProtectedPlatform = 3,
    ProtectedUserException = 4,
    ProtectedCompanion = 5,
    ProtectedSelfOrTarget = 6
}

public sealed record RunningProcessSnapshot(
    int ProcessId,
    int SessionId,
    string ProcessName,
    string? ExecutablePath,
    string? ProductName,
    string? FileDescription,
    long WorkingSetBytes,
    bool HasVisibleMainWindow);

public sealed record RunningAppGroup(
    string GroupKey,
    string FriendlyName,
    string ProcessName,
    string? ExecutablePath,
    int ProcessCount,
    long TotalWorkingSetBytes,
    bool HasVisibleWindow,
    SweepProtectionStatus Status,
    string StatusReason,
    string? MatchedUserException,
    IReadOnlyList<int> ProcessIds,
    IReadOnlyList<RunningProcessSnapshot> Processes);

public sealed record BackgroundSweepPreview(
    IReadOnlyList<RunningAppGroup> WillClose,
    IReadOnlyList<RunningAppGroup> Protected,
    long EstimatedRamToFreeBytes,
    DateTime CapturedAtUtc)
{
    public int WillCloseCount => WillClose.Count;
    public int ProtectedCount => Protected.Count;
}

public sealed record BackgroundSweepExecutionResult(
    bool WasEnabled,
    int ClosedAppCount,
    int ClosedProcessCount,
    int SkippedUnsavedWindowCount,
    long EstimatedRamFreedBytes,
    IReadOnlyList<string> ClosedAppNames,
    IReadOnlyList<string> RelaunchExecutablePaths);

public sealed record PreLaunchRitualResult(
    bool RitualApplied,
    BackgroundSweepExecutionResult? SweepResult,
    bool QuietModeActive);
