using System.Globalization;
using System.Text;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Pure offline playtime statistics aggregator and CSV exporter.
/// Computes summary KPIs, daily/monthly bar buckets, most-played rankings, source/collection
/// breakdowns, streaks, and per-game details summaries.
/// </summary>
public sealed class PlaytimeStatsService
{
    private static readonly string[] SourcePalette =
    [
        "#FF8A5C", // Warm Coral
        "#58A6FF", // Ocean Blue
        "#52D19A", // Aurora Green
        "#B084F5", // Soft Violet
        "#F0B462", // Amber
        "#D9577C", // Rose
        "#4ECDC4", // Teal
        "#95A3B3"  // Slate
    ];

    public PlaytimeStatsSnapshot BuildSnapshot(
        IReadOnlyList<Game> games,
        IReadOnlyList<PlaySession> allSessions,
        IReadOnlyList<GameCollection> collections,
        IReadOnlyList<CollectionMembership> memberships,
        StatsRange range,
        DateTime? nowLocalOverride = null)
    {
        var nowLocal = nowLocalOverride ?? DateTime.Now;
        var todayLocal = nowLocal.Date;
        var gamesById = games.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);

        // Determine inclusive local start boundary for the requested range
        DateTime? rangeStartLocal = range switch
        {
            StatsRange.ThisWeek => todayLocal.AddDays(-6),
            StatsRange.ThisMonth => todayLocal.AddDays(-29),
            StatsRange.ThisYear => new DateTime(todayLocal.Year, 1, 1),
            _ => null
        };

        // Real (non-legacy) completed sessions inside range
        var realSessionsInRange = allSessions
            .Where(static s => !s.IsLegacy && s.DurationSeconds > 0 && s.EndedAtUtc.HasValue)
            .Where(s =>
            {
                if (!rangeStartLocal.HasValue) return true;
                return s.StartedAtUtc.ToLocalTime().Date >= rangeStartLocal.Value;
            })
            .ToList();

