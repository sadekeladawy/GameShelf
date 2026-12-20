using System.Globalization;
using System.Text;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.Core.Utilities;

public sealed record QuickLaunchResultItem(
    Game Game,
    string SectionLabel,
    int MatchScore,
    string? FitReason = null);

public sealed record QuickLaunchSearchResult(
    IReadOnlyList<QuickLaunchResultItem> Items,
    string? MatchedCollectionId,
    string? MatchedCollectionName,
    bool IsEmptyQueryMode,
    int? DurationFilterMinutes = null);

/// <summary>
/// Pre-indexed, zero-IO, offline in-memory search engine for Quick Launch.
/// Supports case/diacritics-insensitive substring, partial-word, acronym/initials ("gta" -> "Grand Theft Auto V"),
/// light fuzzy typo matching, "#collection" prefix filtering, and "Fit my time" duration queries ("30m", "1.5h", "90").
/// </summary>
public sealed class QuickLaunchSearchEngine
{
    private readonly FitMyTimeService _fitMyTime = new();
    private volatile IndexSnapshot _snapshot = IndexSnapshot.Empty;

    public int IndexedGameCount => _snapshot.Entries.Count;

    public void RebuildIndex(
        IEnumerable<Game> games,
        IEnumerable<GameCollection>? collections = null,
        IEnumerable<CollectionMembership>? memberships = null,
        IEnumerable<PlaySession>? sessions = null,
        IReadOnlyDictionary<string, GameNote>? latestNotes = null,
        AppSettings? settings = null,
        IReadOnlyDictionary<string, GameMeta>? gameMetaById = null)
    {
        var collectionList = (collections ?? Array.Empty<GameCollection>())
            .OrderBy(static c => c.SortOrder)
            .ThenBy(static c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(static c => new IndexedCollection(
                c,
                Normalize(c.Name),
                NormalizeCompact(c.Name)))
            .ToList();

        var membershipList = memberships?.ToList() ?? new List<CollectionMembership>();
        var membershipMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in membershipList)
        {
            if (!membershipMap.TryGetValue(m.GameId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                membershipMap[m.GameId] = set;
            }

            set.Add(m.CollectionId);
        }

        var entries = new List<IndexedGame>();
        foreach (var game in games)
        {
            var normalizedTitle = Normalize(game.Title);
            var words = SplitWords(normalizedTitle);
            var initials = BuildInitials(words);
            var initialsWithDigits = BuildInitialsWithTrailingNumbers(words);
            var normalizedPlatform = Normalize(game.EffectiveSource);

            membershipMap.TryGetValue(game.Id, out var gameCollections);

            entries.Add(new IndexedGame(
                game,
                normalizedTitle,
                words,
                initials,
                initialsWithDigits,
                normalizedPlatform,
                gameCollections ?? EmptySet));
        }

        _snapshot = new IndexSnapshot(
            entries,
            collectionList,
            membershipList,
            sessions?.ToList() ?? new List<PlaySession>(),
            latestNotes ?? new Dictionary<string, GameNote>(StringComparer.OrdinalIgnoreCase),
            settings,
            gameMetaById is not null
                ? new Dictionary<string, GameMeta>(gameMetaById, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, GameMeta>(StringComparer.OrdinalIgnoreCase));
    }

    public QuickLaunchSearchResult Search(string? rawQuery, string? explicitCollectionId = null, int maxResults = 7)
    {
        var snap = _snapshot;
        var trimmed = (rawQuery ?? string.Empty).Trim();

        string? matchedCollectionId = explicitCollectionId;
        string? matchedCollectionName = null;
        string textQuery = trimmed;

        if (!string.IsNullOrWhiteSpace(explicitCollectionId))
        {
            matchedCollectionName = snap.Collections
                .FirstOrDefault(c => string.Equals(c.Model.Id, explicitCollectionId, StringComparison.OrdinalIgnoreCase))
                ?.Model.Name;
        }

        // Parse "#collection" prefix syntax (e.g. "#racing" or "#racing forza")
        if (trimmed.StartsWith('#'))
        {
            var afterHash = trimmed[1..];
            int spaceIdx = afterHash.IndexOf(' ');
            string tagToken = spaceIdx >= 0 ? afterHash[..spaceIdx] : afterHash;
            textQuery = spaceIdx >= 0 ? afterHash[(spaceIdx + 1)..].Trim() : string.Empty;

            if (!string.IsNullOrWhiteSpace(tagToken))
            {
                var matched = FindCollectionByTag(snap.Collections, tagToken);
                if (matched is not null)
                {
                    matchedCollectionId = matched.Model.Id;
                    matchedCollectionName = matched.Model.Name;
                }
                else
                {
                    // User typed "#unknown" -> no matches for unknown collection
                    return new QuickLaunchSearchResult(
                        Array.Empty<QuickLaunchResultItem>(),
                        null,
                        null,
                        IsEmptyQueryMode: false);
                }
            }
            else
            {
                textQuery = string.Empty;
            }
        }

        // Empty query and no collection filter -> Recent (last 5 played) + Favorites (fill remaining up to maxResults)
        if (string.IsNullOrWhiteSpace(textQuery) && string.IsNullOrWhiteSpace(matchedCollectionId))
        {
            return BuildEmptyQuerySuggestions(snap.Entries, maxResults);
        }

        IEnumerable<IndexedGame> candidates = snap.Entries;
        if (!string.IsNullOrWhiteSpace(matchedCollectionId))
        {
            candidates = candidates.Where(e => e.CollectionIds.Contains(matchedCollectionId));
        }

        if (string.IsNullOrWhiteSpace(textQuery))
        {
            var collectionGames = candidates
                .OrderByDescending(static e => e.Game.IsFavorite)
                .ThenByDescending(static e => e.Game.LastPlayedUtc.HasValue)
                .ThenByDescending(static e => e.Game.LastPlayedUtc)
                .ThenByDescending(static e => e.Game.TotalPlaytimeSeconds)
                .ThenBy(static e => e.Game.Title, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .Select(e => new QuickLaunchResultItem(e.Game, matchedCollectionName ?? "Collection", 500))
                .ToList();

            return new QuickLaunchSearchResult(
                collectionGames,
                matchedCollectionId,
                matchedCollectionName,
                IsEmptyQueryMode: false);
        }

        // v1.6.0 "Fit my time" duration search in Quick Launch ("30m", "45 min", "1h", "1.5h", "90")
        if (FitMyTimeService.TryParseDurationMinutes(textQuery, out int durationMinutes))
        {
            var candidateGames = candidates.Select(static c => c.Game).ToList();
            var fitResult = _fitMyTime.SuggestGames(
                durationMinutes,
                candidateGames,
                snap.Sessions,
                snap.Memberships,
                snap.LatestNotes,
                snap.Settings,
                maxResults: Math.Min(maxResults, 6),
                gameMetaById: snap.GameMetaById);

            string sectionLabel = $"Fits {FitMyTimeService.FormatDurationChip(durationMinutes)}";
            var fitItems = fitResult.Suggestions
                .Select(s => new QuickLaunchResultItem(
                    s.Game,
                    sectionLabel,
                    (int)Math.Round(s.Score * 10),
                    $"{s.PrimaryReason} · {s.SourceLabel}"))
                .ToList();

            return new QuickLaunchSearchResult(
                fitItems,
                matchedCollectionId,
                matchedCollectionName,
                IsEmptyQueryMode: false,
                DurationFilterMinutes: durationMinutes);
        }

        var normalizedQuery = Normalize(textQuery);
        var queryTokens = SplitWords(normalizedQuery);
        var compactQuery = NormalizeCompact(textQuery);

        var scored = new List<(IndexedGame Entry, int Score)>();
        foreach (var entry in candidates)
        {
            int score = ScoreEntry(entry, normalizedQuery, compactQuery, queryTokens);
            if (score > 0)
            {
                scored.Add((entry, score));
            }
        }

        var results = scored
            .OrderByDescending(static s => s.Score)
            .ThenByDescending(static s => s.Entry.Game.IsFavorite)
            .ThenByDescending(static s => s.Entry.Game.LastPlayedUtc.HasValue)
            .ThenByDescending(static s => s.Entry.Game.LastPlayedUtc)
            .ThenByDescending(static s => s.Entry.Game.TotalPlaytimeSeconds)
            .ThenBy(static s => s.Entry.Game.Title, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .Select(s => new QuickLaunchResultItem(
                s.Entry.Game,
                matchedCollectionName ?? "Matches",
                s.Score))
            .ToList();

        return new QuickLaunchSearchResult(
            results,
            matchedCollectionId,
            matchedCollectionName,
            IsEmptyQueryMode: false);
    }

    private static QuickLaunchSearchResult BuildEmptyQuerySuggestions(IReadOnlyList<IndexedGame> entries, int maxResults)
    {
        var items = new List<QuickLaunchResultItem>(maxResults);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Recent: up to 5 most recently played games
        var recent = entries
            .Where(static e => e.Game.LastPlayedUtc.HasValue)
            .OrderByDescending(static e => e.Game.LastPlayedUtc)
            .Take(Math.Min(5, maxResults));

        foreach (var e in recent)
        {
            if (seen.Add(e.Game.Id))
            {
                items.Add(new QuickLaunchResultItem(e.Game, "Recent", 100));
            }
        }

        // Favorites: remaining slots up to maxResults
        if (items.Count < maxResults)
        {
            var favorites = entries
                .Where(e => e.Game.IsFavorite && !seen.Contains(e.Game.Id))
                .OrderByDescending(static e => e.Game.LastPlayedUtc.HasValue)
                .ThenByDescending(static e => e.Game.LastPlayedUtc)
                .ThenByDescending(static e => e.Game.TotalPlaytimeSeconds)
                .ThenBy(static e => e.Game.Title, StringComparer.OrdinalIgnoreCase);

            foreach (var e in favorites)
            {
                if (items.Count >= maxResults) break;
                if (seen.Add(e.Game.Id))
                {
                    items.Add(new QuickLaunchResultItem(e.Game, "Favorites", 90));
                }
            }
        }

        // If user has neither recent plays nor favorites yet, show top games alphabetically so the list isn't blank
        if (items.Count == 0 && entries.Count > 0)
        {
            foreach (var e in entries
                .OrderByDescending(static x => x.Game.TotalPlaytimeSeconds)
                .ThenBy(static x => x.Game.Title, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults))
            {
                items.Add(new QuickLaunchResultItem(e.Game, "Library", 50));
            }
        }

        return new QuickLaunchSearchResult(items, null, null, IsEmptyQueryMode: true);
    }

    private static IndexedCollection? FindCollectionByTag(IReadOnlyList<IndexedCollection> collections, string rawTag)
    {
        var normTag = Normalize(rawTag);
        var compactTag = NormalizeCompact(rawTag);

        if (string.IsNullOrEmpty(normTag)) return null;

        // 1. Exact normalized or compact match
        var exact = collections.FirstOrDefault(c =>
            c.NormalizedName.Equals(normTag, StringComparison.Ordinal) ||
            c.CompactName.Equals(compactTag, StringComparison.Ordinal));
        if (exact is not null) return exact;

        // 2. Prefix match
        var prefix = collections.FirstOrDefault(c =>
            c.NormalizedName.StartsWith(normTag, StringComparison.Ordinal) ||
            c.CompactName.StartsWith(compactTag, StringComparison.Ordinal));
        if (prefix is not null) return prefix;

        // 3. Contains match
        return collections.FirstOrDefault(c =>
            c.NormalizedName.Contains(normTag, StringComparison.Ordinal) ||
            c.CompactName.Contains(compactTag, StringComparison.Ordinal));
    }

    private static int ScoreEntry(
        IndexedGame entry,
        string normalizedQuery,
        string compactQuery,
        string[] queryTokens)
    {
        if (string.IsNullOrEmpty(normalizedQuery)) return 0;

        // 1. Exact title match
        if (entry.NormalizedTitle.Equals(normalizedQuery, StringComparison.Ordinal))
        {
            return 1000;
        }

        // 2. Title starts with full query
        if (entry.NormalizedTitle.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            return 880;
        }

        // 3. Word-prefix match (every query token matches start of a word in title)
        if (queryTokens.Length > 0 && AllTokensMatchWordPrefix(entry.Words, queryTokens))
        {
            return 800;
        }

        // 4. Initials / acronym match ("gta" -> "Grand Theft Auto V", "rdr2" -> "Red Dead Redemption 2")
        if (compactQuery.Length >= 2 &&
            ((entry.Initials.Length >= compactQuery.Length &&
              entry.Initials.StartsWith(compactQuery, StringComparison.Ordinal)) ||
             (entry.InitialsWithDigits.Length >= compactQuery.Length &&
              entry.InitialsWithDigits.StartsWith(compactQuery, StringComparison.Ordinal))))
        {
            return 740;
        }

        // 5. Direct substring in title
        int idx = entry.NormalizedTitle.IndexOf(normalizedQuery, StringComparison.Ordinal);
        if (idx >= 0)
        {
            return 640 - Math.Min(idx, 40);
        }

        // 6. All query tokens appear anywhere in title
        if (queryTokens.Length > 1 && queryTokens.All(t => entry.NormalizedTitle.Contains(t, StringComparison.Ordinal)))
        {
            return 560;
        }

        // 7. Light fuzzy typo matching (for queries >= 3 chars)
        if (queryTokens.Length > 0 && normalizedQuery.Length >= 3)
        {
            int fuzzyScore = ScoreFuzzy(entry, normalizedQuery, queryTokens);
            if (fuzzyScore > 0)
            {
                return fuzzyScore;
            }
        }

        // 8. Platform/source fallback match (e.g. typing "steam" or "epic")
        if (entry.NormalizedPlatform.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            return 300;
        }

        return 0;
    }

    private static bool AllTokensMatchWordPrefix(string[] titleWords, string[] queryTokens)
    {
        if (titleWords.Length == 0) return false;
        foreach (var token in queryTokens)
        {
            bool matched = false;
            foreach (var word in titleWords)
            {
                if (word.StartsWith(token, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched) return false;
        }

        return true;
    }

    private static int ScoreFuzzy(IndexedGame entry, string normalizedQuery, string[] queryTokens)
    {
        // Match each query token against the closest title word with bounded Damerau-Levenshtein distance
        int totalDistance = 0;
        foreach (var token in queryTokens)
        {
            if (token.Length <= 2)
            {
                if (!entry.Words.Any(w => w.StartsWith(token, StringComparison.Ordinal)))
                {
                    return 0;
                }
                continue;
            }

            int maxAllowed = token.Length >= 7 ? 2 : 1;
            int bestWordDist = int.MaxValue;

            foreach (var word in entry.Words)
            {
                if (word.StartsWith(token, StringComparison.Ordinal))
                {
                    bestWordDist = 0;
                    break;
                }

                // Compare against full word or prefix of word matching token length (+1)
                int d = DamerauLevenshteinBounded(token, word, maxAllowed);
                if (d < bestWordDist) bestWordDist = d;

                if (word.Length > token.Length)
                {
                    var prefix = word[..Math.Min(word.Length, token.Length + 1)];
                    int dp = DamerauLevenshteinBounded(token, prefix, maxAllowed);
                    if (dp < bestWordDist) bestWordDist = dp;
                }

                if (bestWordDist == 0) break;
            }

            if (bestWordDist > maxAllowed)
            {
                // Last chance: compare full single-word query against whole compact title if lengths are close
                if (queryTokens.Length == 1 && Math.Abs(entry.NormalizedTitle.Length - normalizedQuery.Length) <= maxAllowed)
                {
                    int fullDist = DamerauLevenshteinBounded(normalizedQuery, entry.NormalizedTitle, maxAllowed);
                    if (fullDist <= maxAllowed)
                    {
                        return 420 - (fullDist * 45);
                    }
                }

                return 0;
            }

            totalDistance += bestWordDist;
        }

        return Math.Max(340, 460 - (totalDistance * 45));
    }

    public static int DamerauLevenshteinBounded(string a, string b, int maxDistance)
    {
        int n = a.Length;
        int m = b.Length;
        if (Math.Abs(n - m) > maxDistance) return maxDistance + 1;
        if (n == 0) return m;
        if (m == 0) return n;

        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            int rowMin = int.MaxValue;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int val = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    val = Math.Min(val, d[i - 2, j - 2] + 1);
                }

                d[i, j] = val;
                if (val < rowMin) rowMin = val;
            }

            if (rowMin > maxDistance) return maxDistance + 1;
        }

        return d[n, m];
    }

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        var decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        bool lastWasSpace = true;

        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static string NormalizeCompact(string? input)
    {
        var norm = Normalize(input);
        return norm.Replace(" ", string.Empty, StringComparison.Ordinal);
    }

    private static string[] SplitWords(string normalized) =>
        string.IsNullOrEmpty(normalized)
            ? Array.Empty<string>()
            : normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string BuildInitials(string[] words)
    {
        if (words.Length == 0) return string.Empty;
        var sb = new StringBuilder(words.Length);
        foreach (var w in words)
        {
            if (w.Length > 0) sb.Append(w[0]);
        }
        return sb.ToString();
    }

    private static string BuildInitialsWithTrailingNumbers(string[] words)
    {
        if (words.Length == 0) return string.Empty;
        var sb = new StringBuilder(words.Length + 2);
        foreach (var w in words)
        {
            if (w.Length == 0) continue;
            if (w.All(char.IsDigit))
            {
                sb.Append(w);
            }
            else
            {
                sb.Append(w[0]);
            }
        }
        return sb.ToString();
    }

    private static readonly HashSet<string> EmptySet = new(StringComparer.OrdinalIgnoreCase);

    private sealed record IndexedCollection(GameCollection Model, string NormalizedName, string CompactName);

    private sealed record IndexedGame(
        Game Game,
        string NormalizedTitle,
        string[] Words,
        string Initials,
        string InitialsWithDigits,
        string NormalizedPlatform,
        HashSet<string> CollectionIds);

    private sealed record IndexSnapshot(
        IReadOnlyList<IndexedGame> Entries,
        IReadOnlyList<IndexedCollection> Collections,
        IReadOnlyList<CollectionMembership> Memberships,
        IReadOnlyList<PlaySession> Sessions,
        IReadOnlyDictionary<string, GameNote> LatestNotes,
        AppSettings? Settings,
        IReadOnlyDictionary<string, GameMeta> GameMetaById)
    {
        public static IndexSnapshot Empty { get; } = new(
            Array.Empty<IndexedGame>(),
            Array.Empty<IndexedCollection>(),
            Array.Empty<CollectionMembership>(),
            Array.Empty<PlaySession>(),
            new Dictionary<string, GameNote>(StringComparer.OrdinalIgnoreCase),
            null,
            new Dictionary<string, GameMeta>(StringComparer.OrdinalIgnoreCase));
    }
}
