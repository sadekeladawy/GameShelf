using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

public sealed record SessionRangeEstimate(
    int MinMinutes,
    int MaxMinutes,
    int MedianMinutes,
    string Reason,
    bool IsKnownMatch,
    bool IsStoryLike);

/// <summary>
/// Evaluates typical session lengths from online genres/tags/modes + time-to-beat hints
/// OR from the embedded offline JSON table (Resources/session_length_table.json).
/// Never uses total time-to-beat directly as session length — only as a gentle story-pacing hint.
/// </summary>
public sealed class SessionLengthEstimator
{
    private static readonly Lazy<SessionTableData> SharedTable = new(LoadEmbeddedTable);

    private readonly SessionTableData _table;

    public SessionLengthEstimator(string? overrideJson = null)
    {
        _table = !string.IsNullOrWhiteSpace(overrideJson)
            ? ParseTable(overrideJson)
            : SharedTable.Value;
    }

    public int DefaultFallbackMinutes => _table.DefaultFallbackMinutes > 0 ? _table.DefaultFallbackMinutes : 45;

    /// <summary>
    /// Derives an estimated session length range from online metadata (genres, tags, modes, optional time-to-beat).
    /// Returns null if metadata contains no recognizable signals at all.
    /// </summary>
    public SessionRangeEstimate? EstimateFromOnlineMeta(GameMeta meta, string gameTitle)
    {
        if (meta.IsFailureRecord) return null;

        var signalTokens = new List<string>();
        if (meta.Genres is not null) signalTokens.AddRange(meta.Genres);
        if (meta.Tags is not null) signalTokens.AddRange(meta.Tags);
        if (meta.Modes is not null) signalTokens.AddRange(meta.Modes);

        bool hasSignals = signalTokens.Count > 0 || meta.TimeToBeatNormalSeconds is > 0;
        if (!hasSignals) return null;

        // First match structured genres/tags/modes against the category table
        var matchedCategories = MatchCategories(signalTokens);

        int minMins;
        int maxMins;
        bool isStoryLike;
        string reason;

        if (matchedCategories.Count > 0)
        {
            // When online metadata includes explicit match-based/competitive signals alongside generic "Action",
            // prioritize the more specific non-generic categories.
            var specific = matchedCategories.Where(static c => c.MatchWeight >= 2).ToList();
            var chosen = specific.Count > 0 ? specific : matchedCategories;

            // Blend up to top 2 matching categories for balanced ranges
            var primary = chosen[0];
            if (chosen.Count >= 2 && chosen[0].MatchWeight == chosen[1].MatchWeight)
            {
                minMins = (int)Math.Round((chosen[0].Category.MinMinutes + chosen[1].Category.MinMinutes) / 2.0);
                maxMins = (int)Math.Round((chosen[0].Category.MaxMinutes + chosen[1].Category.MaxMinutes) / 2.0);
            }
            else
            {
                minMins = primary.Category.MinMinutes;
                maxMins = primary.Category.MaxMinutes;
            }

            isStoryLike = chosen.Any(static c => c.Category.IsStoryLike) &&
                          !chosen.Any(static c => string.Equals(c.Category.Id, "match_multiplayer", StringComparison.OrdinalIgnoreCase));
            reason = primary.Category.ReasonTemplate;
        }
        else if (TryMatchKnownTitle(gameTitle, out var known))
        {
            minMins = known.MinMinutes;
            maxMins = known.MaxMinutes;
            isStoryLike = known.IsStoryLike;
            reason = known.Reason;
        }
        else if (meta.TimeToBeatNormalSeconds is > 0)
        {
            // Pure story game with time-to-beat but unrecognized genres
            minMins = 45;
            maxMins = 120;
            isStoryLike = true;
            reason = "Story sessions usually run 45 min–2 h";
        }
        else
        {
            return null;
        }

        // Apply gentle time-to-beat hint ONLY for story-type games (never use total TTB as session length!)
        if (isStoryLike && meta.TimeToBeatNormalSeconds is > 0)
        {
            double normalHours = meta.TimeToBeatNormalSeconds.Value / 3600.0;
            int roundedHours = Math.Max(1, (int)Math.Round(normalHours));

            if (normalHours > 30.0)
            {
                maxMins = Math.Min(210, maxMins + 30);
                minMins = Math.Max(minMins, 60);
            }
            else if (normalHours < 6.0)
            {
                maxMins = Math.Min(maxMins, 90);
                minMins = Math.Min(minMins, 45);
            }

            if (normalHours >= 2.0)
            {
                string rangeStr = FormatRangeFriendly(minMins, maxMins);
                reason = $"Story takes about {roundedHours} h, sessions are usually {rangeStr}";
            }
        }

        minMins = Math.Clamp(minMins, 10, 240);
        maxMins = Math.Clamp(Math.Max(minMins + 10, maxMins), 15, 300);
        int median = (int)Math.Round((minMins + maxMins) / 2.0);
        return new SessionRangeEstimate(minMins, maxMins, median, reason, IsKnownMatch: true, IsStoryLike: isStoryLike);
    }

