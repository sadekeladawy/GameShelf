using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Pure, offline Backlog Compass engine:
/// - Computes story completion progress from real playtime vs GameMeta Time-to-Beat.
/// - Evaluates smart backlog filters (Playing Now, Up Next, Almost Done, Dusty Shelf, Archived).
/// - Manages Play Queue ordering cleanly.
/// </summary>
public sealed class BacklogCompassService
{
    public const int DustyShelfDaysThreshold = 60;
    public const double AlmostDoneMaxRemainingHours = 4.0;

    public static string FormatStatusLabel(CompletionStatus status) => status switch
    {
        CompletionStatus.PlayingNow => "Playing now",
        CompletionStatus.UpNext => "Up next",
        CompletionStatus.OnHold => "On hold",
        CompletionStatus.Beaten => "Beaten",
        CompletionStatus.Completed100 => "100% completed",
        CompletionStatus.Endless => "Endless",
        CompletionStatus.Dropped => "Dropped",
        _ => "Not set"
    };

    /// <summary>
    /// Computes an understated Time-to-Beat story progress bar for a game.
    /// Returns null gracefully for Endless games or when no Time-to-Beat metadata is available.
    /// </summary>
    public static StoryProgressInfo? ComputeStoryProgress(Game game, GameMeta? meta)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (game.CompletionStatus == CompletionStatus.Endless || meta is null || meta.IsFailureRecord)
        {
            return null;
        }

        // Prefer Normal (main story / main+extras); if already Beaten and Full (completionist) exists, show 100% progress.
        int? targetSeconds = game.CompletionStatus == CompletionStatus.Beaten && meta.TimeToBeatFullSeconds is > 0
            ? meta.TimeToBeatFullSeconds
            : (meta.TimeToBeatNormalSeconds is > 0 ? meta.TimeToBeatNormalSeconds : meta.TimeToBeatFullSeconds);

        if (targetSeconds is not > 0)
        {
            return null;
        }

        double targetHours = targetSeconds.Value / 3600.0;
        double playedHours = Math.Max(0.0, game.TotalPlaytimeSeconds / 3600.0);
        double fraction = Math.Clamp(playedHours / targetHours, 0.0, 1.0);
        int percent = (int)Math.Round(fraction * 100.0);
        double remainingHours = Math.Max(0.0, targetHours - playedHours);

        string targetLabel = game.CompletionStatus == CompletionStatus.Beaten && meta.TimeToBeatFullSeconds == targetSeconds
            ? "100% completion"
            : "main story";

        string summary;
        if (game.CompletionStatus == CompletionStatus.Completed100)
        {
            summary = $"100% completed · {playedHours:0.#}h played";
            fraction = 1.0;
            percent = 100;
            remainingHours = 0;
        }
        else if (remainingHours <= 0.1)
        {
            summary = $"~100% of {targetLabel} ({targetHours:0.#}h est.)";
        }
        else
        {
            string remText = remainingHours < 1.0
                ? $"~{Math.Max(5, (int)Math.Round(remainingHours * 60))}m remaining"
                : $"~{remainingHours:0.#}h remaining";
            summary = $"~{percent}% of {targetLabel} · {remText}";
        }

        bool almostDone = !game.IsArchived &&
                          game.CompletionStatus is CompletionStatus.PlayingNow or CompletionStatus.OnHold &&
                          remainingHours > 0.0 &&
                          remainingHours < AlmostDoneMaxRemainingHours;

        return new StoryProgressInfo(
            Fraction: fraction,
            Percent: percent,
            PlayedHours: playedHours,
            TargetHours: targetHours,
            RemainingHours: remainingHours,
            SummaryText: summary,
            IsAlmostDone: almostDone);
    }

    public static bool IsPlayingNow(Game game) =>
        !game.IsArchived && game.CompletionStatus == CompletionStatus.PlayingNow;

    public static bool IsInUpNextQueue(Game game) =>
        !game.IsArchived && (game.PlayQueueOrder.HasValue || game.CompletionStatus == CompletionStatus.UpNext);

    public static bool IsAlmostDone(Game game, GameMeta? meta)
    {
        var progress = ComputeStoryProgress(game, meta);
        return progress?.IsAlmostDone == true;
    }

    public static bool IsDustyShelf(Game game, DateTime utcNow) =>
        game.IsInstalled &&
        !game.IsArchived &&
        game.TotalPlaytimeSeconds <= 0 &&
        game.ImportedPlaytimeSeconds <= 0 &&
        !game.LastPlayedUtc.HasValue &&
        (utcNow - game.AddedUtc).TotalDays >= DustyShelfDaysThreshold;

    public static IReadOnlyList<Game> GetOrderedPlayQueue(IEnumerable<Game> games)
    {
        return games
            .Where(static g => !g.IsArchived && (g.PlayQueueOrder.HasValue || g.CompletionStatus == CompletionStatus.UpNext))
            .OrderBy(static g => g.PlayQueueOrder ?? int.MaxValue)
            .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<string> BuildReorderedQueue(IReadOnlyList<string> currentOrderedIds, string gameId, int delta)
    {
        var list = currentOrderedIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int idx = list.FindIndex(id => string.Equals(id, gameId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return list;

        int target = Math.Clamp(idx + delta, 0, list.Count - 1);
        if (target == idx) return list;

        var item = list[idx];
        list.RemoveAt(idx);
        list.Insert(target, item);
        return list;
    }
}
