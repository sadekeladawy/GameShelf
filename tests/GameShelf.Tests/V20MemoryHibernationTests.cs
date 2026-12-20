using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.Core.Data;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V20MemoryHibernationTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v20_hib_{tag}_{Guid.NewGuid():N}");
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

    private static string CreateSamplePng(string path)
    {
        using var bmp = new Bitmap(600, 900, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.FromArgb(255, 62, 48, 88));
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs = 2500)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            Application.Current?.Dispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(static () => { }));
            Thread.Sleep(15);
        }
    }

    [Fact]
    public async Task SqliteMigration_V9ToV10_BacksUpDatabase_PreservesV165Data_AndSupportsAllV20Tables()
    {
        var tempDir = CreateTempDir("mig_v10");
        try
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            // Seed a genuine v1.6.5 (SchemaVersion = 9) database
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (9, '2026-11-29T18:00:00Z');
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
                        AddedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    CREATE TABLE game_notes (
                        id TEXT PRIMARY KEY,
                        game_id TEXT NOT NULL,
                        session_id TEXT NULL,
                        note_text TEXT NOT NULL,
                        screenshot_path TEXT NULL,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );
                    CREATE TABLE play_sessions (
                        id TEXT PRIMARY KEY,
                        game_id TEXT NOT NULL,
                        started_at TEXT NOT NULL,
                        ended_at TEXT NULL,
                        last_heartbeat_at TEXT NULL,
                        duration_seconds INTEGER NOT NULL DEFAULT 0,
                        launch_source TEXT NOT NULL DEFAULT 'MainWindow'
                    );
                    INSERT INTO Games (Id, Title, Platform, DiscoverySource, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, LaunchMethod, TotalPlaytimeSeconds, hide_on_launch_override, AddedUtc, UpdatedUtc)
                    VALUES ('g1', 'Hollow Knight', 1, 'Steam', 'C:\Games\HK', 'c:\games\hk', 'C:\Games\HK\hollow_knight.exe', 'c:\games\hk\hollow_knight.exe', 0, 14400, 1, '2026-10-01T00:00:00Z', '2026-11-29T00:00:00Z');
                    INSERT INTO game_notes (id, game_id, note_text, created_at, updated_at)
                    VALUES ('n1', 'g1', 'At Mantis Lords', '2026-11-28T20:00:00Z', '2026-11-28T20:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // Pre-migration safety backup must exist
            var backups = Directory.GetFiles(paths.DataDirectory, "gameshelf.db.v9_*.bak");
            Assert.NotEmpty(backups);

            await using (var vConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await vConn.OpenAsync();
                await using var vCmd = vConn.CreateCommand();
                vCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                Assert.True(Convert.ToInt32(await vCmd.ExecuteScalarAsync()) >= 10);
            }

            // Preserved v1.6.5 game & note
            var g1 = await repo.GetByIdAsync("g1");
            Assert.NotNull(g1);
            Assert.Equal("Hollow Knight", g1!.Title);
            Assert.Equal(14400, g1.TotalPlaytimeSeconds);
            Assert.Equal(HideOnLaunchOverride.Always, g1.HideOnLaunchOverride);
            Assert.Equal(CompletionStatus.Unset, g1.CompletionStatus);
            Assert.False(g1.IsArchived);

            // Round-trip all v2.0.0 columns & tables
            await repo.SetGameCompletionAsync("g1", CompletionStatus.PlayingNow, playQueueOrder: 1, updateQueueOrder: true);
            await repo.SetGameArchivedAsync("g1", true);
            await repo.SetGameSaveFolderAsync("g1", @"C:\Saves\HK");
            await repo.SetGameInstalledSizeAsync("g1", 9_400_000_000L, DateTime.UtcNow);
            await repo.SetGameThemeAudioPathAsync("g1", @"C:\Music\hk_theme.mp3");
            await repo.SetGameManualMoodTagsAsync("g1", "[\"Story\",\"Action\"]");
            await repo.SetGameLaunchRitualAsync("g1", "{\"IsEnabled\":true}");

            var updated = await repo.GetByIdAsync("g1");
            Assert.Equal(CompletionStatus.PlayingNow, updated!.CompletionStatus);
            Assert.Equal(1, updated.PlayQueueOrder);
            Assert.True(updated.IsArchived);
            Assert.Equal(@"C:\Saves\HK", updated.SaveFolderPath);
            Assert.Equal(9_400_000_000L, updated.InstalledSizeBytes);
            Assert.NotNull(updated.SizeScannedUtc);
            Assert.Equal(@"C:\Music\hk_theme.mp3", updated.ThemeAudioPath);
            Assert.Equal("[\"Story\",\"Action\"]", updated.ManualMoodTagsJson);
            Assert.Equal("{\"IsEnabled\":true}", updated.LaunchRitualJson);

            // Save Vault snapshot CRUD + note linking
            var snap = new SaveSnapshot
            {
                Id = "snap1",
                GameId = "g1",
                ZipPath = Path.Combine(tempDir, "snap1.zip"),
                SizeBytes = 12345,
                FileCount = 3,
                ContentHash = "abc123",
                IsPinned = true,
                Label = "Before Radiance"
            };
            await repo.UpsertSaveSnapshotAsync(snap);
            var snaps = await repo.GetSaveSnapshotsForGameAsync("g1");
            Assert.Single(snaps);
            Assert.True(snaps[0].IsPinned);
            Assert.Equal("Before Radiance", snaps[0].Label);

            // Screenshot CRUD
            await repo.UpsertGameScreenshotAsync(new GameScreenshotEntry
            {
                Id = "shot1",
                GameId = "g1",
                FilePath = Path.Combine(tempDir, "shot1.png"),
                SourceLabel = "Steam",
                IsFavorite = true,
                Width = 1920,
                Height = 1080
            });
            Assert.Single(await repo.GetScreenshotsForGameAsync("g1"));
            Assert.Single(await repo.GetAllFavoriteScreenshotsAsync());

            // Active ritual state CRUD
            await repo.UpsertActiveRitualStateAsync(new ActiveRitualState
            {
                GameId = "g1",
                PreviousPowerPlanGuid = Guid.NewGuid().ToString(),
                PreviousAudioDeviceId = "{0.0.0.00000000}.{test-dev}",
                LaunchedCompanionPids = [4242],
                QuietModeActive = true
            });
            var active = await repo.GetActiveRitualStateAsync("g1");
            Assert.NotNull(active);
            Assert.True(active!.QuietModeActive);
            Assert.Contains(4242, active.LaunchedCompanionPids);
            await repo.DeleteActiveRitualStateAsync("g1");
            Assert.Null(await repo.GetActiveRitualStateAsync("g1"));

            // Memory shrink must execute cleanly without breaking future queries
            await repo.ShrinkMemoryAsync();
            Assert.NotNull(await repo.GetByIdAsync("g1"));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void MemoryHibernationCoordinator_DetachesLazyImages_ClearsCache_NotifiesParticipants_AndRestoresCleanly()
    {
        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("coord_ui");
            Window? hostWindow = null;
            try
            {
                var paths = new AppPaths(tempDir);
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                LazyImage.SetHibernated(false);

                var pngPath = CreateSamplePng(Path.Combine(tempDir, "cover.png"));

                var imgControl = new System.Windows.Controls.Image { Width = 200, Height = 300 };
                hostWindow = new Window
                {
                    Width = 300,
                    Height = 360,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -3200,
                    Top = -3200,
                    ShowInTaskbar = false,
                    Content = imgControl
                };
                hostWindow.Show();

                LazyImage.SetDecodeWidth(imgControl, 200);
                LazyImage.SetSourcePath(imgControl, pngPath);

                WaitUntil(() => imgControl.Source is not null, 2500);
                Assert.NotNull(imgControl.Source);
                Assert.True(imgCache.Count >= 1);

                var participant = new RecordingParticipant();
                using var coordinator = new MemoryHibernationCoordinator(imgCache, repo);
                coordinator.RegisterParticipant(participant);

                var task = coordinator.EnterHibernationAsync(runImmediateTrimForTests: true);
                WaitUntil(() => task.IsCompleted, 3000);
                task.GetAwaiter().GetResult();

                Assert.True(coordinator.IsHibernated);
                Assert.True(LazyImage.IsHibernated);
                Assert.Equal(1, participant.EnterCount);
                Assert.Equal(0, participant.ExitCount);
                Assert.Null(imgControl.Source);
                Assert.Equal(0, imgCache.Count);
                Assert.True(coordinator.LastMetrics.LiveTrackedImagesDetached >= 1);
                Assert.Equal(1, coordinator.LastMetrics.ParticipantsHibernated);

                // Exit hibernation -> visible loaded Image seamlessly re-decodes and participant wakes
                coordinator.ExitHibernation();
                Assert.False(coordinator.IsHibernated);
                Assert.False(LazyImage.IsHibernated);
                Assert.Equal(1, participant.ExitCount);

                WaitUntil(() => imgControl.Source is not null, 2500);
                Assert.NotNull(imgControl.Source);
                Assert.True(imgCache.Count >= 1);
            }
            finally
            {
                LazyImage.SetHibernated(false);
                try { hostWindow?.Close(); } catch { }
                Cleanup(tempDir);
            }
        });
    }

    private sealed class RecordingParticipant : IMemoryHibernationParticipant
    {
        public string ParticipantName => "TestParticipant";
        public int EnterCount { get; private set; }
        public int ExitCount { get; private set; }
        public void OnEnterTrayHibernation() => EnterCount++;
        public void OnExitTrayHibernation() => ExitCount++;
    }
}
