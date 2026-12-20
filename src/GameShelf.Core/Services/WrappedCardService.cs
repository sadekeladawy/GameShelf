using System.Globalization;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Pure local recap computation engine for "GameShelf Wrapped" (Feature 5).
/// Computes Top 3 games, total hours, sessions, longest streak, games beaten, and featured favorite screenshot
/// for This Month, Last Month, This Year, or All Time — 100% offline.
/// </summary>
public sealed class WrappedCardService
{
    public WrappedSummaryData BuildSummary(
        WrappedPeriod period,
        IReadOnlyList<Game> games,
        IReadOnlyList<PlaySession> sessions,
        IReadOnlyList<GameScreenshotEntry>? favoriteScreenshots = null,
        DateTime? nowLocalOverride = null)
    {
        var nowLocal = nowLocalOverride ?? DateTime.Now;
        var (startLocal, endLocal, periodTitle, dateRangeSubtitle) = ResolveWindow(period, nowLocal);

        var gamesById = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in games) gamesById[g.Id] = g;

        var secondsByGame = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var activeDays = new HashSet<DateOnly>();
        int sessionCount = 0;
        long totalSeconds = 0;

        foreach (var s in sessions)
        {
            if (s.IsOpen || s.DurationSeconds <= 0) continue;

            if (period != WrappedPeriod.AllTime)
            {
                if (s.IsLegacy) continue;
                var localStart = s.StartedAtUtc.ToLocalTime();
                if (localStart < startLocal || localStart >= endLocal) continue;
                activeDays.Add(DateOnly.FromDateTime(localStart));
                sessionCount++;
            }
            else
            {
                if (!s.IsLegacy)
                {
                    activeDays.Add(DateOnly.FromDateTime(s.StartedAtUtc.ToLocalTime()));
                    sessionCount++;
                }
            }

            totalSeconds += s.DurationSeconds;
            secondsByGame.TryGetValue(s.GameId, out long prev);
            secondsByGame[s.GameId] = prev + s.DurationSeconds;
        }

        // For AllTime, also include imported/baseline playtime (matching StatsView / PlaytimeStatsService)
        if (period == WrappedPeriod.AllTime)
        {
            foreach (var g in games)
            {
                if (g.ImportedPlaytimeSeconds <= 0) continue;
                totalSeconds += g.ImportedPlaytimeSeconds;
                secondsByGame.TryGetValue(g.Id, out long prev);
                secondsByGame[g.Id] = prev + g.ImportedPlaytimeSeconds;
            }
        }

        var topGames = secondsByGame
            .Where(kv => kv.Value > 0 && gamesById.ContainsKey(kv.Key))
            .OrderByDescending(static kv => kv.Value)
            .Take(3)
            .Select((kv, idx) =>
            {
                var g = gamesById[kv.Key];
                return new WrappedTopGameEntry(
                    Rank: idx + 1,
                    GameId: g.Id,
                    Title: g.Title,
                    CoverImagePath: g.CoverImagePath,
                    DurationSeconds: kv.Value,
                    DurationText: FormatDurationCompact(kv.Value));
            })
            .ToList();

        int longestStreak = ComputeLongestStreak(activeDays);

        int gamesBeaten = games.Count(g =>
        {
            if (g.CompletionStatus is not (CompletionStatus.Beaten or CompletionStatus.Completed100)) return false;
            if (period == WrappedPeriod.AllTime) return true;
            var updatedLocal = (g.LastPlayedUtc ?? g.UpdatedUtc).ToLocalTime();
            return updatedLocal >= startLocal && updatedLocal < endLocal;
        });

        // Featured screenshot: prefer favorite screenshot from top game -> any favorite screenshot -> top game hero/cover
        string? featuredPath = null;
        string? featuredTitle = null;

