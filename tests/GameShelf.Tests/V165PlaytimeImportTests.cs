using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.App.Views;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using GameShelf.Core.Services.PlaytimeImport;
using GameShelf.Core.Utilities;
using LiteDB;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V165PlaytimeImportTests
{
    private static string CreateTempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v165_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    // ==================== 1. DB MIGRATION v7 -> v8 WITH PRE-MIGRATION BACKUP ====================

    [Fact]
    public async Task SqliteMigrationV7ToV8_BacksUpDatabase_PreservesV164Data_AndAddsImportedPlaytimeColumns()
    {
        var tempDir = CreateTempDir("MigV7V8");
        try
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            // Seed a genuine v1.6.4 (SchemaVersion = 7) database
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (7, '2026-11-29T12:00:00Z');
                    CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NULL, UpdatedUtc TEXT NOT NULL);
                    CREATE TABLE Games (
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
                        ambient_color TEXT NULL,
                        suppress_resume_note_prompt INTEGER NOT NULL DEFAULT 0,
                        manual_typical_session_minutes INTEGER NULL,
                        manual_typical_session_max_minutes INTEGER NULL,
                        run_as_administrator INTEGER NOT NULL DEFAULT 0,
                        suppress_crash_doctor INTEGER NOT NULL DEFAULT 0,
                        AddedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    CREATE TABLE game_meta (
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
                        fetched_at TEXT NOT NULL
                    );
                    INSERT INTO Games (Id, Title, Platform, PlatformGameId, DiscoverySource, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, IsFavorite, IsInstalled, TotalPlaytimeSeconds, manual_typical_session_minutes, manual_typical_session_max_minutes, AddedUtc, UpdatedUtc)
                    VALUES ('g1', 'Hades II', 1, '1145350', 'Steam', 'D:\Games\Hades2', 'D:\GAMES\HADES2', 'D:\Games\Hades2\Hades2.exe', 'D:\GAMES\HADES2\HADES2.EXE', 1, 1, 7200, 25, 40, '2026-10-01T00:00:00Z', '2026-10-01T00:00:00Z');
                    INSERT INTO game_meta (game_id, genres, tags, modes, est_session_min, est_session_max, meta_source, fetched_at)
                    VALUES ('g1', '["Roguelike"]', '["Action"]', '["Single-player"]', 20, 40, 'Steam', '2026-11-29T12:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // Pre-migration backup created before upgrading v7 -> v8
            var backups = Directory.GetFiles(paths.DataDirectory, "gameshelf.db.v7_*.bak");
            Assert.NotEmpty(backups);

            await using (var vConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await vConn.OpenAsync();
                await using var vCmd = vConn.CreateCommand();
                vCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                Assert.True(Convert.ToInt32(await vCmd.ExecuteScalarAsync()) >= 8);
            }

            // Existing v1.6.4 game & metadata preserved intact
            var loaded = await repo.GetByIdAsync("g1");
            Assert.NotNull(loaded);
            Assert.Equal("Hades II", loaded!.Title);
            Assert.Equal(7200, loaded.TotalPlaytimeSeconds);
            Assert.Equal(25, loaded.ManualTypicalSessionMinutes);
            Assert.Equal(40, loaded.ManualTypicalSessionMaxMinutes);
            Assert.Equal(0, loaded.ImportedPlaytimeSeconds);
            Assert.False(loaded.PlaytimeLocked);

            var meta = await repo.GetGameMetaAsync("g1");
            Assert.NotNull(meta);
            Assert.Contains("Roguelike", meta!.Genres);

            // New columns round-trip cleanly
            var nowUtc = DateTime.UtcNow;
            await repo.ApplyImportedPlaytimeAsync("g1", 36000, 43200, "Steam", nowUtc, nowUtc.AddDays(-2), nowUtc);
            var after = await repo.GetByIdAsync("g1");
            Assert.NotNull(after);
            Assert.Equal(36000, after!.ImportedPlaytimeSeconds);
            Assert.Equal(43200, after.TotalPlaytimeSeconds);
            Assert.Equal("Steam", after.ImportedSource);
            Assert.NotNull(after.ImportedAtUtc);
            Assert.NotNull(after.ImportedLastPlayedUtc);
            Assert.NotNull(after.ImportedSyncAnchorUtc);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    // ==================== 2. STEAM IMPORTER (5 GAMES, OPEN/LOCKED, MULTI-ACCOUNT, MISSING VDF, 0 MIN, WEB API) ====================

    [Fact]
    public async Task SteamImporter_Imports5Games_HandlesMultiAccount_LockedFile_MissingVdf_ZeroMinutes_AndWebApiFallback()
    {
        var tempDir = CreateTempDir("Steam");
        try
        {
            var steamRoot = Path.Combine(tempDir, "Steam");
            Directory.CreateDirectory(Path.Combine(steamRoot, "config"));
            Directory.CreateDirectory(Path.Combine(steamRoot, "userdata", "1001", "config"));
            Directory.CreateDirectory(Path.Combine(steamRoot, "userdata", "2002", "config"));
            Directory.CreateDirectory(Path.Combine(steamRoot, "userdata", "3003", "config")); // Missing localconfig.vdf

            // loginusers.vdf: Account 1001 (Older) and Account 2002 (MostRecent=1)
            long id1 = 76561197960265728L + 1001L;
            long id2 = 76561197960265728L + 2002L;
            File.WriteAllText(Path.Combine(steamRoot, "config", "loginusers.vdf"), $$"""
                "users"
                {
                    "{{id1}}"
                    {
                        "AccountName" "alt_player"
                        "PersonaName" "AltAccount"
                        "MostRecent" "0"
                    }
                    "{{id2}}"
                    {
                        "AccountName" "main_player"
                        "PersonaName" "MainPlayer"
                        "MostRecent" "1"
                    }
                }
                """);

            // Account 2002 (MostRecent=1) has 5 played games + 1 zero-minute game (with lowercase "valve\steam\apps" casing variant)
            var lc2002Path = Path.Combine(steamRoot, "userdata", "2002", "config", "localconfig.vdf");
            File.WriteAllText(lc2002Path, """
                "UserLocalConfigStore"
                {
                    "Software"
                    {
                        "valve"
                        {
                            "steam"
                            {
                                "apps"
                                {
                                    "1086940" { "LastPlayed" "1732800000" "Playtime" "4420" }
                                    "1145350" { "LastPlayed" "1732700000" "Playtime" "1335" }
                                    "2379780" { "LastPlayed" "1732600000" "Playtime" "1080" }
                                    "264710"  { "LastPlayed" "1732500000" "Playtime" "550" }
                                    "504230"  { "LastPlayed" "1732400000" "Playtime" "405" }
                                    "620"     { "LastPlayed" "0"          "Playtime" "0" }
                                }
                            }
                        }
                    }
                }
                """);

            // Account 1001 has different playtime
            File.WriteAllText(Path.Combine(steamRoot, "userdata", "1001", "config", "localconfig.vdf"), """
                "UserLocalConfigStore"
                {
                    "Software"
                    {
                        "Valve"
                        {
                            "Steam"
                            {
                                "apps"
                                {
                                    "1086940" { "LastPlayed" "1731000000" "Playtime" "120" }
                                }
                            }
                        }
                    }
                }
                """);

            var games = new List<Game>
            {
                new() { Id = "g1", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940" },
                new() { Id = "g2", Title = "Hades II", Platform = GamePlatform.Steam, PlatformGameId = "1145350" },
                new() { Id = "g3", Title = "Balatro", Platform = GamePlatform.Steam, PlatformGameId = "2379780" },
                new() { Id = "g4", Title = "Subnautica", Platform = GamePlatform.Steam, PlatformGameId = "264710" },
                new() { Id = "g5", Title = "Celeste", Platform = GamePlatform.Steam, PlatformGameId = "504230" },
                new() { Id = "g6", Title = "Portal 2", Platform = GamePlatform.Steam, PlatformGameId = "620" } // 0 minutes!
            };

            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var logger = new DiscoveryLogger(paths);
            var importer = new SteamPlaytimeImporter([steamRoot], logger: logger);
            var settings = new AppSettings { ImportSteamEnabled = true };

            // A. Steam closed -> exact 5 games matched, 0-minute game skipped cleanly, MostRecent=1 picked by default
            var probeClosed = await importer.ProbeAsync(games, settings);
            Assert.True(probeClosed.IsFound);
            Assert.Equal("2002", probeClosed.SelectedSteamAccountId);
            Assert.Equal(3, probeClosed.SteamAccounts.Count);
            Assert.Equal(5, probeClosed.Matches.Count);
            Assert.Equal(4420 * 60L, probeClosed.Matches.Single(m => m.GameId == "g1").SourcePlaytimeSeconds);
            Assert.Equal(1335 * 60L, probeClosed.Matches.Single(m => m.GameId == "g2").SourcePlaytimeSeconds);
            Assert.Equal(1080 * 60L, probeClosed.Matches.Single(m => m.GameId == "g3").SourcePlaytimeSeconds);
            Assert.Equal(550 * 60L, probeClosed.Matches.Single(m => m.GameId == "g4").SourcePlaytimeSeconds);
            Assert.Equal(405 * 60L, probeClosed.Matches.Single(m => m.GameId == "g5").SourcePlaytimeSeconds);
            Assert.DoesNotContain(probeClosed.Matches, m => m.GameId == "g6"); // 0-minute game cleanly ignored

            // B. Steam open (shared ReadWrite handle) -> temp copy still succeeds!
            using (var sharedHandle = new FileStream(lc2002Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                var probeOpenShared = await importer.ProbeAsync(games, settings);
                Assert.True(probeOpenShared.IsFound);
                Assert.Equal(5, probeOpenShared.Matches.Count);
            }

            // C. Steam holding exclusive lock (FileShare.None) -> friendly "Close Steam and try again" + CanRetryLater=true
            using (var exclusiveLock = new FileStream(lc2002Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var probeLocked = await importer.ProbeAsync(games, settings);
                Assert.True(probeLocked.IsFound);
                Assert.True(probeLocked.CanRetryLater);
                Assert.Contains("Close Steam and try again", probeLocked.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // D. Switch to second Steam account (1001)
            settings.ImportSteamAccountId = "1001";
            var probeAlt = await importer.ProbeAsync(games, settings);
            Assert.Equal("1001", probeAlt.SelectedSteamAccountId);
            Assert.Single(probeAlt.Matches);
            Assert.Equal(120 * 60L, probeAlt.Matches[0].SourcePlaytimeSeconds);

            // E. Account with missing localconfig.vdf -> graceful non-crashing status
            settings.ImportSteamAccountId = "3003";
            var probeMissing = await importer.ProbeAsync(games, settings);
            Assert.Empty(probeMissing.Matches);
            Assert.Contains("localconfig.vdf", probeMissing.DetailMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // F. Optional Steam Web API fallback (and verify API key is NEVER written to logs!)
            const string fakeSecretApiKey = "SUPER_SECRET_STEAM_WEB_KEY_XYZ987";
            string? capturedUrl = null;
            using var mockHttp = new HttpClient(new StubHttpHandler(req =>
            {
                capturedUrl = req.RequestUri?.ToString();
                var payload = """
                    {
                      "response": {
                        "game_count": 2,
                        "games": [
                          { "appid": 1086940, "playtime_forever": 5000, "rtime_last_played": 1732900000 },
                          { "appid": 620, "playtime_forever": 95, "rtime_last_played": 1732850000 }
                        ]
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }));

            var webImporter = new SteamPlaytimeImporter([steamRoot], mockHttp, logger);
            settings.SteamWebApiKey = fakeSecretApiKey;
            settings.SteamWebApiSteamId = id2.ToString();
            var probeWeb = await webImporter.ProbeAsync(games, settings);
            Assert.Contains("include_played_free_games=1", capturedUrl ?? string.Empty);
            Assert.Equal(2, probeWeb.Matches.Count);
            Assert.Equal(5000 * 60L, probeWeb.Matches.Single(m => m.GameId == "g1").SourcePlaytimeSeconds);
            Assert.Equal(95 * 60L, probeWeb.Matches.Single(m => m.GameId == "g6").SourcePlaytimeSeconds);

            if (File.Exists(logger.LogFilePath))
            {
                var logContent = File.ReadAllText(logger.LogFilePath);
                Assert.DoesNotContain(fakeSecretApiKey, logContent, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    // ==================== 3. GOG GALAXY IMPORTER (PRESENT + NOT FOUND) ====================

    [Fact]
    public async Task GogGalaxyImporter_ReadsTempCopyReadOnly_MapsGogAndOtherPlatforms_AndHandlesNotFound()
    {
        var tempDir = CreateTempDir("GogGalaxy");
        try
        {
            // A. Missing DB -> friendly "Not found"
            var missingImporter = new GogGalaxyPlaytimeImporter(Path.Combine(tempDir, "missing.db"));
            var notFound = await missingImporter.ProbeAsync([]);
            Assert.False(notFound.IsFound);
            Assert.Equal("Not found", notFound.StatusText);

            // B. Realistic galaxy-2.0.db with GOG game + Epic game tracked by Galaxy + ambiguous duplicate
            var dbPath = Path.Combine(tempDir, "galaxy-2.0.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE GameTimes (userId INTEGER, releaseKey TEXT, minutesInGame INTEGER, lastPlayedDate TEXT);
                    CREATE TABLE GamePieceTypes (id INTEGER PRIMARY KEY, type TEXT);
                    CREATE TABLE GamePieces (releaseKey TEXT, gamePieceTypeId INTEGER, value TEXT);
                    CREATE TABLE PlayTasks (id INTEGER PRIMARY KEY, gameReleaseKey TEXT);
                    CREATE TABLE PlayTaskLaunchParameters (playTaskId INTEGER, executablePath TEXT);

                    INSERT INTO GamePieceTypes VALUES (1, 'title');
                    INSERT INTO GameTimes VALUES (1, 'gog_1207658924', 300, '2026-11-20T18:00:00Z');
                    INSERT INTO GameTimes VALUES (1, 'generic_alan', 195, '2026-11-22T20:00:00Z');
                    INSERT INTO GamePieces VALUES ('generic_alan', 1, '{"title":"Control"}');
                    INSERT INTO PlayTasks VALUES (10, 'generic_alan');
                    INSERT INTO PlayTaskLaunchParameters VALUES (10, 'D:\Games\Control\Control.exe');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();
            var originalLastWrite = File.GetLastWriteTimeUtc(dbPath);

            var games = new List<Game>
            {
                new() { Id = "gog1", Title = "Tunic", Platform = GamePlatform.Gog, PlatformGameId = "1207658924", InstallDirectory = @"D:\GOG\Tunic", ExecutablePath = @"D:\GOG\Tunic\Tunic.exe" },
                new() { Id = "ep1", Title = "Control", Platform = GamePlatform.Custom, InstallDirectory = @"D:\Games\Control", ExecutablePath = @"D:\Games\Control\Control.exe" }
            };

            var importer = new GogGalaxyPlaytimeImporter(dbPath);
            var probe = await importer.ProbeAsync(games);
            Assert.True(probe.IsFound);
            Assert.Equal("Found", probe.StatusText);
            Assert.Equal(2, probe.Matches.Count);
            Assert.Equal(300 * 60L, probe.Matches.Single(m => m.GameId == "gog1").SourcePlaytimeSeconds);
            Assert.Equal(195 * 60L, probe.Matches.Single(m => m.GameId == "ep1").SourcePlaytimeSeconds);
            Assert.Equal("GOG Galaxy", probe.Matches[0].SourceLabel);

            // Original DB file was NEVER modified
            Assert.Equal(originalLastWrite, File.GetLastWriteTimeUtc(dbPath));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    // ==================== 4. PLAYNITE IMPORTER (LITEDB TEMP COPY + CORRUPT FALLBACK + NOT FOUND) ====================

    [Fact]
    public async Task PlayniteImporter_ReadsLiteDbTempCopy_HandlesCorruptUnreadable_AndNotFound()
    {
        var tempDir = CreateTempDir("Playnite");
        try
        {
            var settings = new AppSettings { ImportPlayniteEnabled = true };

            // A. Missing Playnite -> friendly "Not found"
            var missingImporter = new PlaynitePlaytimeImporter(Path.Combine(tempDir, "missing_games.db"));
            var notFound = await missingImporter.ProbeAsync([], settings);
            Assert.False(notFound.IsFound);
            Assert.Equal("Not found", notFound.StatusText);

            // B. Valid LiteDB games.db (portable folder via PlayniteDataPath)
            var portableDir = Path.Combine(tempDir, "PlaynitePortable");
            var libDir = Path.Combine(portableDir, "library");
            Directory.CreateDirectory(libDir);
            var gamesDbPath = Path.Combine(libDir, "games.db");

            using (var db = new LiteDatabase(gamesDbPath))
            {
                var col = db.GetCollection("games");
                col.Insert(new BsonDocument
                {
                    ["_id"] = Guid.NewGuid().ToString(),
                    ["Name"] = "Hollow Knight",
                    ["Playtime"] = 48600L, // 13h 30m in seconds
                    ["LastActivity"] = new DateTime(2026, 11, 15, 20, 0, 0, DateTimeKind.Utc),
                    ["InstallDirectory"] = @"D:\Games\HollowKnight",
                    ["GameActions"] = new BsonArray
                    {
                        new BsonDocument { ["Path"] = @"{InstallDir}\hollow_knight.exe" }
                    }
                });
                col.Insert(new BsonDocument
                {
                    ["_id"] = Guid.NewGuid().ToString(),
                    ["Name"] = "Dead Cells",
                    ["Playtime"] = 18000L, // 5h
                    ["LastActivity"] = new DateTime(2026, 11, 10, 18, 0, 0, DateTimeKind.Utc),
                    ["InstallDirectory"] = @"D:\Games\DeadCells"
                });
            }

            var origWriteUtc = File.GetLastWriteTimeUtc(gamesDbPath);
            settings.PlayniteDataPath = portableDir;

            var library = new List<Game>
            {
                new() { Id = "hk", Title = "Hollow Knight", InstallDirectory = @"D:\Games\HollowKnight", ExecutablePath = @"D:\Games\HollowKnight\hollow_knight.exe" },
                new() { Id = "dc", Title = "Dead Cells", InstallDirectory = @"D:\Games\DeadCells", ExecutablePath = @"D:\Games\DeadCells\deadcells.exe" }
            };

            var importer = new PlaynitePlaytimeImporter();
            var probe = await importer.ProbeAsync(library, settings);
            Assert.True(probe.IsFound);
            Assert.Equal("Found", probe.StatusText);
            Assert.Equal(2, probe.Matches.Count);
            Assert.Equal(48600L, probe.Matches.Single(m => m.GameId == "hk").SourcePlaytimeSeconds);
            Assert.Equal(18000L, probe.Matches.Single(m => m.GameId == "dc").SourcePlaytimeSeconds);
            Assert.Equal(origWriteUtc, File.GetLastWriteTimeUtc(gamesDbPath)); // Read-only untouched!

            // C. Corrupt / unreadable Playnite file -> friendly message, zero crash
            var corruptPath = Path.Combine(tempDir, "corrupt_games.db");
            File.WriteAllBytes(corruptPath, Encoding.UTF8.GetBytes("NOT_A_LITEDB_FILE_CORRUPTED_BYTES"));
            settings.PlayniteDataPath = corruptPath;
            var badProbe = await importer.ProbeAsync(library, settings);
            Assert.True(badProbe.IsFound);
            Assert.Contains("Couldn't read Playnite data", badProbe.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(badProbe.Matches);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    // ==================== 5. WINDOWS USERASSIST HISTORY (ROT13, KNOWN FOLDERS, EXPLORER EXE, START MENU LNK, NEVER LAUNCHED, UNRELATED IGNORED) ====================

    [Fact]
    public async Task WindowsUserAssistImporter_DecodesRot13_ResolvesKnownFoldersAndShortcuts_IgnoresUnrelated_AndMarksEstimate()
    {
        // Verify ROT13 round-trip
        const string samplePath = @"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}\PortableGames\Stardew\StardewValley.exe";
        string rot13 = WindowsUserAssistImporter.EncodeRot13(samplePath);
        Assert.NotEqual(samplePath, rot13);
        Assert.Equal(samplePath, WindowsUserAssistImporter.DecodeRot13(rot13));

        // Verify Known Folder GUID resolution
        var resolvedPf86 = WindowsUserAssistImporter.ResolveKnownFolderPath(
            @"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}\Indie\Game.exe",
            guid => guid == new Guid("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E") ? @"C:\Program Files (x86)" : null);
        Assert.Equal(@"C:\Program Files (x86)\Indie\Game.exe", resolvedPf86);

        // Build valid 72-byte Windows 7+ UserAssist blobs
        static byte[] BuildUserAssist72(int runCount, int focusCount, int focusMs, DateTime lastRunUtc)
        {
            var buf = new byte[72];
            BitConverter.GetBytes(runCount).CopyTo(buf, 4);
            BitConverter.GetBytes(focusCount).CopyTo(buf, 8);
            BitConverter.GetBytes(focusMs).CopyTo(buf, 12);
            BitConverter.GetBytes(lastRunUtc.ToFileTimeUtc()).CopyTo(buf, 60);
            return buf;
        }

        var lastRun1 = new DateTime(2026, 11, 25, 19, 30, 0, DateTimeKind.Utc);
        var lastRun2 = new DateTime(2026, 11, 27, 21, 0, 0, DateTimeKind.Utc);

        var rawEntries = new List<RawUserAssistEntry>
        {
            // 1. Portable/cracked game launched by double-click from Explorer (via Program Files (x86) GUID)
            new(WindowsUserAssistImporter.ExeGuid,
                WindowsUserAssistImporter.EncodeRot13(@"{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}\PortableGames\Blackwood\Blackwood.exe"),
                BuildUserAssist72(runCount: 6, focusCount: 12, focusMs: 14_400_000, lastRun1)), // 4 hours

            // 2. Game launched from Start menu .lnk shortcut
            new(WindowsUserAssistImporter.ShortcutGuid,
                WindowsUserAssistImporter.EncodeRot13(@"{A77F5D77-2E2B-44C3-A6A2-ABA601054A51}\Games\EldenRing.lnk"),
                BuildUserAssist72(runCount: 15, focusCount: 30, focusMs: 54_000_000, lastRun2)), // 15 hours

            // 3. Unrelated apps (Chrome, VS Code, System notepad) -> MUST BE IGNORED
            new(WindowsUserAssistImporter.ExeGuid,
                WindowsUserAssistImporter.EncodeRot13(@"{6D809377-6AF0-444B-8957-A3773F02200E}\Google\Chrome\Application\chrome.exe"),
                BuildUserAssist72(runCount: 500, focusCount: 2000, focusMs: 99_000_000, lastRun2)),
            new(WindowsUserAssistImporter.ExeGuid,
                WindowsUserAssistImporter.EncodeRot13(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\notepad.exe"),
                BuildUserAssist72(runCount: 40, focusCount: 80, focusMs: 1_800_000, lastRun2)),

            // 4. Malformed size (40 bytes instead of 72) -> MUST BE IGNORED defensively
            new(WindowsUserAssistImporter.ExeGuid,
                WindowsUserAssistImporter.EncodeRot13(@"D:\Games\NeverLaunched\NeverLaunched.exe"),
                new byte[40])
        };

        var library = new List<Game>
        {
            new() { Id = "portable1", Title = "Blackwood", InstallDirectory = @"C:\Program Files (x86)\PortableGames\Blackwood", ExecutablePath = @"C:\Program Files (x86)\PortableGames\Blackwood\Blackwood.exe" },
            new() { Id = "startmenu2", Title = "Elden Ring", InstallDirectory = @"D:\Games\EldenRing", ExecutablePath = @"D:\Games\EldenRing\Game\eldenring.exe" },
            new() { Id = "never3", Title = "Never Launched Game", InstallDirectory = @"D:\Games\NeverLaunched", ExecutablePath = @"D:\Games\NeverLaunched\NeverLaunched.exe" }
        };

        var importer = new WindowsUserAssistImporter(
            rawEntryReader: () => rawEntries,
            shortcutTargetResolver: lnk => lnk.EndsWith("EldenRing.lnk", StringComparison.OrdinalIgnoreCase)
                ? @"D:\Games\EldenRing\Game\eldenring.exe"
                : null,
            knownFolderResolver: guid =>
            {
                if (guid == new Guid("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E")) return @"C:\Program Files (x86)";
                if (guid == new Guid("6D809377-6AF0-444B-8957-A3773F02200E")) return @"C:\Program Files";
                if (guid == new Guid("A77F5D77-2E2B-44C3-A6A2-ABA601054A51")) return @"C:\Users\Player\AppData\Roaming\Microsoft\Windows\Start Menu\Programs";
                if (guid == new Guid("1AC14E77-02E7-4E5D-B744-2EB1AE5198B7")) return @"C:\Windows\System32";
                return null;
            });

        var probe = await importer.ProbeAsync(library);
        Assert.True(probe.IsFound);
        Assert.True(probe.IsEstimate);
        Assert.Equal(WindowsUserAssistImporter.HonestyNotice, probe.DetailMessage);
        Assert.Equal(2, probe.Matches.Count); // Explorer EXE + Start menu shortcut; never-launched & Chrome/Notepad ignored!

        var m1 = probe.Matches.Single(m => m.GameId == "portable1");
        Assert.Equal(14_400L, m1.SourcePlaytimeSeconds); // 4h
        Assert.True(m1.IsEstimate);
        Assert.Equal("Estimate", m1.SourceLabel);

        var m2 = probe.Matches.Single(m => m.GameId == "startmenu2");
        Assert.Equal(54_000L, m2.SourcePlaytimeSeconds); // 15h
        Assert.True(m2.IsEstimate);
        Assert.Equal("Estimate", m2.SourceLabel);

        Assert.DoesNotContain(probe.Matches, m => m.GameId == "never3");
    }

    // ==================== 6. NO DOUBLE COUNTING, NEVER AUTO-DECREASE, PLAYTIME_LOCKED, STRICT CHART/STREAK/BUDGET/FITMYTIME EXCLUSION ====================

    [Fact]
    public async Task PlaytimeImport_NoDoubleCounting_NeverAutoDecreases_RespectsManualLock_AndExcludesFromChartsBudgetAndFitMyTime()
    {
        var tempDir = CreateTempDir("Invariants");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var logger = new DiscoveryLogger(paths);

            var steamRoot = Path.Combine(tempDir, "Steam");
            var lcDir = Path.Combine(steamRoot, "userdata", "5555", "config");
            Directory.CreateDirectory(lcDir);
            var lcPath = Path.Combine(lcDir, "localconfig.vdf");

            void WriteSteamMinutes(int bg3Min, int hadesMin)
            {
                File.WriteAllText(lcPath, $$"""
                    "UserLocalConfigStore"
                    {
                        "Software"
                        {
                            "Valve"
                            {
                                "Steam"
                                {
                                    "apps"
                                    {
                                        "1086940" { "LastPlayed" "1732800000" "Playtime" "{{bg3Min}}" }
                                        "1145350" { "LastPlayed" "1732700000" "Playtime" "{{hadesMin}}" }
                                    }
                                }
                            }
                        }
                    }
                    """);
            }

            await repo.UpsertGamesAsync([
                new Game { Id = "bg3", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940", IsInstalled = true, InstallDirectory = tempDir, ExecutablePath = @"C:\bg3.exe" },
                new Game { Id = "hades", Title = "Hades II", Platform = GamePlatform.Steam, PlatformGameId = "1145350", IsInstalled = true, InstallDirectory = tempDir, ExecutablePath = @"C:\hades2.exe" }
            ]);

            var settings = new AppSettings { ImportSteamEnabled = true, ImportGogGalaxyEnabled = false, EnablePlayBudget = true, PlayBudgetWeeklyHours = 10 };
            var steamImp = new SteamPlaytimeImporter([steamRoot], logger: logger);
            var gogImp = new GogGalaxyPlaytimeImporter(Path.Combine(tempDir, "no_gog.db"));
            var playniteImp = new PlaynitePlaytimeImporter(Path.Combine(tempDir, "no_playnite.db"));
            var winImp = new WindowsUserAssistImporter(rawEntryReader: () => Array.Empty<RawUserAssistEntry>());
            var importSvc = new PlaytimeImportService(repo, steamImp, gogImp, playniteImp, winImp, logger);

            // Step A: First sync: BG3 = 100 min (6000s), Hades II = 7200 min (120h = 432,000s)
            WriteSteamMinutes(bg3Min: 100, hadesMin: 7200);
            var r1 = await importSvc.RefreshLiveSourcesAsync(settings);
            Assert.Equal(2, r1.UpdatedGamesCount);

            var bg3AfterFirst = (await repo.GetByIdAsync("bg3"))!;
            Assert.Equal(6000L, bg3AfterFirst.ImportedPlaytimeSeconds);
            Assert.Equal(6000L, bg3AfterFirst.TotalPlaytimeSeconds);

            // Step B: Play BG3 through GameShelf for 30 min (1800s), close it, Steam updates to 130 min (7800s) -> re-sync!
            var sessionStart = DateTime.UtcNow.AddSeconds(2);
            var sess = await repo.StartPlaySessionAsync("bg3", sessionStart, "MainWindow");
            await repo.CompletePlaySessionAsync(sess.Id, sessionStart.AddMinutes(30), 1800L);

            WriteSteamMinutes(bg3Min: 130, hadesMin: 7200);
            var r2 = await importSvc.RefreshLiveSourcesAsync(settings, onlyGameId: "bg3");
            var bg3AfterResync = (await repo.GetByIdAsync("bg3"))!;
            // CRITICAL: Total MUST equal Steam's 130 min (7800s), NOT 160 min (9600s)!
            Assert.Equal(7800L, bg3AfterResync.TotalPlaytimeSeconds);
            Assert.Equal(6000L, bg3AfterResync.ImportedPlaytimeSeconds);

            // Step C: Never lower total playtime automatically if source reports less!
            WriteSteamMinutes(bg3Min: 90, hadesMin: 7200);
            var r3 = await importSvc.RefreshLiveSourcesAsync(settings, onlyGameId: "bg3");
            var bg3AfterLower = (await repo.GetByIdAsync("bg3"))!;
            Assert.Equal(7800L, bg3AfterLower.TotalPlaytimeSeconds);
            Assert.Equal(1, r3.SkippedLowerCount);

            // Step D: Manual "Set playtime" sets playtime_locked = true (allows user to reduce OR increase!) and is NEVER overwritten automatically
            await repo.SetManualPlaytimeAsync("bg3", totalPlaytimeSeconds: 50 * 3600L);
            var bg3Locked = (await repo.GetByIdAsync("bg3"))!;
            Assert.True(bg3Locked.PlaytimeLocked);
            Assert.Equal(50 * 3600L, bg3Locked.TotalPlaytimeSeconds);

            WriteSteamMinutes(bg3Min: 9000, hadesMin: 7200); // Steam says 150h, way higher than 50h
            var rLocked = await importSvc.RefreshLiveSourcesAsync(settings, onlyGameId: "bg3");
            Assert.Equal(1, rLocked.SkippedLockedCount);
            Assert.Equal(50 * 3600L, (await repo.GetByIdAsync("bg3"))!.TotalPlaytimeSeconds); // Still 50h!

            // Explicit ReplaceManualValues = true DOES overwrite locked value
            var replacePreview = await importSvc.BuildPreviewAsync(settings, PlaytimeConflictStrategy.KeepHigher, replaceManualValues: true);
            var bg3Row = replacePreview.Items.Single(i => i.GameId == "bg3");
            Assert.True(bg3Row.WillChange);
            Assert.Equal(9000 * 60L, bg3Row.ResultingTotalSeconds);
            await importSvc.ApplyPreviewAsync(replacePreview);
            var bg3Replaced = (await repo.GetByIdAsync("bg3"))!;
            Assert.False(bg3Replaced.PlaytimeLocked);
            Assert.Equal(9000 * 60L, bg3Replaced.TotalPlaytimeSeconds);

            // Manual reduction via "Set playtime" + Reset to imported/automatic
            await repo.SetManualPlaytimeAsync("bg3", totalPlaytimeSeconds: 3600L); // User manually reduces to 1h
            Assert.Equal(3600L, (await repo.GetByIdAsync("bg3"))!.TotalPlaytimeSeconds);
            await importSvc.ResetManualPlaytimeAndRefreshAsync("bg3", settings);
            var bg3Reset = (await repo.GetByIdAsync("bg3"))!;
            Assert.False(bg3Reset.PlaytimeLocked);
            Assert.Equal(9000 * 60L, bg3Reset.TotalPlaytimeSeconds); // Re-synced from Steam!

            // Step E: Strict exclusion of imported time from daily chart, weekly/monthly ranges, streaks, avg/longest session, Play budget, and "I have time" medians!
            var allGames = await repo.GetAllGamesAsync();
            var allSessions = await repo.GetPlaySessionsAsync();
            var statsSvc = new PlaytimeStatsService();
            var nowLocal = sessionStart.ToLocalTime();

            var allTimeSnap = statsSvc.BuildSnapshot(allGames, allSessions, [], [], StatsRange.AllTime, nowLocal);
            Assert.Equal(9000 * 60L + 7200 * 60L, allTimeSnap.TotalSeconds); // Includes imported!
            Assert.True(allTimeSnap.ImportedTotalSeconds > 0);
            Assert.Equal(1, allTimeSnap.SessionCount); // ONLY the 1 real GameShelf session!
            Assert.Equal(1800L, allTimeSnap.LongestSessionSeconds);
            Assert.Equal(1800L, allTimeSnap.AverageSessionSeconds);
            Assert.Equal(1, allTimeSnap.CurrentStreakDays);
            Assert.Equal(1800L, allTimeSnap.PlaytimeByDay.Sum(static b => b.DurationSeconds)); // Chart excludes imported!

            var weekSnap = statsSvc.BuildSnapshot(allGames, allSessions, [], [], StatsRange.ThisWeek, nowLocal);
            Assert.Equal(1800L, weekSnap.TotalSeconds); // ThisWeek excludes imported!
            var monthSnap = statsSvc.BuildSnapshot(allGames, allSessions, [], [], StatsRange.ThisMonth, nowLocal);
            Assert.Equal(1800L, monthSnap.TotalSeconds); // ThisMonth excludes imported!

            // GameDetails summary: ONE "Imported" ("Before GameShelf") entry in session list, Last7Days = 0 for Hades II (only imported)
            var hades = allGames.Single(g => g.Id == "hades");
            var hadesSummary = statsSvc.BuildGameSummary(hades, allSessions.Where(s => s.GameId == "hades").ToList(), nowLocal);
            Assert.Equal(7200 * 60L, hadesSummary.TotalSeconds);
            Assert.Equal(0, hadesSummary.SessionCount);
            Assert.Equal(0L, hadesSummary.Last7Days.Sum(static d => d.DurationSeconds));
            var impEntry = Assert.Single(hadesSummary.SessionEntries);
            Assert.True(impEntry.IsImportedBaseline);
            Assert.Equal("Imported", impEntry.Label);
            Assert.Equal("Before GameShelf", impEntry.SourceTag);
            Assert.Equal(7200 * 60L, impEntry.DurationSeconds);

            // Play budget excludes imported 270 hours — only counts the 0.5h real session!
            var budgetSvc = new PlayBudgetService();
            var budget = budgetSvc.ComputeProgress(settings, allSessions, sessionStart.AddMinutes(31));
            Assert.InRange(budget.WeeklyPlayedHours, 0.45, 0.55);

            // "I have time" excludes imported hours from personal session medians!
            var fitSvc = new FitMyTimeService();
            var fitRes = fitSvc.SuggestGames(30, allGames, allSessions, settings: settings, nowUtc: sessionStart.AddHours(3));
            var hadesSuggestion = fitRes.Suggestions.Single(s => s.Game.Id == "hades");
            Assert.Equal(0, hadesSuggestion.SessionCount);
            Assert.NotEqual(SessionEstimateSource.YourPlay, hadesSuggestion.EstimateSource);

            // Stats CSV export includes ImportedPlaytimeSeconds, ImportedSource, and "Before GameShelf" row
            var csvPath = Path.Combine(tempDir, "stats_export.csv");
            await statsSvc.ExportToCsvAsync(csvPath, allGames, allSessions);
            var csvText = await File.ReadAllTextAsync(csvPath);
            Assert.Contains("ImportedPlaytimeSeconds,ImportedSource", csvText);
            Assert.Contains("Before GameShelf", csvText);
            Assert.Contains("Steam", csvText);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    // ==================== 7. EXTERNAL GAME TRACKING (ON/OFF, ZERO TIMER WHEN OFF, LOW CPU) ====================

    [Fact]
    public async Task ExternalGameTracker_OffHasZeroTimer_OnTracksExternalProcessWithLaunchSourceExternalAndLowCpu()
    {
        var tempDir = CreateTempDir("ExternalTracker");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var logger = new DiscoveryLogger(paths);
            using var launcher = new GameLauncherService(repo);
            using var tracker = new ExternalGameTrackerService(
                repo,
                launcher,
                logger,
                pollIntervalMs: 20_000,
                minRecordedSessionSeconds: 1); // 1s threshold for fast deterministic test

            // Default OFF: zero timer running!
            var settings = new AppSettings { TrackExternalGameLaunches = false };
            tracker.ApplySettings(settings);
            Assert.False(tracker.IsRunning);

            // Use a bounded, local process independent of networking and Windows inbox apps.
            var gameDir = Path.Combine(tempDir, "MockExternalGame");
            Directory.CreateDirectory(gameDir);
            foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "TestGame")))
                File.Copy(file, Path.Combine(gameDir,Path.GetFileName(file)));
            var fakeGameExe = Path.Combine(gameDir, "GameShelf.TestGame.exe");

            var game = new Game
            {
                Id = "ext_game_1",
                Title = "Mock External Game",
                Platform = GamePlatform.Custom,
                InstallDirectory = gameDir,
                ExecutablePath = fakeGameExe,
                IsInstalled = true
            };
            await repo.UpsertGameAsync(game);
            tracker.UpdateLibrarySnapshot([game]);

            // Turn ON: single timer active
            settings.TrackExternalGameLaunches = true;
            tracker.ApplySettings(settings);
            Assert.True(tracker.IsRunning);

            var endedTcs = new TaskCompletionSource<GameSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.ExternalGameEnded += (_, args) => endedTcs.TrySetResult(args);

            // Launch the library game OUTSIDE GameShelf!
            using var extProc = Process.Start(new ProcessStartInfo
            {
                FileName = fakeGameExe,
                Arguments = "--background",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;

            // Trigger one scan tick immediately (same method the 20s timer invokes)
            await tracker.ScanOnceAsync();
            Assert.True(tracker.IsGameTrackedExternally(game.Id));

            // Wait for Process.Exited to fire and finalize the session
            var ended = await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(game.Id, ended.GameId);
            Assert.True(ended.WasRecorded);
            Assert.True(ended.EffectiveDurationSeconds >= 1);

            var sessions = await repo.GetPlaySessionsAsync(gameId: game.Id);
            var externalSession = Assert.Single(sessions);
            Assert.Equal("external", externalSession.LaunchSource);
            Assert.True(externalSession.DurationSeconds >= 1);

            // Verify lightweight CPU across 5 consecutive idle scans
            var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            for (int i = 0; i < 5; i++)
            {
                await tracker.ScanOnceAsync();
            }
            var cpuDeltaMs = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalMilliseconds;
            Assert.True(cpuDeltaMs < 500, $"Expected lightweight scan CPU, observed {cpuDeltaMs:0.0} ms across 5 scans.");

            // Turn OFF: timer stops completely!
            settings.TrackExternalGameLaunches = false;
            tracker.ApplySettings(settings);
            Assert.False(tracker.IsRunning);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    // ==================== 8. VISUAL VERIFICATION SCREENSHOT CAPTURE HARNESS (GATED BY ENV VAR) ====================

    [Fact]
    public void CaptureV165Screenshots_WhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V165_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        Directory.CreateDirectory(outDir);

        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("V165Shots");
            try
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                // Create crisp styled 2:3 posters
                var postersDir = Path.Combine(tempDir, "posters");
                Directory.CreateDirectory(postersDir);
                var cBg3 = CreateStyledPosterPng(Path.Combine(postersDir, "bg3.png"), System.Drawing.Color.FromArgb(148, 84, 42), System.Drawing.Color.FromArgb(46, 26, 22), "BALDUR'S\nGATE 3");
                var cBg3Hero = CreateBackdropPng(Path.Combine(postersDir, "bg3_hero.png"), System.Drawing.Color.FromArgb(124, 68, 34), System.Drawing.Color.FromArgb(30, 18, 26));
                var cHades = CreateStyledPosterPng(Path.Combine(postersDir, "hades.png"), System.Drawing.Color.FromArgb(172, 46, 56), System.Drawing.Color.FromArgb(48, 16, 28), "HADES II");
                var cTunic = CreateStyledPosterPng(Path.Combine(postersDir, "tunic.png"), System.Drawing.Color.FromArgb(164, 124, 48), System.Drawing.Color.FromArgb(44, 34, 20), "TUNIC");
                var cBlackwood = CreateStyledPosterPng(Path.Combine(postersDir, "blackwood.png"), System.Drawing.Color.FromArgb(72, 118, 86), System.Drawing.Color.FromArgb(24, 38, 32), "BLACKWOOD");
                var cBalatro = CreateStyledPosterPng(Path.Combine(postersDir, "balatro.png"), System.Drawing.Color.FromArgb(128, 56, 178), System.Drawing.Color.FromArgb(34, 22, 62), "BALATRO");

                var now = DateTime.UtcNow;
                var exeStub = Path.Combine(Environment.SystemDirectory, "notepad.exe");

                var games = new List<Game>
                {
                    new()
                    {
                        Id = "g1", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940", DiscoverySource = "Steam",
                        InstallDirectory = tempDir, ExecutablePath = exeStub, LaunchUri = "steam://rungameid/1086940",
                        CoverImagePath = cBg3, CoverKind = CoverKind.RealCover, BackgroundImagePath = cBg3Hero, ReleaseYear = 2023,
                        IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 73 * 3600 + 40 * 60,
                        ImportedPlaytimeSeconds = 73 * 3600 + 40 * 60, ImportedSource = "Steam", ImportedAtUtc = now.AddMinutes(-10), ImportedLastPlayedUtc = now.AddDays(-2),
                        LastPlayedUtc = now.AddHours(-5), AddedUtc = now.AddDays(-60)
                    },
                    new()
                    {
                        Id = "g2", Title = "Hades II", Platform = GamePlatform.Steam, PlatformGameId = "1145350", DiscoverySource = "Steam",
                        InstallDirectory = tempDir, ExecutablePath = exeStub, LaunchUri = "steam://rungameid/1145350",
                        CoverImagePath = cHades, CoverKind = CoverKind.RealCover, ReleaseYear = 2024, IsFavorite = true, IsInstalled = true,
                        TotalPlaytimeSeconds = 24 * 3600 + 15 * 60, ImportedPlaytimeSeconds = 24 * 3600 + 15 * 60, ImportedSource = "Steam", LastPlayedUtc = now.AddDays(-1)
                    },
                    new()
                    {
                        Id = "g3", Title = "Balatro", Platform = GamePlatform.Steam, PlatformGameId = "2379780", DiscoverySource = "Steam",
                        InstallDirectory = tempDir, ExecutablePath = exeStub, LaunchUri = "steam://rungameid/2379780",
                        CoverImagePath = cBalatro, CoverKind = CoverKind.RealCover, ReleaseYear = 2024, IsFavorite = true, IsInstalled = true,
                        TotalPlaytimeSeconds = 18 * 3600, ImportedPlaytimeSeconds = 18 * 3600, ImportedSource = "Steam", LastPlayedUtc = now.AddDays(-3)
                    },
                    new()
                    {
                        Id = "g4", Title = "Tunic", Platform = GamePlatform.Gog, PlatformGameId = "1207658924", DiscoverySource = "GOG",
                        InstallDirectory = tempDir, ExecutablePath = exeStub,
                        CoverImagePath = cTunic, CoverKind = CoverKind.RealCover, ReleaseYear = 2022, IsInstalled = true,
                        TotalPlaytimeSeconds = 9 * 3600 + 30 * 60, ImportedPlaytimeSeconds = 9 * 3600 + 30 * 60, ImportedSource = "GOG Galaxy", LastPlayedUtc = now.AddDays(-6)
                    },
                    new()
                    {
                        Id = "g5", Title = "Blackwood", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan",
                        InstallDirectory = tempDir, ExecutablePath = exeStub,
                        CoverImagePath = cBlackwood, CoverKind = CoverKind.RealCover, ReleaseYear = 2025, IsInstalled = true,
                        TotalPlaytimeSeconds = 4 * 3600 + 20 * 60, ImportedPlaytimeSeconds = 4 * 3600 + 20 * 60, ImportedSource = "Estimate", LastPlayedUtc = now.AddDays(-4)
                    }
                };
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                // Real GameShelf sessions on Baldur's Gate 3 (so Details shows tracked sessions + ONE "Imported · Before GameShelf" entry)
                var s1 = repo.StartPlaySessionAsync("g1", now.AddHours(-6), "MainWindow").GetAwaiter().GetResult();
                repo.CompletePlaySessionAsync(s1.Id, now.AddHours(-4.5), 5400).GetAwaiter().GetResult(); // 1h 30m today
                var s2 = repo.StartPlaySessionAsync("g1", now.AddDays(-2).AddHours(-3), "MainWindow").GetAwaiter().GetResult();
                repo.CompletePlaySessionAsync(s2.Id, now.AddDays(-2).AddHours(-2), 3600).GetAwaiter().GetResult(); // 1h two days ago

                repo.UpsertGameNoteAsync(new GameNote
                {
                    Id = "n1",
                    GameId = "g1",
                    NoteText = "Entered Moonrise Towers courtyard — talk to Jaheira before going upstairs",
                    CreatedAtUtc = now.AddHours(-4.5),
                    SessionDurationSeconds = 5400
                }).GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                cfg.EnableAutomaticScanning = false;
                cfg.AutoFetchArtwork = false;
                cfg.PreferLocalSteamArtwork = false;
                cfg.EnableAnimations = false;
                cfg.HasSeenPlaytimeImportPrompt = true;
                cfg.ShowGameSourceLabels = false;
                cfg.ImportSteamEnabled = true;
                cfg.ImportGogGalaxyEnabled = true;
                cfg.ImportPlayniteEnabled = false;
                cfg.ImportWindowsHistoryEnabled = true;
                settingsSvc.SaveAsync(cfg).GetAwaiter().GetResult();

                var logger = new DiscoveryLogger(paths);
                var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orchestrator, logger);
                using var launcher = new GameLauncherService(repo);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>(),
                    artworkProvider: new DirectSteamGridDbArtworkProvider(keyResolver: () => "capture-key", retryBaseDelayMs: 0));
                var imageCache = new ImageCacheService();
                LazyImage.CacheService = imageCache;
                using var artworkQueue = new ArtworkQueueService(artwork, settingsSvc);
                var dialog = new DummyDialogService();
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imageCache, dialog, logger, paths);
                var statsSvc = new PlaytimeStatsService();
                var budgetSvc = new PlayBudgetService();
                var statsVm = new StatsViewModel(repo, statsSvc, settingsSvc, budgetSvc);
                var importSvc = new PlaytimeImportService(repo, logger: logger);
                using var extTracker = new ExternalGameTrackerService(repo, launcher, logger);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artworkQueue, imageCache, settingsSvc, dialog, settingsVm,
                    playtimeStatsService: statsSvc, statsViewModel: statsVm, playBudgetService: budgetSvc,
                    playtimeImportService: importSvc, externalGameTracker: extTracker);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                // Populate realistic Import Playtime probes in SettingsViewModel
                var steamAccounts = new List<SteamAccountOption>
                {
                    new("20481920", "76561197980747648", "Alex", "alex_main", true, @"C:\Steam\userdata\20481920\config\localconfig.vdf"),
                    new("98123456", "76561198058389184", "AlexAlt", "alex_alt", false, @"C:\Steam\userdata\98123456\config\localconfig.vdf")
                };
                var sampleProbes = new List<PlaytimeSourceProbeResult>
                {
                    new()
                    {
                        SourceKind = PlaytimeImportSourceKind.Steam,
                        DisplayName = "Steam",
                        IsFound = true,
                        StatusText = "Found",
                        SteamAccounts = steamAccounts,
                        SelectedSteamAccountId = "20481920",
                        Matches =
                        [
                            new("g1", PlaytimeImportSourceKind.Steam, "Steam", 73 * 3600 + 40 * 60, now.AddDays(-2), false),
                            new("g2", PlaytimeImportSourceKind.Steam, "Steam", 24 * 3600 + 15 * 60, now.AddDays(-1), false),
                            new("g3", PlaytimeImportSourceKind.Steam, "Steam", 18 * 3600, now.AddDays(-3), false)
                        ]
                    },
                    new()
                    {
                        SourceKind = PlaytimeImportSourceKind.GogGalaxy,
                        DisplayName = "GOG Galaxy",
                        IsFound = true,
                        StatusText = "Found",
                        Matches =
                        [
                            new("g4", PlaytimeImportSourceKind.GogGalaxy, "GOG Galaxy", 9 * 3600 + 30 * 60, now.AddDays(-6), false)
                        ]
                    },
                    new()
                    {
                        SourceKind = PlaytimeImportSourceKind.Playnite,
                        DisplayName = "Playnite",
                        IsFound = false,
                        StatusText = "Not found",
                        DetailMessage = "Playnite library not found. Use Browse to pick a portable Playnite folder."
                    },
                    new()
                    {
                        SourceKind = PlaytimeImportSourceKind.WindowsHistory,
                        DisplayName = "Windows history",
                        IsFound = true,
                        StatusText = "Found",
                        IsEstimate = true,
                        DetailMessage = WindowsUserAssistImporter.HonestyNotice,
                        Matches =
                        [
                            new("g5", PlaytimeImportSourceKind.WindowsHistory, "Estimate", 4 * 3600 + 20 * 60, now.AddDays(-4), true)
                        ]
                    }
                };
                settingsVm.ApplyPlaytimeSourceProbes(sampleProbes);
                settingsVm.MarkPlaytimeImportUpdated("Updated · Just now");

                var mainWindow = new MainWindow(mainVm, settingsSvc, new GlobalHotkeyService(), new TrayIconService(), new QuickLaunchWindow(new QuickLaunchViewModel(mainVm.QuickLaunchSearch)))
                {
                    Width = 1280,
                    Height = 800,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -3200,
                    Top = -3200,
                    ShowInTaskbar = false
                };
                mainWindow.Show();
                PumpUi(250);

                // Screenshot 1: Import playtime Settings group
                mainVm.NavigateCommand.Execute(NavigationSection.Settings);
                PumpUi(250);
                var settingsView = FindVisualChild<SettingsView>(mainWindow);
                if (settingsView is not null)
                {
                    var sv = FindVisualChild<ScrollViewer>(settingsView);
                    var card = settingsView.FindName("ImportPlaytimeCard") as FrameworkElement;
                    if (sv is not null && card is not null)
                    {
                        var transform = card.TransformToVisual(sv.Content as Visual ?? settingsView);
                        var pt = transform.Transform(new System.Windows.Point(0, 0));
                        sv.ScrollToVerticalOffset(Math.Max(0, pt.Y - 64));
                        PumpUi(200);
                    }
                }
                RenderElementToPng(mainWindow, Path.Combine(outDir, "v165_01_settings_import_playtime.png"), 1.25);

                // Screenshot 2: Game Details with imported playtime ("Imported · Before GameShelf" + "Set playtime…" + real sessions)
                mainVm.NavigateCommand.Execute(NavigationSection.Home);
                PumpUi(200);
                mainVm.OpenGameDetailsById("g1");
                PumpUi(350);
                var detailsPanel = FindVisualChild<GameDetailsPanel>(mainWindow);
                if (detailsPanel is not null)
                {
                    var dsv = FindVisualChild<ScrollViewer>(detailsPanel);
                    dsv?.ScrollToVerticalOffset(340);
                    PumpUi(200);
                }
                RenderElementToPng(mainWindow, Path.Combine(outDir, "v165_03_details_imported_playtime.png"), 1.25);

                // Screenshot 3: Playtime Import Preview Dialog (glass dialog with Steam, GOG Galaxy, and Windows history Estimate!)
                var preview = new PlaytimeImportPreview
                {
                    Sources = sampleProbes,
                    Strategy = PlaytimeConflictStrategy.KeepHigher,
                    ReplaceManualValues = false,
                    Items =
                    [
                        new() { GameId = "g1", GameTitle = "Baldur's Gate 3", SourceKind = PlaytimeImportSourceKind.Steam, SourceLabel = "Steam", CurrentTotalSeconds = 9000, FoundPlaytimeSeconds = 73 * 3600 + 40 * 60, ResultingTotalSeconds = 73 * 3600 + 40 * 60, ResultingImportedSeconds = 71 * 3600 + 10 * 60, WillChange = true, IsSelected = true },
                        new() { GameId = "g2", GameTitle = "Hades II", SourceKind = PlaytimeImportSourceKind.Steam, SourceLabel = "Steam", CurrentTotalSeconds = 0, FoundPlaytimeSeconds = 24 * 3600 + 15 * 60, ResultingTotalSeconds = 24 * 3600 + 15 * 60, ResultingImportedSeconds = 24 * 3600 + 15 * 60, WillChange = true, IsSelected = true },
                        new() { GameId = "g3", GameTitle = "Balatro", SourceKind = PlaytimeImportSourceKind.Steam, SourceLabel = "Steam", CurrentTotalSeconds = 0, FoundPlaytimeSeconds = 18 * 3600, ResultingTotalSeconds = 18 * 3600, ResultingImportedSeconds = 18 * 3600, WillChange = true, IsSelected = true },
                        new() { GameId = "g4", GameTitle = "Tunic", SourceKind = PlaytimeImportSourceKind.GogGalaxy, SourceLabel = "GOG Galaxy", CurrentTotalSeconds = 3600, FoundPlaytimeSeconds = 9 * 3600 + 30 * 60, ResultingTotalSeconds = 9 * 3600 + 30 * 60, ResultingImportedSeconds = 8 * 3600 + 30 * 60, WillChange = true, IsSelected = true },
                        new() { GameId = "g5", GameTitle = "Blackwood", SourceKind = PlaytimeImportSourceKind.WindowsHistory, SourceLabel = "Estimate", IsEstimate = true, CurrentTotalSeconds = 0, FoundPlaytimeSeconds = 4 * 3600 + 20 * 60, ResultingTotalSeconds = 4 * 3600 + 20 * 60, ResultingImportedSeconds = 4 * 3600 + 20 * 60, WillChange = true, IsSelected = true, NoteText = "Based on Windows activity history" }
                    ]
                };

                var previewDialog = new PlaytimeImportPreviewDialog(preview, null, isDarkTheme: true)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -3200,
                    Top = -3200,
                    ShowInTaskbar = false
                };
                previewDialog.Show();
                PumpUi(250);
                RenderElementToPng(previewDialog, Path.Combine(outDir, "v165_02_preview_dialog.png"), 1.25);

                previewDialog.Close();
                mainWindow.Close();
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    private static void PumpUi(int waitMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            Application.Current?.Dispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(static () => { }));
            Thread.Sleep(15);
        }
    }

    private static void RenderElementToPng(FrameworkElement element, string outputPath, double dpiScale)
    {
        element.UpdateLayout();
        int width = Math.Max(1, (int)Math.Round(element.ActualWidth * dpiScale));
        int height = Math.Max(1, (int)Math.Round(element.ActualHeight * dpiScale));

        var rtb = new RenderTargetBitmap(width, height, 96.0 * dpiScale, 96.0 * dpiScale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Dark charcoal desktop backdrop behind glass so translucency looks realistic
            dc.DrawRectangle(
                new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x13, 0x1B)),
                null,
                new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            dc.DrawRectangle(
                new VisualBrush(element) { Stretch = Stretch.None },
                null,
                new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        rtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T matched) return matched;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static string CreateStyledPosterPng(string path, System.Drawing.Color c1, System.Drawing.Color c2, string label)
    {
        using var bmp = new Bitmap(600, 900, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            using var grad = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 600, 900), c1, c2, 55f);
            g.FillRectangle(grad, 0, 0, 600, 900);
            using var glow = new SolidBrush(System.Drawing.Color.FromArgb(46, 255, 255, 255));
            g.FillEllipse(glow, 130, 170, 340, 340);
            using var font = new Font("Segoe UI", 34, System.Drawing.FontStyle.Bold);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var textBrush = new SolidBrush(System.Drawing.Color.FromArgb(235, 250, 245, 248));
            g.DrawString(label, font, textBrush, new RectangleF(40, 610, 520, 210), sf);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static string CreateBackdropPng(string path, System.Drawing.Color c1, System.Drawing.Color c2)
    {
        using var bmp = new Bitmap(1280, 720, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            using var grad = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 1280, 720), c1, c2, 20f);
            g.FillRectangle(grad, 0, 0, 1280, 720);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class DummyDialogService : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false) => true;
        public void ShowAlertDialog(string title, string message) { }
        public string? PickImageFile(string title = "Select Cover Image") => null;
        public string? PickExecutableFile(string? initialDirectory = null) => null;
        public string? PickGameExecutableOrShortcut(string? initialDirectory = null) => null;
        public string? PickFolder(string title = "Select Folder") => null;
        public string? PickSaveLogPath(string defaultFileName = "discovery.log") => null;
        public string? PickSaveCsvPath(string defaultFileName = "GameShelf_playtime.csv") => null;
        public string? PickSaveMarkdownPath(string defaultFileName = "GameShelf_journal.md") => null;
        public GameCollection? ShowCollectionEditorDialog(GameCollection? existing, Func<string, bool> isDuplicateName, bool canPinToHome) => null;
        public IReadOnlyList<string>? ShowCollectionGamePickerDialog(string collectionName, IReadOnlyList<Game> allGames, IReadOnlySet<string> alreadyInCollection) => null;
        public void OpenFolderInExplorer(string path) { }
        public void OpenFileWithDefaultApp(string filePath) { }
    }
}