    /// <summary>
    /// Computes an offline "Rough guess" estimate from known titles, title keywords, or fallback median.
    /// Always returns a valid estimate so suggestions work from day one with zero sessions and zero internet.
    /// </summary>
    public SessionRangeEstimate EstimateOffline(string gameTitle, int? userOverallMedianMinutes = null, int? configuredFallbackMinutes = null)
    {
        if (TryMatchKnownTitle(gameTitle, out var known))
        {
            int median = (int)Math.Round((known.MinMinutes + known.MaxMinutes) / 2.0);
            return new SessionRangeEstimate(
                known.MinMinutes,
                known.MaxMinutes,
                median,
                known.Reason,
                IsKnownMatch: true,
                IsStoryLike: known.IsStoryLike);
        }

        var matched = MatchCategories([gameTitle]);
        if (matched.Count > 0)
        {
            var top = matched[0].Category;
            int median = (int)Math.Round((top.MinMinutes + top.MaxMinutes) / 2.0);
            return new SessionRangeEstimate(
                top.MinMinutes,
                top.MaxMinutes,
                median,
                top.ReasonTemplate,
                IsKnownMatch: true,
                IsStoryLike: top.IsStoryLike);
        }

        int fallbackMedian = userOverallMedianMinutes is > 0
            ? Math.Clamp(userOverallMedianMinutes.Value, 15, 180)
            : Math.Clamp(configuredFallbackMinutes ?? DefaultFallbackMinutes, 15, 180);
        int low = Math.Max(15, (int)Math.Round(fallbackMedian * 0.70));
        int high = Math.Min(240, Math.Max(low + 15, (int)Math.Round(fallbackMedian * 1.35)));
        string reason = userOverallMedianMinutes is > 0
            ? $"Rough guess based on your ~{FitMyTimeService.FormatDurationChip(fallbackMedian)} pace"
            : $"Rough guess (usually ~{FitMyTimeService.FormatDurationChip(fallbackMedian)})";
        return new SessionRangeEstimate(low, high, fallbackMedian, reason, IsKnownMatch: false, IsStoryLike: false);
    }

    public static string FormatRangeFriendly(int minMinutes, int maxMinutes)
    {
        if (minMinutes >= 60 && maxMinutes >= 60 && minMinutes % 30 == 0 && maxMinutes % 30 == 0)
        {
            string lo = FormatHoursNumber(minMinutes / 60.0);
            string hi = FormatHoursNumber(maxMinutes / 60.0);
            return lo == hi ? $"{lo} h" : $"{lo}–{hi} h";
        }
        return $"{FitMyTimeService.FormatDurationChip(minMinutes)}–{FitMyTimeService.FormatDurationChip(maxMinutes)}";
    }

