using System.Drawing;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Read-only screenshot discovery & gallery indexer for Feature 5 (Memory Gallery).
/// Discovers existing screenshots from Steam, Xbox Game Bar, Windows Screenshots, NVIDIA, AMD ReLive,
/// and GameShelf notes without ever moving, modifying, or deleting original user files.
/// </summary>
public sealed class MemoryGalleryService : IMemoryGalleryService
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    private readonly IGameRepository _repository;
    private readonly IEnumerable<string>? _overrideSteamRoots;
    private readonly string? _overrideCapturesDir;
    private readonly string? _overridePicturesScreenshotsDir;
    private readonly string? _overrideVideosRoot;
    private readonly string? _overridePicturesRoot;

    public MemoryGalleryService(
        IGameRepository repository,
        IEnumerable<string>? overrideSteamRoots = null,
        string? overrideCapturesDir = null,
        string? overridePicturesScreenshotsDir = null,
        string? overrideVideosRoot = null,
        string? overridePicturesRoot = null)
    {
        _repository = repository;
        _overrideSteamRoots = overrideSteamRoots;
        _overrideCapturesDir = overrideCapturesDir;
        _overridePicturesScreenshotsDir = overridePicturesScreenshotsDir;
        _overrideVideosRoot = overrideVideosRoot;
        _overridePicturesRoot = overridePicturesRoot;
    }

    public async Task<IReadOnlyList<GameScreenshotEntry>> ScanAndIndexScreenshotsAsync(
        Game game,
        IReadOnlyList<PlaySession> sessions,
        IReadOnlyList<GameNote> notes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);

        var existing = await _repository.GetScreenshotsForGameAsync(game.Id, cancellationToken).ConfigureAwait(false);
        var byPath = new Dictionary<string, GameScreenshotEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in existing)
        {
            byPath[item.FilePath] = item;
        }

        var discovered = await Task.Run(() => DiscoverCandidates(game, sessions, notes, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        foreach (var candidate in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (byPath.ContainsKey(candidate.FilePath)) continue;

            var (w, h) = TryReadImageDimensions(candidate.FilePath);
            var entry = new GameScreenshotEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                GameId = game.Id,
                FilePath = candidate.FilePath,
                CapturedAtUtc = candidate.CapturedAtUtc,
                SourceLabel = candidate.SourceLabel,
                IsFavorite = false,
                Width = w,
                Height = h,
                AddedAtUtc = DateTime.UtcNow
            };

            await _repository.UpsertGameScreenshotAsync(entry, cancellationToken).ConfigureAwait(false);
            byPath[entry.FilePath] = entry;
        }

        var all = await _repository.GetScreenshotsForGameAsync(game.Id, cancellationToken).ConfigureAwait(false);
        return all.Where(static s => File.Exists(s.FilePath)).ToList();
    }

    public async Task<GameScreenshotEntry?> ImportScreenshotAsync(
        string gameId,
        string sourceFilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return null;
        }

        string fullPath = Path.GetFullPath(sourceFilePath);
        var existing = await _repository.GetScreenshotsForGameAsync(gameId, cancellationToken).ConfigureAwait(false);
        var match = existing.FirstOrDefault(e => string.Equals(e.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        var (w, h) = await Task.Run(() => TryReadImageDimensions(fullPath), cancellationToken).ConfigureAwait(false);
        DateTime captured = DateTime.UtcNow;
        try { captured = File.GetLastWriteTimeUtc(fullPath); } catch { }

        var entry = new GameScreenshotEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            FilePath = fullPath,
            CapturedAtUtc = captured,
            SourceLabel = "Imported",
            IsFavorite = false,
            Width = w,
            Height = h,
            AddedAtUtc = DateTime.UtcNow
        };

        await _repository.UpsertGameScreenshotAsync(entry, cancellationToken).ConfigureAwait(false);
        return entry;
    }

    private List<DiscoveredCandidate> DiscoverCandidates(
        Game game,
        IReadOnlyList<PlaySession> sessions,
        IReadOnlyList<GameNote> notes,
        CancellationToken ct)
    {
        var results = new List<DiscoveredCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string path, string sourceLabel, DateTime? capturedUtc = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); } catch { return; }
            if (!seen.Add(full) || !File.Exists(full)) return;

            DateTime ts = capturedUtc ?? DateTime.UtcNow;
            if (!capturedUtc.HasValue)
            {
                try { ts = File.GetLastWriteTimeUtc(full); } catch { }
            }
            results.Add(new DiscoveredCandidate(full, sourceLabel, ts));
        }

        // 1. Existing GameNote screenshots for this game
        foreach (var note in notes)
        {
            if (!string.IsNullOrWhiteSpace(note.ScreenshotPath) && File.Exists(note.ScreenshotPath))
            {
                TryAdd(note.ScreenshotPath, "Journal", note.CreatedAtUtc);
            }
        }

        // 2. Steam screenshots: <SteamRoot>\userdata\<uid>\760\remote\<appid>\screenshots
        if (game.Platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(game.PlatformGameId))
        {
            var steamRoots = _overrideSteamRoots ?? SteamDiscoveryProvider.DetectSteamRoots();
            foreach (var root in steamRoots)
            {
                ct.ThrowIfCancellationRequested();
                var userdata = Path.Combine(root, "userdata");
                if (!Directory.Exists(userdata)) continue;

                try
                {
                    foreach (var userDir in Directory.EnumerateDirectories(userdata))
                    {
                        var shotsDir = Path.Combine(userDir, "760", "remote", game.PlatformGameId, "screenshots");
                        if (!Directory.Exists(shotsDir)) continue;

                        foreach (var file in EnumerateImagesTopOnly(shotsDir, limit: 80))
                        {
                            TryAdd(file, "Steam");
                        }
                    }
                }
                catch { }
            }
        }

        var normalizedTitleTokens = BuildTitleTokens(game.Title);
        var gameSessions = sessions
            .Where(s => string.Equals(s.GameId, game.Id, StringComparison.OrdinalIgnoreCase) && !s.IsLegacy && !s.IsOpen && s.EndedAtUtc.HasValue)
            .ToList();

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string videosRoot = _overrideVideosRoot ?? Path.Combine(userProfile, "Videos");
        string picturesRoot = _overridePicturesRoot ?? Path.Combine(userProfile, "Pictures");

        // 3. Xbox Game Bar (Videos\Captures) & Windows Screenshots (Pictures\Screenshots)
        string capturesDir = _overrideCapturesDir ?? Path.Combine(videosRoot, "Captures");
        ScanSharedFolder(capturesDir, "Xbox Game Bar", normalizedTitleTokens, gameSessions, TryAdd, ct);

        string winShotsDir = _overridePicturesScreenshotsDir ?? Path.Combine(picturesRoot, "Screenshots");
        ScanSharedFolder(winShotsDir, "Screenshots", normalizedTitleTokens, gameSessions, TryAdd, ct);

        // 4. NVIDIA GeForce Experience / App (Videos\<GameTitle> or Pictures\NVIDIA\<GameTitle>)
        ScanGameSubfolders(videosRoot, "NVIDIA", normalizedTitleTokens, TryAdd, ct, skipFolderNames: ["Captures", "ReLive", "Radeon ReLive"]);
        ScanGameSubfolders(Path.Combine(picturesRoot, "NVIDIA"), "NVIDIA", normalizedTitleTokens, TryAdd, ct);

        // 5. AMD ReLive / Adrenalin (Videos\ReLive\<GameTitle> or Videos\Radeon ReLive\<GameTitle>)
        ScanGameSubfolders(Path.Combine(videosRoot, "ReLive"), "AMD ReLive", normalizedTitleTokens, TryAdd, ct);
        ScanGameSubfolders(Path.Combine(videosRoot, "Radeon ReLive"), "AMD ReLive", normalizedTitleTokens, TryAdd, ct);

        return results
            .OrderByDescending(static r => r.CapturedAtUtc)
            .Take(100)
            .ToList();
    }

    private static void ScanSharedFolder(
        string folderPath,
        string sourceLabel,
        string[] titleTokens,
        List<PlaySession> gameSessions,
        Action<string, string, DateTime?> addCallback,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

        try
        {
            foreach (var file in EnumerateImagesTopOnly(folderPath, limit: 250))
            {
                ct.ThrowIfCancellationRequested();
                string fileName = Path.GetFileNameWithoutExtension(file);
                bool nameMatch = MatchesTitleTokens(fileName, titleTokens);

                DateTime mtime = DateTime.UtcNow;
                try { mtime = File.GetLastWriteTimeUtc(file); } catch { }

                bool sessionMatch = !nameMatch && gameSessions.Any(s =>
                {
                    var start = s.StartedAtUtc.AddMinutes(-2);
                    var end = (s.EndedAtUtc ?? s.StartedAtUtc).AddMinutes(3);
                    return mtime >= start && mtime <= end;
                });

                if (nameMatch || sessionMatch)
                {
                    addCallback(file, sourceLabel, mtime);
                }
            }
        }
        catch { }
    }

    private static void ScanGameSubfolders(
        string parentDir,
        string sourceLabel,
        string[] titleTokens,
        Action<string, string, DateTime?> addCallback,
        CancellationToken ct,
        string[]? skipFolderNames = null)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir) || titleTokens.Length == 0) return;

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(parentDir))
            {
                ct.ThrowIfCancellationRequested();
                string dirName = Path.GetFileName(sub);
                if (skipFolderNames is not null && skipFolderNames.Any(s => string.Equals(s, dirName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!MatchesTitleTokens(dirName, titleTokens)) continue;

                foreach (var file in EnumerateImagesTopOnly(sub, limit: 60))
                {
                    addCallback(file, sourceLabel, null);
                }
            }
        }
        catch { }
    }

    private static IEnumerable<string> EnumerateImagesTopOnly(string directory, int limit)
    {
        int yielded = 0;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directory); }
        catch { yield break; }

        foreach (var f in files)
        {
            if (yielded >= limit) yield break;
            var ext = Path.GetExtension(f);
            if (ImageExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
            {
                yielded++;
                yield return f;
            }
        }
    }

    private static string[] BuildTitleTokens(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return Array.Empty<string>();
        return title
            .Split([' ', ':', '-', '_', '—', '–', '.', '/', '\\', '(', ')', '\'', '"', '!'], StringSplitOptions.RemoveEmptyEntries)
            .Where(static t => t.Length >= 3 && !string.Equals(t, "the", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool MatchesTitleTokens(string candidateText, string[] titleTokens)
    {
        if (string.IsNullOrWhiteSpace(candidateText) || titleTokens.Length == 0) return false;
        int matched = 0;
        foreach (var tok in titleTokens)
        {
            if (candidateText.Contains(tok, StringComparison.OrdinalIgnoreCase)) matched++;
        }

        return titleTokens.Length == 1
            ? matched == 1
            : matched >= Math.Min(2, titleTokens.Length);
    }

    private static (int Width, int Height) TryReadImageDimensions(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
            return (img.Width, img.Height);
        }
        catch
        {
            return (0, 0);
        }
    }

    private readonly record struct DiscoveredCandidate(string FilePath, string SourceLabel, DateTime CapturedAtUtc);
}
