using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

public sealed record GameSessionPaceStats(
    int SessionCount,
    int MedianMinutes,
    int P25Minutes,
    int P75Minutes);

/// <summary>
/// Explainable "I have time" recommendation engine that works from day one and improves with play:
/// Priority:
///   0. Per-game manual override (min or min-max in Details) — always wins
///   1. "Your play" (High): user's play_sessions longer than 5 min (3+ sessions: median & P25-P75; 1-2 sessions: 50/50 blend with source 2 or 3)
///   2. "Game info" (Likely): cached online metadata (Steam Store / IGDB genres, modes, tags, time-to-beat hint)
///   3. "Rough guess" (Possible): embedded offline JSON table (known titles & genre/title keywords), else user's overall median or 45 min
/// Zero network calls on the suggestion path; works 100% offline.
/// </summary>
public sealed partial class FitMyTimeService
{
    public const int MinSessionsForPersonalEstimate = 3;
    public const int MinSessionSecondsForPace = 300; // Strictly longer than 5 minutes (> 300s)

    private readonly SessionLengthEstimator _estimator;

    public FitMyTimeService(SessionLengthEstimator? estimator = null)
    {
        _estimator = estimator ?? new SessionLengthEstimator();
    }

    [GeneratedRegex(@"^\s*(?:(?<h>\d+(?:\.\d+)?)\s*(?:h|hr|hrs|hour|hours)\s*(?:(?<m>\d+)\s*(?:m|min|mins|minute|minutes)?)?|(?<m2>\d+)\s*(?:m|min|mins|minute|minutes)|(?<bare>\d{2,3}))\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationRegex();

    /// <summary>
    /// Parses user duration expressions such as "25", "25m", "30m", "45 min", "1h", "1.5h", "1h 30m", or "90 min".
    /// Bare integers are accepted in 10..480 minutes so titles like "Cyberpunk 2077" or "2" stay normal text searches.
    /// </summary>
    public static bool TryParseDurationMinutes(string? input, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var m = DurationRegex().Match(input);
        if (!m.Success) return false;

        if (m.Groups["h"].Success)
        {
            if (!double.TryParse(m.Groups["h"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hours))
                return false;
            double total = hours * 60.0;
            if (m.Groups["m"].Success && int.TryParse(m.Groups["m"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int extraMin))
            {
                total += extraMin;
            }
            int rounded = (int)Math.Round(total);
            if (rounded is < 5 or > 600) return false;
            minutes = rounded;
            return true;
        }

        if (m.Groups["m2"].Success)
        {
            if (!int.TryParse(m.Groups["m2"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins))
                return false;
            if (mins is < 5 or > 600) return false;
            minutes = mins;
            return true;
        }

        if (m.Groups["bare"].Success)
        {
            if (!int.TryParse(m.Groups["bare"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bare))
                return false;
            if (bare is < 10 or > 480) return false;
            minutes = bare;
            return true;
        }

        return false;
    }

    public static bool TryParseDurationOrRange(string? input, out int minMinutes, out int? maxMinutes)
    {
        minMinutes = 0;
        maxMinutes = null;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var trimmed = input.Trim();
        var sepIdx = trimmed.IndexOfAny(['-', '–', '—']);
        if (sepIdx > 0 && sepIdx < trimmed.Length - 1)
        {
            var left = trimmed[..sepIdx].Trim();
            var right = trimmed[(sepIdx + 1)..].Trim();
            if (TryParseSingleOverrideMinutes(left, out int lo) && TryParseSingleOverrideMinutes(right, out int hi))
            {
                if (hi < lo) (lo, hi) = (hi, lo);
                minMinutes = lo;
                maxMinutes = hi == lo ? null : hi;
                return true;
            }
        }

        if (TryParseSingleOverrideMinutes(trimmed, out int single))
        {
            minMinutes = single;
            maxMinutes = null;
            return true;
        }

        return false;
    }

    public static bool TryParseSingleOverrideMinutes(string? input, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;
        if (TryParseDurationMinutes(input, out int parsed))
        {
            minutes = parsed;
            return true;
        }
        if (int.TryParse(input.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bare) && bare is >= 5 and <= 600)
        {
            minutes = bare;
            return true;
        }
        return false;
    }

    public static string FormatDurationChip(int minutes)
    {
        if (minutes < 60) return $"{minutes} min";
        if (minutes % 60 == 0) return $"{minutes / 60} h";
        return $"{minutes / 60}h {minutes % 60}m";
    }

    /// <summary>
    /// Computes per-game and overall median/quartile pace from real completed sessions longer than 5 minutes.
    /// </summary>
    public static Dictionary<string, GameSessionPaceStats> ComputeSessionStatsByGame(
        IReadOnlyList<PlaySession> sessions,
        out int globalMedianMinutes,
        out int totalRealSessions,
        int defaultFallbackMinutes = 45)
    {
        var byGame = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var allMinutes = new List<int>();

        foreach (var s in sessions)
        {
            if (s.IsOpen || s.IsLegacy || s.DurationSeconds <= MinSessionSecondsForPace) continue;
            int mins = Math.Max(6, (int)Math.Round(s.DurationSeconds / 60.0));
            allMinutes.Add(mins);

            if (!byGame.TryGetValue(s.GameId, out var list))
            {
                list = new List<int>();
                byGame[s.GameId] = list;
            }
            list.Add(mins);
        }

        totalRealSessions = allMinutes.Count;
        globalMedianMinutes = allMinutes.Count > 0
            ? ComputePercentile(allMinutes, 0.50)
            : Math.Clamp(defaultFallbackMinutes, 10, 240);

        var stats = new Dictionary<string, GameSessionPaceStats>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gameId, list) in byGame)
        {
            list.Sort();
            stats[gameId] = new GameSessionPaceStats(
                SessionCount: list.Count,
                MedianMinutes: ComputePercentileSorted(list, 0.50),
                P25Minutes: ComputePercentileSorted(list, 0.25),
                P75Minutes: ComputePercentileSorted(list, 0.75));
        }

        return stats;
    }

    public static int? GetEstimatedTypicalSessionMinutes(
        Game game,
        IReadOnlyList<PlaySession> sessions,
        AppSettings settings,
        IReadOnlyDictionary<string, GameMeta>? gameMetaById = null)
    {
        if (game.ManualTypicalSessionMinutes is > 0)
        {
            return game.ManualTypicalSessionMaxMinutes is > 0
                ? (int)Math.Round((game.ManualTypicalSessionMinutes.Value + game.ManualTypicalSessionMaxMinutes.Value) / 2.0)
                : game.ManualTypicalSessionMinutes.Value;
        }

        var statsMap = ComputeSessionStatsByGame(sessions, out _, out _, settings.FitMyTimeDefaultSessionMinutes);
        if (statsMap.TryGetValue(game.Id, out var st) && st.SessionCount >= MinSessionsForPersonalEstimate)
        {
            return st.MedianMinutes;
        }

        if (gameMetaById is not null && gameMetaById.TryGetValue(game.Id, out var meta) && meta.HasUsableOnlineEstimate)
        {
            return (int)Math.Round((meta.EstSessionMinMinutes!.Value + meta.EstSessionMaxMinutes!.Value) / 2.0);
        }

        if (st is not null && st.SessionCount > 0)
        {
            return st.MedianMinutes;
        }

        return null;
    }

    public FitMyTimeSourceCoverage ComputeSourceCoverage(
        IReadOnlyList<Game> games,
        IReadOnlyList<PlaySession> sessions,
        IReadOnlyDictionary<string, GameMeta>? gameMetaById = null,
        AppSettings? settings = null)
    {
        int fallbackMin = settings?.FitMyTimeDefaultSessionMinutes ?? _estimator.DefaultFallbackMinutes;
        var statsByGame = ComputeSessionStatsByGame(sessions, out int globalMedian, out int totalRealSessions, fallbackMin);

        int manualCount = 0;
        int yourPlayCount = 0;
        int gameInfoCount = 0;
        int roughGuessCount = 0;

        foreach (var game in games)
        {
            if (!game.IsInstalled) continue;
            var resolved = ResolveGameEstimate(game, statsByGame, gameMetaById, totalRealSessions > 0 ? globalMedian : null, fallbackMin);
            switch (resolved.Source)
            {
                case SessionEstimateSource.ManualOverride: manualCount++; break;
                case SessionEstimateSource.YourPlay: yourPlayCount++; break;
                case SessionEstimateSource.GameInfo: gameInfoCount++; break;
                default: roughGuessCount++; break;
            }
        }

        return new FitMyTimeSourceCoverage(yourPlayCount, gameInfoCount, roughGuessCount, manualCount);
    }

    public static string FormatMoodLabel(GameMood mood) => mood switch
    {
        GameMood.Chill => "Chill",
        GameMood.Story => "Story",
        GameMood.Action => "Action",
        GameMood.PodcastFriendly => "Podcast-friendly",
        GameMood.CoopMulti => "Co-op / Multi",
        _ => "Any mood"
    };

    public static HashSet<GameMood> ParseManualMoodTags(string? json)
    {
        var result = new HashSet<GameMood>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            var names = JsonSerializer.Deserialize<List<string>>(json);
            if (names is not null)
            {
                foreach (var n in names)
                {
                    if (Enum.TryParse<GameMood>(n, ignoreCase: true, out var mood) && mood != GameMood.Any)
                    {
                        result.Add(mood);
                    }
                }
            }
        }
        catch { }
        return result;
    }

    public static string? SerializeManualMoodTags(IEnumerable<GameMood> moods)
    {
        var list = moods
            .Where(static m => m != GameMood.Any)
            .Distinct()
            .OrderBy(static m => (int)m)
            .Select(static m => m.ToString())
            .ToList();
        return list.Count == 0 ? null : JsonSerializer.Serialize(list);
    }

    private static readonly Dictionary<GameMood, string[]> MoodKeywords = new()
    {
        [GameMood.Chill] =
        [
            "cozy", "relaxing", "casual", "puzzle", "farming", "life sim", "city builder", "wholesome",
            "card", "deckbuilder", "simulation", "management", "sandbox", "stardew", "dorfromantik",
            "unpacking", "balatro", "mini motorways", "powerwash", "euro truck", "animal", "minecraft", "terraria"
        ],
        [GameMood.Story] =
        [
            "rpg", "jrpg", "narrative", "visual novel", "adventure", "story rich", "story-rich",
            "interactive fiction", "choices matter", "atmospheric", "detective", "mystery", "singleplayer",
            "witcher", "persona", "baldur", "mass effect", "life is strange", "disco elysium",
            "last of us", "cyberpunk", "red dead", "god of war", "final fantasy", "alan wake", "control", "nier"
        ],
        [GameMood.Action] =
        [
            "action", "shooter", "fps", "hack and slash", "fighting", "roguelike", "roguelite",
            "soulslike", "souls-like", "platformer", "racing", "arcade", "beat 'em up", "bullet hell",
            "fast-paced", "combat", "hades", "doom", "elden ring", "sekiro", "devil may cry",
            "hollow knight", "dead cells", "ultrakill", "celeste", "cyberpunk", "titanfall", "armored core"
        ],
        [GameMood.PodcastFriendly] =
        [
            "roguelike", "roguelite", "strategy", "card", "deckbuilder", "simulation", "city builder",
            "farming", "management", "survival", "sandbox", "racing", "sports", "idle", "incremental",
            "arpg", "crafting", "automation", "diablo", "path of exile", "vampire survivors", "balatro",
            "factorio", "slay the spire", "euro truck", "powerwash", "minecraft", "terraria", "stardew", "civilization"
        ],
        [GameMood.CoopMulti] =
        [
            "co-op", "coop", "multiplayer", "online co-op", "local co-op", "pvp", "mmo", "team-based",
            "split screen", "party", "battle royale", "competitive", "counter-strike", "valorant",
            "rocket league", "overcooked", "it takes two", "helldivers", "lethal company", "deep rock",
            "left 4 dead", "borderlands", "portal 2", "among us", "apex", "overwatch", "dota", "league of legends"
        ]
    };

    public static (double ScoreDelta, string? Reason) ScoreMoodAffinity(
        Game game,
        GameMood mood,
        GameMeta? meta,
        IReadOnlyList<PlaySession>? sessions = null,
        DateTime? localNow = null)
    {
        if (mood == GameMood.Any) return (0.0, null);

        var manualMoods = ParseManualMoodTags(game.ManualMoodTagsJson);
        bool hasManualTag = manualMoods.Contains(mood);

        int keywordHits = 0;
        if (MoodKeywords.TryGetValue(mood, out var keywords))
        {
            var haystack = new List<string>(16) { game.Title };
            if (meta is not null)
            {
                haystack.AddRange(meta.Genres);
                haystack.AddRange(meta.Tags);
                haystack.AddRange(meta.Modes);
            }

            foreach (var token in haystack)
            {
                if (string.IsNullOrWhiteSpace(token)) continue;
                foreach (var kw in keywords)
                {
                    if (token.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        keywordHits++;
                        break;
                    }
                }
            }
        }

        // Gentle time-of-day familiarity bonus from user's real play history (±3h of current local hour)
        double todBonus = 0.0;
        if (sessions is not null && sessions.Count > 0)
        {
            int nowHour = (localNow ?? DateTime.Now).Hour;
            int matchingHourSessions = 0;
            foreach (var s in sessions)
            {
                if (!string.Equals(s.GameId, game.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.IsOpen || s.IsLegacy || s.DurationSeconds <= MinSessionSecondsForPace) continue;
                int sHour = s.StartedAtUtc.ToLocalTime().Hour;
                int hourDiff = Math.Min(Math.Abs(sHour - nowHour), 24 - Math.Abs(sHour - nowHour));
                if (hourDiff <= 3) matchingHourSessions++;
            }

            if (matchingHourSessions >= 2)
            {
                todBonus = Math.Min(6.0, matchingHourSessions * 2.0);
            }
        }

        string label = FormatMoodLabel(mood);
        if (hasManualTag)
        {
            return (28.0 + Math.Min(8.0, keywordHits * 2.5) + todBonus, $"Tagged {label}");
        }

        if (keywordHits > 0)
        {
            double boost = Math.Min(22.0, 12.0 + (keywordHits * 3.5)) + todBonus;
            return (boost, $"Matches {label} mood");
        }

        // Subtle preference when favorite & played at this time of day even without genre metadata
        if (todBonus >= 4.0)
        {
            return (-10.0 + todBonus, null);
        }

        return (-24.0, null);
    }

    public FitMyTimeResult SuggestGames(
        int requestedMinutes,
        IReadOnlyList<Game> games,
        IReadOnlyList<PlaySession> sessions,
        IReadOnlyList<CollectionMembership>? memberships = null,
        IReadOnlyDictionary<string, GameNote>? latestNotes = null,
        AppSettings? settings = null,
        DateTime? nowUtc = null,
        int maxResults = 6,
        IReadOnlyDictionary<string, GameMeta>? gameMetaById = null,
        GameMood mood = GameMood.Any,
        DateTime? localNow = null)
    {
        int clampedReq = Math.Clamp(requestedMinutes, 5, 600);
        var now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var effectiveLocalNow = localNow ?? now.ToLocalTime();
        int fallbackMin = settings?.FitMyTimeDefaultSessionMinutes ?? _estimator.DefaultFallbackMinutes;

        var statsByGame = ComputeSessionStatsByGame(sessions, out int globalMedian, out int totalRealSessions, fallbackMin);

        var gamesInCollections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (memberships is not null)
        {
            foreach (var m in memberships) gamesInCollections.Add(m.GameId);
        }

        // Never suggest games marked "Not installed" or "Archived"
        var installedGames = games.Where(static g => g.IsInstalled && !g.IsArchived).ToList();
        if (installedGames.Count == 0)
        {
            return new FitMyTimeResult(
                clampedReq,
                Array.Empty<FitMyTimeSuggestion>(),
                HasAnySessionHistory: totalRealSessions > 0,
                UsedGlobalFallback: true,
                GlobalMedianMinutes: globalMedian,
                GuidanceMessage: "Add or scan your installed games to get suggestions.");
        }

        var scored = new List<FitMyTimeSuggestion>(installedGames.Count);
        foreach (var game in installedGames)
        {
            var est = ResolveGameEstimate(
                game,
                statsByGame,
                gameMetaById,
                totalRealSessions > 0 ? globalMedian : null,
                fallbackMin);

            // Requested time fit relative to estimated median and [min..max] range.
            // Best when requested is between 0.7x and 1.2x of the median (or inside [min..max]).
            double reqVsMedian = clampedReq / (double)Math.Max(5, est.MedianMinutes);
            bool inSweetSpot = reqVsMedian >= 0.70 && reqVsMedian <= 1.20;
            bool insideRange = clampedReq >= est.MinMinutes && clampedReq <= est.MaxMinutes;
            bool usuallyLonger = est.MedianMinutes > clampedReq;

            double fitScore;
            if (inSweetSpot)
            {
                fitScore = 100.0 - (Math.Abs(reqVsMedian - 0.96) * 32.0);
            }
            else if (insideRange)
            {
                double distFromCenter = Math.Abs(clampedReq - est.MedianMinutes) / Math.Max(15.0, (est.MaxMinutes - est.MinMinutes) / 2.0);
                fitScore = 92.0 - (Math.Min(1.0, distFromCenter) * 10.0);
            }
            else if (clampedReq > est.MaxMinutes)
            {
                // Shorter game than requested — fits easily, ranks moderately below exact-length matches
                double excessRatio = clampedReq / (double)Math.Max(10, est.MaxMinutes);
                fitScore = Math.Max(54.0, 82.0 - ((excessRatio - 1.0) * 16.0));
            }
            else
            {
                // Game usually takes longer than requested — ranks lower, labeled "You usually play longer"
                usuallyLonger = true;
                double deficitRatio = est.MedianMinutes / (double)clampedReq;
                fitScore = deficitRatio <= 1.65
                    ? Math.Max(34.0, 68.0 - ((deficitRatio - 1.20) * 60.0))
                    : Math.Max(8.0, 38.0 - ((deficitRatio - 1.65) * 18.0));
            }

            // Modest confidence preference so stronger sources gently win close ties
            fitScore += est.Source switch
            {
                SessionEstimateSource.ManualOverride => 8.0,
                SessionEstimateSource.YourPlay when est.Confidence == SessionEstimateConfidence.High => 7.0,
                SessionEstimateSource.YourPlay => 5.0,
                SessionEstimateSource.GameInfo => 3.0,
                _ => est.IsKnownOfflineMatch ? 1.5 : -4.0
            };

            // Boosts: favorite, collections, "Where was I?" note, not played recently (> 2h), Revisit, recently installed
            if (game.IsFavorite) fitScore += 11.0;
            if (gamesInCollections.Contains(game.Id)) fitScore += 2.5;

            GameNote? note = null;
            latestNotes?.TryGetValue(game.Id, out note);
            if (note is not null && !string.IsNullOrWhiteSpace(note.NoteText))
            {
                fitScore += 10.0;
            }

            if ((now - game.AddedUtc.ToUniversalTime()).TotalDays <= 14.0)
            {
                fitScore += 6.0;
            }

            string? revisitReason = null;
            if (game.LastPlayedUtc.HasValue)
            {
                var since = now - game.LastPlayedUtc.Value.ToUniversalTime();
                if (since.TotalMinutes < 60.0)
                {
                    // Strong penalty for the game that was just played in the last 60 minutes
                    fitScore -= 34.0;
                }
                else if (since.TotalHours < 2.0)
                {
                    fitScore -= 12.0;
                }
                else if (since.TotalDays >= 21.0)
                {
                    fitScore += 8.0;
                    int weeks = Math.Max(3, (int)Math.Round(since.TotalDays / 7.0));
                    revisitReason = weeks >= 8
                        ? $"You haven't played this in {Math.Max(2, (int)Math.Round(since.TotalDays / 30.0))} months"
                        : $"You haven't played this in {weeks} weeks";
                }
                else
                {
                    // Not played in the last 2 hours -> healthy ready-to-play boost
                    fitScore += 5.0;
                }
            }
            else
            {
                // Never played yet -> eligible for not-played-in-last-2-hours boost
                fitScore += 4.0;
            }

            // v2.0.0 Mood Affinity & Time-of-Day scoring (zero impact when GameMood.Any)
            GameMeta? gameMeta = null;
            gameMetaById?.TryGetValue(game.Id, out gameMeta);
            if (game.CompletionStatus is CompletionStatus.PlayingNow or CompletionStatus.UpNext) fitScore += 8;
            if (game.CompletionStatus is CompletionStatus.Completed100 or CompletionStatus.Beaten) fitScore -= 14;
            var (moodDelta, moodReason) = ScoreMoodAffinity(game, mood, gameMeta, sessions, effectiveLocalNow);
            fitScore += moodDelta;

            string primaryReason = usuallyLonger
                ? $"If you have extra time · {est.Reason}"
                : est.Reason;

            string? badgeText = null;
            if (usuallyLonger) badgeText = "You usually play longer";
            else if (moodReason is not null) badgeText = FormatMoodLabel(mood);
            else if (revisitReason is not null) badgeText = "Revisit";
            else if (est.Source == SessionEstimateSource.ManualOverride) badgeText = "Custom length";

            string? secondaryReason = null;
            if (note is not null && !string.IsNullOrWhiteSpace(note.NoteText))
            {
                secondaryReason = $"Last time: \"{note.NoteText}\"";
            }
            else if (moodReason is not null)
            {
                secondaryReason = moodReason;
            }
            else if (revisitReason is not null)
            {
                secondaryReason = revisitReason;
            }
            else if (est.Source == SessionEstimateSource.YourPlay && est.SessionCount >= MinSessionsForPersonalEstimate && est.MaxMinutes > est.MinMinutes + 5)
            {
                secondaryReason = $"Usually {FormatDurationChip(est.MinMinutes)}–{FormatDurationChip(est.MaxMinutes)} ({est.SessionCount} sessions)";
            }

            bool hasSufficient = est.Source is SessionEstimateSource.ManualOverride or SessionEstimateSource.YourPlay or SessionEstimateSource.GameInfo;

            scored.Add(new FitMyTimeSuggestion(
                Game: game,
                Score: Math.Round(fitScore, 2),
                EstimatedSessionMinutes: est.MedianMinutes,
                P25Minutes: est.Source == SessionEstimateSource.YourPlay && est.SessionCount >= MinSessionsForPersonalEstimate ? est.MinMinutes : null,
                P75Minutes: est.Source == SessionEstimateSource.YourPlay && est.SessionCount >= MinSessionsForPersonalEstimate ? est.MaxMinutes : null,
                SessionCount: est.SessionCount,
                HasSufficientData: hasSufficient,
                UsesManualOverride: est.Source == SessionEstimateSource.ManualOverride,
                UsuallyPlaysLonger: usuallyLonger,
                PrimaryReason: primaryReason,
                SecondaryReason: secondaryReason,
                LatestNoteText: note?.NoteText,
                BadgeText: badgeText,
                EstimateSource: est.Source,
                EstimateConfidence: est.Confidence,
                EstimatedMinMinutes: est.MinMinutes,
                EstimatedMaxMinutes: est.MaxMinutes,
                SourceLabel: est.SourceLabel));
        }

        var top = scored
            .Where(s=>settings?.StrictTimeLimit!=true || s.EstimatedSessionMinutes<=clampedReq)
            .OrderBy(s=>s.EstimatedSessionMinutes>clampedReq)
            .ThenByDescending(static s => s.Score)
            .ThenByDescending(static s => s.EstimateConfidence)
            .ThenByDescending(static s => s.Game.IsFavorite)
            .ThenBy(static s => s.Game.Title, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();

        bool allRoughGuess = top.Count > 0 && top.All(static s => s.EstimateSource == SessionEstimateSource.RoughGuess);
        return new FitMyTimeResult(
            clampedReq,
            top,
            HasAnySessionHistory: totalRealSessions > 0,
            UsedGlobalFallback: allRoughGuess,
            GlobalMedianMinutes: globalMedian,
            GuidanceMessage: null);
    }

    private ResolvedEstimate ResolveGameEstimate(
        Game game,
        Dictionary<string, GameSessionPaceStats> statsByGame,
        IReadOnlyDictionary<string, GameMeta>? gameMetaById,
        int? userOverallMedianMinutes,
        int fallbackDefaultMinutes)
    {
        statsByGame.TryGetValue(game.Id, out var sessionStats);
        int sessionCount = sessionStats?.SessionCount ?? 0;

        // 0. Per-game manual override ALWAYS wins
        if (game.ManualTypicalSessionMinutes is > 0)
        {
            int lo = Math.Clamp(game.ManualTypicalSessionMinutes.Value, 5, 600);
            int? manualMax = game.ManualTypicalSessionMaxMinutes is > 0
                ? Math.Clamp(game.ManualTypicalSessionMaxMinutes.Value, 5, 600)
                : null;

            if (manualMax.HasValue && manualMax.Value != lo)
            {
                int minM = Math.Min(lo, manualMax.Value);
                int maxM = Math.Max(lo, manualMax.Value);
                int med = (int)Math.Round((minM + maxM) / 2.0);
                return new ResolvedEstimate(
                    SessionEstimateSource.ManualOverride,
                    SessionEstimateConfidence.High,
                    minM,
                    maxM,
                    med,
                    $"Typical session set to {SessionLengthEstimator.FormatRangeFriendly(minM, maxM)}",
                    "Your setting",
                    sessionCount,
                    IsKnownOfflineMatch: true);
            }
            else
            {
                int minM = Math.Max(5, (int)Math.Round(lo * 0.80));
                int maxM = Math.Min(600, Math.Max(minM + 5, (int)Math.Round(lo * 1.20)));
                return new ResolvedEstimate(
                    SessionEstimateSource.ManualOverride,
                    SessionEstimateConfidence.High,
                    minM,
                    maxM,
                    lo,
                    $"Typical session set to {FormatDurationChip(lo)}",
                    "Your setting",
                    sessionCount,
                    IsKnownOfflineMatch: true);
            }
        }

        // 1a. "Your play" (High): 3+ sessions longer than 5 minutes
        if (sessionStats is not null && sessionCount >= MinSessionsForPersonalEstimate)
        {
            int minM = Math.Max(6, sessionStats.P25Minutes);
            int maxM = Math.Max(minM + 5, sessionStats.P75Minutes);
            int med = sessionStats.MedianMinutes;
            return new ResolvedEstimate(
                SessionEstimateSource.YourPlay,
                SessionEstimateConfidence.High,
                minM,
                maxM,
                med,
                $"Your sessions here are usually about {FormatDurationChip(med)}",
                "From your play",
                sessionCount,
                IsKnownOfflineMatch: true);
        }

        // Compute Source 2 ("Game info") or Source 3 ("Rough guess") as either the primary source OR 50/50 blend partner
        ResolvedEstimate nonPersonal = ResolveOnlineOrOfflineBase(game, gameMetaById, userOverallMedianMinutes, fallbackDefaultMinutes, sessionCount);

        // 1b. "Your play" (1–2 sessions): blend 50/50 with Source 2 (Game info) or Source 3 (Rough guess)
        if (sessionStats is not null && sessionCount is >= 1 and < MinSessionsForPersonalEstimate)
        {
            int blendedMed = Math.Clamp((int)Math.Round((sessionStats.MedianMinutes + nonPersonal.MedianMinutes) / 2.0), 10, 300);
            int blendedMin = Math.Clamp((int)Math.Round((sessionStats.P25Minutes + nonPersonal.MinMinutes) / 2.0), 10, blendedMed);
            int blendedMax = Math.Clamp((int)Math.Round((sessionStats.P75Minutes + nonPersonal.MaxMinutes) / 2.0), Math.Max(blendedMin + 10, blendedMed), 360);
            string partnerLabel = nonPersonal.Source == SessionEstimateSource.GameInfo ? "game info" : "genre guess";
            string sessionWord = sessionCount == 1 ? "session" : "sessions";

            return new ResolvedEstimate(
                SessionEstimateSource.YourPlay,
                SessionEstimateConfidence.Likely,
                blendedMin,
                blendedMax,
                blendedMed,
                $"Usually around {FormatDurationChip(blendedMed)} ({sessionCount} {sessionWord} + {partnerLabel})",
                "From your play",
                sessionCount,
                IsKnownOfflineMatch: true);
        }

        return nonPersonal;
    }

    private ResolvedEstimate ResolveOnlineOrOfflineBase(
        Game game,
        IReadOnlyDictionary<string, GameMeta>? gameMetaById,
        int? userOverallMedianMinutes,
        int fallbackDefaultMinutes,
        int sessionCount)
    {
        // 2. "Game info" (Likely): online cached metadata from Steam Store / IGDB
        if (gameMetaById is not null &&
            gameMetaById.TryGetValue(game.Id, out var meta) &&
            meta.HasUsableOnlineEstimate)
        {
            var derived = _estimator.EstimateFromOnlineMeta(meta, game.Title);
            if (derived is not null)
            {
                int minM = meta.EstSessionMinMinutes ?? derived.MinMinutes;
                int maxM = meta.EstSessionMaxMinutes ?? derived.MaxMinutes;
                int med = (int)Math.Round((minM + maxM) / 2.0);
                return new ResolvedEstimate(
                    SessionEstimateSource.GameInfo,
                    SessionEstimateConfidence.Likely,
                    minM,
                    maxM,
                    med,
                    derived.Reason,
                    "From game info",
                    sessionCount,
                    IsKnownOfflineMatch: true);
            }

            int fallbackMin = meta.EstSessionMinMinutes!.Value;
            int fallbackMax = Math.Max(fallbackMin + 10, meta.EstSessionMaxMinutes!.Value);
            int fallbackMed = (int)Math.Round((fallbackMin + fallbackMax) / 2.0);
            return new ResolvedEstimate(
                SessionEstimateSource.GameInfo,
                SessionEstimateConfidence.Likely,
                fallbackMin,
                fallbackMax,
                fallbackMed,
                $"Sessions usually run {SessionLengthEstimator.FormatRangeFriendly(fallbackMin, fallbackMax)}",
                "From game info",
                sessionCount,
                IsKnownOfflineMatch: true);
        }

        // 3. "Rough guess" (Possible): offline JSON table -> user overall median -> 45 min
        var offline = _estimator.EstimateOffline(game.Title, userOverallMedianMinutes, fallbackDefaultMinutes);
        return new ResolvedEstimate(
            SessionEstimateSource.RoughGuess,
            SessionEstimateConfidence.Possible,
            offline.MinMinutes,
            offline.MaxMinutes,
            offline.MedianMinutes,
            offline.Reason,
            "Rough guess",
            sessionCount,
            IsKnownOfflineMatch: offline.IsKnownMatch);
    }

    private static int ComputePercentile(List<int> unsorted, double percentile)
    {
        var copy = new List<int>(unsorted);
        copy.Sort();
        return ComputePercentileSorted(copy, percentile);
    }

    private static int ComputePercentileSorted(List<int> sorted, double percentile)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];

        double idx = Math.Clamp(percentile, 0.0, 1.0) * (sorted.Count - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return sorted[lo];

        double frac = idx - lo;
        return (int)Math.Round(sorted[lo] + ((sorted[hi] - sorted[lo]) * frac));
    }

    private readonly record struct ResolvedEstimate(
        SessionEstimateSource Source,
        SessionEstimateConfidence Confidence,
        int MinMinutes,
        int MaxMinutes,
        int MedianMinutes,
        string Reason,
        string SourceLabel,
        int SessionCount,
        bool IsKnownOfflineMatch);
}
