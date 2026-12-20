using System.Globalization;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using LiteDB;

namespace GameShelf.Core.Services.PlaytimeImport;

/// <summary>
/// Read-only Playnite one-time playtime importer:
/// Locates %APPDATA%\Playnite\library\games.db (or a user-picked portable install folder),
/// copies games.db to a temp folder, and opens it via LiteDB in read-only mode
/// (with automatic LiteDB v4-to-v5 upgrade on the temp copy ONLY if needed — never touches original files).
/// </summary>
public sealed class PlaynitePlaytimeImporter
{
    private readonly string? _overrideDefaultDbPath;
    private readonly IDiscoveryLogger? _logger;

    public PlaynitePlaytimeImporter(string? overrideDefaultDbPath = null, IDiscoveryLogger? logger = null)
    {
        _overrideDefaultDbPath = overrideDefaultDbPath;
        _logger = logger;
    }

    public string? ResolveGamesDbPath(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PlayniteDataPath))
        {
            var custom = settings.PlayniteDataPath.Trim().Trim('"');
            if (File.Exists(custom)) return custom;

            if (Directory.Exists(custom))
            {
                var nested = Path.Combine(custom, "library", "games.db");
                if (File.Exists(nested)) return nested;

                var direct = Path.Combine(custom, "games.db");
                if (File.Exists(direct)) return direct;
            }
        }

        if (!string.IsNullOrWhiteSpace(_overrideDefaultDbPath))
        {
            return File.Exists(_overrideDefaultDbPath) ? _overrideDefaultDbPath : null;
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var defaultPath = Path.Combine(appData, "Playnite", "library", "games.db");
        return File.Exists(defaultPath) ? defaultPath : null;
    }

    public Task<PlaytimeSourceProbeResult> ProbeAsync(
        IReadOnlyList<Game> libraryGames,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ProbeInternal(libraryGames, settings, cancellationToken), cancellationToken);
    }

    private PlaytimeSourceProbeResult ProbeInternal(
        IReadOnlyList<Game> libraryGames,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var dbPath = ResolveGamesDbPath(settings);
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.Playnite,
                DisplayName = "Playnite",
                IsFound = false,
                StatusText = "Not found",
                DetailMessage = "Playnite library not found. Use Browse to pick a portable Playnite folder."
            };
        }

        if (!PlaytimeImportFileHelper.TryCopyToTempReadOnly(
                dbPath,
                "playnite_games",
                copySqliteSidecars: false,
                out var tempCopy,
                out bool isLocked,
                out var copyEx))
        {
            _logger?.LogError("PlaytimeImport.Playnite", "Could not copy Playnite games.db", copyEx);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.Playnite,
                DisplayName = "Playnite",
                IsFound = true,
                StatusText = isLocked ? "Busy" : "Unreadable",
                ErrorMessage = isLocked
                    ? "Playnite database is currently locked. Close Playnite and try again."
                    : "Couldn't read Playnite data. You can export your library from Playnite instead, or enter playtime manually with 'Set playtime…'.",
                CanRetryLater = isLocked
            };
        }

        try
        {
            var entries = ReadEntriesFromTempLiteDb(tempCopy!, cancellationToken);
            var matchesByGameId = new Dictionary<string, PlaytimeImportMatch>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.PlaytimeSeconds <= 0) continue;

                var matched = MatchLibraryGame(entry, libraryGames, out string reason);
                if (matched is null) continue;

                if (!matchesByGameId.TryGetValue(matched.Id, out var prev) ||
                    entry.PlaytimeSeconds > prev.SourcePlaytimeSeconds)
                {
                    matchesByGameId[matched.Id] = new PlaytimeImportMatch(
                        GameId: matched.Id,
                        SourceKind: PlaytimeImportSourceKind.Playnite,
                        SourceLabel: "Playnite",
                        SourcePlaytimeSeconds: entry.PlaytimeSeconds,
                        SourceLastPlayedUtc: entry.LastActivityUtc,
                        IsEstimate: false,
                        MatchReason: reason);
                }
            }

            _logger?.LogInfo("PlaytimeImport.Playnite", $"Read {entries.Count} Playnite game record(s), matched {matchesByGameId.Count} library game(s).");

            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.Playnite,
                DisplayName = "Playnite",
                IsFound = true,
                StatusText = "Found",
                Matches = matchesByGameId.Values.ToList()
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError("PlaytimeImport.Playnite", "Failed reading Playnite LiteDB copy", ex);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.Playnite,
                DisplayName = "Playnite",
                IsFound = true,
                StatusText = "Unreadable",
                ErrorMessage = "Couldn't read Playnite data. You can export your library from Playnite instead, or enter playtime manually with 'Set playtime…'."
            };
        }
        finally
        {
            PlaytimeImportFileHelper.TryDeleteTempFile(tempCopy);
        }
    }

    private static List<PlayniteGameEntry> ReadEntriesFromTempLiteDb(string tempCopyPath, CancellationToken ct)
    {
        // Validate LiteDB header magic bytes before opening so corrupted/non-LiteDB files fail cleanly
        byte[] header = new byte[64];
        int bytesRead;
        using (var fs = new FileStream(tempCopyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bytesRead = fs.Read(header, 0, header.Length);
        }

        if (bytesRead < 60)
        {
            throw new InvalidDataException("Playnite database file is empty or truncated.");
        }

        string magic = System.Text.Encoding.ASCII.GetString(header, 0, bytesRead);
        if (!magic.Contains("LiteDB", StringComparison.Ordinal))
        {
            throw new InvalidDataException("File does not have a valid LiteDB header.");
        }

        byte fileVersion = header[59];
        if (fileVersion == 7)
        {
            // Playnite 9/10 stores games.db in LiteDB v4 format; upgrade the TEMP COPY ONLY (never the original file)
            using var upgradedDb = new LiteDatabase(new ConnectionString
            {
                Filename = tempCopyPath,
                Upgrade = true
            });
            return ExtractEntries(upgradedDb, ct);
        }

        try
        {
            using var db = new LiteDatabase(new ConnectionString
            {
                Filename = tempCopyPath,
                ReadOnly = true
            });
            return ExtractEntries(db, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using var upgradedDb = new LiteDatabase(new ConnectionString
            {
                Filename = tempCopyPath,
                Upgrade = true
            });
            return ExtractEntries(upgradedDb, ct);
        }
    }

    private static List<PlayniteGameEntry> ExtractEntries(LiteDatabase db, CancellationToken ct)
    {
        var results = new List<PlayniteGameEntry>();
        var collectionName = db.GetCollectionNames()
            .FirstOrDefault(static n => string.Equals(n, "games", StringComparison.OrdinalIgnoreCase))
            ?? "games";

        var collection = db.GetCollection(collectionName);
        foreach (var doc in collection.FindAll())
        {
            ct.ThrowIfCancellationRequested();
            if (doc is null) continue;

            string name = GetBsonString(doc, "Name") ?? string.Empty;
            long playtimeSec = GetBsonInt64(doc, "Playtime");
            DateTime? lastActivity = GetBsonDateTimeUtc(doc, "LastActivity");
            string? installDir = GetBsonString(doc, "InstallDirectory");
            string? gameId = GetBsonString(doc, "GameId");
            var exePaths = ExtractActionExecutables(doc, installDir);

            results.Add(new PlayniteGameEntry(
                Name: name,
                PlaytimeSeconds: Math.Max(0, playtimeSec),
                LastActivityUtc: lastActivity,
                InstallDirectory: installDir,
                GameId: gameId,
                ExecutablePaths: exePaths));
        }

        return results;
    }

    private static List<string> ExtractActionExecutables(BsonDocument doc, string? installDir)
    {
        var paths = new List<string>();
        if (!TryGetBsonValue(doc, "GameActions", out var actionsVal) || !actionsVal.IsArray)
        {
            return paths;
        }

        foreach (var item in actionsVal.AsArray)
        {
            if (!item.IsDocument) continue;
            var actionDoc = item.AsDocument;
            var rawPath = GetBsonString(actionDoc, "Path");
            if (string.IsNullOrWhiteSpace(rawPath)) continue;

            var expanded = rawPath.Trim();
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                expanded = expanded.Replace("{InstallDir}", installDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
            }

            if (!Path.IsPathRooted(expanded) && !string.IsNullOrWhiteSpace(installDir))
            {
                try { expanded = Path.Combine(installDir, expanded); } catch { }
            }

            if (expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(PathNormalizer.NormalizePath(expanded));
            }
        }

        return paths;
    }

    private static Game? MatchLibraryGame(
        PlayniteGameEntry entry,
        IReadOnlyList<Game> libraryGames,
        out string reason)
    {
        reason = string.Empty;

        // 1. Exact executable path match
        foreach (var exe in entry.ExecutablePaths)
        {
            var exeMatches = libraryGames
                .Where(g => !string.IsNullOrWhiteSpace(g.ExecutablePath) && PathNormalizer.PathsEqual(g.ExecutablePath, exe))
                .ToList();
            if (exeMatches.Count == 1)
            {
                reason = "Playnite executable path";
                return exeMatches[0];
            }
        }

        // 2. Exact install directory match
        if (!string.IsNullOrWhiteSpace(entry.InstallDirectory))
        {
            var dirMatches = libraryGames
                .Where(g => !string.IsNullOrWhiteSpace(g.InstallDirectory) &&
                            PathNormalizer.PathsEqual(g.InstallDirectory, entry.InstallDirectory))
                .ToList();
            if (dirMatches.Count == 1)
            {
                reason = "Playnite install folder";
                return dirMatches[0];
            }
        }

        // 3. Unambiguous normalized title match
        var normTitle = TitleSimilarityMatcher.Normalize(entry.Name);
        if (!string.IsNullOrWhiteSpace(normTitle))
        {
            var titleMatches = libraryGames
                .Where(g => string.Equals(TitleSimilarityMatcher.Normalize(g.Title), normTitle, StringComparison.Ordinal))
                .ToList();
            if (titleMatches.Count == 1)
            {
                reason = "Playnite title";
                return titleMatches[0];
            }
        }

        return null;
    }

    private static bool TryGetBsonValue(BsonDocument doc, string key, out BsonValue value)
    {
        if (doc.TryGetValue(key, out value)) return true;
        foreach (var kv in doc)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }
        value = BsonValue.Null;
        return false;
    }

    private static string? GetBsonString(BsonDocument doc, string key)
    {
        if (!TryGetBsonValue(doc, key, out var val) || val.IsNull) return null;
        return val.IsString ? val.AsString?.Trim() : val.ToString()?.Trim();
    }

    private static long GetBsonInt64(BsonDocument doc, string key)
    {
        if (!TryGetBsonValue(doc, key, out var val) || val.IsNull) return 0;
        if (val.IsInt64) return val.AsInt64;
        if (val.IsInt32) return val.AsInt32;
        if (val.IsDouble) return (long)Math.Round(val.AsDouble);
        if (val.IsDecimal) return (long)Math.Round(val.AsDecimal);
        if (val.IsString && long.TryParse(val.AsString.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return parsed;
        }
        return 0;
    }

    private static DateTime? GetBsonDateTimeUtc(BsonDocument doc, string key)
    {
        if (!TryGetBsonValue(doc, key, out var val) || val.IsNull) return null;
        if (val.IsDateTime)
        {
            var dt = val.AsDateTime;
            if (dt.Year is >= 1995 and <= 2100)
            {
                return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
            }
        }
        else if (val.IsString &&
                 DateTime.TryParse(val.AsString, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) &&
                 parsed.Year is >= 1995 and <= 2100)
        {
            return parsed.ToUniversalTime();
        }
        return null;
    }

    private sealed record PlayniteGameEntry(
        string Name,
        long PlaytimeSeconds,
        DateTime? LastActivityUtc,
        string? InstallDirectory,
        string? GameId,
        IReadOnlyList<string> ExecutablePaths);
}
