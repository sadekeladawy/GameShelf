using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Data.Sqlite;

namespace GameShelf.Core.Data;

public sealed class SqliteGameRepository : IGameRepository
{
    private const int CurrentSchemaVersion = 11;
    private readonly AppPaths _paths;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public string? LastMigrationBackupPath { get; private set; }

    public SqliteGameRepository(AppPaths paths)
    {
        _paths = paths;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 15
        };
        _connectionString = builder.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys=ON;", cancellationToken).ConfigureAwait(false);
        return connection;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            _paths.EnsureDirectoriesExist();

            // Safety backup BEFORE migrating an existing database from an older schema version
            await TryBackupBeforeMigrationAsync(cancellationToken).ConfigureAwait(false);

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA synchronous=NORMAL;", cancellationToken).ConfigureAwait(false);

            const string schemaSql = """
                CREATE TABLE IF NOT EXISTS SchemaVersion (
                    Version INTEGER PRIMARY KEY,
                    AppliedUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Games (
                    Id TEXT PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Platform INTEGER NOT NULL,
                    PlatformGameId TEXT NULL,
                    DiscoverySource TEXT NOT NULL DEFAULT '',
                    InstallDirectory TEXT NOT NULL,
                    NormalizedInstallDir TEXT NOT NULL,
                    ExecutablePath TEXT NOT NULL,
                    NormalizedExecutablePath TEXT NOT NULL,
                    LaunchMethod INTEGER NOT NULL DEFAULT 0,
                    LaunchUri TEXT NULL,
                    LaunchArguments TEXT NULL,
                    WorkingDirectory TEXT NULL,
                    CoverImagePath TEXT NULL,
                    CoverKind INTEGER NOT NULL DEFAULT 0,
                    BackgroundImagePath TEXT NULL,
                    IconImagePath TEXT NULL,
                    IconPixelWidth INTEGER NOT NULL DEFAULT 0,
                    IconPixelHeight INTEGER NOT NULL DEFAULT 0,
                    GeneratedCoverSignature TEXT NULL,
                    ArtworkLastFailedUtc TEXT NULL,
                    ReleaseYear INTEGER NULL,
                    IsFavorite INTEGER NOT NULL DEFAULT 0,
                    IsInstalled INTEGER NOT NULL DEFAULT 1,
                    NeedsAttention INTEGER NOT NULL DEFAULT 0,
                    AttentionReason TEXT NULL,
                    CandidateExecutablesJson TEXT NULL,
                    UserCustomizedTitle INTEGER NOT NULL DEFAULT 0,
                    UserCustomizedExecutable INTEGER NOT NULL DEFAULT 0,
                    UserCustomizedCover INTEGER NOT NULL DEFAULT 0,
                    LastPlayedUtc TEXT NULL,
                    TotalPlaytimeSeconds INTEGER NOT NULL DEFAULT 0,
                    imported_playtime_seconds INTEGER NOT NULL DEFAULT 0,
                    imported_source TEXT NULL,
                    imported_at TEXT NULL,
                    imported_last_played TEXT NULL,
                    imported_sync_anchor_utc TEXT NULL,
                    playtime_locked INTEGER NOT NULL DEFAULT 0,
                    ambient_color TEXT NULL,
                    suppress_resume_note_prompt INTEGER NOT NULL DEFAULT 0,
                    manual_typical_session_minutes INTEGER NULL,
                    manual_typical_session_max_minutes INTEGER NULL,
                    run_as_administrator INTEGER NOT NULL DEFAULT 0,
                    suppress_crash_doctor INTEGER NOT NULL DEFAULT 0,
                    hide_on_launch_override INTEGER NOT NULL DEFAULT 0,
                    completion_status INTEGER NOT NULL DEFAULT 0,
                    play_queue_order INTEGER NULL,
                    is_archived INTEGER NOT NULL DEFAULT 0,
                    save_folder_path TEXT NULL,
                    installed_size_bytes INTEGER NULL,
                    size_scanned_utc TEXT NULL,
                    theme_audio_path TEXT NULL,
                    manual_mood_tags_json TEXT NULL,
                    launch_ritual_json TEXT NULL,
                    AddedUtc TEXT NOT NULL,
                    UpdatedUtc TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_Games_Title ON Games(Title COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS IX_Games_Platform_PlatformGameId ON Games(Platform, PlatformGameId);
                CREATE INDEX IF NOT EXISTS IX_Games_NormalizedExe ON Games(NormalizedExecutablePath);
                CREATE INDEX IF NOT EXISTS IX_Games_NormalizedInstallDir ON Games(NormalizedInstallDir);
                CREATE INDEX IF NOT EXISTS IX_Games_LastPlayed ON Games(LastPlayedUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_Games_Favorite ON Games(IsFavorite);
                CREATE INDEX IF NOT EXISTS IX_Games_Installed ON Games(IsInstalled);

                CREATE TABLE IF NOT EXISTS Settings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NULL,
                    UpdatedUtc TEXT NOT NULL
                );
                """;

            await ExecuteNonQueryAsync(connection, schemaSql, cancellationToken).ConfigureAwait(false);

