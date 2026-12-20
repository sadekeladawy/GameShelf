using System.Globalization;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Data.Sqlite;

namespace GameShelf.Core.Services.PlaytimeImport;

/// <summary>
/// Read-only GOG Galaxy 2.0 playtime importer:
/// Copies C:\ProgramData\GOG.com\Galaxy\storage\galaxy-2.0.db to a temp folder,
/// opens SQLite in ReadOnly mode, reads GameTimes (userId, releaseKey, minutesInGame, lastPlayedDate),
/// maps gog_&lt;productId&gt; directly via existing GOG detection, and matches other platforms tracked by Galaxy
/// by normalized title + install path ONLY when unambiguous.
/// </summary>
public sealed class GogGalaxyPlaytimeImporter
{
    public const string DefaultGalaxyDatabasePath = @"C:\ProgramData\GOG.com\Galaxy\storage\galaxy-2.0.db";

    private readonly string _databasePath;
    private readonly IDiscoveryLogger? _logger;

    public GogGalaxyPlaytimeImporter(string? overrideDatabasePath = null, IDiscoveryLogger? logger = null)
    {
        _databasePath = string.IsNullOrWhiteSpace(overrideDatabasePath)
            ? DefaultGalaxyDatabasePath
            : overrideDatabasePath;
        _logger = logger;
    }

