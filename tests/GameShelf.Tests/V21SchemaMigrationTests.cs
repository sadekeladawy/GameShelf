using System.IO;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V21SchemaMigrationTests
{
    [Fact]
    public async Task UpgradeV10DatabaseToV11_CreatesBackup_PreservesData_AndEnablesWikiAndRamHealth()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_V21_Schema_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var paths = new AppPaths(tempDir);
            Directory.CreateDirectory(paths.DataDirectory);

            // Seed a synthetic Schema v10 database (just before v2.1.0 upgrade)
            var connStr = new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString();
            await using (var conn = new SqliteConnection(connStr))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (10, '2026-11-29T00:00:00Z');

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

                    CREATE TABLE play_sessions (
                        id TEXT PRIMARY KEY,
                        game_id TEXT NOT NULL,
                        started_at TEXT NOT NULL,
                        ended_at TEXT NULL,
                        last_heartbeat_at TEXT NULL,
                        duration_seconds INTEGER NOT NULL DEFAULT 0,
                        launch_source TEXT NOT NULL DEFAULT 'MainWindow',
                        FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                    );

                    INSERT INTO Games (Id, Title, Platform, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, TotalPlaytimeSeconds, AddedUtc, UpdatedUtc)
                    VALUES ('g-elden', 'Elden Ring', 1, 'C:\Games\EldenRing', 'c:\games\eldenring', 'C:\Games\EldenRing\eldenring.exe', 'c:\games\eldenring\eldenring.exe', 36000, '2026-01-01T00:00:00Z', '2026-11-01T00:00:00Z');

                    INSERT INTO play_sessions (id, game_id, started_at, ended_at, last_heartbeat_at, duration_seconds, launch_source)
                    VALUES ('sess-1', 'g-elden', '2026-11-01T10:00:00Z', '2026-11-01T11:30:00Z', '2026-11-01T11:30:00Z', 5400, 'MainWindow');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            SqliteConnection.ClearAllPools();

            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // 1. Pre-migration backup exists for v10
            Assert.False(string.IsNullOrWhiteSpace(repo.LastMigrationBackupPath));
            Assert.True(File.Exists(repo.LastMigrationBackupPath));
            Assert.Contains("gameshelf.db.v10_", Path.GetFileName(repo.LastMigrationBackupPath));

            // 2. Existing game & session preserved
            var game = await repo.GetByIdAsync("g-elden");
            Assert.NotNull(game);
            Assert.Equal("Elden Ring", game!.Title);
            Assert.Equal(36000, game.TotalPlaytimeSeconds);

            var sessions = await repo.GetPlaySessionsAsync(gameId: "g-elden");
            Assert.Single(sessions);
            Assert.Null(sessions[0].PeakGameRamBytes);
            Assert.False(sessions[0].HadMemoryPressure);

            // 3. New Session Health Pulse columns work cleanly
            await repo.UpdatePlaySessionHealthAsync("sess-1", 10_737_418_240L, 8_589_934_592L, 92, true);
            sessions = await repo.GetPlaySessionsAsync(gameId: "g-elden");
            Assert.Equal(10_737_418_240L, sessions[0].PeakGameRamBytes);
            Assert.Equal(8_589_934_592L, sessions[0].AvgGameRamBytes);
            Assert.Equal(92, sessions[0].PeakSystemRamPercent);
            Assert.True(sessions[0].HadMemoryPressure);

            var footprint = await repo.GetGameRamFootprintAsync("g-elden");
            Assert.True(footprint.HasData);
            Assert.Equal(1, footprint.SampledSessionCount);
            Assert.Equal(8_589_934_592L, footprint.AvgGameRamBytes);
            Assert.Equal(10_737_418_240L, footprint.PeakGameRamBytes);
            Assert.Contains("Avg RAM ~8.0 GB", footprint.SummaryText);
            Assert.Contains("Peak 10.0 GB", footprint.SummaryText);

            // 4. Personal Game Wiki tables work cleanly
            await repo.UpsertGameWikiNotesAsync("g-elden", "# Boss Notes\n- Dodge **delayed** attacks");
            var entry = await repo.GetGameWikiEntryAsync("g-elden");
            Assert.NotNull(entry);
            Assert.Contains("Boss Notes", entry!.MarkdownNotes);

            var item1 = new GameWikiChecklistItem { GameId = "g-elden", Text = "Collect Somber Smithing Stone 7", SortOrder = 0 };
            var item2 = new GameWikiChecklistItem { GameId = "g-elden", Text = "Talk to Ranni at Three Sisters", SortOrder = 1 };
            await repo.UpsertWikiChecklistItemAsync(item1);
            await repo.UpsertWikiChecklistItemAsync(item2);
            await repo.SetWikiChecklistCompletedAsync(item1.Id, true);

            var checklist = await repo.GetWikiChecklistAsync("g-elden");
            Assert.Equal(2, checklist.Count);
            Assert.True(checklist[0].IsCompleted);
            Assert.False(checklist[1].IsCompleted);

            var uncheckedMap = await repo.GetAllUncheckedWikiChecklistItemsAsync();
            Assert.True(uncheckedMap.ContainsKey("g-elden"));
            Assert.Single(uncheckedMap["g-elden"]);

            var link = new GameWikiLink { GameId = "g-elden", Label = "Interactive Map", Url = "https://mapgenie.io/elden-ring", Category = "Map" };
            await repo.UpsertWikiLinkAsync(link);
            var links = await repo.GetWikiLinksAsync("g-elden");
            Assert.Single(links);
            Assert.Equal("Map", links[0].Category);

            var img = new GameWikiImage { GameId = "g-elden", Label = "Controls", FilePath = Path.Combine(paths.WikiImagesDirectory, "g-elden", "controls.png") };
            await repo.UpsertWikiImageAsync(img);
            var fetchedImg = await repo.GetWikiImageByIdAsync(img.Id);
            Assert.NotNull(fetchedImg);
            Assert.Equal("Controls", fetchedImg!.Label);

            // 5. WikiImagesDirectory is permanent and excluded from CalculateCacheSizeBytes
            Directory.CreateDirectory(Path.Combine(paths.WikiImagesDirectory, "g-elden"));
            await File.WriteAllBytesAsync(img.FilePath, new byte[4096]);
            Assert.Equal(0, paths.CalculateCacheSizeBytes());

            // 6. Foreign key cascade cleans up wiki rows when game is deleted
            await repo.DeleteGameAsync("g-elden");
            Assert.Null(await repo.GetGameWikiEntryAsync("g-elden"));
            Assert.Empty(await repo.GetWikiChecklistAsync("g-elden"));
            Assert.Empty(await repo.GetWikiLinksAsync("g-elden"));
            Assert.Empty(await repo.GetWikiImagesAsync("g-elden"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
