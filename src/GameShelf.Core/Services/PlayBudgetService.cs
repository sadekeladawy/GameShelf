using System.Globalization;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Gentle, optional weekly Play Budget tracker and reminder evaluator.
/// - Derives weekly and daily totals directly from play_sessions (zero duplicate counters).
/// - Splits sessions cleanly across local midnight and week-start boundaries.
/// - Evaluates reminders ONLY when invoked by the existing active-session heartbeat (zero idle polling).
/// - Never blocks launching, never closes games, and uses warm, non-judgmental language.
/// </summary>
public sealed class PlayBudgetService
{
    public const string NotifiedKeysSettingKey = "PlayBudgetNotifiedKeysJson";

    public static DayOfWeek ResolveWeekStartDay(int configuredValue)
    {
        if (configuredValue >= 0 && configuredValue <= 6)
        {
            return (DayOfWeek)configuredValue;
        }

        return CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
    }

    public static (DateTime WeekStartLocal, DateTime WeekEndLocal, string WeekKey) GetWeekBoundsLocal(
        DateTime localNow,
        DayOfWeek weekStartDay)
    {
        var today = localNow.Date;
        int diff = ((int)today.DayOfWeek - (int)weekStartDay + 7) % 7;
        var start = today.AddDays(-diff);
        var end = start.AddDays(7);
        return (start, end, start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Splits a session across local midnight boundaries so sessions crossing midnight or a week boundary
    /// contribute the exact proportion of time to each calendar day and week.
    /// </summary>
    public static IEnumerable<(DateTime LocalDate, double Seconds)> SplitSessionByLocalDay(
        DateTime startedUtc,
        DateTime endedUtc,
        long? effectiveDurationSeconds = null,
        TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var startUtc = startedUtc.Kind == DateTimeKind.Utc ? startedUtc : startedUtc.ToUniversalTime();
        var endUtc = endedUtc.Kind == DateTimeKind.Utc ? endedUtc : endedUtc.ToUniversalTime();

        double rawSeconds = (endUtc - startUtc).TotalSeconds;
        double effectiveSeconds = effectiveDurationSeconds.HasValue
            ? Math.Max(0.0, effectiveDurationSeconds.Value)
            : Math.Max(0.0, rawSeconds);

        if (effectiveSeconds <= 0.0) yield break;

        var startLocal = TimeZoneInfo.ConvertTimeFromUtc(startUtc, tz);
        var endLocal = TimeZoneInfo.ConvertTimeFromUtc(endUtc, tz);

        if (endLocal <= startLocal || rawSeconds <= 0.0)
        {
            yield return (startLocal.Date, effectiveSeconds);
            yield break;
        }

        double scale = effectiveSeconds / rawSeconds;
        var cursor = startLocal;
        while (cursor < endLocal)
        {
            var nextMidnight = cursor.Date.AddDays(1);
            var sliceEnd = endLocal < nextMidnight ? endLocal : nextMidnight;
            double sliceRaw = (sliceEnd - cursor).TotalSeconds;
            if (sliceRaw > 0.0)
            {
                yield return (cursor.Date, sliceRaw * scale);
            }
            cursor = sliceEnd;
        }
    }

    public PlayBudgetProgress ComputeProgress(
        AppSettings settings,
        IReadOnlyList<PlaySession> sessions,
        DateTime? nowUtc = null,
        DateTime? activeSessionStartedUtc = null,
        long activeSessionElapsedSeconds = 0,
        TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var utc = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        var weekStartDay = ResolveWeekStartDay(settings.PlayBudgetWeekStartDay);
        var (weekStart, weekEnd, weekKey) = GetWeekBoundsLocal(localNow, weekStartDay);

        double targetHours = Math.Clamp(settings.PlayBudgetWeeklyHours, 0.01, 168.0);
        double? dailyLimit = settings.PlayBudgetDailyLimitHours is > 0
            ? Math.Clamp(settings.PlayBudgetDailyLimitHours.Value, 0.01, 24.0)
            : null;

        bool turnedOffThisWeek = string.Equals(settings.PlayBudgetDisabledForWeekKey, weekKey, StringComparison.OrdinalIgnoreCase);
        bool isSnoozed = settings.PlayBudgetSnoozedUntilUtc.HasValue && settings.PlayBudgetSnoozedUntilUtc.Value > utc;

        if (!settings.EnablePlayBudget)
        {
            return new PlayBudgetProgress(
                IsEnabled: false,
                IsTurnedOffThisWeek: false,
                IsSnoozed: false,
                WeekKey: weekKey,
                WeekStartLocal: weekStart,
                WeekEndLocal: weekEnd,
                WeeklyPlayedHours: 0,
                WeeklyTargetHours: targetHours,
                WeeklyFraction: 0,
                DailyPlayedHours: null,
                DailyLimitHours: dailyLimit,
                DailyFraction: null,
                SummaryText: string.Empty,
                ShortHomeText: string.Empty,
                RemainingText: string.Empty);
        }

        double weeklySeconds = 0.0;
        double todaySeconds = 0.0;
        var today = localNow.Date;

        foreach (var s in sessions)
        {
            if (s.IsOpen || s.IsLegacy || s.DurationSeconds <= 0) continue;
            var end = s.EndedAtUtc ?? s.StartedAtUtc.AddSeconds(s.DurationSeconds);

            foreach (var (localDate, sec) in SplitSessionByLocalDay(s.StartedAtUtc, end, s.DurationSeconds, tz))
            {
                if (localDate >= weekStart && localDate < weekEnd)
                {
                    weeklySeconds += sec;
                }
                if (localDate == today)
                {
                    todaySeconds += sec;
                }
            }
        }

        // Include live active session elapsed seconds seamlessly without duplicating DB rows
        if (activeSessionStartedUtc.HasValue && activeSessionElapsedSeconds > 0)
        {
            foreach (var (localDate, sec) in SplitSessionByLocalDay(activeSessionStartedUtc.Value, utc, activeSessionElapsedSeconds, tz))
            {
                if (localDate >= weekStart && localDate < weekEnd)
                {
                    weeklySeconds += sec;
                }
                if (localDate == today)
                {
                    todaySeconds += sec;
                }
            }
        }

        double weeklyHours = weeklySeconds / 3600.0;
        double dailyHours = todaySeconds / 3600.0;
        double weeklyFraction = targetHours > 0 ? Math.Clamp(weeklyHours / targetHours, 0.0, 1.0) : 0.0;
        double? dailyFraction = dailyLimit is > 0 ? Math.Clamp(dailyHours / dailyLimit.Value, 0.0, 1.0) : null;

        string playedFmt = FormatBudgetHours(weeklyHours);
        string targetFmt = FormatBudgetHours(targetHours);
        string summaryText = $"{playedFmt} of {targetFmt} this week";
        string shortHomeText = $"{playedFmt} / {targetFmt} this week";

        double remainingHours = Math.Max(0.0, targetHours - weeklyHours);
        string remainingText;
        if (turnedOffThisWeek)
        {
            remainingText = "Reminders paused for this week";
        }
        else if (weeklyHours >= targetHours)
        {
            remainingText = "Weekly goal reached — enjoy at your own pace";
        }
        else
        {
            remainingText = $"{FormatBudgetHours(remainingHours)} left in your weekly target";
        }

        return new PlayBudgetProgress(
            IsEnabled: true,
            IsTurnedOffThisWeek: turnedOffThisWeek,
            IsSnoozed: isSnoozed,
            WeekKey: weekKey,
            WeekStartLocal: weekStart,
            WeekEndLocal: weekEnd,
            WeeklyPlayedHours: weeklyHours,
            WeeklyTargetHours: targetHours,
            WeeklyFraction: weeklyFraction,
            DailyPlayedHours: dailyLimit.HasValue ? dailyHours : null,
            DailyLimitHours: dailyLimit,
            DailyFraction: dailyFraction,
            SummaryText: summaryText,
            ShortHomeText: shortHomeText,
            RemainingText: remainingText);
    }

    /// <summary>
    /// Evaluates whether a gentle reminder should fire during a running tracked session.
    /// Guarantees at most ONE reminder per threshold per week (persisted in SQLite Settings).
    /// </summary>
    public async Task<PlayBudgetReminderEvent?> EvaluateDuringActiveSessionAsync(
        AppSettings settings,
        IGameRepository repository,
        IReadOnlyList<PlaySession> completedSessions,
        Game activeGame,
        DateTime activeSessionStartedUtc,
        long activeSessionElapsedSeconds,
        DateTime? nowUtc = null,
        TimeZoneInfo? timeZone = null,
        CancellationToken cancellationToken = default)
    {
        if (!settings.EnablePlayBudget) return null;
        if (settings.PlayBudgetNotificationStyle == PlayBudgetNotificationStyle.Silent) return null;

        var utc = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var progress = ComputeProgress(
            settings,
            completedSessions,
            utc,
            activeSessionStartedUtc,
            activeSessionElapsedSeconds,
            timeZone);

        if (progress.IsTurnedOffThisWeek || progress.IsSnoozed) return null;

        var notified = await LoadNotifiedKeysAsync(repository, progress.WeekKey, cancellationToken).ConfigureAwait(false);
        string? stopHint = BuildStopPointHint(settings, activeGame, completedSessions, activeSessionElapsedSeconds);

        double ratio = progress.WeeklyTargetHours > 0
            ? progress.WeeklyPlayedHours / progress.WeeklyTargetHours
            : 0.0;

        PlayBudgetReminderEvent? reminder = null;
        string? keyToRecord = null;

        // Priority 1: Optional +1 hour gentle follow-ups past 100% (only when explicitly enabled)
        if (ratio >= 1.0 && settings.PlayBudgetKeepRemindingHourly)
        {
            int extraWholeHours = (int)Math.Floor(progress.WeeklyPlayedHours - progress.WeeklyTargetHours);
            if (extraWholeHours >= 1)
            {
                string stepKey = $"{progress.WeekKey}:over:{extraWholeHours}";
                if (!notified.Contains(stepKey))
                {
                    keyToRecord = stepKey;
                    reminder = new PlayBudgetReminderEvent(
                        progress.WeekKey,
                        stepKey,
                        (int)Math.Round(ratio * 100.0),
                        "Gentle play check-in",
                        $"You've played {FormatBudgetHours(progress.WeeklyPlayedHours)} this week ({FormatBudgetHours(extraWholeHours)} past your {FormatBudgetHours(progress.WeeklyTargetHours)} target). Great time to wrap up whenever you're ready.",
                        stopHint,
                        progress.WeeklyPlayedHours,
                        progress.WeeklyTargetHours,
                        IsDailyLimit: false);
                }
            }
        }

        // Priority 2: 100% weekly goal reached (max once per week)
        if (reminder is null && ratio >= 1.0)
        {
            string key100 = $"{progress.WeekKey}:100";
            if (!notified.Contains(key100))
            {
                keyToRecord = key100;
                // Mark 80% as superseded too if user jumped directly over 100%
                notified.Add($"{progress.WeekKey}:80");
                reminder = new PlayBudgetReminderEvent(
                    progress.WeekKey,
                    key100,
                    100,
                    "You've reached your goal",
                    $"You've played {FormatBudgetHours(progress.WeeklyPlayedHours)} of your {FormatBudgetHours(progress.WeeklyTargetHours)} weekly target. Feel free to wrap up whenever you reach a good stopping point.",
                    stopHint,
                    progress.WeeklyPlayedHours,
                    progress.WeeklyTargetHours,
                    IsDailyLimit: false);
            }
        }

        // Priority 3: 80% weekly goal approaching (max once per week)
        if (reminder is null && ratio >= 0.80 && ratio < 1.0)
        {
            string key80 = $"{progress.WeekKey}:80";
            if (!notified.Contains(key80))
            {
                keyToRecord = key80;
                reminder = new PlayBudgetReminderEvent(
                    progress.WeekKey,
                    key80,
                    80,
                    "You're close to your weekly goal",
                    $"You're at {FormatBudgetHours(progress.WeeklyPlayedHours)} of {FormatBudgetHours(progress.WeeklyTargetHours)} this week.",
                    stopHint,
                    progress.WeeklyPlayedHours,
                    progress.WeeklyTargetHours,
                    IsDailyLimit: false);
            }
        }

        // Priority 4: Optional daily soft limit (max once per local day)
        if (reminder is null && progress.DailyLimitHours is > 0 && progress.DailyPlayedHours is not null &&
            progress.DailyPlayedHours.Value >= progress.DailyLimitHours.Value)
        {
            var tz = timeZone ?? TimeZoneInfo.Local;
            var dayKey = TimeZoneInfo.ConvertTimeFromUtc(utc, tz).Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dailyKey = $"{progress.WeekKey}:daily:{dayKey}";
            if (!notified.Contains(dailyKey))
            {
                keyToRecord = dailyKey;
                reminder = new PlayBudgetReminderEvent(
                    progress.WeekKey,
                    dailyKey,
                    100,
                    "Today's gentle target reached",
                    $"You've played {FormatBudgetHours(progress.DailyPlayedHours.Value)} today (target: {FormatBudgetHours(progress.DailyLimitHours.Value)}).",
                    stopHint,
                    progress.WeeklyPlayedHours,
                    progress.WeeklyTargetHours,
                    IsDailyLimit: true);
            }
        }

        if (reminder is not null && keyToRecord is not null)
        {
            notified.Add(keyToRecord);
            await SaveNotifiedKeysAsync(repository, notified, cancellationToken).ConfigureAwait(false);
        }

        return reminder;
    }

    public static string? BuildStopPointHint(
        AppSettings settings,
        Game activeGame,
        IReadOnlyList<PlaySession> completedSessions,
        long activeElapsedSeconds)
    {
        if (!settings.PlayBudgetShowStopPointHint) return null;
        var typicalMin = FitMyTimeService.GetEstimatedTypicalSessionMinutes(activeGame, completedSessions, settings);
        if (!typicalMin.HasValue || typicalMin.Value <= 0) return null;

        int elapsedMin = (int)Math.Floor(activeElapsedSeconds / 60.0);
        int remainingMin = typicalMin.Value - elapsedMin;
        if (remainingMin is >= 3 and <= 45)
        {
            return $"Your usual session ends in about {remainingMin} min.";
        }

        return null;
    }

    public async Task SnoozeAsync(ISettingsService settingsService, TimeSpan duration, DateTime? nowUtc = null, CancellationToken cancellationToken = default)
    {
        var utc = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        settingsService.Current.PlayBudgetSnoozedUntilUtc = utc.Add(duration);
        await settingsService.SaveAsync(settingsService.Current, cancellationToken).ConfigureAwait(false);
    }

    public async Task TurnOffThisWeekAsync(ISettingsService settingsService, DateTime? nowUtc = null, TimeZoneInfo? timeZone = null, CancellationToken cancellationToken = default)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTimeFromUtc((nowUtc ?? DateTime.UtcNow).ToUniversalTime(), tz);
        var weekStartDay = ResolveWeekStartDay(settingsService.Current.PlayBudgetWeekStartDay);
        var (_, _, weekKey) = GetWeekBoundsLocal(localNow, weekStartDay);
        settingsService.Current.PlayBudgetDisabledForWeekKey = weekKey;
        await settingsService.SaveAsync(settingsService.Current, cancellationToken).ConfigureAwait(false);
    }

    public static string FormatBudgetHours(double hours)
    {
        if (hours <= 0.005) return "0m";
        if (hours < 1.0)
        {
            int mins = Math.Max(1, (int)Math.Round(hours * 60.0));
            return $"{mins}m";
        }
        double rounded = Math.Round(hours, 1);
        if (Math.Abs(rounded - Math.Round(rounded)) < 0.05)
        {
            return $"{(int)Math.Round(rounded)}h";
        }
        return $"{rounded.ToString("0.0", CultureInfo.InvariantCulture)}h";
    }

    private static async Task<HashSet<string>> LoadNotifiedKeysAsync(
        IGameRepository repository,
        string activeWeekKey,
        CancellationToken cancellationToken)
    {
        var raw = await repository.GetSettingAsync(NotifiedKeysSettingKey, cancellationToken).ConfigureAwait(false);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return result;

        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(raw);
            if (list is not null)
            {
                // Keep only keys belonging to the active week so stored list never grows unboundedly
                foreach (var k in list)
                {
                    if (!string.IsNullOrWhiteSpace(k) && k.StartsWith(activeWeekKey + ":", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(k);
                    }
                }
            }
        }
        catch { }

        return result;
    }

    private static Task SaveNotifiedKeysAsync(
        IGameRepository repository,
        HashSet<string> keys,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(keys.OrderBy(static k => k, StringComparer.Ordinal).ToList());
        return repository.SetSettingAsync(NotifiedKeysSettingKey, json, cancellationToken);
    }
}
