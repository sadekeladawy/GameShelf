using System.Text.RegularExpressions;

namespace GameShelf.Core.Utilities;

public static partial class PathNormalizer
{
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        // Strip trailing icon index if path came from DisplayIcon like "C:\Game\game.exe,0"
        int commaIdx = trimmed.LastIndexOf(',');
        if (commaIdx > 2 && trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is >= 0 and var exeIdx && commaIdx > exeIdx)
        {
            trimmed = trimmed[..commaIdx].Trim().Trim('"');
        }

        try
        {
            var full = Path.GetFullPath(trimmed);
            return TrimTrailingSeparators(full);
        }
        catch
        {
            return TrimTrailingSeparators(trimmed.Replace('/', '\\'));
        }
    }

    public static string NormalizeKey(string? path)
    {
        return NormalizePath(path).ToUpperInvariant();
    }

    public static string NormalizeTitleKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var cleaned = CleanDisplayTitle(title);
        cleaned = cleaned
            .Replace("™", "", StringComparison.Ordinal)
            .Replace("®", "", StringComparison.Ordinal)
            .Replace("©", "", StringComparison.Ordinal);

        return NonAlphaNumUnicodeRegex().Replace(cleaned, string.Empty).ToLowerInvariant();
    }

    public static string CleanDisplayTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return string.Empty;
        }

        var name = rawTitle.Trim();
        name = RepackDashSuffixRegex().Replace(name, string.Empty);
        name = TrailingBracketTagRegex().Replace(name, string.Empty);
        name = TrailingVersionWordRegex().Replace(name, string.Empty);
        name = TrailingBuildDateRegex().Replace(name, string.Empty);

        if (!name.Contains(' ') && name.Contains('_'))
        {
            name = name.Replace('_', ' ');
        }

        name = MultiSpaceRegex().Replace(name, " ").Trim(' ', '-', '_');
        return string.IsNullOrWhiteSpace(name) ? rawTitle.Trim() : name;
    }

    public static bool PathsEqual(string? a, string? b)
    {
        var na = NormalizeKey(a);
        var nb = NormalizeKey(b);
        return !string.IsNullOrEmpty(na) && string.Equals(na, nb, StringComparison.Ordinal);
    }

    public static bool IsSubPathOf(string candidatePath, string parentPath)
    {
        var candidate = NormalizeKey(candidatePath);
        var parent = NormalizeKey(parentPath);

        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(parent))
        {
            return false;
        }

        if (string.Equals(candidate, parent, StringComparison.Ordinal))
        {
            return true;
        }

        var parentWithSep = parent.EndsWith('\\') ? parent : parent + "\\";
        return candidate.StartsWith(parentWithSep, StringComparison.Ordinal);
    }

    private static string TrimTrailingSeparators(string path)
    {
        if (path.Length == 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
        {
            return path[..2] + "\\";
        }

        return path.TrimEnd('\\', '/');
    }

    [GeneratedRegex(@"[^\p{L}\p{Nd}]")]
    private static partial Regex NonAlphaNumUnicodeRegex();

    [GeneratedRegex(@"\s*-\s*(ElAmigos|DODI[\s\-]?Repacks?|FitGirl|CODEX|PLAZA|RUNE|EMPRESS|FLT|TENOKE|GOG|Portable).*$", RegexOptions.IgnoreCase)]
    private static partial Regex RepackDashSuffixRegex();

    [GeneratedRegex(@"\s*(\[(portable|gog|win64|win32|x64|x86|repack|fitgirl|dodi|codex|plaza|elamigos)\])+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingBracketTagRegex();

    [GeneratedRegex(@"\s*(?:[_\-\s]+)?(?:version|ver\.?|v)\s*\d+(?:[\.\-]\d+){0,3}\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingVersionWordRegex();

    [GeneratedRegex(@"\s*\(?(?:build\s*)?\d{2,4}\.\d{2}\.\d{2,4}\)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingBuildDateRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
}
