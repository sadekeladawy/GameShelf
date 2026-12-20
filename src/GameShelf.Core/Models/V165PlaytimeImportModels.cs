namespace GameShelf.Core.Models;

public enum PlaytimeImportSourceKind
{
    Steam = 0,
    GogGalaxy = 1,
    Playnite = 2,
    WindowsHistory = 3
}

public enum PlaytimeConflictStrategy
{
    /// <summary>Default: keep whichever total is higher, never lower automatically, skip manually locked games.</summary>
    KeepHigher = 0,
    /// <summary>Use the imported source's value (even if lower than current); respects playtime_locked unless ReplaceManualValues is true.</summary>
    UseSourceValue = 1,
    /// <summary>Explicitly skip any game where playtime_locked = true (same as KeepHigher for unlocked games).</summary>
    SkipManual = 2
}

public sealed record SteamAccountOption(
    string AccountId3,
    string SteamId64,
    string PersonaName,
    string AccountName,
    bool IsMostRecent,
    string LocalConfigPath)
{
    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(PersonaName)
            ? (IsMostRecent ? $"{PersonaName} ({AccountId3}) · Recent" : $"{PersonaName} ({AccountId3})")
            : (IsMostRecent ? $"Account {AccountId3} · Recent" : $"Account {AccountId3}");

    public override string ToString() => DisplayLabel;
}

public sealed record PlaytimeImportMatch(
    string GameId,
    PlaytimeImportSourceKind SourceKind,
    string SourceLabel,
    long SourcePlaytimeSeconds,
    DateTime? SourceLastPlayedUtc,
    bool IsEstimate,
    string? MatchReason = null);

public sealed class PlaytimeSourceProbeResult
{
    public PlaytimeImportSourceKind SourceKind { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public bool IsFound { get; init; }
    public string StatusText { get; init; } = "Not found";
    public string? DetailMessage { get; init; }
    public string? ErrorMessage { get; init; }
    public bool CanRetryLater { get; init; }
    public bool IsEstimate { get; init; }
    public IReadOnlyList<SteamAccountOption> SteamAccounts { get; init; } = Array.Empty<SteamAccountOption>();
    public string? SelectedSteamAccountId { get; init; }
    public IReadOnlyList<PlaytimeImportMatch> Matches { get; init; } = Array.Empty<PlaytimeImportMatch>();

    public int MatchedGameCount => Matches.Count;
    public long TotalFoundSeconds => Matches.Sum(static m => m.SourcePlaytimeSeconds);
}

public sealed class PlaytimeImportPreviewItem
{
    public required string GameId { get; init; }
    public required string GameTitle { get; init; }
    public string? CoverImagePath { get; init; }
    public PlaytimeImportSourceKind SourceKind { get; init; }
    public required string SourceLabel { get; init; }
    public bool IsEstimate { get; init; }
    public bool IsManualLocked { get; init; }
    public long CurrentTotalSeconds { get; init; }
    public long TrackedSessionSeconds { get; init; }
    public long FoundPlaytimeSeconds { get; init; }
    public long ResultingTotalSeconds { get; init; }
    public long ResultingImportedSeconds { get; init; }
    public DateTime? SourceLastPlayedUtc { get; init; }
    public bool WillChange { get; init; }
    public bool IsSelected { get; set; } = true;
    public string? NoteText { get; init; }
}

public sealed class PlaytimeImportPreview
{
    public IReadOnlyList<PlaytimeSourceProbeResult> Sources { get; init; } = Array.Empty<PlaytimeSourceProbeResult>();
    public IReadOnlyList<PlaytimeImportPreviewItem> Items { get; init; } = Array.Empty<PlaytimeImportPreviewItem>();
    public PlaytimeConflictStrategy Strategy { get; init; }
    public bool ReplaceManualValues { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public int MatchedGamesCount => Items.Count;
    public long TotalResultingSeconds => Items.Where(static i => i.IsSelected).Sum(static i => i.ResultingTotalSeconds);
    public long TotalFoundSeconds => Items.Where(static i => i.IsSelected).Sum(static i => i.FoundPlaytimeSeconds);
}

public sealed class PlaytimeImportApplyResult
{
    public int UpdatedGamesCount { get; init; }
    public int SkippedLockedCount { get; init; }
    public int SkippedLowerCount { get; init; }
    public int UnchangedCount { get; init; }
    public long TotalImportedSecondsApplied { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public DateTime CompletedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record GameSessionListEntry(
    string EntryId,
    bool IsImportedBaseline,
    string Label,
    string? SourceTag,
    DateTime? TimestampUtc,
    long DurationSeconds,
    string LaunchSource);