    private static string FormatHoursNumber(double hours) =>
        Math.Abs(hours - Math.Round(hours)) < 0.05
            ? ((int)Math.Round(hours)).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : hours.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private bool TryMatchKnownTitle(string? title, out KnownTitleRule matched)
    {
        matched = null!;
        string normTitle = TitleSimilarityMatcher.Normalize(title);
        if (string.IsNullOrWhiteSpace(normTitle)) return false;

        KnownTitleRule? best = null;
        int bestLen = 0;
        foreach (var rule in _table.KnownTitles)
        {
            string normRule = TitleSimilarityMatcher.Normalize(rule.Match);
            if (string.IsNullOrEmpty(normRule)) continue;

            bool isExact = string.Equals(normTitle, normRule, StringComparison.Ordinal);
            bool isWordPrefix = normTitle.StartsWith(normRule + " ", StringComparison.Ordinal);
            bool isWholePhrase = normRule.Length >= 6 && ContainsWholePhrase(normTitle, normRule);

            if (isExact || isWordPrefix || isWholePhrase)
            {
                int score = (isExact ? 1000 : 0) + normRule.Length;
                if (score > bestLen)
                {
                    bestLen = score;
                    best = rule;
                }
            }
        }

        if (best is not null)
        {
            matched = best;
            return true;
        }
        return false;
    }

    private List<(CategoryRule Category, int MatchWeight)> MatchCategories(IEnumerable<string> rawSignals)
    {
        var normalizedSignals = rawSignals
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim().ToLowerInvariant())
            .ToList();

        if (normalizedSignals.Count == 0) return new List<(CategoryRule, int)>();

        var combined = " " + string.Join(" | ", normalizedSignals) + " ";
        var hits = new List<(CategoryRule Category, int MatchWeight)>();

        foreach (var cat in _table.Categories)
        {
            int weight = 0;
            foreach (var kw in cat.Keywords)
            {
                if (string.IsNullOrWhiteSpace(kw)) continue;
                string normKw = kw.Trim().ToLowerInvariant();
                if (normalizedSignals.Any(s => string.Equals(s, normKw, StringComparison.Ordinal)))
                {
                    // Exact genre/tag match counts stronger; generic single words ("action", "adventure") stay lighter
                    weight += IsGenericGenreWord(normKw) ? 1 : 3;
                }
                else if (ContainsWholePhrase(combined, normKw))
                {
                    weight += IsGenericGenreWord(normKw) ? 1 : 2;
                }
            }

            if (weight > 0)
            {
                hits.Add((cat, weight));
            }
        }

        return hits
            .OrderByDescending(static h => h.MatchWeight)
            .ToList();
    }

    private static bool IsGenericGenreWord(string kw) =>
        kw is "action" or "adventure" or "casual" or "indie" or "single-player" or "multiplayer";

    private static bool ContainsWholePhrase(string haystack, string needle)
    {
        int idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + needle.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            idx = haystack.IndexOf(needle, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static SessionTableData LoadEmbeddedTable()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("GameShelf.Core.Resources.session_length_table.json");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                return ParseTable(reader.ReadToEnd());
            }
        }
        catch
        {
            // Fall through to safe built-in defaults
        }

        return new SessionTableData();
    }

    private static SessionTableData ParseTable(string json)
    {
        try
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<SessionTableData>(json, opts) ?? new SessionTableData();
        }
        catch
        {
            return new SessionTableData();
        }
    }

    private sealed class SessionTableData
    {
        [JsonPropertyName("defaultFallbackMinutes")]
        public int DefaultFallbackMinutes { get; set; } = 45;

        [JsonPropertyName("categories")]
        public List<CategoryRule> Categories { get; set; } = new();

        [JsonPropertyName("knownTitles")]
        public List<KnownTitleRule> KnownTitles { get; set; } = new();
    }

    private sealed class CategoryRule
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("minMinutes")]
        public int MinMinutes { get; set; } = 30;

        [JsonPropertyName("maxMinutes")]
        public int MaxMinutes { get; set; } = 60;

        [JsonPropertyName("isStoryLike")]
        public bool IsStoryLike { get; set; }

        [JsonPropertyName("reasonTemplate")]
        public string ReasonTemplate { get; set; } = string.Empty;

        [JsonPropertyName("keywords")]
        public List<string> Keywords { get; set; } = new();
    }

    private sealed class KnownTitleRule
    {
        [JsonPropertyName("match")]
        public string Match { get; set; } = string.Empty;

        [JsonPropertyName("minMinutes")]
        public int MinMinutes { get; set; } = 30;

        [JsonPropertyName("maxMinutes")]
        public int MaxMinutes { get; set; } = 60;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;

        [JsonPropertyName("isStoryLike")]
        public bool IsStoryLike { get; set; }
    }
}