            // Non-destructive migration for v1.0.0 databases upgrading to v1.1.0
            await EnsureColumnAsync(connection, "Games", "DiscoverySource", "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "NeedsAttention", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "AttentionReason", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "CandidateExecutablesJson", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "UserCustomizedTitle", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "UserCustomizedExecutable", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "UserCustomizedCover", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "CREATE INDEX IF NOT EXISTS IX_Games_NeedsAttention ON Games(NeedsAttention);", cancellationToken).ConfigureAwait(false);

            // Non-destructive migration for v1.2.x databases upgrading to v1.3.0
            await EnsureColumnAsync(connection, "Games", "CoverKind", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "IconPixelWidth", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "IconPixelHeight", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "GeneratedCoverSignature", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "ArtworkLastFailedUtc", "TEXT NULL", cancellationToken).ConfigureAwait(false);

            // Backfill CoverKind for existing v1.2.x rows so user custom covers are immediately recognized
            await ExecuteNonQueryAsync(
                connection,
                "UPDATE Games SET CoverKind = 3 WHERE UserCustomizedCover = 1 AND CoverKind = 0 AND CoverImagePath IS NOT NULL AND CoverImagePath <> '';",
                cancellationToken).ConfigureAwait(false);

            // v1.4.0 Schema (v4): collections, collection_games, play_sessions + legacy playtime import
            const string v4SchemaSql = """
                CREATE TABLE IF NOT EXISTS collections (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    color TEXT NOT NULL DEFAULT 'Coral',
                    icon TEXT NOT NULL DEFAULT 'E7FC',
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    pinned_to_home INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS collection_games (
                    collection_id TEXT NOT NULL,
                    game_id TEXT NOT NULL,
                    added_at TEXT NOT NULL,
                    PRIMARY KEY (collection_id, game_id),
                    FOREIGN KEY (collection_id) REFERENCES collections(id) ON DELETE CASCADE,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_collection_games_game ON collection_games(game_id);

                CREATE TABLE IF NOT EXISTS play_sessions (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    started_at TEXT NOT NULL,
                    ended_at TEXT NULL,
                    last_heartbeat_at TEXT NULL,
                    duration_seconds INTEGER NOT NULL DEFAULT 0,
                    launch_source TEXT NOT NULL DEFAULT 'MainWindow',
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_play_sessions_game ON play_sessions(game_id);
                CREATE INDEX IF NOT EXISTS IX_play_sessions_started ON play_sessions(started_at DESC);
                """;
            await ExecuteNonQueryAsync(connection, v4SchemaSql, cancellationToken).ConfigureAwait(false);

            // Preserve existing total playtime as a single "Legacy" session per game so All-Time stats match existing totals
            const string importLegacySql = """
                INSERT OR IGNORE INTO play_sessions (id, game_id, started_at, ended_at, last_heartbeat_at, duration_seconds, launch_source)
                SELECT 'legacy_' || g.Id,
                       g.Id,
                       COALESCE(g.LastPlayedUtc, g.AddedUtc),
                       COALESCE(g.LastPlayedUtc, g.AddedUtc),
                       COALESCE(g.LastPlayedUtc, g.AddedUtc),
                       g.TotalPlaytimeSeconds,
                       'Legacy'
                FROM Games g
                WHERE g.TotalPlaytimeSeconds > 0
                  AND NOT EXISTS (SELECT 1 FROM play_sessions ps WHERE ps.game_id = g.Id);
                """;
            await ExecuteNonQueryAsync(connection, importLegacySql, cancellationToken).ConfigureAwait(false);

            // v1.5.0 Schema (v5): Games.ambient_color, Games.suppress_resume_note_prompt, and game_notes table
            await EnsureColumnAsync(connection, "Games", "ambient_color", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "suppress_resume_note_prompt", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);

            const string v5SchemaSql = """
                CREATE TABLE IF NOT EXISTS game_notes (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    session_id TEXT NULL,
                    note_text TEXT NOT NULL,
                    screenshot_path TEXT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE,
                    FOREIGN KEY (session_id) REFERENCES play_sessions(id) ON DELETE SET NULL
                );

                CREATE INDEX IF NOT EXISTS IX_game_notes_game_created ON game_notes(game_id, created_at DESC);
                """;
            await ExecuteNonQueryAsync(connection, v5SchemaSql, cancellationToken).ConfigureAwait(false);

            // v1.6.0 Schema (v6): Per-game session override, RunAsAdministrator, SuppressCrashDoctor, and crash_reports table
            await EnsureColumnAsync(connection, "Games", "manual_typical_session_minutes", "INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "run_as_administrator", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "suppress_crash_doctor", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);

            const string v6SchemaSql = """
                CREATE TABLE IF NOT EXISTS crash_reports (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    occurred_at TEXT NOT NULL,
                    exit_code INTEGER NULL,
                    faulting_module TEXT NULL,
                    exception_code TEXT NULL,
                    diagnosis_key TEXT NOT NULL,
                    confidence TEXT NOT NULL,
                    details_json TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_crash_reports_game_occurred ON crash_reports(game_id, occurred_at DESC);
                """;
            await ExecuteNonQueryAsync(connection, v6SchemaSql, cancellationToken).ConfigureAwait(false);

            // v1.6.4 Schema (v7): optional manual max session length + cached online game metadata (game_meta)
            await EnsureColumnAsync(connection, "Games", "manual_typical_session_max_minutes", "INTEGER NULL", cancellationToken).ConfigureAwait(false);

            const string v7SchemaSql = """
                CREATE TABLE IF NOT EXISTS game_meta (
                    game_id TEXT PRIMARY KEY,
                    genres TEXT NOT NULL DEFAULT '[]',
                    tags TEXT NOT NULL DEFAULT '[]',
                    modes TEXT NOT NULL DEFAULT '[]',
                    time_to_beat_fast INTEGER NULL,
                    time_to_beat_normal INTEGER NULL,
                    time_to_beat_full INTEGER NULL,
                    est_session_min INTEGER NULL,
                    est_session_max INTEGER NULL,
                    meta_source TEXT NOT NULL DEFAULT '',
                    fetched_at TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_game_meta_fetched ON game_meta(fetched_at);
                """;
            await ExecuteNonQueryAsync(connection, v7SchemaSql, cancellationToken).ConfigureAwait(false);

            // v1.6.5 Schema (v8): Imported playtime baseline, source tracking, sync anchor, and manual playtime lock
            await EnsureColumnAsync(connection, "Games", "imported_playtime_seconds", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "imported_source", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "imported_at", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "imported_last_played", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "imported_sync_anchor_utc", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "playtime_locked", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);

            // v1.6.5 Schema (v9): Per-game hide-to-tray override (0=Default, 1=Always, 2=Never)
            await EnsureColumnAsync(connection, "Games", "hide_on_launch_override", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);

            // v2.0.0 Schema (v10): Backlog Compass, Save Vault, Storage Radar, Memory Gallery, Living Shelf & Game Day Rituals
            await EnsureColumnAsync(connection, "Games", "completion_status", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "play_queue_order", "INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "is_archived", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "save_folder_path", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "installed_size_bytes", "INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "size_scanned_utc", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "theme_audio_path", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "manual_mood_tags_json", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "Games", "launch_ritual_json", "TEXT NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "game_notes", "save_snapshot_id", "TEXT NULL", cancellationToken).ConfigureAwait(false);

            const string v10SchemaSql = """
                CREATE TABLE IF NOT EXISTS save_snapshots (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    session_id TEXT NULL,
                    zip_path TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL DEFAULT 0,
                    file_count INTEGER NOT NULL DEFAULT 0,
                    content_hash TEXT NOT NULL DEFAULT '',
                    is_pinned INTEGER NOT NULL DEFAULT 0,
                    label TEXT NULL,
                    is_pre_restore_backup INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_save_snapshots_game_created ON save_snapshots(game_id, created_at DESC);

                CREATE TABLE IF NOT EXISTS game_screenshots (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    captured_at TEXT NOT NULL,
                    source_label TEXT NOT NULL DEFAULT 'Screenshot',
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    width INTEGER NOT NULL DEFAULT 0,
                    height INTEGER NOT NULL DEFAULT 0,
                    added_at TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE UNIQUE INDEX IF NOT EXISTS UX_game_screenshots_game_path ON game_screenshots(game_id, file_path COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS IX_game_screenshots_game_captured ON game_screenshots(game_id, captured_at DESC);
                CREATE INDEX IF NOT EXISTS IX_game_screenshots_favorite ON game_screenshots(is_favorite, captured_at DESC);

                CREATE TABLE IF NOT EXISTS active_ritual_state (
                    game_id TEXT PRIMARY KEY,
                    started_at TEXT NOT NULL,
                    previous_power_plan_guid TEXT NULL,
                    previous_audio_device_id TEXT NULL,
                    launched_companion_pids_json TEXT NULL,
                    closed_process_paths_json TEXT NULL,
                    quiet_mode_active INTEGER NOT NULL DEFAULT 0
                );
                """;
            await ExecuteNonQueryAsync(connection, v10SchemaSql, cancellationToken).ConfigureAwait(false);

            // v2.1.0 Schema (v11): Session Health Pulse columns on play_sessions + Personal Game Wiki tables
            await EnsureColumnAsync(connection, "play_sessions", "peak_game_ram_bytes", "INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "play_sessions", "avg_game_ram_bytes", "INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "play_sessions", "peak_system_ram_percent", "INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(connection, "play_sessions", "had_memory_pressure", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);

            const string v11SchemaSql = """
                CREATE TABLE IF NOT EXISTS game_wiki (
                    game_id TEXT PRIMARY KEY,
                    markdown_notes TEXT NOT NULL DEFAULT '',
                    updated_at TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS game_wiki_checklists (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    text TEXT NOT NULL,
                    is_completed INTEGER NOT NULL DEFAULT 0,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_game_wiki_checklists_game_order ON game_wiki_checklists(game_id, sort_order, created_at);

                CREATE TABLE IF NOT EXISTS game_wiki_links (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    label TEXT NOT NULL,
                    url TEXT NOT NULL,
                    category TEXT NOT NULL DEFAULT 'Wiki',
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_game_wiki_links_game_order ON game_wiki_links(game_id, sort_order);

                CREATE TABLE IF NOT EXISTS game_wiki_images (
                    id TEXT PRIMARY KEY,
                    game_id TEXT NOT NULL,
                    label TEXT NOT NULL,
                    file_path TEXT NOT NULL,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS IX_game_wiki_images_game_order ON game_wiki_images(game_id, sort_order, created_at);
                """;
            await ExecuteNonQueryAsync(connection, v11SchemaSql, cancellationToken).ConfigureAwait(false);

            await using var verCmd = connection.CreateCommand();
            verCmd.CommandText = "INSERT OR IGNORE INTO SchemaVersion (Version, AppliedUtc) VALUES ($v, $ts);";
            verCmd.Parameters.AddWithValue("$v", CurrentSchemaVersion);
            verCmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
            await verCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task TryBackupBeforeMigrationAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_paths.DatabasePath) || new FileInfo(_paths.DatabasePath).Length == 0)
        {
            return;
        }

        try
        {
            int existingVersion = 0;
            var roBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = _paths.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 5
            };

            await using (var roConn = new SqliteConnection(roBuilder.ToString()))
            {
                await roConn.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var tblCmd = roConn.CreateCommand();
                tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='SchemaVersion' LIMIT 1;";
                if (await tblCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                {
                    await using var maxCmd = roConn.CreateCommand();
                    maxCmd.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM SchemaVersion;";
                    var val = await maxCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    if (val is not null and not DBNull)
                    {
                        existingVersion = Convert.ToInt32(val);
                    }
                }
            }

            if (existingVersion > 0 && existingVersion < CurrentSchemaVersion)
            {
                // Checkpoint WAL cleanly before copying so the backup is self-contained
                await using (var walConn = new SqliteConnection(_connectionString))
                {
                    await walConn.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await using var checkpoint=walConn.CreateCommand();
                    checkpoint.CommandText="PRAGMA wal_checkpoint(TRUNCATE);";
                    if(Convert.ToInt32(await checkpoint.ExecuteScalarAsync(cancellationToken))!=0)
                        throw new IOException("Database busy. Close other copies before upgrading.");
                }

                SqliteConnection.ClearAllPools();
                var backupName = $"gameshelf.db.v{existingVersion}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.bak";
                var backupPath = Path.Combine(_paths.DataDirectory, backupName);
                File.Copy(_paths.DatabasePath, backupPath, overwrite: true);
                LastMigrationBackupPath = backupPath;
            }
        }
        catch
        {
            throw new IOException("Cannot create the pre-upgrade backup. Close other copies and check free space.");
        }
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = $"PRAGMA table_info({table});";
        bool exists = false;

        await using (var reader = await checkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            await ExecuteNonQueryAsync(connection, $"ALTER TABLE {table} ADD COLUMN {columnName} {columnDefinition};", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<Game>> GetAllGamesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM Games ORDER BY Title COLLATE NOCASE ASC;";

        return await ReadGamesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Game>> QueryGamesAsync(LibraryFilter filter, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var whereClauses = new List<string>();

        switch (filter.Section)
        {
            case NavigationSection.Favorites:
                whereClauses.Add("IsFavorite = 1");
                break;
            case NavigationSection.Installed:
                whereClauses.Add("IsInstalled = 1");
                break;
            case NavigationSection.RecentlyPlayed:
                whereClauses.Add("LastPlayedUtc IS NOT NULL");
                break;
            case NavigationSection.NeedsAttention:
                whereClauses.Add("NeedsAttention = 1");
                break;
        }

        if (filter.Platform.HasValue)
        {
            whereClauses.Add("Platform = $platform");
            command.Parameters.AddWithValue("$platform", (int)filter.Platform.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.SearchQuery))
        {
            whereClauses.Add("Title LIKE $search ESCAPE '\\'");
            var escaped = filter.SearchQuery.Trim()
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");
            command.Parameters.AddWithValue("$search", $"%{escaped}%");
        }

        var whereSql = whereClauses.Count > 0
            ? " WHERE " + string.Join(" AND ", whereClauses)
            : string.Empty;

        var orderSql = filter.SortBy switch
        {
            GameSortOption.TitleDescending => " ORDER BY Title COLLATE NOCASE DESC",
            GameSortOption.RecentlyPlayed => " ORDER BY (LastPlayedUtc IS NULL) ASC, LastPlayedUtc DESC, Title COLLATE NOCASE ASC",
            GameSortOption.MostPlayed => " ORDER BY TotalPlaytimeSeconds DESC, Title COLLATE NOCASE ASC",
            GameSortOption.RecentlyAdded => " ORDER BY AddedUtc DESC, Title COLLATE NOCASE ASC",
            _ => " ORDER BY Title COLLATE NOCASE ASC"
        };

        command.CommandText = $"SELECT * FROM Games{whereSql}{orderSql};";
        return await ReadGamesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Game?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM Games WHERE Id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);

        var games = await ReadGamesAsync(command, cancellationToken).ConfigureAwait(false);
        return games.Count > 0 ? games[0] : null;
    }

    public async Task<Game?> FindMatchingGameAsync(
        GamePlatform platform,
        string? platformGameId,
        string? executablePath,
        string? installDirectory,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(platformGameId))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM Games WHERE Platform = $p AND PlatformGameId = $pid LIMIT 1;";
            cmd.Parameters.AddWithValue("$p", (int)platform);
            cmd.Parameters.AddWithValue("$pid", platformGameId.Trim());
            var byPlatformId = await ReadGamesAsync(cmd, cancellationToken).ConfigureAwait(false);
            if (byPlatformId.Count > 0)
            {
                return byPlatformId[0];
            }
        }

        var normExe = PathNormalizer.NormalizeKey(executablePath);
        if (!string.IsNullOrEmpty(normExe))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM Games WHERE NormalizedExecutablePath = $exe LIMIT 1;";
            cmd.Parameters.AddWithValue("$exe", normExe);
            var byExe = await ReadGamesAsync(cmd, cancellationToken).ConfigureAwait(false);
            if (byExe.Count > 0)
            {
                return byExe[0];
            }
        }

        var normDir = PathNormalizer.NormalizeKey(installDirectory);
        if (!string.IsNullOrEmpty(normDir))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM Games WHERE NormalizedInstallDir = $dir LIMIT 1;";
            cmd.Parameters.AddWithValue("$dir", normDir);
            var byDir = await ReadGamesAsync(cmd, cancellationToken).ConfigureAwait(false);
            if (byDir.Count > 0)
            {
                return byDir[0];
            }
        }