        if (favoriteScreenshots is { Count: > 0 })
        {
            var validFavs = favoriteScreenshots
                .Where(static s => !string.IsNullOrWhiteSpace(s.FilePath) && File.Exists(s.FilePath))
                .ToList();

            var topGameId = topGames.FirstOrDefault()?.GameId;
            var chosen = (topGameId is not null
                    ? validFavs.FirstOrDefault(s => string.Equals(s.GameId, topGameId, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? validFavs.FirstOrDefault(s =>
                    period == WrappedPeriod.AllTime ||
                    (s.CapturedAtUtc.ToLocalTime() >= startLocal && s.CapturedAtUtc.ToLocalTime() < endLocal))
                ?? validFavs.FirstOrDefault();

            if (chosen is not null)
            {
                featuredPath = chosen.FilePath;
                if (gamesById.TryGetValue(chosen.GameId, out var fg)) featuredTitle = fg.Title;
            }
        }

        if (featuredPath is null && topGames.Count > 0 && gamesById.TryGetValue(topGames[0].GameId, out var topG))
        {
            if (!string.IsNullOrWhiteSpace(topG.BackgroundImagePath) && File.Exists(topG.BackgroundImagePath))
            {
                featuredPath = topG.BackgroundImagePath;
                featuredTitle = topG.Title;
            }
            else if (!string.IsNullOrWhiteSpace(topG.CoverImagePath) && File.Exists(topG.CoverImagePath))
            {
                featuredPath = topG.CoverImagePath;
                featuredTitle = topG.Title;
            }
        }

        return new WrappedSummaryData(
            Period: period,
            PeriodTitle: periodTitle,
            DateRangeSubtitle: dateRangeSubtitle,
            TotalSeconds: totalSeconds,
            TotalHoursText: FormatHoursHeadline(totalSeconds),
            SessionCount: sessionCount,
            GamesPlayedCount: secondsByGame.Count(static kv => kv.Value > 0),
            LongestStreakDays: longestStreak,
            GamesBeatenCount: gamesBeaten,
            TopGames: topGames,
            FeaturedScreenshotPath: featuredPath,
            FeaturedGameTitle: featuredTitle);
    }

    private static (DateTime StartLocal, DateTime EndLocal, string Title, string RangeSubtitle) ResolveWindow(
        WrappedPeriod period,
        DateTime nowLocal)
    {
        var ci = CultureInfo.CurrentCulture;
        return period switch
        {
            WrappedPeriod.ThisMonth => (
                new DateTime(nowLocal.Year, nowLocal.Month, 1),
                new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(1),
                $"{nowLocal.ToString("MMMM yyyy", ci)} Wrapped",
                $"{new DateTime(nowLocal.Year, nowLocal.Month, 1).ToString("MMM d", ci)} – {nowLocal.ToString("MMM d, yyyy", ci)}"),

            WrappedPeriod.LastMonth => (
                new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(-1),
                new DateTime(nowLocal.Year, nowLocal.Month, 1),
                $"{new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(-1).ToString("MMMM yyyy", ci)} Wrapped",
                new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(-1).ToString("MMMM yyyy", ci)),

            WrappedPeriod.ThisYear => (
                new DateTime(nowLocal.Year, 1, 1),
                new DateTime(nowLocal.Year + 1, 1, 1),
                $"{nowLocal.Year} Wrapped",
                $"Jan 1 – {nowLocal.ToString("MMM d, yyyy", ci)}"),

            _ => (
                DateTime.MinValue,
                DateTime.MaxValue,
                "All-Time Wrapped",
                "Complete GameShelf journey")
        };
    }

    private static int ComputeLongestStreak(HashSet<DateOnly> days)
    {
        if (days.Count == 0) return 0;
        var sorted = days.OrderBy(static d => d).ToList();
        int longest = 1;
        int current = 1;

        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].DayNumber - sorted[i - 1].DayNumber == 1)
            {
                current++;
                if (current > longest) longest = current;
            }
            else
            {
                current = 1;
            }
        }

        return longest;
    }

    public static string FormatHoursHeadline(long totalSeconds)
    {
        if (totalSeconds <= 0) return "0 hrs";
        if (totalSeconds < 3600)
        {
            int mins = Math.Max(1, (int)Math.Round(totalSeconds / 60.0));
            return $"{mins} min";
        }
        double hrs = totalSeconds / 3600.0;
        return hrs >= 100 ? $"{Math.Round(hrs):0} hrs" : $"{hrs:0.0} hrs";
    }

    public static string FormatDurationCompact(long seconds)
    {
        if (seconds < 3600)
        {
            int mins = Math.Max(1, (int)Math.Round(seconds / 60.0));
            return $"{mins} min";
        }
        double hrs = seconds / 3600.0;
        return hrs >= 10 ? $"{hrs:0.0} h" : $"{hrs:0.0} h";
    }
}
