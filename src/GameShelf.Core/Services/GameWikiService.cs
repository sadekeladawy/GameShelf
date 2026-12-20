using GameShelf.Core.Data;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Offline-first Personal Game Wiki &amp; "Welcome Back" Companion service (Workstream 2).
/// Stores markdown cheat sheets, checklists, validated web quick links, and permanent reference images
/// under %LOCALAPPDATA%\GameShelf\wiki\&lt;gameId&gt;\ (never touched by artwork cache clearing).
/// </summary>
public sealed class GameWikiService : IGameWikiService
{
    public static readonly string[] LinkCategories = ["Wiki", "Map", "Build", "Mods", "Guide"];

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp"
    };

    private readonly IGameRepository _repository;
    private readonly AppPaths _paths;

    public GameWikiService(IGameRepository repository, AppPaths paths)
    {
        _repository = repository;
        _paths = paths;
    }

    public async Task<GameWikiBundle> LoadWikiAsync(string gameId, CancellationToken cancellationToken = default)
    {
        var entry = await _repository.GetGameWikiEntryAsync(gameId, cancellationToken).ConfigureAwait(false);
        var checklist = await _repository.GetWikiChecklistAsync(gameId, cancellationToken).ConfigureAwait(false);
        var links = await _repository.GetWikiLinksAsync(gameId, cancellationToken).ConfigureAwait(false);
        var images = await _repository.GetWikiImagesAsync(gameId, cancellationToken).ConfigureAwait(false);

        return new GameWikiBundle
        {
            GameId = gameId,
            MarkdownNotes = entry?.MarkdownNotes ?? string.Empty,
            NotesUpdatedAtUtc = entry?.UpdatedAtUtc,
            Checklist = checklist.ToList(),
            Links = links.ToList(),
            Images = images.ToList()
        };
    }

    public async Task SaveNotesAsync(string gameId, string markdownNotes, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return;
        await _repository.UpsertGameWikiNotesAsync(gameId, markdownNotes ?? string.Empty, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameWikiChecklistItem> AddChecklistItemAsync(string gameId, string text, CancellationToken cancellationToken = default)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Checklist item text cannot be empty.", nameof(text));
        }

        if (trimmed.Length > 240)
        {
            trimmed = trimmed[..240].Trim();
        }

        var existing = await _repository.GetWikiChecklistAsync(gameId, cancellationToken).ConfigureAwait(false);
        int nextOrder = existing.Count > 0 ? existing.Max(static x => x.SortOrder) + 1 : 0;

        var item = new GameWikiChecklistItem
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            Text = trimmed,
            IsCompleted = false,
            SortOrder = nextOrder,
            CreatedAtUtc = DateTime.UtcNow
        };

        await _repository.UpsertWikiChecklistItemAsync(item, cancellationToken).ConfigureAwait(false);
        return item;
    }

    public Task ToggleChecklistItemAsync(string itemId, bool isCompleted, CancellationToken cancellationToken = default) =>
        _repository.SetWikiChecklistCompletedAsync(itemId, isCompleted, cancellationToken);

    public async Task MoveChecklistItemAsync(string gameId, string itemId, int delta, CancellationToken cancellationToken = default)
    {
        if (delta == 0) return;
        var items = (await _repository.GetWikiChecklistAsync(gameId, cancellationToken).ConfigureAwait(false)).ToList();
        int index = items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;

        int target = Math.Clamp(index + delta, 0, items.Count - 1);
        if (target == index) return;

        var moved = items[index];
        items.RemoveAt(index);
        items.Insert(target, moved);

        await _repository.ReorderWikiChecklistAsync(gameId, items.Select(static i => i.Id).ToList(), cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteChecklistItemAsync(string itemId, CancellationToken cancellationToken = default) =>
        _repository.DeleteWikiChecklistItemAsync(itemId, cancellationToken);

    public bool TryValidateWebUrl(string? rawUrl, out string normalizedUrl, out string? error)
    {
        normalizedUrl = string.Empty;
        error = null;

        var candidate = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            error = "Enter a website URL (http:// or https://).";
            return false;
        }

        // Only auto-prefix https:// when the user typed a bare domain like "eldenring.wiki.fextralife.com/..."
        // without any URI scheme or backslash/drive path.
        if (!candidate.Contains("://", StringComparison.Ordinal) &&
            !candidate.Contains(':', StringComparison.Ordinal) &&
            !candidate.StartsWith('\\') &&
            !candidate.StartsWith('/') &&
            candidate.Contains('.', StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            error = "That doesn't look like a valid web address.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Only http:// and https:// web links are allowed for safety.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "URL must include a valid host name.";
            return false;
        }

        normalizedUrl = uri.AbsoluteUri;
        return true;
    }

    public async Task<GameWikiLink> AddLinkAsync(
        string gameId,
        string label,
        string url,
        string category,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidateWebUrl(url, out var normalizedUrl, out var error))
        {
            throw new ArgumentException(error ?? "Invalid URL.", nameof(url));
        }

        var cleanLabel = (label ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanLabel))
        {
            cleanLabel = new Uri(normalizedUrl).Host.Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        var cleanCategory = LinkCategories.FirstOrDefault(c => string.Equals(c, (category ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
            ?? "Wiki";

        var existing = await _repository.GetWikiLinksAsync(gameId, cancellationToken).ConfigureAwait(false);
        int nextOrder = existing.Count > 0 ? existing.Max(static x => x.SortOrder) + 1 : 0;

        var link = new GameWikiLink
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            Label = cleanLabel.Length > 80 ? cleanLabel[..80] : cleanLabel,
            Url = normalizedUrl,
            Category = cleanCategory,
            SortOrder = nextOrder
        };

        await _repository.UpsertWikiLinkAsync(link, cancellationToken).ConfigureAwait(false);
        return link;
    }

    public Task DeleteLinkAsync(string linkId, CancellationToken cancellationToken = default) =>
        _repository.DeleteWikiLinkAsync(linkId, cancellationToken);

    public async Task<GameWikiImage> ImportImageFromFileAsync(
        string gameId,
        string sourceFilePath,
        string? label = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Image file was not found.", sourceFilePath);
        }

        var ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext) || !SupportedImageExtensions.Contains(ext))
        {
            throw new InvalidOperationException("Unsupported image format. Use PNG, JPG, WebP, or BMP.");
        }

        var destDir = GetGameWikiImagesFolder(gameId);
        Directory.CreateDirectory(destDir);

        var id = Guid.NewGuid().ToString("N");
        var destPath = Path.Combine(destDir, $"{id}{ext.ToLowerInvariant()}");
        await Task.Run(() => File.Copy(sourceFilePath, destPath, overwrite: true), cancellationToken).ConfigureAwait(false);

        var existing = await _repository.GetWikiImagesAsync(gameId, cancellationToken).ConfigureAwait(false);
        int nextOrder = existing.Count > 0 ? existing.Max(static x => x.SortOrder) + 1 : 0;

        var cleanLabel = string.IsNullOrWhiteSpace(label)
            ? Path.GetFileNameWithoutExtension(sourceFilePath)
            : label.Trim();

        var entry = new GameWikiImage
        {
            Id = id,
            GameId = gameId,
            Label = string.IsNullOrWhiteSpace(cleanLabel) ? "Reference" : (cleanLabel.Length > 60 ? cleanLabel[..60] : cleanLabel),
            FilePath = destPath,
            SortOrder = nextOrder,
            CreatedAtUtc = DateTime.UtcNow
        };

        await _repository.UpsertWikiImageAsync(entry, cancellationToken).ConfigureAwait(false);
        return entry;
    }

    public async Task<GameWikiImage> ImportImageFromPngBytesAsync(
        string gameId,
        byte[] pngBytes,
        string? label = null,
        CancellationToken cancellationToken = default)
    {
        if (pngBytes is null || pngBytes.Length == 0)
        {
            throw new ArgumentException("Image bytes cannot be empty.", nameof(pngBytes));
        }

        var destDir = GetGameWikiImagesFolder(gameId);
        Directory.CreateDirectory(destDir);

        var id = Guid.NewGuid().ToString("N");
        var destPath = Path.Combine(destDir, $"{id}.png");
        await File.WriteAllBytesAsync(destPath, pngBytes, cancellationToken).ConfigureAwait(false);

        var existing = await _repository.GetWikiImagesAsync(gameId, cancellationToken).ConfigureAwait(false);
        int nextOrder = existing.Count > 0 ? existing.Max(static x => x.SortOrder) + 1 : 0;

        var entry = new GameWikiImage
        {
            Id = id,
            GameId = gameId,
            Label = string.IsNullOrWhiteSpace(label) ? $"Pasted map {existing.Count + 1}" : label.Trim(),
            FilePath = destPath,
            SortOrder = nextOrder,
            CreatedAtUtc = DateTime.UtcNow
        };

        await _repository.UpsertWikiImageAsync(entry, cancellationToken).ConfigureAwait(false);
        return entry;
    }

    public async Task DeleteImageAsync(string imageId, CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetWikiImageByIdAsync(imageId, cancellationToken).ConfigureAwait(false);
        await _repository.DeleteWikiImageAsync(imageId, cancellationToken).ConfigureAwait(false);

        if (existing is not null && !string.IsNullOrWhiteSpace(existing.FilePath))
        {
            TryDeleteManagedWikiFile(existing.FilePath);
        }
    }

    public WelcomeBackSummary? BuildWelcomeBackSummary(
        Game game,
        GameNote? latestNote,
        IReadOnlyList<GameWikiChecklistItem>? uncheckedItems,
        bool hasWikiNotes,
        AppSettings settings,
        DateTime? nowUtc = null)
    {
        if (!settings.EnableWelcomeBackCard) return null;
        if (!game.LastPlayedUtc.HasValue) return null;

        int thresholdDays = Math.Clamp(settings.WelcomeBackDaysThreshold, 1, 365);
        var referenceUtc = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var lastUtc = game.LastPlayedUtc.Value.ToUniversalTime();
        int daysAway = (int)Math.Floor((referenceUtc - lastUtc).TotalDays);
        if (daysAway < thresholdDays) return null;

        var noteText = !string.IsNullOrWhiteSpace(latestNote?.NoteText) ? latestNote!.NoteText.Trim() : null;
        var openItems = uncheckedItems?.Where(static i => !i.IsCompleted).ToList() ?? [];

        // Only show when there is real helpful context to remind the player!
        if (noteText is null && openItems.Count == 0 && !hasWikiNotes)
        {
            return null;
        }

        string headline = daysAway == 1
            ? "Welcome back after 1 day"
            : $"Welcome back after {daysAway} days";

        return new WelcomeBackSummary(
            GameId: game.Id,
            DaysSinceLastPlayed: daysAway,
            Headline: headline,
            LatestNoteText: noteText,
            TopUncheckedItems: openItems.Take(3).ToList(),
            HasWikiNotes: hasWikiNotes,
            TotalUncheckedCount: openItems.Count);
    }

    private string GetGameWikiImagesFolder(string gameId)
    {
        var safeId = SanitizeFolderName(gameId);
        return Path.Combine(_paths.WikiImagesDirectory, safeId);
    }

    private void TryDeleteManagedWikiFile(string filePath)
    {
        try
        {
            var fullRoot = Path.GetFullPath(_paths.WikiImagesDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var fullFile = Path.GetFullPath(filePath);
            if (fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(fullFile))
            {
                File.Delete(fullFile);
            }
        }
        catch { }
    }

    private static string SanitizeFolderName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "game";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) ? "game" : cleaned;
    }
}