        return null;
    }

    public async Task UpsertGameAsync(Game game, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await UpsertSingleAsync(connection, null, game, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertGamesAsync(IEnumerable<Game> games, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await UpsertSingleAsync(connection, transaction, game, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteGameAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Games WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetFavoriteAsync(string id, bool isFavorite, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Games SET IsFavorite = $fav, UpdatedUtc = $ts WHERE Id = $id;";
        command.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordPlaySessionAsync(string id, DateTime playedUtc, long durationSeconds, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Games
            SET LastPlayedUtc = $played,
                TotalPlaytimeSeconds = TotalPlaytimeSeconds + $delta,
                UpdatedUtc = $ts
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$played", playedUtc.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$delta", Math.Max(0, durationSeconds));
        command.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateArtworkAsync(
        string id,
        string? coverPath,
        string? backgroundPath,
        string? iconPath,
        int? releaseYear,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Games
            SET CoverImagePath = $cover,
                BackgroundImagePath = $bg,
                IconImagePath = $icon,
                ReleaseYear = COALESCE($year, ReleaseYear),
                UpdatedUtc = $ts
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$cover", (object?)coverPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$bg", (object?)backgroundPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$icon", (object?)iconPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$year", (object?)releaseYear ?? DBNull.Value);
        command.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateArtworkMetadataAsync(
        string id,
        string? coverPath,
        CoverKind coverKind,
        string? backgroundPath,
        string? iconPath,
        int iconPixelWidth,
        int iconPixelHeight,
        string? generatedCoverSignature,
        DateTime? artworkLastFailedUtc,
        int? releaseYear,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Games
            SET CoverImagePath = $cover,
                CoverKind = $coverKind,
                BackgroundImagePath = $bg,
                IconImagePath = $icon,
                IconPixelWidth = $iconW,
                IconPixelHeight = $iconH,
                GeneratedCoverSignature = $genSig,
                ArtworkLastFailedUtc = $lastFail,
                ReleaseYear = COALESCE($year, ReleaseYear),
                UpdatedUtc = $ts
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$cover", (object?)coverPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$coverKind", (int)coverKind);
        command.Parameters.AddWithValue("$bg", (object?)backgroundPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$icon", (object?)iconPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$iconW", Math.Max(0, iconPixelWidth));
        command.Parameters.AddWithValue("$iconH", Math.Max(0, iconPixelHeight));
        command.Parameters.AddWithValue("$genSig", (object?)generatedCoverSignature ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastFail", artworkLastFailedUtc.HasValue ? artworkLastFailedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$year", (object?)releaseYear ?? DBNull.Value);
        command.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Settings WHERE Key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is DBNull or null ? null : Convert.ToString(result);
    }

    public async Task SetSettingAsync(string key, string? value, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Settings (Key, Value, UpdatedUtc)
            VALUES ($key, $val, $ts)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value, UpdatedUtc = excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$val", (object?)value ?? DBNull.Value);
        command.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetGameCountAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Games;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    // ==================== v1.4.0 COLLECTIONS ====================

    public async Task<IReadOnlyList<GameCollection>> GetAllCollectionsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, name, color, icon, sort_order, pinned_to_home, created_at FROM collections ORDER BY sort_order ASC, name COLLATE NOCASE ASC;";

        var list = new List<GameCollection>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var colorStr = reader.GetString(2);
            if (!Enum.TryParse<AccentColorPreset>(colorStr, ignoreCase: true, out var preset))
            {
                preset = AccentColorPreset.Coral;
            }

            list.Add(new GameCollection
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                ColorPreset = preset,
                IconGlyph = DecodeIconGlyph(reader.GetString(3)),
                SortOrder = reader.GetInt32(4),
                PinnedToHome = reader.GetInt32(5) != 0,
                CreatedAtUtc = ParseIsoUtc(reader.GetString(6)) ?? DateTime.UtcNow
            });
        }

        return list;
    }

    public async Task<IReadOnlyList<CollectionMembership>> GetAllCollectionMembershipsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT collection_id, game_id, added_at FROM collection_games ORDER BY added_at ASC;";

        var list = new List<CollectionMembership>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new CollectionMembership(
                reader.GetString(0),
                reader.GetString(1),
                ParseIsoUtc(reader.GetString(2)) ?? DateTime.UtcNow));
        }

        return list;
    }

    public async Task UpsertCollectionAsync(GameCollection collection, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(collection.Id)) collection.Id = Guid.NewGuid().ToString("N");
        if (collection.CreatedAtUtc == default) collection.CreatedAtUtc = DateTime.UtcNow;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO collections (id, name, color, icon, sort_order, pinned_to_home, created_at)
            VALUES ($id, $name, $color, $icon, $order, $pinned, $created)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                color = excluded.color,
                icon = excluded.icon,
                sort_order = excluded.sort_order,
                pinned_to_home = excluded.pinned_to_home;
            """;
        cmd.Parameters.AddWithValue("$id", collection.Id);
        cmd.Parameters.AddWithValue("$name", collection.Name.Trim());
        cmd.Parameters.AddWithValue("$color", collection.ColorPreset.ToString());
        cmd.Parameters.AddWithValue("$icon", EncodeIconGlyph(collection.IconGlyph));
        cmd.Parameters.AddWithValue("$order", collection.SortOrder);
        cmd.Parameters.AddWithValue("$pinned", collection.PinnedToHome ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", collection.CreatedAtUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteCollectionAsync(string collectionId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM collections WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", collectionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReorderCollectionsAsync(IReadOnlyList<string> orderedCollectionIds, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < orderedCollectionIds.Count; i++)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE collections SET sort_order = $order WHERE id = $id;";
            cmd.Parameters.AddWithValue("$order", i);
            cmd.Parameters.AddWithValue("$id", orderedCollectionIds[i]);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AddGamesToCollectionAsync(string collectionId, IEnumerable<string> gameIds, CancellationToken cancellationToken = default)
    {
        var ids = gameIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return;

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var nowIso = DateTime.UtcNow.ToString("O");

        foreach (var gameId in ids)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO collection_games (collection_id, game_id, added_at) VALUES ($cid, $gid, $ts);";
            cmd.Parameters.AddWithValue("$cid", collectionId);
            cmd.Parameters.AddWithValue("$gid", gameId);
            cmd.Parameters.AddWithValue("$ts", nowIso);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveGamesFromCollectionAsync(string collectionId, IEnumerable<string> gameIds, CancellationToken cancellationToken = default)
    {
        var ids = gameIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return;

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var gameId in ids)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM collection_games WHERE collection_id = $cid AND game_id = $gid;";
            cmd.Parameters.AddWithValue("$cid", collectionId);
            cmd.Parameters.AddWithValue("$gid", gameId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CollectionNameExistsAsync(string name, string? excludeCollectionId = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(excludeCollectionId)
            ? "SELECT 1 FROM collections WHERE name = $name COLLATE NOCASE LIMIT 1;"
            : "SELECT 1 FROM collections WHERE name = $name COLLATE NOCASE AND id <> $excl LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", name.Trim());
        if (!string.IsNullOrWhiteSpace(excludeCollectionId))
        {
            cmd.Parameters.AddWithValue("$excl", excludeCollectionId);
        }

        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    // ==================== v1.4.0 PLAY SESSIONS ====================

    public async Task<PlaySession> StartPlaySessionAsync(
        string gameId,
        DateTime startedAtUtc,
        string launchSource,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var utcStart = startedAtUtc.ToUniversalTime();
        var session = new PlaySession
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            StartedAtUtc = utcStart,
            LastHeartbeatAtUtc = utcStart,
            DurationSeconds = 0,
            LaunchSource = string.IsNullOrWhiteSpace(launchSource) ? "MainWindow" : launchSource
        };

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO play_sessions (id, game_id, started_at, ended_at, last_heartbeat_at, duration_seconds, launch_source)
            VALUES ($id, $gid, $start, NULL, $hb, 0, $src);
            """;
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.Parameters.AddWithValue("$gid", session.GameId);
        cmd.Parameters.AddWithValue("$start", utcStart.ToString("O"));
        cmd.Parameters.AddWithValue("$hb", utcStart.ToString("O"));
        cmd.Parameters.AddWithValue("$src", session.LaunchSource);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public async Task UpdatePlaySessionHeartbeatAsync(string sessionId, DateTime heartbeatUtc, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE play_sessions SET last_heartbeat_at = $hb WHERE id = $id AND ended_at IS NULL;";
        cmd.Parameters.AddWithValue("$hb", heartbeatUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$id", sessionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompletePlaySessionAsync(string sessionId, DateTime endedAtUtc, long durationSeconds, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var utcEnd = endedAtUtc.ToUniversalTime();
        long safeDuration = Math.Max(0, durationSeconds);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        string? gameId = null;
        await using (var findCmd = connection.CreateCommand())
        {
            findCmd.Transaction = tx;
            findCmd.CommandText = "SELECT game_id FROM play_sessions WHERE id = $id AND ended_at IS NULL LIMIT 1;";
            findCmd.Parameters.AddWithValue("$id", sessionId);
            gameId = await findCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE play_sessions
                SET ended_at = $end,
                    last_heartbeat_at = $end,
                    duration_seconds = $dur
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$end", utcEnd.ToString("O"));
            cmd.Parameters.AddWithValue("$dur", safeDuration);
            cmd.Parameters.AddWithValue("$id", sessionId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Atomically update the game's aggregate playtime & last_played_utc whenever completing an open session
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            await using var gameCmd = connection.CreateCommand();
            gameCmd.Transaction = tx;
            gameCmd.CommandText = """
                UPDATE Games
                SET LastPlayedUtc = CASE
                        WHEN LastPlayedUtc IS NULL OR LastPlayedUtc < $end THEN $end
                        ELSE LastPlayedUtc
                    END,
                    TotalPlaytimeSeconds = TotalPlaytimeSeconds + $dur,
                    UpdatedUtc = $now
                WHERE Id = $gid;
                """;
            gameCmd.Parameters.AddWithValue("$end", utcEnd.ToString("O"));
            gameCmd.Parameters.AddWithValue("$dur", safeDuration);
            gameCmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            gameCmd.Parameters.AddWithValue("$gid", gameId);
            await gameCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeletePlaySessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM play_sessions WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", sessionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlaySession>> GetOpenPlaySessionsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, game_id, started_at, ended_at, last_heartbeat_at, duration_seconds, launch_source, peak_game_ram_bytes, avg_game_ram_bytes, peak_system_ram_percent, had_memory_pressure FROM play_sessions WHERE ended_at IS NULL;";
        return await ReadPlaySessionsAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlaySession>> GetPlaySessionsAsync(
        DateTime? sinceUtc = null,
        string? gameId = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();

        var clauses = new List<string> { "ended_at IS NOT NULL", "duration_seconds > 0" };
        if (sinceUtc.HasValue)
        {
            clauses.Add("started_at >= $since");
            cmd.Parameters.AddWithValue("$since", sinceUtc.Value.ToUniversalTime().ToString("O"));
        }

        if (!string.IsNullOrWhiteSpace(gameId))
        {
            clauses.Add("game_id = $gid");
            cmd.Parameters.AddWithValue("$gid", gameId);
        }

        cmd.CommandText = $"SELECT id, game_id, started_at, ended_at, last_heartbeat_at, duration_seconds, launch_source, peak_game_ram_bytes, avg_game_ram_bytes, peak_system_ram_percent, had_memory_pressure FROM play_sessions WHERE {string.Join(" AND ", clauses)} ORDER BY started_at DESC;";
        return await ReadPlaySessionsAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResetPlaytimeHistoryAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var delCmd = connection.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM play_sessions;";
            await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var updCmd = connection.CreateCommand())
        {
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE Games
                SET TotalPlaytimeSeconds = 0,
                    LastPlayedUtc = NULL,
                    imported_playtime_seconds = 0,
                    imported_source = NULL,
                    imported_at = NULL,
                    imported_last_played = NULL,
                    imported_sync_anchor_utc = NULL,
                    playtime_locked = 0,
                    UpdatedUtc = $ts;
                """;
            updCmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
            await updCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ==================== v1.5.0 RESUME NOTES & AMBIENT COLOR ====================

    public async Task UpdateAmbientColorAsync(string gameId, string? ambientColorHex, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET ambient_color = $color, UpdatedUtc = $ts WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$color", (object?)ambientColorHex ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSuppressResumeNotePromptAsync(string gameId, bool suppress, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET suppress_resume_note_prompt = $sup, UpdatedUtc = $ts WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$sup", suppress ? 1 : 0);
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameNote>> GetNotesForGameAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT n.id, n.game_id, n.session_id, n.note_text, n.screenshot_path, n.created_at, n.updated_at, ps.duration_seconds, n.save_snapshot_id
            FROM game_notes n
            LEFT JOIN play_sessions ps ON ps.id = n.session_id
            WHERE n.game_id = $gid
            ORDER BY n.created_at DESC;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        return await ReadGameNotesAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameNote>> GetAllNotesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT n.id, n.game_id, n.session_id, n.note_text, n.screenshot_path, n.created_at, n.updated_at, ps.duration_seconds, n.save_snapshot_id
            FROM game_notes n
            LEFT JOIN play_sessions ps ON ps.id = n.session_id
            ORDER BY n.created_at DESC;
            """;
        return await ReadGameNotesAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, GameNote>> GetLatestNotesByGameAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            WITH latest AS (SELECT *,ROW_NUMBER() OVER(PARTITION BY game_id ORDER BY created_at DESC,id DESC) rn FROM game_notes)
            SELECT n.id,n.game_id,n.session_id,n.note_text,n.screenshot_path,n.created_at,n.updated_at,
                ps.duration_seconds,n.save_snapshot_id FROM latest n LEFT JOIN play_sessions ps ON ps.id=n.session_id WHERE n.rn=1;
            """;
        var all = await ReadGameNotesAsync(cmd,cancellationToken).ConfigureAwait(false);
        var dict = new Dictionary<string, GameNote>(StringComparer.OrdinalIgnoreCase);
        foreach (var note in all)
        {
            if (!dict.ContainsKey(note.GameId))
            {
                dict[note.GameId] = note;
            }
        }
        return dict;
    }

    public async Task UpsertGameNoteAsync(GameNote note, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(note);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(note.Id))
        {
            note.Id = Guid.NewGuid().ToString("N");
        }

        var trimmed = (note.NoteText ?? string.Empty).Trim();
        if (trimmed.Length > GameNote.MaxNoteLength)
        {
            trimmed = trimmed[..GameNote.MaxNoteLength];
        }
        note.NoteText = trimmed;

        var now = DateTime.UtcNow;
        if (note.CreatedAtUtc == default) note.CreatedAtUtc = now;
        note.UpdatedAtUtc = now;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_notes (id, game_id, session_id, note_text, screenshot_path, save_snapshot_id, created_at, updated_at)
            VALUES ($id, $gid, $sid, $text, $shot, $snapId, $created, $updated)
            ON CONFLICT(id) DO UPDATE SET
                note_text = excluded.note_text,
                screenshot_path = excluded.screenshot_path,
                save_snapshot_id = COALESCE(excluded.save_snapshot_id, game_notes.save_snapshot_id),
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$id", note.Id);
        cmd.Parameters.AddWithValue("$gid", note.GameId);
        cmd.Parameters.AddWithValue("$sid", (object?)note.SessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$text", note.NoteText);
        cmd.Parameters.AddWithValue("$shot", (object?)note.ScreenshotPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$snapId", (object?)note.SaveSnapshotId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", note.CreatedAtUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$updated", note.UpdatedAtUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteGameNoteAsync(string noteId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_notes WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", noteId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ==================== v1.6.0 FIT MY TIME, CRASH DOCTOR & PER-GAME OVERRIDES ====================

    public Task SetGameTypicalSessionMinutesAsync(string gameId, int? minutes, CancellationToken cancellationToken = default) =>
        SetGameTypicalSessionRangeAsync(gameId, minutes, null, cancellationToken);

    public async Task SetGameTypicalSessionRangeAsync(string gameId, int? minMinutes, int? maxMinutes, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        int? normMin = minMinutes is > 0 ? Math.Clamp(minMinutes.Value, 5, 600) : null;
        int? normMax = maxMinutes is > 0 ? Math.Clamp(maxMinutes.Value, 5, 600) : null;
        if (normMin is null && normMax is not null)
        {
            normMin = normMax;
            normMax = null;
        }
        else if (normMin is not null && normMax is not null && normMax < normMin)
        {
            (normMin, normMax) = (normMax, normMin);
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET manual_typical_session_minutes = $m, manual_typical_session_max_minutes = $mx, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$m", (object?)normMin ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mx", (object?)normMax ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameRunAsAdministratorAsync(string gameId, bool runAsAdmin, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET run_as_administrator = $v, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$v", runAsAdmin ? 1 : 0);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSuppressCrashDoctorAsync(string gameId, bool suppress, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET suppress_crash_doctor = $v, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$v", suppress ? 1 : 0);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task InsertCrashReportAsync(CrashReport report, int maxPerGame = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(report.Id))
        {
            report.Id = Guid.NewGuid().ToString("N");
        }
        if (report.OccurredAtUtc == default)
        {
            report.OccurredAtUtc = DateTime.UtcNow;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO crash_reports (id, game_id, occurred_at, exit_code, faulting_module, exception_code, diagnosis_key, confidence, details_json)
                    VALUES ($id, $gid, $at, $ec, $mod, $ex, $key, $conf, $json);
                    """;
                cmd.Parameters.AddWithValue("$id", report.Id);
                cmd.Parameters.AddWithValue("$gid", report.GameId);
                cmd.Parameters.AddWithValue("$at", report.OccurredAtUtc.ToUniversalTime().ToString("O"));
                cmd.Parameters.AddWithValue("$ec", (object?)report.ExitCode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$mod", (object?)report.FaultingModule ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ex", (object?)report.ExceptionCode ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$key", report.DiagnosisKey);
                cmd.Parameters.AddWithValue("$conf", report.Confidence.ToString());
                cmd.Parameters.AddWithValue("$json", report.DetailsJson ?? "{}");
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (maxPerGame > 0)
            {
                await using var trimCmd = connection.CreateCommand();
                trimCmd.Transaction = tx;
                trimCmd.CommandText = """
                    DELETE FROM crash_reports
                    WHERE game_id = $gid
                      AND id NOT IN (
                          SELECT id FROM crash_reports
                          WHERE game_id = $gid
                          ORDER BY occurred_at DESC
                          LIMIT $lim
                      );
                    """;
                trimCmd.Parameters.AddWithValue("$gid", report.GameId);
                trimCmd.Parameters.AddWithValue("$lim", maxPerGame);
                await trimCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<CrashReport>> GetCrashReportsForGameAsync(string gameId, int limit = 20, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, occurred_at, exit_code, faulting_module, exception_code, diagnosis_key, confidence, details_json
            FROM crash_reports
            WHERE game_id = $gid
            ORDER BY occurred_at DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        cmd.Parameters.AddWithValue("$lim", Math.Max(1, limit));

        var list = new List<CrashReport>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var confStr = reader.IsDBNull(7) ? "Possible" : reader.GetString(7);
            if (!Enum.TryParse<CrashConfidence>(confStr, ignoreCase: true, out var conf))
            {
                conf = CrashConfidence.Possible;
            }

            list.Add(new CrashReport
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                OccurredAtUtc = ParseIsoUtc(reader.GetString(2)) ?? DateTime.UtcNow,
                ExitCode = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                FaultingModule = reader.IsDBNull(4) ? null : reader.GetString(4),
                ExceptionCode = reader.IsDBNull(5) ? null : reader.GetString(5),
                DiagnosisKey = reader.GetString(6),
                Confidence = conf,
                DetailsJson = reader.IsDBNull(8) ? "{}" : reader.GetString(8)
            });
        }

        return list;
    }

    public async Task ClearCrashReportsForGameAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM crash_reports WHERE game_id = $gid;";
        cmd.Parameters.AddWithValue("$gid", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ==================== v1.6.4 CACHED ONLINE GAME METADATA (game_meta) ====================

    public async Task<IReadOnlyDictionary<string, GameMeta>> GetAllGameMetaAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT game_id, genres, tags, modes,
                   time_to_beat_fast, time_to_beat_normal, time_to_beat_full,
                   est_session_min, est_session_max, meta_source, fetched_at
            FROM game_meta;
            """;

        var map = new Dictionary<string, GameMeta>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var meta = ReadGameMetaRow(reader);
            map[meta.GameId] = meta;
        }
        return map;
    }

    public async Task<GameMeta?> GetGameMetaAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT game_id, genres, tags, modes,
                   time_to_beat_fast, time_to_beat_normal, time_to_beat_full,
                   est_session_min, est_session_max, meta_source, fetched_at
            FROM game_meta
            WHERE game_id = $gid
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadGameMetaRow(reader)
            : null;
    }

    public async Task UpsertGameMetaAsync(GameMeta meta, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        if (meta.FetchedAtUtc == default)
        {
            meta.FetchedAtUtc = DateTime.UtcNow;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_meta (
                game_id, genres, tags, modes,
                time_to_beat_fast, time_to_beat_normal, time_to_beat_full,
                est_session_min, est_session_max, meta_source, fetched_at
            )
            VALUES (
                $gid, $genres, $tags, $modes,
                $ttbFast, $ttbNormal, $ttbFull,
                $estMin, $estMax, $source, $fetched
            )
            ON CONFLICT(game_id) DO UPDATE SET
                genres = excluded.genres,
                tags = excluded.tags,
                modes = excluded.modes,
                time_to_beat_fast = excluded.time_to_beat_fast,
                time_to_beat_normal = excluded.time_to_beat_normal,
                time_to_beat_full = excluded.time_to_beat_full,
                est_session_min = excluded.est_session_min,
                est_session_max = excluded.est_session_max,
                meta_source = excluded.meta_source,
                fetched_at = excluded.fetched_at;
            """;

        cmd.Parameters.AddWithValue("$gid", meta.GameId);
        cmd.Parameters.AddWithValue("$genres", System.Text.Json.JsonSerializer.Serialize(meta.Genres ?? []));
        cmd.Parameters.AddWithValue("$tags", System.Text.Json.JsonSerializer.Serialize(meta.Tags ?? []));
        cmd.Parameters.AddWithValue("$modes", System.Text.Json.JsonSerializer.Serialize(meta.Modes ?? []));
        cmd.Parameters.AddWithValue("$ttbFast", (object?)meta.TimeToBeatFastSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ttbNormal", (object?)meta.TimeToBeatNormalSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ttbFull", (object?)meta.TimeToBeatFullSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$estMin", (object?)meta.EstSessionMinMinutes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$estMax", (object?)meta.EstSessionMaxMinutes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source", meta.MetaSource ?? string.Empty);
        cmd.Parameters.AddWithValue("$fetched", meta.FetchedAtUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteGameMetaAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_meta WHERE game_id = $gid;";
        cmd.Parameters.AddWithValue("$gid", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearAllGameMetaAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, "DELETE FROM game_meta;", cancellationToken).ConfigureAwait(false);
    }

    // ==================== v1.6.5 IMPORTED PLAYTIME & MANUAL OVERRIDES ====================

    public async Task ApplyImportedPlaytimeAsync(
        string gameId,
        long importedPlaytimeSeconds,
        long resultingTotalPlaytimeSeconds,
        string? importedSource,
        DateTime importedAtUtc,
        DateTime? importedLastPlayedUtc,
        DateTime? syncAnchorUtc,
        bool unlockManualOverride = false,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Remove any legacy pre-v1.4 synthetic session so imported baseline never double-counts with legacy rows
        await using (var delLegacy = connection.CreateCommand())
        {
            delLegacy.Transaction = tx;
            delLegacy.CommandText = "DELETE FROM play_sessions WHERE game_id = $gid AND LOWER(launch_source) = 'legacy';";
            delLegacy.Parameters.AddWithValue("$gid", gameId);
            await delLegacy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        string? impLastIso = importedLastPlayedUtc.HasValue
            ? importedLastPlayedUtc.Value.ToUniversalTime().ToString("O")
            : null;
        string? anchorIso = syncAnchorUtc.HasValue
            ? syncAnchorUtc.Value.ToUniversalTime().ToString("O")
            : null;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Games
                SET imported_playtime_seconds = $impSec,
                    TotalPlaytimeSeconds = $totalSec,
                    imported_source = $impSrc,
                    imported_at = $impAt,
                    imported_last_played = COALESCE($impLast, imported_last_played),
                    imported_sync_anchor_utc = COALESCE(imported_sync_anchor_utc, $syncAnchor),
                    LastPlayedUtc = CASE
                        WHEN $impLast IS NOT NULL AND (LastPlayedUtc IS NULL OR LastPlayedUtc < $impLast) THEN $impLast
                        ELSE LastPlayedUtc
                    END,
                    playtime_locked = CASE WHEN $unlock = 1 THEN 0 ELSE playtime_locked END,
                    UpdatedUtc = $now
                WHERE Id = $gid;
                """;
            cmd.Parameters.AddWithValue("$impSec", Math.Max(0, importedPlaytimeSeconds));
            cmd.Parameters.AddWithValue("$totalSec", Math.Max(0, resultingTotalPlaytimeSeconds));
            cmd.Parameters.AddWithValue("$impSrc", (object?)importedSource ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$impAt", importedAtUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$impLast", (object?)impLastIso ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$syncAnchor", (object?)anchorIso ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$unlock", unlockManualOverride ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$gid", gameId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetManualPlaytimeAsync(
        string gameId,
        long totalPlaytimeSeconds,
        DateTime? lastPlayedUtc = null,
        bool updateLastPlayed = false,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        long realTrackedSeconds = 0;
        await using (var sumCmd = connection.CreateCommand())
        {
            sumCmd.Transaction = tx;
            sumCmd.CommandText = """
                SELECT COALESCE(SUM(duration_seconds), 0)
                FROM play_sessions
                WHERE game_id = $gid
                  AND ended_at IS NOT NULL
                  AND duration_seconds > 0
                  AND LOWER(launch_source) <> 'legacy';
                """;
            sumCmd.Parameters.AddWithValue("$gid", gameId);
            var val = await sumCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (val is not null and not DBNull)
            {
                realTrackedSeconds = Math.Max(0, Convert.ToInt64(val));
            }
        }

        await using (var delLegacy = connection.CreateCommand())
        {
            delLegacy.Transaction = tx;
            delLegacy.CommandText = "DELETE FROM play_sessions WHERE game_id = $gid AND LOWER(launch_source) = 'legacy';";
            delLegacy.Parameters.AddWithValue("$gid", gameId);
            await delLegacy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long safeTotal = Math.Max(0, totalPlaytimeSeconds);
        long baseline = Math.Max(0, safeTotal - realTrackedSeconds);
        var nowIso = DateTime.UtcNow.ToString("O");
        string? lastPlayedIso = lastPlayedUtc.HasValue
            ? lastPlayedUtc.Value.ToUniversalTime().ToString("O")
            : null;
        bool shouldSetLastPlayed = updateLastPlayed || lastPlayedUtc.HasValue;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = shouldSetLastPlayed
                ? """
                  UPDATE Games
                  SET TotalPlaytimeSeconds = $totalSec,
                      imported_playtime_seconds = $impSec,
                      imported_source = 'Manual',
                      imported_at = $now,
                      imported_last_played = $lastPlayed,
                      LastPlayedUtc = $lastPlayed,
                      playtime_locked = 1,
                      UpdatedUtc = $now
                  WHERE Id = $gid;
                  """
                : """
                  UPDATE Games
                  SET TotalPlaytimeSeconds = $totalSec,
                      imported_playtime_seconds = $impSec,
                      imported_source = 'Manual',
                      imported_at = $now,
                      playtime_locked = 1,
                      UpdatedUtc = $now
                  WHERE Id = $gid;
                  """;
            cmd.Parameters.AddWithValue("$totalSec", safeTotal);
            cmd.Parameters.AddWithValue("$impSec", baseline);
            cmd.Parameters.AddWithValue("$now", nowIso);
            if (shouldSetLastPlayed)
            {
                cmd.Parameters.AddWithValue("$lastPlayed", (object?)lastPlayedIso ?? DBNull.Value);
            }
            cmd.Parameters.AddWithValue("$gid", gameId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ResetPlaytimeLockAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        long realTrackedSeconds = 0;
        string? latestSessionEndIso = null;

        await using (var sumCmd = connection.CreateCommand())
        {
            sumCmd.Transaction = tx;
            sumCmd.CommandText = """
                SELECT COALESCE(SUM(duration_seconds), 0), MAX(ended_at)
                FROM play_sessions
                WHERE game_id = $gid
                  AND ended_at IS NOT NULL
                  AND duration_seconds > 0
                  AND LOWER(launch_source) <> 'legacy';
                """;
            sumCmd.Parameters.AddWithValue("$gid", gameId);
            await using var reader = await sumCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                realTrackedSeconds = reader.IsDBNull(0) ? 0 : Math.Max(0, reader.GetInt64(0));
                latestSessionEndIso = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        await using (var delLegacy = connection.CreateCommand())
        {
            delLegacy.Transaction = tx;
            delLegacy.CommandText = "DELETE FROM play_sessions WHERE game_id = $gid AND LOWER(launch_source) = 'legacy';";
            delLegacy.Parameters.AddWithValue("$gid", gameId);
            await delLegacy.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Games
                SET TotalPlaytimeSeconds = $totalSec,
                    imported_playtime_seconds = 0,
                    imported_source = NULL,
                    imported_at = NULL,
                    imported_last_played = NULL,
                    imported_sync_anchor_utc = NULL,
                    LastPlayedUtc = $lastPlayed,
                    playtime_locked = 0,
                    UpdatedUtc = $now
                WHERE Id = $gid;
                """;
            cmd.Parameters.AddWithValue("$totalSec", realTrackedSeconds);
            cmd.Parameters.AddWithValue("$lastPlayed", (object?)latestSessionEndIso ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$gid", gameId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameHideOnLaunchOverrideAsync(string gameId, HideOnLaunchOverride mode, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET hide_on_launch_override = $v, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$v", (int)mode);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ==================== v2.0.0 BACKLOG, STORAGE, SAVE VAULT, GALLERY, AUDIO, RITUALS & MEMORY SHRINK ====================

    public async Task SetGameCompletionAsync(
        string gameId,
        CompletionStatus status,
        int? playQueueOrder = null,
        bool updateQueueOrder = false,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        if (updateQueueOrder)
        {
            cmd.CommandText = "UPDATE Games SET completion_status = $st, play_queue_order = $qo, UpdatedUtc = $u WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$qo", (object?)playQueueOrder ?? DBNull.Value);
        }
        else
        {
            cmd.CommandText = "UPDATE Games SET completion_status = $st, UpdatedUtc = $u WHERE Id = $id;";
        }

        cmd.Parameters.AddWithValue("$st", (int)status);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameArchivedAsync(string gameId, bool isArchived, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET is_archived = $a, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$a", isArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReorderPlayQueueAsync(IReadOnlyList<string> orderedGameIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedGameIds);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTime.UtcNow.ToString("O");
        await using (var clearCmd = connection.CreateCommand())
        {
            clearCmd.Transaction = tx;
            clearCmd.CommandText = "UPDATE Games SET play_queue_order = NULL WHERE play_queue_order IS NOT NULL;";
            await clearCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int i = 0; i < orderedGameIds.Count; i++)
        {
            var id = orderedGameIds[i];
            if (string.IsNullOrWhiteSpace(id)) continue;
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE Games
                SET play_queue_order = $ord,
                    completion_status = CASE WHEN completion_status = 0 THEN 2 ELSE completion_status END,
                    UpdatedUtc = $u
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$ord", i + 1);
            cmd.Parameters.AddWithValue("$u", now);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameSaveFolderAsync(string gameId, string? saveFolderPath, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET save_folder_path = $p, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$p", string.IsNullOrWhiteSpace(saveFolderPath) ? DBNull.Value : saveFolderPath.Trim());
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameInstalledSizeAsync(string gameId, long? installedSizeBytes, DateTime? scannedUtc, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET installed_size_bytes = $sz, size_scanned_utc = $sc, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$sz", (object?)installedSizeBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sc", scannedUtc.HasValue ? scannedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameThemeAudioPathAsync(string gameId, string? audioPath, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET theme_audio_path = $p, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$p", string.IsNullOrWhiteSpace(audioPath) ? DBNull.Value : audioPath.Trim());
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameManualMoodTagsAsync(string gameId, string? manualMoodTagsJson, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET manual_mood_tags_json = $m, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$m", string.IsNullOrWhiteSpace(manualMoodTagsJson) ? DBNull.Value : manualMoodTagsJson);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetGameLaunchRitualAsync(string gameId, string? launchRitualJson, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE Games SET launch_ritual_json = $r, UpdatedUtc = $u WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$r", string.IsNullOrWhiteSpace(launchRitualJson) ? DBNull.Value : launchRitualJson);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SaveSnapshot>> GetSaveSnapshotsForGameAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, session_id, zip_path, created_at, size_bytes, file_count, content_hash, is_pinned, label, is_pre_restore_backup
            FROM save_snapshots
            WHERE game_id = $gid
            ORDER BY is_pinned DESC, created_at DESC;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        var list = new List<SaveSnapshot>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadSaveSnapshotRow(reader));
        }
        return list;
    }

    public async Task<SaveSnapshot?> GetSaveSnapshotByIdAsync(string snapshotId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, session_id, zip_path, created_at, size_bytes, file_count, content_hash, is_pinned, label, is_pre_restore_backup
            FROM save_snapshots
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", snapshotId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSaveSnapshotRow(reader)
            : null;
    }

    public async Task UpsertSaveSnapshotAsync(SaveSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(snapshot.Id)) snapshot.Id = Guid.NewGuid().ToString("N");
        if (snapshot.CreatedAtUtc == default) snapshot.CreatedAtUtc = DateTime.UtcNow;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO save_snapshots (id, game_id, session_id, zip_path, created_at, size_bytes, file_count, content_hash, is_pinned, label, is_pre_restore_backup)
            VALUES ($id, $gid, $sid, $zip, $created, $sz, $cnt, $hash, $pinned, $label, $preRestore)
            ON CONFLICT(id) DO UPDATE SET
                is_pinned = excluded.is_pinned,
                label = excluded.label,
                size_bytes = excluded.size_bytes,
                file_count = excluded.file_count;
            """;
        cmd.Parameters.AddWithValue("$id", snapshot.Id);
        cmd.Parameters.AddWithValue("$gid", snapshot.GameId);
        cmd.Parameters.AddWithValue("$sid", (object?)snapshot.SessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$zip", snapshot.ZipPath);
        cmd.Parameters.AddWithValue("$created", snapshot.CreatedAtUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$sz", Math.Max(0, snapshot.SizeBytes));
        cmd.Parameters.AddWithValue("$cnt", Math.Max(0, snapshot.FileCount));
        cmd.Parameters.AddWithValue("$hash", snapshot.ContentHash ?? string.Empty);
        cmd.Parameters.AddWithValue("$pinned", snapshot.IsPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("$label", string.IsNullOrWhiteSpace(snapshot.Label) ? DBNull.Value : snapshot.Label.Trim());
        cmd.Parameters.AddWithValue("$preRestore", snapshot.IsPreRestoreBackup ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSaveSnapshotPinAndLabelAsync(string snapshotId, bool isPinned, string? label, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE save_snapshots SET is_pinned = $p, label = $l WHERE id = $id;";
        cmd.Parameters.AddWithValue("$p", isPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("$l", string.IsNullOrWhiteSpace(label) ? DBNull.Value : label.Trim());
        cmd.Parameters.AddWithValue("$id", snapshotId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteSaveSnapshotAsync(string snapshotId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM save_snapshots WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", snapshotId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameScreenshotEntry>> GetScreenshotsForGameAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, file_path, captured_at, source_label, is_favorite, width, height, added_at
            FROM game_screenshots
            WHERE game_id = $gid
            ORDER BY is_favorite DESC, captured_at DESC;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        var list = new List<GameScreenshotEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadScreenshotRow(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<GameScreenshotEntry>> GetAllFavoriteScreenshotsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, file_path, captured_at, source_label, is_favorite, width, height, added_at
            FROM game_screenshots
            WHERE is_favorite = 1
            ORDER BY captured_at DESC;
            """;
        var list = new List<GameScreenshotEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadScreenshotRow(reader));
        }
        return list;
    }

    public async Task UpsertGameScreenshotAsync(GameScreenshotEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N");
        if (entry.CapturedAtUtc == default) entry.CapturedAtUtc = DateTime.UtcNow;
        if (entry.AddedAtUtc == default) entry.AddedAtUtc = DateTime.UtcNow;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_screenshots (id, game_id, file_path, captured_at, source_label, is_favorite, width, height, added_at)
            VALUES ($id, $gid, $path, $cap, $src, $fav, $w, $h, $added)
            ON CONFLICT(game_id, file_path COLLATE NOCASE) DO UPDATE SET
                captured_at = excluded.captured_at,
                source_label = excluded.source_label,
                width = CASE WHEN excluded.width > 0 THEN excluded.width ELSE game_screenshots.width END,
                height = CASE WHEN excluded.height > 0 THEN excluded.height ELSE game_screenshots.height END;
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id);
        cmd.Parameters.AddWithValue("$gid", entry.GameId);
        cmd.Parameters.AddWithValue("$path", entry.FilePath);
        cmd.Parameters.AddWithValue("$cap", entry.CapturedAtUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$src", entry.SourceLabel ?? "Screenshot");
        cmd.Parameters.AddWithValue("$fav", entry.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$w", Math.Max(0, entry.Width));
        cmd.Parameters.AddWithValue("$h", Math.Max(0, entry.Height));
        cmd.Parameters.AddWithValue("$added", entry.AddedAtUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetScreenshotFavoriteAsync(string screenshotId, bool isFavorite, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE game_screenshots SET is_favorite = $fav WHERE id = $id;";
        cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", screenshotId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteGameScreenshotAsync(string screenshotId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_screenshots WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", screenshotId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActiveRitualState>> GetAllActiveRitualStatesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT game_id, started_at, previous_power_plan_guid, previous_audio_device_id, launched_companion_pids_json, closed_process_paths_json, quiet_mode_active
            FROM active_ritual_state
            ORDER BY started_at ASC;
            """;
        var list = new List<ActiveRitualState>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadActiveRitualStateRow(reader));
        }
        return list;
    }

    public async Task<ActiveRitualState?> GetActiveRitualStateAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT game_id, started_at, previous_power_plan_guid, previous_audio_device_id, launched_companion_pids_json, closed_process_paths_json, quiet_mode_active
            FROM active_ritual_state
            WHERE game_id = $gid
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadActiveRitualStateRow(reader)
            : null;
    }

    public async Task UpsertActiveRitualStateAsync(ActiveRitualState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (state.StartedAtUtc == default) state.StartedAtUtc = DateTime.UtcNow;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO active_ritual_state (game_id, started_at, previous_power_plan_guid, previous_audio_device_id, launched_companion_pids_json, closed_process_paths_json, quiet_mode_active)
            VALUES ($gid, $started, $power, $audio, $pids, $closed, $quiet)
            ON CONFLICT(game_id) DO UPDATE SET
                started_at = excluded.started_at,
                previous_power_plan_guid = excluded.previous_power_plan_guid,
                previous_audio_device_id = excluded.previous_audio_device_id,
                launched_companion_pids_json = excluded.launched_companion_pids_json,
                closed_process_paths_json = excluded.closed_process_paths_json,
                quiet_mode_active = excluded.quiet_mode_active;
            """;
        cmd.Parameters.AddWithValue("$gid", state.GameId);
        cmd.Parameters.AddWithValue("$started", state.StartedAtUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$power", (object?)state.PreviousPowerPlanGuid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$audio", (object?)state.PreviousAudioDeviceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pids", System.Text.Json.JsonSerializer.Serialize(state.LaunchedCompanionPids));
        cmd.Parameters.AddWithValue("$closed", System.Text.Json.JsonSerializer.Serialize(state.ClosedProcessPaths));
        cmd.Parameters.AddWithValue("$quiet", state.QuietModeActive ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteActiveRitualStateAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM active_ritual_state WHERE game_id = $gid;";
        cmd.Parameters.AddWithValue("$gid", gameId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ==================== v2.1.0 PERSONAL GAME WIKI & SESSION HEALTH PULSE ====================

    public async Task<GameWikiEntry?> GetGameWikiEntryAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT game_id, markdown_notes, updated_at FROM game_wiki WHERE game_id = $gid LIMIT 1;";
        cmd.Parameters.AddWithValue("$gid", gameId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new GameWikiEntry
        {
            GameId = reader.GetString(0),
            MarkdownNotes = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
            UpdatedAtUtc = ParseIsoUtc(reader.GetString(2)) ?? DateTime.UtcNow
        };
    }

    public async Task UpsertGameWikiNotesAsync(string gameId, string markdownNotes, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_wiki (game_id, markdown_notes, updated_at)
            VALUES ($gid, $notes, $ts)
            ON CONFLICT(game_id) DO UPDATE SET
                markdown_notes = excluded.markdown_notes,
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        cmd.Parameters.AddWithValue("$notes", markdownNotes ?? string.Empty);
        cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameWikiChecklistItem>> GetWikiChecklistAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, text, is_completed, sort_order, created_at
            FROM game_wiki_checklists
            WHERE game_id = $gid
            ORDER BY sort_order ASC, created_at ASC;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        var list = new List<GameWikiChecklistItem>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new GameWikiChecklistItem
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                Text = reader.GetString(2),
                IsCompleted = !reader.IsDBNull(3) && reader.GetInt32(3) != 0,
                SortOrder = reader.GetInt32(4),
                CreatedAtUtc = ParseIsoUtc(reader.GetString(5)) ?? DateTime.UtcNow
            });
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<string, List<GameWikiChecklistItem>>> GetAllUncheckedWikiChecklistItemsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, text, is_completed, sort_order, created_at
            FROM game_wiki_checklists
            WHERE is_completed = 0
            ORDER BY game_id ASC, sort_order ASC, created_at ASC;
            """;
        var dict = new Dictionary<string, List<GameWikiChecklistItem>>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var item = new GameWikiChecklistItem
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                Text = reader.GetString(2),
                IsCompleted = false,
                SortOrder = reader.GetInt32(4),
                CreatedAtUtc = ParseIsoUtc(reader.GetString(5)) ?? DateTime.UtcNow
            };
            if (!dict.TryGetValue(item.GameId, out var bucket))
            {
                bucket = new List<GameWikiChecklistItem>();
                dict[item.GameId] = bucket;
            }
            bucket.Add(item);
        }
        return dict;
    }

    public async Task<IReadOnlySet<string>> GetGameIdsWithWikiNotesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT game_id FROM game_wiki WHERE LENGTH(TRIM(markdown_notes)) > 0;";
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            set.Add(reader.GetString(0));
        }
        return set;
    }

    public async Task UpsertWikiChecklistItemAsync(GameWikiChecklistItem item, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(item.Id)) item.Id = Guid.NewGuid().ToString("N");
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_wiki_checklists (id, game_id, text, is_completed, sort_order, created_at)
            VALUES ($id, $gid, $text, $done, $order, $created)
            ON CONFLICT(id) DO UPDATE SET
                text = excluded.text,
                is_completed = excluded.is_completed,
                sort_order = excluded.sort_order;
            """;
        cmd.Parameters.AddWithValue("$id", item.Id);
        cmd.Parameters.AddWithValue("$gid", item.GameId);
        cmd.Parameters.AddWithValue("$text", item.Text.Trim());
        cmd.Parameters.AddWithValue("$done", item.IsCompleted ? 1 : 0);
        cmd.Parameters.AddWithValue("$order", item.SortOrder);
        cmd.Parameters.AddWithValue("$created", item.CreatedAtUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetWikiChecklistCompletedAsync(string itemId, bool isCompleted, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE game_wiki_checklists SET is_completed = $done WHERE id = $id;";
        cmd.Parameters.AddWithValue("$done", isCompleted ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", itemId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReorderWikiChecklistAsync(string gameId, IReadOnlyList<string> orderedIds, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < orderedIds.Count; i++)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE game_wiki_checklists SET sort_order = $order WHERE id = $id AND game_id = $gid;";
            cmd.Parameters.AddWithValue("$order", i);
            cmd.Parameters.AddWithValue("$id", orderedIds[i]);
            cmd.Parameters.AddWithValue("$gid", gameId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteWikiChecklistItemAsync(string itemId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_wiki_checklists WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", itemId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameWikiLink>> GetWikiLinksAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, label, url, category, sort_order
            FROM game_wiki_links
            WHERE game_id = $gid
            ORDER BY sort_order ASC, label COLLATE NOCASE ASC;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        var list = new List<GameWikiLink>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new GameWikiLink
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                Label = reader.GetString(2),
                Url = reader.GetString(3),
                Category = reader.IsDBNull(4) ? "Wiki" : reader.GetString(4),
                SortOrder = reader.GetInt32(5)
            });
        }
        return list;
    }

    public async Task UpsertWikiLinkAsync(GameWikiLink link, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(link.Id)) link.Id = Guid.NewGuid().ToString("N");
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_wiki_links (id, game_id, label, url, category, sort_order)
            VALUES ($id, $gid, $label, $url, $cat, $order)
            ON CONFLICT(id) DO UPDATE SET
                label = excluded.label,
                url = excluded.url,
                category = excluded.category,
                sort_order = excluded.sort_order;
            """;
        cmd.Parameters.AddWithValue("$id", link.Id);
        cmd.Parameters.AddWithValue("$gid", link.GameId);
        cmd.Parameters.AddWithValue("$label", link.Label.Trim());
        cmd.Parameters.AddWithValue("$url", link.Url.Trim());
        cmd.Parameters.AddWithValue("$cat", string.IsNullOrWhiteSpace(link.Category) ? "Wiki" : link.Category.Trim());
        cmd.Parameters.AddWithValue("$order", link.SortOrder);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteWikiLinkAsync(string linkId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_wiki_links WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", linkId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GameWikiImage>> GetWikiImagesAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, label, file_path, sort_order, created_at
            FROM game_wiki_images
            WHERE game_id = $gid
            ORDER BY sort_order ASC, created_at ASC;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        var list = new List<GameWikiImage>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new GameWikiImage
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                Label = reader.GetString(2),
                FilePath = reader.GetString(3),
                SortOrder = reader.GetInt32(4),
                CreatedAtUtc = ParseIsoUtc(reader.GetString(5)) ?? DateTime.UtcNow
            });
        }
        return list;
    }

    public async Task<GameWikiImage?> GetWikiImageByIdAsync(string imageId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, game_id, label, file_path, sort_order, created_at
            FROM game_wiki_images
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", imageId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new GameWikiImage
        {
            Id = reader.GetString(0),
            GameId = reader.GetString(1),
            Label = reader.GetString(2),
            FilePath = reader.GetString(3),
            SortOrder = reader.GetInt32(4),
            CreatedAtUtc = ParseIsoUtc(reader.GetString(5)) ?? DateTime.UtcNow
        };
    }

    public async Task UpsertWikiImageAsync(GameWikiImage image, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(image.Id)) image.Id = Guid.NewGuid().ToString("N");
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_wiki_images (id, game_id, label, file_path, sort_order, created_at)
            VALUES ($id, $gid, $label, $path, $order, $created)
            ON CONFLICT(id) DO UPDATE SET
                label = excluded.label,
                file_path = excluded.file_path,
                sort_order = excluded.sort_order;
            """;
        cmd.Parameters.AddWithValue("$id", image.Id);
        cmd.Parameters.AddWithValue("$gid", image.GameId);
        cmd.Parameters.AddWithValue("$label", string.IsNullOrWhiteSpace(image.Label) ? "Reference" : image.Label.Trim());
        cmd.Parameters.AddWithValue("$path", image.FilePath);
        cmd.Parameters.AddWithValue("$order", image.SortOrder);
        cmd.Parameters.AddWithValue("$created", image.CreatedAtUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteWikiImageAsync(string imageId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_wiki_images WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", imageId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdatePlaySessionHealthAsync(
        string sessionId,
        long peakGameRamBytes,
        long avgGameRamBytes,
        int peakSystemRamPercent,
        bool hadMemoryPressure,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE play_sessions
            SET peak_game_ram_bytes = $peak,
                avg_game_ram_bytes = $avg,
                peak_system_ram_percent = $sysPeak,
                had_memory_pressure = $pressure
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$peak", Math.Max(0, peakGameRamBytes));
        cmd.Parameters.AddWithValue("$avg", Math.Max(0, avgGameRamBytes));
        cmd.Parameters.AddWithValue("$sysPeak", Math.Clamp(peakSystemRamPercent, 0, 100));
        cmd.Parameters.AddWithValue("$pressure", hadMemoryPressure ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", sessionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameRamFootprintStats> GetGameRamFootprintAsync(string gameId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   CAST(ROUND(AVG(avg_game_ram_bytes)) AS INTEGER),
                   MAX(peak_game_ram_bytes),
                   MAX(peak_system_ram_percent)
            FROM play_sessions
            WHERE game_id = $gid
              AND ended_at IS NOT NULL
              AND avg_game_ram_bytes IS NOT NULL
              AND avg_game_ram_bytes > 0;
            """;
        cmd.Parameters.AddWithValue("$gid", gameId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new GameRamFootprintStats(0, 0, 0, null);
        }

        int count = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
        long avg = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
        long peak = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
        int? sysPeak = reader.IsDBNull(3) ? null : reader.GetInt32(3);
        return new GameRamFootprintStats(count, avg, peak, sysPeak);
    }

    public async Task ShrinkMemoryAsync(CancellationToken cancellationToken = default)
    {
        if (!_initialized) return;
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA shrink_memory;", cancellationToken).ConfigureAwait(false);
        }
        catch { }

        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch { }
    }

    private static SaveSnapshot ReadSaveSnapshotRow(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        GameId = reader.GetString(1),
        SessionId = reader.IsDBNull(2) ? null : reader.GetString(2),
        ZipPath = reader.GetString(3),
        CreatedAtUtc = ParseIsoUtc(reader.GetString(4)) ?? DateTime.UtcNow,
        SizeBytes = reader.GetInt64(5),
        FileCount = reader.GetInt32(6),
        ContentHash = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
        IsPinned = !reader.IsDBNull(8) && reader.GetInt32(8) != 0,
        Label = reader.IsDBNull(9) ? null : reader.GetString(9),
        IsPreRestoreBackup = !reader.IsDBNull(10) && reader.GetInt32(10) != 0
    };

    private static GameScreenshotEntry ReadScreenshotRow(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        GameId = reader.GetString(1),
        FilePath = reader.GetString(2),
        CapturedAtUtc = ParseIsoUtc(reader.GetString(3)) ?? DateTime.UtcNow,
        SourceLabel = reader.IsDBNull(4) ? "Screenshot" : reader.GetString(4),
        IsFavorite = !reader.IsDBNull(5) && reader.GetInt32(5) != 0,
        Width = reader.GetInt32(6),
        Height = reader.GetInt32(7),
        AddedAtUtc = ParseIsoUtc(reader.GetString(8)) ?? DateTime.UtcNow
    };

    private static ActiveRitualState ReadActiveRitualStateRow(SqliteDataReader reader)
    {
        static List<T> ParseJsonList<T>(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<T>();
            try { return System.Text.Json.JsonSerializer.Deserialize<List<T>>(json) ?? new List<T>(); }
            catch { return new List<T>(); }
        }

        return new ActiveRitualState
        {
            GameId = reader.GetString(0),
            StartedAtUtc = ParseIsoUtc(reader.GetString(1)) ?? DateTime.UtcNow,
            PreviousPowerPlanGuid = reader.IsDBNull(2) ? null : reader.GetString(2),
            PreviousAudioDeviceId = reader.IsDBNull(3) ? null : reader.GetString(3),
            LaunchedCompanionPids = ParseJsonList<int>(reader.IsDBNull(4) ? null : reader.GetString(4)),
            ClosedProcessPaths = ParseJsonList<string>(reader.IsDBNull(5) ? null : reader.GetString(5)),
            QuietModeActive = !reader.IsDBNull(6) && reader.GetInt32(6) != 0
        };
    }

    private static GameMeta ReadGameMetaRow(SqliteDataReader reader)
    {
        static List<string> ParseList(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<string>();
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
            }
            catch
            {
                return new List<string>();
            }
        }

        return new GameMeta
        {
            GameId = reader.GetString(0),
            Genres = ParseList(reader.IsDBNull(1) ? null : reader.GetString(1)),
            Tags = ParseList(reader.IsDBNull(2) ? null : reader.GetString(2)),
            Modes = ParseList(reader.IsDBNull(3) ? null : reader.GetString(3)),
            TimeToBeatFastSeconds = reader.IsDBNull(4) ? null : reader.GetInt32(4),
            TimeToBeatNormalSeconds = reader.IsDBNull(5) ? null : reader.GetInt32(5),
            TimeToBeatFullSeconds = reader.IsDBNull(6) ? null : reader.GetInt32(6),
            EstSessionMinMinutes = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            EstSessionMaxMinutes = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            MetaSource = reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
            FetchedAtUtc = ParseIsoUtc(reader.IsDBNull(10) ? null : reader.GetString(10)) ?? DateTime.UtcNow
        };
    }

    private static async Task<List<GameNote>> ReadGameNotesAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var list = new List<GameNote>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new GameNote
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                SessionId = reader.IsDBNull(2) ? null : reader.GetString(2),
                NoteText = reader.GetString(3),
                ScreenshotPath = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedAtUtc = ParseIsoUtc(reader.GetString(5)) ?? DateTime.UtcNow,
                UpdatedAtUtc = ParseIsoUtc(reader.GetString(6)) ?? DateTime.UtcNow,
                SessionDurationSeconds = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                SaveSnapshotId = reader.FieldCount > 8 && !reader.IsDBNull(8) ? reader.GetString(8) : null
            });
        }
        return list;
    }

    private static async Task<List<PlaySession>> ReadPlaySessionsAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var list = new List<PlaySession>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new PlaySession
            {
                Id = reader.GetString(0),
                GameId = reader.GetString(1),
                StartedAtUtc = ParseIsoUtc(reader.GetString(2)) ?? DateTime.UtcNow,
                EndedAtUtc = reader.IsDBNull(3) ? null : ParseIsoUtc(reader.GetString(3)),
                LastHeartbeatAtUtc = reader.IsDBNull(4) ? null : ParseIsoUtc(reader.GetString(4)),
                DurationSeconds = reader.GetInt64(5),
                LaunchSource = reader.IsDBNull(6) ? "MainWindow" : reader.GetString(6),
                PeakGameRamBytes = reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetInt64(7) : null,
                AvgGameRamBytes = reader.FieldCount > 8 && !reader.IsDBNull(8) ? reader.GetInt64(8) : null,
                PeakSystemRamPercent = reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetInt32(9) : null,
                HadMemoryPressure = reader.FieldCount > 10 && !reader.IsDBNull(10) && reader.GetInt32(10) != 0
            });
        }

        return list;
    }

    private static string EncodeIconGlyph(string? glyph)
    {
        if (string.IsNullOrWhiteSpace(glyph)) return "E7FC";
        if (glyph.Length == 1) return ((int)glyph[0]).ToString("X4");
        return glyph.Trim();
    }

    private static string DecodeIconGlyph(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return "\uE7FC";
        if (stored.Length == 1) return stored;
        if (int.TryParse(stored.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int code) && code > 0)
        {
            return char.ConvertFromUtf32(code);
        }

        return "\uE7FC";
    }

    private static async Task UpsertSingleAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Game game,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(game.Id))
        {
            game.Id = Guid.NewGuid().ToString("N");
        }

        game.UpdatedUtc = DateTime.UtcNow;
        if (game.AddedUtc == default)
        {
            game.AddedUtc = game.UpdatedUtc;
        }

        if (string.IsNullOrWhiteSpace(game.DiscoverySource))
        {
            game.DiscoverySource = game.EffectiveSource;
        }

        var normalizedDir = PathNormalizer.NormalizeKey(game.InstallDirectory);
        var normalizedExe = PathNormalizer.NormalizeKey(game.ExecutablePath);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Games (
                Id, Title, Platform, PlatformGameId, DiscoverySource, InstallDirectory, NormalizedInstallDir,
                ExecutablePath, NormalizedExecutablePath, LaunchMethod, LaunchUri, LaunchArguments,
                WorkingDirectory, CoverImagePath, CoverKind, BackgroundImagePath, IconImagePath,
                IconPixelWidth, IconPixelHeight, GeneratedCoverSignature, ArtworkLastFailedUtc, ReleaseYear,
                IsFavorite, IsInstalled, NeedsAttention, AttentionReason, CandidateExecutablesJson,
                UserCustomizedTitle, UserCustomizedExecutable, UserCustomizedCover,
                LastPlayedUtc, TotalPlaytimeSeconds,
                imported_playtime_seconds, imported_source, imported_at, imported_last_played, imported_sync_anchor_utc, playtime_locked,
                ambient_color, suppress_resume_note_prompt,
                manual_typical_session_minutes, manual_typical_session_max_minutes, run_as_administrator, suppress_crash_doctor, hide_on_launch_override,
                completion_status, play_queue_order, is_archived, save_folder_path, installed_size_bytes, size_scanned_utc, theme_audio_path, manual_mood_tags_json, launch_ritual_json,
                AddedUtc, UpdatedUtc
            )
            VALUES (
                $id, $title, $platform, $platformGameId, $source, $installDir, $normInstallDir,
                $exePath, $normExePath, $launchMethod, $launchUri, $launchArgs,
                $workingDir, $cover, $coverKind, $bg, $icon,
                $iconW, $iconH, $genSig, $lastFail, $year,
                $fav, $installed, $needsAttention, $attentionReason, $candidatesJson,
                $userTitle, $userExe, $userCover,
                $lastPlayed, $playtime,
                $impPlaytime, $impSource, $impAt, $impLastPlayed, $impSyncAnchor, $playtimeLocked,
                $ambientColor, $suppressPrompt,
                $manualTypicalMin, $manualTypicalMax, $runAsAdmin, $suppressCrashDoc, $hideOverride,
                $compStatus, $queueOrder, $isArchived, $saveFolder, $sizeBytes, $sizeScanned, $themeAudio, $moodTags, $launchRitual,
                $added, $updated
            )
            ON CONFLICT(Id) DO UPDATE SET
                Title = excluded.Title,
                Platform = excluded.Platform,
                PlatformGameId = excluded.PlatformGameId,
                DiscoverySource = excluded.DiscoverySource,
                InstallDirectory = excluded.InstallDirectory,
                NormalizedInstallDir = excluded.NormalizedInstallDir,
                ExecutablePath = excluded.ExecutablePath,
                NormalizedExecutablePath = excluded.NormalizedExecutablePath,
                LaunchMethod = excluded.LaunchMethod,
                LaunchUri = excluded.LaunchUri,
                LaunchArguments = excluded.LaunchArguments,
                WorkingDirectory = excluded.WorkingDirectory,
                CoverImagePath = excluded.CoverImagePath,
                CoverKind = excluded.CoverKind,
                BackgroundImagePath = excluded.BackgroundImagePath,
                IconImagePath = excluded.IconImagePath,
                IconPixelWidth = excluded.IconPixelWidth,
                IconPixelHeight = excluded.IconPixelHeight,
                GeneratedCoverSignature = excluded.GeneratedCoverSignature,
                ArtworkLastFailedUtc = excluded.ArtworkLastFailedUtc,
                ReleaseYear = excluded.ReleaseYear,
                IsFavorite = excluded.IsFavorite,
                IsInstalled = excluded.IsInstalled,
                NeedsAttention = excluded.NeedsAttention,
                AttentionReason = excluded.AttentionReason,
                CandidateExecutablesJson = excluded.CandidateExecutablesJson,
                UserCustomizedTitle = excluded.UserCustomizedTitle,
                UserCustomizedExecutable = excluded.UserCustomizedExecutable,
                UserCustomizedCover = excluded.UserCustomizedCover,
                LastPlayedUtc = excluded.LastPlayedUtc,
                TotalPlaytimeSeconds = excluded.TotalPlaytimeSeconds,
                imported_playtime_seconds = excluded.imported_playtime_seconds,
                imported_source = excluded.imported_source,
                imported_at = excluded.imported_at,
                imported_last_played = excluded.imported_last_played,
                imported_sync_anchor_utc = excluded.imported_sync_anchor_utc,
                playtime_locked = excluded.playtime_locked,
                ambient_color = excluded.ambient_color,
                suppress_resume_note_prompt = excluded.suppress_resume_note_prompt,
                manual_typical_session_minutes = excluded.manual_typical_session_minutes,
                manual_typical_session_max_minutes = excluded.manual_typical_session_max_minutes,
                run_as_administrator = excluded.run_as_administrator,
                suppress_crash_doctor = excluded.suppress_crash_doctor,
                hide_on_launch_override = excluded.hide_on_launch_override,
                completion_status = excluded.completion_status,
                play_queue_order = excluded.play_queue_order,
                is_archived = excluded.is_archived,
                save_folder_path = excluded.save_folder_path,
                installed_size_bytes = excluded.installed_size_bytes,
                size_scanned_utc = excluded.size_scanned_utc,
                theme_audio_path = excluded.theme_audio_path,
                manual_mood_tags_json = excluded.manual_mood_tags_json,
                launch_ritual_json = excluded.launch_ritual_json,
                UpdatedUtc = excluded.UpdatedUtc;
            """;

        command.Parameters.AddWithValue("$id", game.Id);
        command.Parameters.AddWithValue("$title", game.Title.Trim());
        command.Parameters.AddWithValue("$platform", (int)game.Platform);
        command.Parameters.AddWithValue("$platformGameId", (object?)game.PlatformGameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", game.DiscoverySource ?? string.Empty);
        command.Parameters.AddWithValue("$installDir", game.InstallDirectory ?? string.Empty);
        command.Parameters.AddWithValue("$normInstallDir", normalizedDir);
        command.Parameters.AddWithValue("$exePath", game.ExecutablePath ?? string.Empty);
        command.Parameters.AddWithValue("$normExePath", normalizedExe);
        command.Parameters.AddWithValue("$launchMethod", (int)game.LaunchMethod);
        command.Parameters.AddWithValue("$launchUri", (object?)game.LaunchUri ?? DBNull.Value);
        command.Parameters.AddWithValue("$launchArgs", (object?)game.LaunchArguments ?? DBNull.Value);
        command.Parameters.AddWithValue("$workingDir", (object?)game.WorkingDirectory ?? DBNull.Value);
        command.Parameters.AddWithValue("$cover", (object?)game.CoverImagePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$coverKind", (int)game.CoverKind);
        command.Parameters.AddWithValue("$bg", (object?)game.BackgroundImagePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$icon", (object?)game.IconImagePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$iconW", Math.Max(0, game.IconPixelWidth));
        command.Parameters.AddWithValue("$iconH", Math.Max(0, game.IconPixelHeight));
        command.Parameters.AddWithValue("$genSig", (object?)game.GeneratedCoverSignature ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastFail", game.ArtworkLastFailedUtc.HasValue ? game.ArtworkLastFailedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$year", (object?)game.ReleaseYear ?? DBNull.Value);
        command.Parameters.AddWithValue("$fav", game.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$installed", game.IsInstalled ? 1 : 0);
        command.Parameters.AddWithValue("$needsAttention", game.NeedsAttention ? 1 : 0);
        command.Parameters.AddWithValue("$attentionReason", (object?)game.AttentionReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$candidatesJson", (object?)game.CandidateExecutablesJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$userTitle", game.UserCustomizedTitle ? 1 : 0);
        command.Parameters.AddWithValue("$userExe", game.UserCustomizedExecutable ? 1 : 0);
        command.Parameters.AddWithValue("$userCover", game.UserCustomizedCover ? 1 : 0);
        command.Parameters.AddWithValue("$lastPlayed", game.LastPlayedUtc.HasValue ? game.LastPlayedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$playtime", game.TotalPlaytimeSeconds);
        command.Parameters.AddWithValue("$impPlaytime", Math.Max(0, game.ImportedPlaytimeSeconds));
        command.Parameters.AddWithValue("$impSource", (object?)game.ImportedSource ?? DBNull.Value);
        command.Parameters.AddWithValue("$impAt", game.ImportedAtUtc.HasValue ? game.ImportedAtUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$impLastPlayed", game.ImportedLastPlayedUtc.HasValue ? game.ImportedLastPlayedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$impSyncAnchor", game.ImportedSyncAnchorUtc.HasValue ? game.ImportedSyncAnchorUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$playtimeLocked", game.PlaytimeLocked ? 1 : 0);
        command.Parameters.AddWithValue("$ambientColor", (object?)game.AmbientColorHex ?? DBNull.Value);
        command.Parameters.AddWithValue("$suppressPrompt", game.SuppressResumeNotePrompt ? 1 : 0);
        command.Parameters.AddWithValue("$manualTypicalMin", (object?)game.ManualTypicalSessionMinutes ?? DBNull.Value);
        command.Parameters.AddWithValue("$manualTypicalMax", (object?)game.ManualTypicalSessionMaxMinutes ?? DBNull.Value);
        command.Parameters.AddWithValue("$runAsAdmin", game.RunAsAdministrator ? 1 : 0);
        command.Parameters.AddWithValue("$suppressCrashDoc", game.SuppressCrashDoctor ? 1 : 0);
        command.Parameters.AddWithValue("$hideOverride", (int)game.HideOnLaunchOverride);
        command.Parameters.AddWithValue("$compStatus", (int)game.CompletionStatus);
        command.Parameters.AddWithValue("$queueOrder", (object?)game.PlayQueueOrder ?? DBNull.Value);
        command.Parameters.AddWithValue("$isArchived", game.IsArchived ? 1 : 0);
        command.Parameters.AddWithValue("$saveFolder", (object?)game.SaveFolderPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$sizeBytes", (object?)game.InstalledSizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$sizeScanned", game.SizeScannedUtc.HasValue ? game.SizeScannedUtc.Value.ToUniversalTime().ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$themeAudio", (object?)game.ThemeAudioPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$moodTags", (object?)game.ManualMoodTagsJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$launchRitual", (object?)game.LaunchRitualJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$added", game.AddedUtc.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$updated", game.UpdatedUtc.ToUniversalTime().ToString("O"));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<Game>> ReadGamesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var results = new List<Game>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var ordId = reader.GetOrdinal("Id");
        var ordTitle = reader.GetOrdinal("Title");
        var ordPlatform = reader.GetOrdinal("Platform");
        var ordPlatformGameId = reader.GetOrdinal("PlatformGameId");
        var ordSource = reader.GetOrdinal("DiscoverySource");
        var ordInstallDir = reader.GetOrdinal("InstallDirectory");
        var ordExePath = reader.GetOrdinal("ExecutablePath");
        var ordLaunchMethod = reader.GetOrdinal("LaunchMethod");
        var ordLaunchUri = reader.GetOrdinal("LaunchUri");
        var ordLaunchArgs = reader.GetOrdinal("LaunchArguments");
        var ordWorkingDir = reader.GetOrdinal("WorkingDirectory");
        var ordCover = reader.GetOrdinal("CoverImagePath");
        var ordCoverKind = reader.GetOrdinal("CoverKind");
        var ordBg = reader.GetOrdinal("BackgroundImagePath");
        var ordIcon = reader.GetOrdinal("IconImagePath");
        var ordIconW = reader.GetOrdinal("IconPixelWidth");
        var ordIconH = reader.GetOrdinal("IconPixelHeight");
        var ordGenSig = reader.GetOrdinal("GeneratedCoverSignature");
        var ordLastFail = reader.GetOrdinal("ArtworkLastFailedUtc");
        var ordYear = reader.GetOrdinal("ReleaseYear");
        var ordFav = reader.GetOrdinal("IsFavorite");
        var ordInstalled = reader.GetOrdinal("IsInstalled");
        var ordNeedsAttention = reader.GetOrdinal("NeedsAttention");
        var ordAttentionReason = reader.GetOrdinal("AttentionReason");
        var ordCandidatesJson = reader.GetOrdinal("CandidateExecutablesJson");
        var ordUserTitle = reader.GetOrdinal("UserCustomizedTitle");
        var ordUserExe = reader.GetOrdinal("UserCustomizedExecutable");
        var ordUserCover = reader.GetOrdinal("UserCustomizedCover");
        var ordLastPlayed = reader.GetOrdinal("LastPlayedUtc");
        var ordPlaytime = reader.GetOrdinal("TotalPlaytimeSeconds");
        var ordImpPlaytime = reader.GetOrdinal("imported_playtime_seconds");
        var ordImpSource = reader.GetOrdinal("imported_source");
        var ordImpAt = reader.GetOrdinal("imported_at");
        var ordImpLastPlayed = reader.GetOrdinal("imported_last_played");
        var ordImpSyncAnchor = reader.GetOrdinal("imported_sync_anchor_utc");
        var ordPlaytimeLocked = reader.GetOrdinal("playtime_locked");
        var ordAmbientColor = reader.GetOrdinal("ambient_color");
        var ordSuppressPrompt = reader.GetOrdinal("suppress_resume_note_prompt");
        var ordManualTypical = reader.GetOrdinal("manual_typical_session_minutes");
        var ordManualTypicalMax = reader.GetOrdinal("manual_typical_session_max_minutes");
        var ordRunAsAdmin = reader.GetOrdinal("run_as_administrator");
        var ordSuppressCrash = reader.GetOrdinal("suppress_crash_doctor");
        var ordHideOverride = reader.GetOrdinal("hide_on_launch_override");
        var ordCompStatus = reader.GetOrdinal("completion_status");
        var ordQueueOrder = reader.GetOrdinal("play_queue_order");
        var ordIsArchived = reader.GetOrdinal("is_archived");
        var ordSaveFolder = reader.GetOrdinal("save_folder_path");
        var ordSizeBytes = reader.GetOrdinal("installed_size_bytes");
        var ordSizeScanned = reader.GetOrdinal("size_scanned_utc");
        var ordThemeAudio = reader.GetOrdinal("theme_audio_path");
        var ordMoodTags = reader.GetOrdinal("manual_mood_tags_json");
        var ordLaunchRitual = reader.GetOrdinal("launch_ritual_json");
        var ordAdded = reader.GetOrdinal("AddedUtc");
        var ordUpdated = reader.GetOrdinal("UpdatedUtc");

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new Game
            {
                Id = reader.GetString(ordId),
                Title = reader.GetString(ordTitle),
                Platform = (GamePlatform)reader.GetInt32(ordPlatform),
                PlatformGameId = reader.IsDBNull(ordPlatformGameId) ? null : reader.GetString(ordPlatformGameId),
                DiscoverySource = reader.IsDBNull(ordSource) ? string.Empty : reader.GetString(ordSource),
                InstallDirectory = reader.GetString(ordInstallDir),
                ExecutablePath = reader.GetString(ordExePath),
                LaunchMethod = (LaunchMethod)reader.GetInt32(ordLaunchMethod),
                LaunchUri = reader.IsDBNull(ordLaunchUri) ? null : reader.GetString(ordLaunchUri),
                LaunchArguments = reader.IsDBNull(ordLaunchArgs) ? null : reader.GetString(ordLaunchArgs),
                WorkingDirectory = reader.IsDBNull(ordWorkingDir) ? null : reader.GetString(ordWorkingDir),
                CoverImagePath = reader.IsDBNull(ordCover) ? null : reader.GetString(ordCover),
                CoverKind = (CoverKind)reader.GetInt32(ordCoverKind),
                BackgroundImagePath = reader.IsDBNull(ordBg) ? null : reader.GetString(ordBg),
                IconImagePath = reader.IsDBNull(ordIcon) ? null : reader.GetString(ordIcon),
                IconPixelWidth = reader.GetInt32(ordIconW),
                IconPixelHeight = reader.GetInt32(ordIconH),
                GeneratedCoverSignature = reader.IsDBNull(ordGenSig) ? null : reader.GetString(ordGenSig),
                ArtworkLastFailedUtc = reader.IsDBNull(ordLastFail) ? null : ParseIsoUtc(reader.GetString(ordLastFail)),
                ReleaseYear = reader.IsDBNull(ordYear) ? null : reader.GetInt32(ordYear),
                IsFavorite = reader.GetInt32(ordFav) != 0,
                IsInstalled = reader.GetInt32(ordInstalled) != 0,
                NeedsAttention = reader.GetInt32(ordNeedsAttention) != 0,
                AttentionReason = reader.IsDBNull(ordAttentionReason) ? null : reader.GetString(ordAttentionReason),
                CandidateExecutablesJson = reader.IsDBNull(ordCandidatesJson) ? null : reader.GetString(ordCandidatesJson),
                UserCustomizedTitle = reader.GetInt32(ordUserTitle) != 0,
                UserCustomizedExecutable = reader.GetInt32(ordUserExe) != 0,
                UserCustomizedCover = reader.GetInt32(ordUserCover) != 0,
                LastPlayedUtc = reader.IsDBNull(ordLastPlayed) ? null : ParseIsoUtc(reader.GetString(ordLastPlayed)),
                TotalPlaytimeSeconds = reader.GetInt64(ordPlaytime),
                ImportedPlaytimeSeconds = reader.IsDBNull(ordImpPlaytime) ? 0 : reader.GetInt64(ordImpPlaytime),
                ImportedSource = reader.IsDBNull(ordImpSource) ? null : reader.GetString(ordImpSource),
                ImportedAtUtc = reader.IsDBNull(ordImpAt) ? null : ParseIsoUtc(reader.GetString(ordImpAt)),
                ImportedLastPlayedUtc = reader.IsDBNull(ordImpLastPlayed) ? null : ParseIsoUtc(reader.GetString(ordImpLastPlayed)),
                ImportedSyncAnchorUtc = reader.IsDBNull(ordImpSyncAnchor) ? null : ParseIsoUtc(reader.GetString(ordImpSyncAnchor)),
                PlaytimeLocked = !reader.IsDBNull(ordPlaytimeLocked) && reader.GetInt32(ordPlaytimeLocked) != 0,
                AmbientColorHex = reader.IsDBNull(ordAmbientColor) ? null : reader.GetString(ordAmbientColor),
                SuppressResumeNotePrompt = !reader.IsDBNull(ordSuppressPrompt) && reader.GetInt32(ordSuppressPrompt) != 0,
                ManualTypicalSessionMinutes = reader.IsDBNull(ordManualTypical) ? null : reader.GetInt32(ordManualTypical),
                ManualTypicalSessionMaxMinutes = reader.IsDBNull(ordManualTypicalMax) ? null : reader.GetInt32(ordManualTypicalMax),
                RunAsAdministrator = !reader.IsDBNull(ordRunAsAdmin) && reader.GetInt32(ordRunAsAdmin) != 0,
                SuppressCrashDoctor = !reader.IsDBNull(ordSuppressCrash) && reader.GetInt32(ordSuppressCrash) != 0,
                HideOnLaunchOverride = reader.IsDBNull(ordHideOverride) ? HideOnLaunchOverride.Default : (HideOnLaunchOverride)reader.GetInt32(ordHideOverride),
                CompletionStatus = reader.IsDBNull(ordCompStatus) ? CompletionStatus.Unset : (CompletionStatus)reader.GetInt32(ordCompStatus),
                PlayQueueOrder = reader.IsDBNull(ordQueueOrder) ? null : reader.GetInt32(ordQueueOrder),
                IsArchived = !reader.IsDBNull(ordIsArchived) && reader.GetInt32(ordIsArchived) != 0,
                SaveFolderPath = reader.IsDBNull(ordSaveFolder) ? null : reader.GetString(ordSaveFolder),
                InstalledSizeBytes = reader.IsDBNull(ordSizeBytes) ? null : reader.GetInt64(ordSizeBytes),
                SizeScannedUtc = reader.IsDBNull(ordSizeScanned) ? null : ParseIsoUtc(reader.GetString(ordSizeScanned)),
                ThemeAudioPath = reader.IsDBNull(ordThemeAudio) ? null : reader.GetString(ordThemeAudio),
                ManualMoodTagsJson = reader.IsDBNull(ordMoodTags) ? null : reader.GetString(ordMoodTags),
                LaunchRitualJson = reader.IsDBNull(ordLaunchRitual) ? null : reader.GetString(ordLaunchRitual),
                AddedUtc = ParseIsoUtc(reader.GetString(ordAdded)) ?? DateTime.UtcNow,
                UpdatedUtc = ParseIsoUtc(reader.GetString(ordUpdated)) ?? DateTime.UtcNow
            });
        }

        return results;
    }

    private static DateTime? ParseIsoUtc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
