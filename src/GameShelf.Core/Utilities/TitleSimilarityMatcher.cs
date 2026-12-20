using System.Text;
using System.Text.RegularExpressions;

namespace GameShelf.Core.Utilities;

/// <summary>
/// Strict normalized-title similarity matcher for SteamGridDB autocomplete searches.
/// Ensures wrong games (different sequels, partial substring hits, unrelated words) are never accepted.
/// </summary>
public static partial class TitleSimilarityMatcher
{
    public const double AcceptanceThreshold = 0.85;

    private static readonly Dictionary<string, string> RomanToArabic = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ii"] = "2",
        ["iii"] = "3",
        ["iv"] = "4",
        ["v"] = "5",
        ["vi"] = "6",
        ["vii"] = "7",
        ["viii"] = "8",
        ["ix"] = "9",
        ["x"] = "10"
    };

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled)]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"^\d+$", RegexOptions.Compiled)]
    private static partial Regex DigitsOnlyRegex();

    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;

        var cleaned = title
            .Replace("™", " ", StringComparison.Ordinal)
            .Replace("®", " ", StringComparison.Ordinal)
            .Replace("©", " ", StringComparison.Ordinal)
            .Replace("&", " and ", StringComparison.Ordinal)
            .Normalize(NormalizationForm.FormKD);

        // Strip diacritics (e.g., Pokémon -> pokemon)
        var sb = new StringBuilder(cleaned.Length);
        foreach (char c in cleaned)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) !=
                System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        var rawTokens = NonAlnumRegex()
            .Replace(sb.ToString().ToLowerInvariant(), " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (rawTokens.Length == 0) return string.Empty;

        for (int i = 0; i < rawTokens.Length; i++)
        {
            // Convert trailing/non-leading Roman numerals (e.g. "Hades II" -> "hades 2")
            if (i > 0 && RomanToArabic.TryGetValue(rawTokens[i], out var arabic))
            {
                rawTokens[i] = arabic;
            }
        }

        return string.Join(' ', rawTokens);
    }

    public static double ComputeSimilarity(string? queryTitle, string? candidateTitle)
    {
        var a = Normalize(queryTitle);
        var b = Normalize(candidateTitle);

        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
        if (string.Equals(a, b, StringComparison.Ordinal)) return 1.0;

        var tokensA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tokensB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Guard against sequel/year mismatches (e.g. "Portal 2" vs "Portal", "FC 27" vs "FC 24")
        var numsA = tokensA.Where(static t => DigitsOnlyRegex().IsMatch(t)).ToHashSet(StringComparer.Ordinal);
        var numsB = tokensB.Where(static t => DigitsOnlyRegex().IsMatch(t)).ToHashSet(StringComparer.Ordinal);

        if (numsA.Count > 0 && numsB.Count > 0 && !numsA.SetEquals(numsB))
        {
            return 0.0;
        }

        // One side has a sequel/year number and the other does not (e.g. "Hades" vs "Hades 2")
        if (numsA.Count != numsB.Count)
        {
            return 0.50;
        }

        // Token Dice coefficient
        var setA = tokensA.ToHashSet(StringComparer.Ordinal);
        var setB = tokensB.ToHashSet(StringComparer.Ordinal);
        int intersection = setA.Count(setB.Contains);
        double dice = (2.0 * intersection) / (setA.Count + setB.Count);

        // Character Levenshtein similarity
        int dist = LevenshteinDistance(a, b);
        int maxLen = Math.Max(a.Length, b.Length);
        double lev = 1.0 - ((double)dist / maxLen);

        double combined = (0.55 * lev) + (0.45 * dice);

        // If candidate has extra words not in query (or vice versa) on short single-word queries,
        // prevent false matches like "Blackwood" matching "Blackwood Crossing"
        if (Math.Min(setA.Count, setB.Count) == 1 && Math.Max(setA.Count, setB.Count) > 1)
        {
            combined = Math.Min(combined, 0.72);
        }

        return Math.Clamp(combined, 0.0, 1.0);
    }

    public static bool IsAcceptableMatch(string? queryTitle, string? candidateTitle) =>
        ComputeSimilarity(queryTitle, candidateTitle) >= AcceptanceThreshold;

    private static int LevenshteinDistance(string s, string t)
    {
        int n = s.Length;
        int m = t.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }
}
