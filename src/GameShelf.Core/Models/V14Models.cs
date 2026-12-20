namespace GameShelf.Core.Models;

public sealed class GameCollection
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public AccentColorPreset ColorPreset { get; set; } = AccentColorPreset.Coral;
    public string IconGlyph { get; set; } = "\uE7FC";
    public int SortOrder { get; set; }
    public bool PinnedToHome { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public GameCollection Clone() => new()
    {
        Id = Id,
        Name = Name,
        ColorPreset = ColorPreset,
        IconGlyph = IconGlyph,
        SortOrder = SortOrder,
        PinnedToHome = PinnedToHome,
        CreatedAtUtc = CreatedAtUtc
    };
}

public sealed record CollectionMembership(string CollectionId, string GameId, DateTime AddedAtUtc);

public sealed class PlaySession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
    public DateTime? LastHeartbeatAtUtc { get; set; }
    public long DurationSeconds { get; set; }
    public string LaunchSource { get; set; } = "MainWindow";

    // v2.1.0 Zero-overlay Session Health Pulse aggregates (null when unsampled)
    public long? PeakGameRamBytes { get; set; }
    public long? AvgGameRamBytes { get; set; }
    public int? PeakSystemRamPercent { get; set; }
    public bool HadMemoryPressure { get; set; }

    public bool IsLegacy => string.Equals(LaunchSource, "Legacy", StringComparison.OrdinalIgnoreCase);
    public bool IsOpen => !EndedAtUtc.HasValue;
}

public sealed record CollectionIconOption(string Name, string Glyph);

public static class CollectionIconCatalog
{
    public static IReadOnlyList<CollectionIconOption> BuiltInIcons { get; } =
    [
        new("Controller", "\uE7FC"),
        new("Racing", "\uE804"),
        new("Friends", "\uE716"),
        new("Star", "\uE734"),
        new("Heart", "\uEB52"),
        new("Flag", "\uE7C1"),
        new("Compass", "\uE707"),
        new("Rocket", "\uE724"),
        new("Puzzle", "\uEA86"),
        new("Shield", "\uE83D"),
        new("Music", "\uE8D6"),
        new("Clock", "\uE823"),
        new("Folder", "\uE8B7"),
        new("Bookmark", "\uE8A4"),
        new("Globe", "\uE774"),
        new("Bolt", "\uE945"),
        new("Trophy", "\uE789"),
        new("Tag", "\uE8EC"),
        new("Layers", "\uE81E"),
        new("Target", "\uE702"),
        new("Display", "\uE7F4"),
        new("Sparkle", "\uE819"),
        new("Flame", "\uEA80"),
        new("Archive", "\uE7B8")
    ];
}

public sealed record PlaytimeDayBucket(
    DateTime DateLocal,
    string Label,
    string TooltipDate,
    long DurationSeconds,
    bool IsToday);

public sealed record MostPlayedGameEntry(
    string GameId,
    string Title,
    string PlatformLabel,
    string? CoverImagePath,
    long DurationSeconds,
    double RelativeFraction);

public sealed record BreakdownSlice(
    string Label,
    long DurationSeconds,
    double Fraction,
    string ColorHex);

public sealed record RecentSessionEntry(
    string SessionId,
    string GameId,
    string GameTitle,
    string? CoverImagePath,
    DateTime StartedAtUtc,
    long DurationSeconds,
    string LaunchSource);

public sealed class PlaytimeStatsSnapshot
{
    public StatsRange Range { get; init; }
    public long TotalSeconds { get; init; }
    public long ImportedTotalSeconds { get; init; }
    public int GamesPlayedCount { get; init; }
    public int SessionCount { get; init; }
    public long LongestSessionSeconds { get; init; }
    public long AverageSessionSeconds { get; init; }
    public int CurrentStreakDays { get; init; }
    public bool HasAnyData => TotalSeconds > 0 || SessionCount > 0;
    public bool HasImportedPlaytime => ImportedTotalSeconds > 0;

    public IReadOnlyList<PlaytimeDayBucket> PlaytimeByDay { get; init; } = Array.Empty<PlaytimeDayBucket>();
    public IReadOnlyList<MostPlayedGameEntry> MostPlayed { get; init; } = Array.Empty<MostPlayedGameEntry>();
    public IReadOnlyList<BreakdownSlice> TimeBySource { get; init; } = Array.Empty<BreakdownSlice>();
    public IReadOnlyList<BreakdownSlice> TimeByCollection { get; init; } = Array.Empty<BreakdownSlice>();
    public IReadOnlyList<RecentSessionEntry> RecentSessions { get; init; } = Array.Empty<RecentSessionEntry>();
}

public sealed class GamePlaytimeSummary
{
    public long TotalSeconds { get; init; }
    public long ImportedSeconds { get; init; }
    public string? ImportedSource { get; init; }
    public bool PlaytimeLocked { get; init; }
    public int SessionCount { get; init; }
    public DateTime? FirstPlayedUtc { get; init; }
    public IReadOnlyList<PlaytimeDayBucket> Last7Days { get; init; } = Array.Empty<PlaytimeDayBucket>();
    public IReadOnlyList<GameSessionListEntry> SessionEntries { get; init; } = Array.Empty<GameSessionListEntry>();
    public GameRamFootprintStats? RamFootprint { get; init; }
}
