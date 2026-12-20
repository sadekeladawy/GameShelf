using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Manages "Where was I?" resume notes:
/// - Persists notes via IGameRepository.
/// - Imports/downsizes attached screenshots (file, clipboard bytes, or suggested file) to max 1280px JPEG (q=85)
///   inside %LOCALAPPDATA%\GameShelf\notes\ without ever modifying or locking original files.
/// - Read-only lookup of screenshots created during a session window in Steam, Xbox Game Bar, and Pictures\Screenshots.
/// - Exports the complete journal to portable Markdown with relative image links.
/// </summary>
public sealed class GameNotesService
{
    public const int MaxScreenshotWidth = 1280;
    public const long JpegQuality = 85L;

    private static readonly string[] SupportedImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp"];

    private readonly AppPaths _paths;
    private readonly IGameRepository _repository;
    private readonly IEnumerable<string>? _overrideSteamRoots;
    private readonly string? _overrideCapturesDir;
    private readonly string? _overridePicturesScreenshotsDir;

    public GameNotesService(
        AppPaths paths,
        IGameRepository repository,
        IEnumerable<string>? overrideSteamRoots = null,
        string? overrideCapturesDir = null,
        string? overridePicturesScreenshotsDir = null)
    {
        _paths = paths;
        _repository = repository;
        _overrideSteamRoots = overrideSteamRoots;
        _overrideCapturesDir = overrideCapturesDir;
        _overridePicturesScreenshotsDir = overridePicturesScreenshotsDir;
    }