        // Per-game totals in range: start with real sessions
        var gameSecondsMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in realSessionsInRange)
        {
            gameSecondsMap[s.GameId] = gameSecondsMap.TryGetValue(s.GameId, out var cur)
                ? cur + s.DurationSeconds
                : s.DurationSeconds;
        }

        long importedTotalSeconds = 0;

        // Imported ("Before GameShelf") playtime counts ONLY in AllTime totals, Most played, Source, and Collection breakdowns.
        // It NEVER counts toward daily/monthly charts, weekly/monthly/yearly ranges, streaks, or avg/longest session!
        if (range == StatsRange.AllTime)
        {
            var legacyByGame = allSessions
                .Where(static s => s.IsLegacy && s.DurationSeconds > 0 && s.EndedAtUtc.HasValue)
                .GroupBy(static s => s.GameId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.Sum(static s => s.DurationSeconds), StringComparer.OrdinalIgnoreCase);

            foreach (var game in games)
            {
                long baseline = game.ImportedPlaytimeSeconds > 0
                    ? game.ImportedPlaytimeSeconds
                    : (legacyByGame.TryGetValue(game.Id, out var leg) ? leg : 0);

                gameSecondsMap.TryGetValue(game.Id, out var realForGame);

                if (baseline > 0)
                {
                    importedTotalSeconds += baseline;
                    gameSecondsMap[game.Id] = realForGame + baseline;
                }

                if (game.PlaytimeLocked && game.TotalPlaytimeSeconds >= 0 &&
                    game.TotalPlaytimeSeconds < (gameSecondsMap.TryGetValue(game.Id, out var combined) ? combined : 0))
                {
                    gameSecondsMap[game.Id] = game.TotalPlaytimeSeconds;
                }
            }

            // Include legacy sessions for any removed games not in gamesById
            foreach (var (gid, legSec) in legacyByGame)
            {
                if (!gamesById.ContainsKey(gid) && legSec > 0)
                {
                    importedTotalSeconds += legSec;
                    gameSecondsMap[gid] = gameSecondsMap.TryGetValue(gid, out var cur) ? cur + legSec : legSec;
                }
            }
        }

        long totalSeconds = gameSecondsMap.Values.Where(static v => v > 0).Sum();
        int gamesPlayed = gameSecondsMap.Count(static kv => kv.Value > 0);
        int sessionCount = realSessionsInRange.Count;
        long longestSession = realSessionsInRange.Count > 0 ? realSessionsInRange.Max(static s => s.DurationSeconds) : 0;
        long avgSession = sessionCount > 0 ? realSessionsInRange.Sum(static s => s.DurationSeconds) / sessionCount : 0;

        // Current consecutive-day play streak across ALL non-legacy sessions (never imported)
        int streakDays = ComputeCurrentStreakDays(allSessions, todayLocal);

        // Playtime by day/month chart buckets (real sessions ONLY; never imported)
        var dayBuckets = BuildTimeBuckets(realSessionsInRange, range, todayLocal);

        // Most played top 8 (includes imported baseline in AllTime)
        var perGameTotals = gameSecondsMap
            .Where(static kv => kv.Value > 0)
            .Select(static kv => (GameId: kv.Key, Seconds: kv.Value))
            .OrderByDescending(static x => x.Seconds)
            .Take(8)
            .ToList();

        long topGameSeconds = perGameTotals.Count > 0 ? perGameTotals[0].Seconds : 1;
        var mostPlayed = perGameTotals
            .Select(x =>
            {
                gamesById.TryGetValue(x.GameId, out var g);
                return new MostPlayedGameEntry(
                    GameId: x.GameId,
                    Title: g?.Title ?? "Removed Game",
                    PlatformLabel: g?.EffectiveSource ?? "Library",
                    CoverImagePath: g?.CoverImagePath,
                    DurationSeconds: x.Seconds,
                    RelativeFraction: Math.Clamp((double)x.Seconds / Math.Max(1, topGameSeconds), 0.04, 1.0));
            })
            .ToList();

        // Time by source (Steam, Epic, GOG, EA, Folder scan, Manual...)
        var sourceTotals = gameSecondsMap
            .Where(static kv => kv.Value > 0)
            .GroupBy(kv => gamesById.TryGetValue(kv.Key, out var g) ? g.EffectiveSource : "Other", StringComparer.OrdinalIgnoreCase)
            .Select(g => (Source: g.Key, Seconds: g.Sum(static kv => kv.Value)))
            .Where(static x => x.Seconds > 0)
            .OrderByDescending(static x => x.Seconds)
            .ToList();

        long sourceSum = Math.Max(1, sourceTotals.Sum(static x => x.Seconds));
        var timeBySource = sourceTotals
            .Select((x, idx) => new BreakdownSlice(
                Label: x.Source,
                DurationSeconds: x.Seconds,
                Fraction: (double)x.Seconds / sourceSum,
                ColorHex: SourcePalette[idx % SourcePalette.Length]))
            .ToList();

        // Time by user collection
        var membersByCollection = memberships
            .GroupBy(static m => m.CollectionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Select(static m => m.GameId).ToList(), StringComparer.OrdinalIgnoreCase);

        var colTotals = collections
            .Select(c =>
            {
                long sec = 0;
                if (membersByCollection.TryGetValue(c.Id, out var gids))
                {
                    foreach (var gid in gids)
                    {
                        if (gameSecondsMap.TryGetValue(gid, out var s)) sec += s;
                    }
                }
                return (Collection: c, Seconds: sec);
            })
            .Where(static x => x.Seconds > 0)
            .OrderByDescending(static x => x.Seconds)
            .ToList();

        long colMax = colTotals.Count > 0 ? colTotals[0].Seconds : 1;
        var timeByCollection = colTotals
            .Select(x => new BreakdownSlice(
                Label: x.Collection.Name,
                DurationSeconds: x.Seconds,
                Fraction: Math.Clamp((double)x.Seconds / Math.Max(1, colMax), 0.04, 1.0),
                ColorHex: AccentPresetToHex(x.Collection.ColorPreset)))
            .ToList();

        // Recent sessions (last 10 real sessions)
        var recentSessions = realSessionsInRange
            .OrderByDescending(static s => s.StartedAtUtc)
            .Take(10)
            .Select(s =>
            {
                gamesById.TryGetValue(s.GameId, out var g);
                return new RecentSessionEntry(
                    SessionId: s.Id,
                    GameId: s.GameId,
                    GameTitle: g?.Title ?? "Removed Game",
                    CoverImagePath: g?.CoverImagePath,
                    StartedAtUtc: s.StartedAtUtc,
                    DurationSeconds: s.DurationSeconds,
                    LaunchSource: s.LaunchSource);
            })
            .ToList();

        return new PlaytimeStatsSnapshot
        {
            Range = range,
            TotalSeconds = totalSeconds,
            ImportedTotalSeconds = importedTotalSeconds,
            GamesPlayedCount = gamesPlayed,
            SessionCount = sessionCount,
            LongestSessionSeconds = longestSession,
            AverageSessionSeconds = avgSession,
            CurrentStreakDays = streakDays,
            PlaytimeByDay = dayBuckets,
            MostPlayed = mostPlayed,
            TimeBySource = timeBySource,
            TimeByCollection = timeByCollection,
            RecentSessions = recentSessions
        };
    }

    public GamePlaytimeSummary BuildGameSummary(
        Game game,
        IReadOnlyList<PlaySession> gameSessions,
        DateTime? nowLocalOverride = null)
    {
        var todayLocal = (nowLocalOverride ?? DateTime.Now).Date;
        var completed = gameSessions.Where(static s => s.EndedAtUtc.HasValue && s.DurationSeconds > 0).ToList();
        var real = completed.Where(static s => !s.IsLegacy).ToList();

        long realTotal = real.Sum(static s => s.DurationSeconds);
        long legacyTotal = game.ImportedPlaytimeSeconds > 0
            ? 0
            : completed.Where(static s => s.IsLegacy).Sum(static s => s.DurationSeconds);
        long importedBaseline = game.ImportedPlaytimeSeconds > 0 ? game.ImportedPlaytimeSeconds : legacyTotal;

        long total = game.PlaytimeLocked
            ? Math.Max(0, game.TotalPlaytimeSeconds)
            : Math.Max(game.TotalPlaytimeSeconds, importedBaseline + realTotal);

        DateTime? firstPlayed = real.Count > 0
            ? real.Min(static s => s.StartedAtUtc)
            : (game.ImportedLastPlayedUtc ?? game.LastPlayedUtc);

        var last7 = BuildDailyBuckets(real, todayLocal.AddDays(-6), 7, todayLocal, shortDayLabel: true);

        // Session list: real tracked sessions (newest first) + ONE entry labeled "Imported" ("Before GameShelf") when baseline > 0
        var sessionEntries = new List<GameSessionListEntry>();
        foreach (var s in real.OrderByDescending(static s => s.StartedAtUtc).Take(20))
        {
            var localStart = s.StartedAtUtc.ToLocalTime();
            string label = $"{localStart.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)} · {localStart.ToString("t", CultureInfo.CurrentCulture)}";
            string? tag = string.Equals(s.LaunchSource, "external", StringComparison.OrdinalIgnoreCase)
                ? "External"
                : null;
            sessionEntries.Add(new GameSessionListEntry(
                EntryId: s.Id,
                IsImportedBaseline: false,
                Label: label,
                SourceTag: tag,
                TimestampUtc: s.StartedAtUtc,
                DurationSeconds: s.DurationSeconds,
                LaunchSource: s.LaunchSource));
        }

        if (importedBaseline > 0)
        {
            sessionEntries.Add(new GameSessionListEntry(
                EntryId: $"imported_{game.Id}",
                IsImportedBaseline: true,
                Label: "Imported",
                SourceTag: "Before GameShelf",
                TimestampUtc: game.ImportedLastPlayedUtc ?? game.ImportedAtUtc,
                DurationSeconds: importedBaseline,
                LaunchSource: game.ImportedSource ?? "Before GameShelf"));
        }

        return new GamePlaytimeSummary
        {
            TotalSeconds = total,
            ImportedSeconds = importedBaseline,
            ImportedSource = game.ImportedSource,
            PlaytimeLocked = game.PlaytimeLocked,
            SessionCount = real.Count,
            FirstPlayedUtc = firstPlayed,
            Last7Days = last7,
            SessionEntries = sessionEntries
        };
    }

    public async Task ExportToCsvAsync(
        string outputPath,
        IReadOnlyList<Game> games,
        IReadOnlyList<PlaySession> sessions,
        CancellationToken cancellationToken = default,
        IReadOnlyList<GameNote>? notes = null)
    {
        var gamesById = games.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);
        var notesBySession = (notes ?? Array.Empty<GameNote>())
            .Where(static n => !string.IsNullOrWhiteSpace(n.SessionId))
            .GroupBy(static n => n.SessionId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => string.Join(" | ", g.Select(static x => x.NoteText)), StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("SessionId,GameTitle,Source,StartedLocal,EndedLocal,DurationSeconds,DurationFormatted,LaunchSource,Note,ImportedPlaytimeSeconds,ImportedSource");

        foreach (var s in sessions.Where(static x => x.EndedAtUtc.HasValue && x.DurationSeconds > 0).OrderByDescending(static x => x.StartedAtUtc))
        {
            gamesById.TryGetValue(s.GameId, out var g);
            var title = g?.Title ?? "Unknown";
            var source = g?.EffectiveSource ?? "Unknown";
            var startLocal = s.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var endLocal = s.EndedAtUtc!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var formatted = FormatCompactDuration(s.DurationSeconds);
            notesBySession.TryGetValue(s.Id, out var noteText);

            sb.Append(CsvEscape(s.Id)).Append(',')
              .Append(CsvEscape(title)).Append(',')
              .Append(CsvEscape(source)).Append(',')
              .Append(CsvEscape(startLocal)).Append(',')
              .Append(CsvEscape(endLocal)).Append(',')
              .Append(s.DurationSeconds).Append(',')
              .Append(CsvEscape(formatted)).Append(',')
              .Append(CsvEscape(s.LaunchSource)).Append(',')
              .Append(CsvEscape(noteText)).Append(',')
              .Append(g?.ImportedPlaytimeSeconds ?? 0).Append(',')
              .AppendLine(CsvEscape(g?.ImportedSource));
        }

        // Include ONE "Before GameShelf" imported row per game that has imported playtime
        foreach (var g in games.Where(static x => x.ImportedPlaytimeSeconds > 0).OrderByDescending(static x => x.ImportedPlaytimeSeconds))
        {
            var ts = (g.ImportedLastPlayedUtc ?? g.ImportedAtUtc)?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty;
            var formatted = FormatCompactDuration(g.ImportedPlaytimeSeconds);

            sb.Append(CsvEscape($"imported_{g.Id}")).Append(',')
              .Append(CsvEscape(g.Title)).Append(',')
              .Append(CsvEscape(g.EffectiveSource)).Append(',')
              .Append(CsvEscape(ts)).Append(',')
              .Append(CsvEscape(ts)).Append(',')
              .Append(g.ImportedPlaytimeSeconds).Append(',')
              .Append(CsvEscape(formatted)).Append(',')
              .Append(CsvEscape("Before GameShelf")).Append(',')
              .Append(CsvEscape("Imported")).Append(',')
              .Append(g.ImportedPlaytimeSeconds).Append(',')
              .AppendLine(CsvEscape(g.ImportedSource ?? "Imported"));
        }

        // Also include standalone/manual notes not tied to a specific play session
        if (notes is { Count: > 0 })
        {
            foreach (var n in notes.Where(static x => string.IsNullOrWhiteSpace(x.SessionId)).OrderByDescending(static x => x.CreatedAtUtc))
            {
                gamesById.TryGetValue(n.GameId, out var g);
                var title = g?.Title ?? "Unknown";
                var source = g?.EffectiveSource ?? "Unknown";
                var createdLocal = n.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                sb.Append(CsvEscape($"note_{n.Id}")).Append(',')
                  .Append(CsvEscape(title)).Append(',')
                  .Append(CsvEscape(source)).Append(',')
                  .Append(CsvEscape(createdLocal)).Append(',')
                  .Append(CsvEscape(createdLocal)).Append(',')
                  .Append('0').Append(',')
                  .Append(CsvEscape("Note")).Append(',')
                  .Append(CsvEscape("Journal")).Append(',')
                  .Append(CsvEscape(n.NoteText)).Append(',')
                  .Append(g?.ImportedPlaytimeSeconds ?? 0).Append(',')
                  .AppendLine(CsvEscape(g?.ImportedSource));
            }
        }

        await File.WriteAllTextAsync(outputPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken)
            .ConfigureAwait(false);
    }

    public static string FormatCompactDuration(long totalSeconds)
    {
        if (totalSeconds <= 0) return "0 min";
        if (totalSeconds < 60) return "< 1 min";

        long totalMinutes = (long)Math.Round(totalSeconds / 60.0);
        long hours = totalMinutes / 60;
        long mins = totalMinutes % 60;

        if (hours == 0) return $"{mins} min";
        if (mins == 0) return $"{hours}h";
        return $"{hours}h {mins}m";
    }

    public static int ComputeCurrentStreakDays(IReadOnlyList<PlaySession> allSessions, DateTime todayLocal)
    {
        var activeDays = allSessions
            .Where(static s => !s.IsLegacy && s.EndedAtUtc.HasValue && s.DurationSeconds > 0)
            .Select(static s => s.StartedAtUtc.ToLocalTime().Date)
            .ToHashSet();

        if (activeDays.Count == 0) return 0;

        // Streak counts consecutive days ending today, or ending yesterday if user hasn't played yet today
        var cursor = activeDays.Contains(todayLocal)
            ? todayLocal
            : activeDays.Contains(todayLocal.AddDays(-1))
                ? todayLocal.AddDays(-1)
                : (DateTime?)null;

        if (!cursor.HasValue) return 0;

        int streak = 0;
        var day = cursor.Value;
        while (activeDays.Contains(day))
        {
            streak++;
            day = day.AddDays(-1);
        }

        return streak;
    }

    private static IReadOnlyList<PlaytimeDayBucket> BuildTimeBuckets(
        IReadOnlyList<PlaySession> realSessions,
        StatsRange range,
        DateTime todayLocal)
    {
        return range switch
        {
            StatsRange.ThisWeek => BuildDailyBuckets(realSessions, todayLocal.AddDays(-6), 7, todayLocal, shortDayLabel: true),
            StatsRange.ThisMonth => BuildDailyBuckets(realSessions, todayLocal.AddDays(-29), 30, todayLocal, shortDayLabel: false),
            StatsRange.ThisYear => BuildMonthlyBuckets(realSessions, new DateTime(todayLocal.Year, 1, 1), 12, todayLocal),
            _ => BuildMonthlyBuckets(realSessions, new DateTime(todayLocal.Year, todayLocal.Month, 1).AddMonths(-11), 12, todayLocal)
        };
    }

    private static IReadOnlyList<PlaytimeDayBucket> BuildDailyBuckets(
        IReadOnlyList<PlaySession> sessions,
        DateTime startDayLocal,
        int dayCount,
        DateTime todayLocal,
        bool shortDayLabel)
    {
        var totalsByDay = sessions
            .GroupBy(static s => s.StartedAtUtc.ToLocalTime().Date)
            .ToDictionary(static g => g.Key, static g => g.Sum(static s => s.DurationSeconds));

        var culture = CultureInfo.CurrentCulture;
        var list = new List<PlaytimeDayBucket>(dayCount);
        for (int i = 0; i < dayCount; i++)
        {
            var day = startDayLocal.AddDays(i);
            totalsByDay.TryGetValue(day, out long sec);
            bool isToday = day == todayLocal;

            string label = shortDayLabel
                ? day.ToString("ddd", culture)
                : (i % 5 == 0 || isToday ? day.ToString("d", culture) : string.Empty);

            string tooltipDate = day.ToString("ddd, MMM d", culture);
            list.Add(new PlaytimeDayBucket(day, label, tooltipDate, sec, isToday));
        }

        return list;
    }

    private static IReadOnlyList<PlaytimeDayBucket> BuildMonthlyBuckets(
        IReadOnlyList<PlaySession> sessions,
        DateTime startMonthLocal,
        int monthCount,
        DateTime todayLocal)
    {
        var totalsByMonth = sessions
            .GroupBy(static s =>
            {
                var d = s.StartedAtUtc.ToLocalTime();
                return (d.Year, d.Month);
            })
            .ToDictionary(static g => g.Key, static g => g.Sum(static s => s.DurationSeconds));

        var culture = CultureInfo.CurrentCulture;
        var list = new List<PlaytimeDayBucket>(monthCount);
        for (int i = 0; i < monthCount; i++)
        {
            var m = startMonthLocal.AddMonths(i);
            totalsByMonth.TryGetValue((m.Year, m.Month), out long sec);
            bool isCurrentMonth = m.Year == todayLocal.Year && m.Month == todayLocal.Month;

            list.Add(new PlaytimeDayBucket(
                DateLocal: m,
                Label: m.ToString("MMM", culture),
                TooltipDate: m.ToString("MMMM yyyy", culture),
                DurationSeconds: sec,
                IsToday: isCurrentMonth));
        }

        return list;
    }

    public static string AccentPresetToHex(AccentColorPreset preset) => preset switch
    {
        AccentColorPreset.AuroraGreen => "#52D19A",
        AccentColorPreset.OceanBlue => "#58A6FF",
        AccentColorPreset.Violet => "#B084F5",
        _ => "#FF8A5C"
    };

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
    }
}