    public async Task<PlaytimeSourceProbeResult> ProbeAsync(
        IReadOnlyList<Game> libraryGames,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_databasePath))
        {
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.GogGalaxy,
                DisplayName = "GOG Galaxy",
                IsFound = false,
                StatusText = "Not found",
                DetailMessage = "GOG Galaxy database not found."
            };
        }

        if (!PlaytimeImportFileHelper.TryCopyToTempReadOnly(
                _databasePath,
                "gog_galaxy",
                copySqliteSidecars: true,
                out var tempCopy,
                out bool isLocked,
                out var copyEx))
        {
            _logger?.LogError("PlaytimeImport.GOG", "Could not copy GOG Galaxy database", copyEx);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.GogGalaxy,
                DisplayName = "GOG Galaxy",
                IsFound = true,
                StatusText = isLocked ? "Busy" : "Error",
                ErrorMessage = isLocked
                    ? "GOG Galaxy database is currently locked. Close GOG Galaxy and try again."
                    : $"Couldn't read GOG Galaxy database: {copyEx?.Message ?? "access error"}",
                CanRetryLater = isLocked
            };
        }

        try
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = tempCopy!,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString();

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            if (!await TableExistsAsync(conn, "GameTimes", cancellationToken).ConfigureAwait(false))
            {
                return new PlaytimeSourceProbeResult
                {
                    SourceKind = PlaytimeImportSourceKind.GogGalaxy,
                    DisplayName = "GOG Galaxy",
                    IsFound = true,
                    StatusText = "Found",
                    DetailMessage = "No playtime entries found in GOG Galaxy."
                };
            }

            var timeRows = await ReadGameTimesAsync(conn, cancellationToken).ConfigureAwait(false);
            var metadataByReleaseKey = await ReadReleaseMetadataAsync(conn, cancellationToken).ConfigureAwait(false);

            // Collapse multiple user rows per releaseKey by taking the highest minutesInGame and latest lastPlayedDate
            var bestByReleaseKey = new Dictionary<string, GalaxyTimeRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in timeRows)
            {
                if (row.MinutesInGame <= 0 || string.IsNullOrWhiteSpace(row.ReleaseKey)) continue;
                if (!bestByReleaseKey.TryGetValue(row.ReleaseKey, out var existing) ||
                    row.MinutesInGame > existing.MinutesInGame)
                {
                    bestByReleaseKey[row.ReleaseKey] = row;
                }
            }

            var matchesByGameId = new Dictionary<string, PlaytimeImportMatch>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in bestByReleaseKey.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matchedGame = MatchLibraryGame(row.ReleaseKey, metadataByReleaseKey, libraryGames, out string matchReason);
                if (matchedGame is null) continue;

                long seconds = row.MinutesInGame * 60L;
                if (!matchesByGameId.TryGetValue(matchedGame.Id, out var prev) ||
                    seconds > prev.SourcePlaytimeSeconds)
                {
                    matchesByGameId[matchedGame.Id] = new PlaytimeImportMatch(
                        GameId: matchedGame.Id,
                        SourceKind: PlaytimeImportSourceKind.GogGalaxy,
                        SourceLabel: "GOG Galaxy",
                        SourcePlaytimeSeconds: seconds,
                        SourceLastPlayedUtc: row.LastPlayedUtc,
                        IsEstimate: false,
                        MatchReason: matchReason);
                }
            }

            _logger?.LogInfo("PlaytimeImport.GOG", $"Read {bestByReleaseKey.Count} Galaxy GameTimes rows, matched {matchesByGameId.Count} library game(s).");

            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.GogGalaxy,
                DisplayName = "GOG Galaxy",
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
            _logger?.LogError("PlaytimeImport.GOG", "Failed reading GOG Galaxy database", ex);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.GogGalaxy,
                DisplayName = "GOG Galaxy",
                IsFound = true,
                StatusText = "Error",
                ErrorMessage = $"Couldn't read GOG Galaxy data: {ex.Message}"
            };
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            PlaytimeImportFileHelper.TryDeleteTempFile(tempCopy);
        }
    }

    private static Game? MatchLibraryGame(
        string releaseKey,
        Dictionary<string, ReleaseMetadata> metadataByReleaseKey,
        IReadOnlyList<Game> libraryGames,
        out string matchReason)
    {
        matchReason = string.Empty;

        // 1. Direct GOG releaseKey: "gog_<productId>"
        if (releaseKey.StartsWith("gog_", StringComparison.OrdinalIgnoreCase))
        {
            string productId = releaseKey[4..].Trim();
            if (!string.IsNullOrWhiteSpace(productId))
            {
                var gogMatches = libraryGames
                    .Where(g => g.Platform == GamePlatform.Gog &&
                                !string.IsNullOrWhiteSpace(g.PlatformGameId) &&
                                string.Equals(g.PlatformGameId.Trim(), productId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (gogMatches.Count == 1)
                {
                    matchReason = $"GOG ID {productId}";
                    return gogMatches[0];
                }
            }
        }

        // 2. Direct platform releaseKey for other launchers tracked by Galaxy (steam_, epic_, uplay_, origin_)
        int underscoreIdx = releaseKey.IndexOf('_');
        if (underscoreIdx > 0 && underscoreIdx < releaseKey.Length - 1)
        {
            string prefix = releaseKey[..underscoreIdx].ToLowerInvariant();
            string extId = releaseKey[(underscoreIdx + 1)..].Trim();
            GamePlatform? platform = prefix switch
            {
                "steam" => GamePlatform.Steam,
                "epic" => GamePlatform.Epic,
                "uplay" or "ubisoft" => GamePlatform.Ubisoft,
                "origin" or "ea" => GamePlatform.Ea,
                "xbox" => GamePlatform.Xbox,
                "battlenet" => GamePlatform.BattleNet,
                _ => null
            };

            if (platform.HasValue && !string.IsNullOrWhiteSpace(extId))
            {
                var idMatches = libraryGames
                    .Where(g => g.Platform == platform.Value &&
                                !string.IsNullOrWhiteSpace(g.PlatformGameId) &&
                                string.Equals(g.PlatformGameId.Trim(), extId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (idMatches.Count == 1)
                {
                    matchReason = $"Galaxy {releaseKey}";
                    return idMatches[0];
                }
            }
        }

        // 3. Unambiguous match by normalized title AND install path (for other platforms tracked by Galaxy)
        if (metadataByReleaseKey.TryGetValue(releaseKey, out var meta))
        {
            string normTitle = TitleSimilarityMatcher.Normalize(meta.Title);
            string normInstall = PathNormalizer.NormalizeKey(meta.InstallPath);

            if (!string.IsNullOrWhiteSpace(normTitle) && !string.IsNullOrWhiteSpace(normInstall) && meta.InstallPath is not null)
            {
                string galaxyInstallPath = meta.InstallPath;
                var candidates = libraryGames.Where(g =>
                {
                    bool titleMatches = string.Equals(TitleSimilarityMatcher.Normalize(g.Title), normTitle, StringComparison.Ordinal) ||
                                        TitleSimilarityMatcher.ComputeSimilarity(g.Title, meta.Title) >= 0.92;
                    if (!titleMatches) return false;

                    bool pathMatches =
                        (!string.IsNullOrWhiteSpace(g.InstallDirectory) &&
                         (PathNormalizer.PathsEqual(g.InstallDirectory, galaxyInstallPath) ||
                          PathNormalizer.IsSubPathOf(galaxyInstallPath, g.InstallDirectory) ||
                          PathNormalizer.IsSubPathOf(g.InstallDirectory, galaxyInstallPath))) ||
                        (!string.IsNullOrWhiteSpace(g.ExecutablePath) &&
                         (PathNormalizer.PathsEqual(g.ExecutablePath, galaxyInstallPath) ||
                          PathNormalizer.IsSubPathOf(g.ExecutablePath, galaxyInstallPath)));

                    return pathMatches;
                }).ToList();

                if (candidates.Count == 1)
                {
                    matchReason = "Galaxy title + install path";
                    return candidates[0];
                }
            }
        }

        return null;
    }

    private static async Task<List<GalaxyTimeRow>> ReadGameTimesAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<GalaxyTimeRow>();
        var columns = await GetTableColumnsAsync(conn, "GameTimes", ct).ConfigureAwait(false);

        string userCol = FindCol(columns, "userId", "user_id") ?? "''";
        string keyCol = FindCol(columns, "releaseKey", "release_key") ?? throw new InvalidOperationException("GameTimes.releaseKey column missing.");
        string minCol = FindCol(columns, "minutesInGame", "minutes_in_game") ?? throw new InvalidOperationException("GameTimes.minutesInGame column missing.");
        string? lastCol = FindCol(columns, "lastPlayedDate", "last_played_date");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = lastCol is not null
            ? $"SELECT {userCol}, {keyCol}, {minCol}, {lastCol} FROM GameTimes;"
            : $"SELECT {userCol}, {keyCol}, {minCol}, NULL FROM GameTimes;";

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string userId = reader.IsDBNull(0) ? string.Empty : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty;
            string releaseKey = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
            long minutes = reader.IsDBNull(2) ? 0 : Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);
            DateTime? lastPlayed = reader.IsDBNull(3) ? null : ParseFlexibleDate(reader.GetValue(3));

            if (!string.IsNullOrWhiteSpace(releaseKey))
            {
                list.Add(new GalaxyTimeRow(userId, releaseKey, Math.Max(0, minutes), lastPlayed));
            }
        }

        return list;
    }

    private static async Task<Dictionary<string, ReleaseMetadata>> ReadReleaseMetadataAsync(SqliteConnection conn, CancellationToken ct)
    {
        var map = new Dictionary<string, ReleaseMetadata>(StringComparer.OrdinalIgnoreCase);

        // 1. Optional titles from GamePieces (joined with GamePieceTypes where type='title' or 'originalTitle')
        try
        {
            if (await TableExistsAsync(conn, "GamePieces", ct).ConfigureAwait(false) &&
                await TableExistsAsync(conn, "GamePieceTypes", ct).ConfigureAwait(false))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT gp.releaseKey, gp.value
                    FROM GamePieces gp
                    INNER JOIN GamePieceTypes gpt ON gpt.id = gp.gamePieceTypeId
                    WHERE LOWER(gpt.type) IN ('title', 'originaltitle');
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                    string rk = reader.GetString(0).Trim();
                    string rawVal = reader.GetString(1);
                    string? title = ExtractTitleFromPieceJson(rawVal);
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        map.TryGetValue(rk, out var existing);
                        map[rk] = new ReleaseMetadata(title, existing?.InstallPath);
                    }
                }
            }
        }
        catch { }

        // 2. Optional install paths from InstalledBaseProducts (productId -> installationPath)
        try
        {
            if (await TableExistsAsync(conn, "InstalledBaseProducts", ct).ConfigureAwait(false))
            {
                var cols = await GetTableColumnsAsync(conn, "InstalledBaseProducts", ct).ConfigureAwait(false);
                var prodCol = FindCol(cols, "productId", "releaseKey");
                var pathCol = FindCol(cols, "installationPath", "installPath");
                if (prodCol is not null && pathCol is not null)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT {prodCol}, {pathCol} FROM InstalledBaseProducts;";
                    await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                        string key = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                        string path = reader.GetString(1).Trim();
                        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(path)) continue;
                        string rk = key.Contains('_') ? key : $"gog_{key}";
                        map.TryGetValue(rk, out var existing);
                        map[rk] = new ReleaseMetadata(existing?.Title, path);
                    }
                }
            }
        }
        catch { }

        // 3. Optional install/exe paths from PlayTasks + PlayTaskLaunchParameters (works for non-GOG platforms in Galaxy!)
        try
        {
            if (await TableExistsAsync(conn, "PlayTasks", ct).ConfigureAwait(false) &&
                await TableExistsAsync(conn, "PlayTaskLaunchParameters", ct).ConfigureAwait(false))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT pt.gameReleaseKey, lp.executablePath
                    FROM PlayTasks pt
                    INNER JOIN PlayTaskLaunchParameters lp ON lp.playTaskId = pt.id
                    WHERE lp.executablePath IS NOT NULL AND lp.executablePath <> '';
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                    string rk = reader.GetString(0).Trim();
                    string exePath = reader.GetString(1).Trim();
                    if (string.IsNullOrWhiteSpace(rk) || string.IsNullOrWhiteSpace(exePath)) continue;
                    map.TryGetValue(rk, out var existing);
                    if (string.IsNullOrWhiteSpace(existing?.InstallPath))
                    {
                        map[rk] = new ReleaseMetadata(existing?.Title, exePath);
                    }
                }
            }
        }
        catch { }

        return map;
    }

    private static string? ExtractTitleFromPieceJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('{')) return trimmed;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
            {
                return t.GetString()?.Trim();
            }
        }
        catch { }

        return null;
    }

    private static DateTime? ParseFlexibleDate(object value)
    {
        if (value is long l)
        {
            return TryFromUnix(l);
        }

        if (value is double d)
        {
            return TryFromUnix((long)d);
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix))
        {
            return TryFromUnix(unix);
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return dt.ToUniversalTime();
        }

        return null;
    }

    private static DateTime? TryFromUnix(long unix)
    {
        if (unix <= 0) return null;
        try
        {
            // Handle milliseconds vs seconds
            if (unix > 100_000_000_000L)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(unix).UtcDateTime;
            }

            if (unix < 4102444800L)
            {
                return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
            }
        }
        catch { }

        return null;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND LOWER(name) = LOWER($name) LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            cols.Add(reader.GetString(1));
        }
        return cols;
    }

    private static string? FindCol(HashSet<string> columns, params string[] candidates)
    {
        foreach (var c in candidates)
        {
            if (columns.Contains(c)) return c;
        }
        return null;
    }

    private sealed record GalaxyTimeRow(string UserId, string ReleaseKey, long MinutesInGame, DateTime? LastPlayedUtc);
    private sealed record ReleaseMetadata(string? Title, string? InstallPath);
}