    public async Task<GameNote> SaveNoteAsync(
        string gameId,
        string noteText,
        string? sessionId = null,
        string? existingNoteId = null,
        string? sourceScreenshotFile = null,
        byte[]? pastedImageBytes = null,
        string? existingManagedScreenshotPath = null,
        bool removeExistingScreenshot = false,
        CancellationToken cancellationToken = default,
        string? saveSnapshotId = null)
    {
        var trimmed = (noteText ?? string.Empty).Trim();
        if (trimmed.Length > GameNote.MaxNoteLength)
        {
            trimmed = trimmed[..GameNote.MaxNoteLength];
        }

        string noteId = string.IsNullOrWhiteSpace(existingNoteId) ? Guid.NewGuid().ToString("N") : existingNoteId;
        string? finalScreenshotPath = removeExistingScreenshot ? null : existingManagedScreenshotPath;

        if (removeExistingScreenshot && !string.IsNullOrWhiteSpace(existingManagedScreenshotPath))
        {
            TryDeleteManagedNoteImage(existingManagedScreenshotPath);
        }

        if (pastedImageBytes is { Length: > 0 })
        {
            var saved = await SaveDownsizedJpegFromBytesAsync(gameId, noteId, pastedImageBytes, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(saved))
            {
                if (!string.IsNullOrWhiteSpace(existingManagedScreenshotPath) &&
                    !string.Equals(existingManagedScreenshotPath, saved, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteManagedNoteImage(existingManagedScreenshotPath);
                }
                finalScreenshotPath = saved;
            }
        }
        else if (!string.IsNullOrWhiteSpace(sourceScreenshotFile) && File.Exists(sourceScreenshotFile))
        {
            if (IsInsideNotesDirectory(sourceScreenshotFile))
            {
                finalScreenshotPath = sourceScreenshotFile;
            }
            else
            {
                var saved = await ImportScreenshotFileAsync(gameId, noteId, sourceScreenshotFile, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(saved))
                {
                    if (!string.IsNullOrWhiteSpace(existingManagedScreenshotPath) &&
                        !string.Equals(existingManagedScreenshotPath, saved, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteManagedNoteImage(existingManagedScreenshotPath);
                    }
                    finalScreenshotPath = saved;
                }
            }
        }

        GameNote? existing = null;
        if (!string.IsNullOrWhiteSpace(existingNoteId))
        {
            var gameNotes = await _repository.GetNotesForGameAsync(gameId, cancellationToken).ConfigureAwait(false);
            existing = gameNotes.FirstOrDefault(n => string.Equals(n.Id, existingNoteId, StringComparison.OrdinalIgnoreCase));
        }

        var note = new GameNote
        {
            Id = noteId,
            GameId = gameId,
            SessionId = existing?.SessionId ?? sessionId,
            NoteText = trimmed,
            ScreenshotPath = finalScreenshotPath,
            SaveSnapshotId = saveSnapshotId ?? existing?.SaveSnapshotId,
            SessionDurationSeconds = existing?.SessionDurationSeconds,
            CreatedAtUtc = existing?.CreatedAtUtc ?? DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await _repository.UpsertGameNoteAsync(note, cancellationToken).ConfigureAwait(false);
        return note;
    }

    public async Task DeleteNoteAsync(GameNote note, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(note);
        await _repository.DeleteGameNoteAsync(note.Id, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(note.ScreenshotPath))
        {
            TryDeleteManagedNoteImage(note.ScreenshotPath);
        }
    }

    /// <summary>
    /// Copies an image file (read-only) into %LOCALAPPDATA%\GameShelf\notes\ as a JPEG (max 1280px wide, quality 85).
    /// Original file is NEVER modified or locked.
    /// </summary>
    public Task<string?> ImportScreenshotFileAsync(
        string gameId,
        string noteId,
        string sourceFilePath,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<string?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath)) return null;

            byte[] bytes;
            using (var fs = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[fs.Length];
                int readTotal = 0;
                while (readTotal < bytes.Length)
                {
                    int n = fs.Read(bytes, readTotal, bytes.Length - readTotal);
                    if (n == 0) break;
                    readTotal += n;
                }
            }

            return EncodeDownsizedJpeg(gameId, noteId, bytes);
        }, cancellationToken);
    }

    public Task<string?> SaveDownsizedJpegFromBytesAsync(
        string gameId,
        string noteId,
        byte[] imageBytes,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<string?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (imageBytes is null || imageBytes.Length == 0) return null;
            return EncodeDownsizedJpeg(gameId, noteId, imageBytes);
        }, cancellationToken);
    }

    private string? EncodeDownsizedJpeg(string gameId, string noteId, byte[] imageBytes)
    {
        try
        {
            _paths.EnsureDirectoriesExist();
            using var ms = new MemoryStream(imageBytes);
            using var srcImg = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);

            int targetW = srcImg.Width;
            int targetH = srcImg.Height;
            if (targetW <= 0 || targetH <= 0) return null;

            if (targetW > MaxScreenshotWidth)
            {
                double scale = (double)MaxScreenshotWidth / targetW;
                targetW = MaxScreenshotWidth;
                targetH = Math.Max(1, (int)Math.Round(targetH * scale));
            }

            using var destBmp = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(destBmp))
            {
                g.Clear(Color.FromArgb(0x1E, 0x1A, 0x1F));
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(srcImg, 0, 0, targetW, targetH);
            }

            var safeGame = SanitizeFileSegment(gameId);
            var safeNote = SanitizeFileSegment(noteId);
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var outPath = Path.Combine(_paths.NotesDirectory, $"{safeGame}_{safeNote}_{stamp}.jpg");

            var jpegCodec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(static c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));

            if (jpegCodec is not null)
            {
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
                destBmp.Save(outPath, jpegCodec, ep);
            }
            else
            {
                destBmp.Save(outPath, ImageFormat.Jpeg);
            }

            return outPath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Targeted read-only lookup for screenshots created during the play session window in:
    /// 1. &lt;Steam&gt;\userdata\&lt;id&gt;\760\remote\&lt;appid&gt;\screenshots (Steam games)
    /// 2. %USERPROFILE%\Videos\Captures (Xbox Game Bar)
    /// 3. %USERPROFILE%\Pictures\Screenshots
    /// Never scans broadly and never modifies any file.
    /// </summary>
    public Task<IReadOnlyList<SuggestedScreenshot>> FindSuggestedScreenshotsAsync(
        GamePlatform platform,
        string? platformGameId,
        DateTime sessionStartedUtc,
        DateTime sessionEndedUtc,
        int maxSuggestions = 6,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<SuggestedScreenshot>>(() =>
        {
            var windowStart = sessionStartedUtc.ToUniversalTime().AddSeconds(-30);
            var windowEnd = sessionEndedUtc.ToUniversalTime().AddSeconds(90);

            var candidateFolders = new List<(string Path, string Label)>();

            // 1. Steam screenshots for this appid
            if (platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(platformGameId))
            {
                var steamRoots = _overrideSteamRoots ?? SteamDiscoveryProvider.DetectSteamRoots();
                foreach (var root in steamRoots)
                {
                    var userData = Path.Combine(root, "userdata");
                    if (!Directory.Exists(userData)) continue;
                    try
                    {
                        foreach (var userDir in Directory.EnumerateDirectories(userData))
                        {
                            var ssDir = Path.Combine(userDir, "760", "remote", platformGameId.Trim(), "screenshots");
                            if (Directory.Exists(ssDir))
                            {
                                candidateFolders.Add((ssDir, "Steam"));
                            }
                        }
                    }
                    catch { }
                }
            }

            // 2. Xbox Game Bar captures (%USERPROFILE%\Videos\Captures)
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var capturesDir = _overrideCapturesDir ?? Path.Combine(userProfile, "Videos", "Captures");
            if (Directory.Exists(capturesDir))
            {
                candidateFolders.Add((capturesDir, "Xbox Game Bar"));
            }

            // 3. Windows Pictures\Screenshots (%USERPROFILE%\Pictures\Screenshots)
            var picturesSsDir = _overridePicturesScreenshotsDir ?? Path.Combine(userProfile, "Pictures", "Screenshots");
            if (Directory.Exists(picturesSsDir))
            {
                candidateFolders.Add((picturesSsDir, "Screenshots"));
            }

            var found = new List<SuggestedScreenshot>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (folder, label) in candidateFolders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
                    {
                        if (!IsSupportedImagePath(file)) continue;
                        if (!seenPaths.Add(file)) continue;

                        try
                        {
                            var fi = new FileInfo(file);
                            if (fi.Length == 0) continue;
                            var createdUtc = fi.CreationTimeUtc;
                            var modifiedUtc = fi.LastWriteTimeUtc;
                            bool inWindow = (createdUtc >= windowStart && createdUtc <= windowEnd) ||
                                            (modifiedUtc >= windowStart && modifiedUtc <= windowEnd);
                            if (!inWindow) continue;

                            var ts = modifiedUtc >= windowStart && modifiedUtc <= windowEnd ? modifiedUtc : createdUtc;
                            found.Add(new SuggestedScreenshot(file, fi.Name, ts, label));
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return found
                .OrderByDescending(static s => s.CreatedAtUtc)
                .Take(maxSuggestions)
                .ToList();
        }, cancellationToken);
    }

    /// <summary>
    /// Exports all game notes to a single portable Markdown document with attached screenshots
    /// copied to an adjacent "images/" folder referenced by relative path.
    /// </summary>
    public async Task<int> ExportJournalToMarkdownAsync(
        string outputMarkdownPath,
        IReadOnlyList<Game> games,
        IReadOnlyList<GameNote> notes,
        CancellationToken cancellationToken = default)
    {
        var outDir = Path.GetDirectoryName(outputMarkdownPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var imagesDir = Path.Combine(outDir ?? ".", "images");
        var gamesById = games.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("# GameShelf Journal");
        sb.AppendLine();
        sb.AppendLine($"Exported on {DateTime.Now.ToString("f", CultureInfo.CurrentCulture)} · {notes.Count} {(notes.Count == 1 ? "note" : "notes")}");
        sb.AppendLine();

        var grouped = notes
            .GroupBy(static n => n.GameId, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static g => g.Max(static n => n.CreatedAtUtc))
            .ToList();

        int exportedNotes = 0;
        foreach (var group in grouped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            gamesById.TryGetValue(group.Key, out var game);
            string title = game?.Title ?? "Unknown Game";
            string source = game?.EffectiveSource ?? "Library";
            string totalTime = game is not null && game.TotalPlaytimeSeconds > 0
                ? PlaytimeStatsService.FormatCompactDuration(game.TotalPlaytimeSeconds)
                : "No playtime";
            string beforeHint = game is not null && game.ImportedPlaytimeSeconds > 0
                ? $" · includes {PlaytimeStatsService.FormatCompactDuration(game.ImportedPlaytimeSeconds)} before GameShelf"
                : string.Empty;

            sb.AppendLine($"## {title}");
            sb.AppendLine($"*{source} · Total playtime: {totalTime}{beforeHint}*");
            sb.AppendLine();

            foreach (var note in group.OrderByDescending(static n => n.CreatedAtUtc))
            {
                var localCreated = note.CreatedAtUtc.ToLocalTime();
                var dateStr = $"{localCreated.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)} · {localCreated.ToString("t", CultureInfo.CurrentCulture)}";
                var sessionStr = note.SessionDurationSeconds is > 0
                    ? $" · Session: {PlaytimeStatsService.FormatCompactDuration(note.SessionDurationSeconds.Value)}"
                    : string.Empty;

                sb.AppendLine($"### {dateStr}{sessionStr}");
                sb.AppendLine();
                sb.AppendLine($"> {note.NoteText}");
                sb.AppendLine();

                if (!string.IsNullOrWhiteSpace(note.ScreenshotPath) && File.Exists(note.ScreenshotPath))
                {
                    try
                    {
                        Directory.CreateDirectory(imagesDir);
                        var fileName = Path.GetFileName(note.ScreenshotPath);
                        var destImg = Path.Combine(imagesDir, fileName);
                        File.Copy(note.ScreenshotPath, destImg, overwrite: true);
                        sb.AppendLine($"![Screenshot for {title}](images/{Uri.EscapeDataString(fileName)})");
                        sb.AppendLine();
                    }
                    catch { }
                }

                exportedNotes++;
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        await File.WriteAllTextAsync(outputMarkdownPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken)
            .ConfigureAwait(false);
        return exportedNotes;
    }

    public bool IsInsideNotesDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(_paths.NotesDirectory);
            if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSupportedImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return SupportedImageExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    private void TryDeleteManagedNoteImage(string path)
    {
        if (!IsInsideNotesDirectory(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static string SanitizeFileSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "item";
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-') sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "item";
    }
}
