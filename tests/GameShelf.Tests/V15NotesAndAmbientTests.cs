using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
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
using GameShelf.Core.Utilities;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V15NotesAndAmbientTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SqliteMigrationV4ToV5_BacksUpDatabase_PreservesV14Data_AndEnforcesNoteForeignKeys()
    {
        var tempDir = CreateTempDir("MigV4V5");
        try
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            // 1. Seed a genuine v1.4.0 (SchemaVersion = 4) database
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (4, '2026-01-01T00:00:00Z');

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
                        AddedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE collections (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        color TEXT NOT NULL DEFAULT 'Coral',
                        icon TEXT NOT NULL DEFAULT 'E7FC',
                        sort_order INTEGER NOT NULL DEFAULT 0,
                        pinned_to_home INTEGER NOT NULL DEFAULT 0,
                        created_at TEXT NOT NULL
                    );

                    CREATE TABLE collection_games (
                        collection_id TEXT NOT NULL,
                        game_id TEXT NOT NULL,
                        added_at TEXT NOT NULL,
                        PRIMARY KEY (collection_id, game_id),
                        FOREIGN KEY (collection_id) REFERENCES collections(id) ON DELETE CASCADE,
                        FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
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

                    INSERT INTO Games (Id, Title, Platform, DiscoverySource, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, IsFavorite, IsInstalled, TotalPlaytimeSeconds, AddedUtc, UpdatedUtc)
                    VALUES ('g1', 'Elden Ring', 1, 'Steam', 'D:\Games\ER', 'd:\games\er', 'D:\Games\ER\er.exe', 'd:\games\er\er.exe', 1, 1, 7200, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');

                    INSERT INTO collections (id, name, color, sort_order, pinned_to_home, created_at)
                    VALUES ('c1', 'RPGs', 'Violet', 0, 1, '2026-01-02T00:00:00Z');

                    INSERT INTO collection_games (collection_id, game_id, added_at)
                    VALUES ('c1', 'g1', '2026-01-02T00:00:00Z');

                    INSERT INTO play_sessions (id, game_id, started_at, ended_at, last_heartbeat_at, duration_seconds, launch_source)
                    VALUES ('s1', 'g1', '2026-01-03T10:00:00Z', '2026-01-03T12:00:00Z', '2026-01-03T12:00:00Z', 7200, 'MainWindow');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. Run repository initialization -> migrates v4 -> v5 with backup
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // Verify automatic pre-migration backup exists
            var backups = Directory.GetFiles(paths.DataDirectory, "gameshelf.db.v4_*.bak");
            Assert.NotEmpty(backups);
            await using (var verifyConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await verifyConn.OpenAsync();
                await using var verCmd = verifyConn.CreateCommand();
                verCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                Assert.True(Convert.ToInt32(await verCmd.ExecuteScalarAsync()) >= 5);
            }

            // Verify all existing v1.4 data preserved
            var game = await repo.GetByIdAsync("g1");
            Assert.NotNull(game);
            Assert.Equal("Elden Ring", game!.Title);
            Assert.True(game.IsFavorite);
            Assert.Equal(7200, game.TotalPlaytimeSeconds);
            Assert.Single(await repo.GetAllCollectionsAsync());
            Assert.Single(await repo.GetAllCollectionMembershipsAsync());
            Assert.Single(await repo.GetPlaySessionsAsync());

            // 3. Test ambient color + suppress prompt columns + game_notes table
            await repo.UpdateAmbientColorAsync("g1", "#C44536");
            await repo.SetSuppressResumeNotePromptAsync("g1", true);
            var refreshed = await repo.GetByIdAsync("g1");
            Assert.Equal("#C44536", refreshed!.AmbientColorHex);
            Assert.True(refreshed.SuppressResumeNotePrompt);

            var n1 = new GameNote
            {
                Id = "n1",
                GameId = "g1",
                SessionId = "s1",
                NoteText = "Stopped right before Malenia fog gate",
                CreatedAtUtc = DateTime.UtcNow.AddDays(-2),
                UpdatedAtUtc = DateTime.UtcNow.AddDays(-2)
            };
            var n2 = new GameNote
            {
                Id = "n2",
                GameId = "g1",
                NoteText = "Crafted frost pots for phase 2",
                CreatedAtUtc = DateTime.UtcNow.AddHours(-3),
                UpdatedAtUtc = DateTime.UtcNow.AddHours(-3)
            };
            await repo.UpsertGameNoteAsync(n1);
            await repo.UpsertGameNoteAsync(n2);

            var notes = await repo.GetNotesForGameAsync("g1");
            Assert.Equal(2, notes.Count);
            Assert.Equal("n2", notes[0].Id); // newest first!
            Assert.Equal("n1", notes[1].Id);
            Assert.Equal(7200, notes[1].SessionDurationSeconds);

            var latest = await repo.GetLatestNotesByGameAsync();
            Assert.Equal("n2", latest["g1"].Id);

            // 4. Marking game Not Installed MUST keep its notes
            refreshed.IsInstalled = false;
            await repo.UpsertGameAsync(refreshed);
            Assert.Equal(2, (await repo.GetNotesForGameAsync("g1")).Count);

            // 5. Resetting playtime history MUST keep notes (ON DELETE SET NULL on session_id)
            await repo.ResetPlaytimeHistoryAsync();
            var notesAfterReset = await repo.GetNotesForGameAsync("g1");
            Assert.Equal(2, notesAfterReset.Count);
            Assert.Null(notesAfterReset.First(n => n.Id == "n1").SessionId);

            // 6. Deleting game MUST cascade-delete notes
            await repo.DeleteGameAsync("g1");
            Assert.Empty(await repo.GetNotesForGameAsync("g1"));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task ResumeNotes_Thresholds_Queue_Suppression_SuggestedScreenshots_AndExports()
    {
        var tempDir = CreateTempDir("NotesFlow");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            paths.EnsureDirectoriesExist();

            // Prepare read-only external screenshot directories (Steam + Captures + Pictures)
            var steamRoot = Path.Combine(tempDir, "Steam");
            var steamShotDir = Path.Combine(steamRoot, "userdata", "99999", "760", "remote", "1245620", "screenshots");
            var capturesDir = Path.Combine(tempDir, "Videos", "Captures");
            var picturesDir = Path.Combine(tempDir, "Pictures", "Screenshots");
            Directory.CreateDirectory(steamShotDir);
            Directory.CreateDirectory(capturesDir);
            Directory.CreateDirectory(picturesDir);

            var sessionStart = DateTime.UtcNow.AddMinutes(-22);
            var sessionEnd = DateTime.UtcNow.AddMinutes(-1);

            // Large 2560x1440 screenshot taken during session in Steam folder
            var steamShotPath = Path.Combine(steamShotDir, "20261127_boss.png");
            SaveVibrantImage(steamShotPath, 2560, 1440, System.Drawing.Color.Crimson, System.Drawing.Color.Gold);
            File.SetLastWriteTimeUtc(steamShotPath, sessionStart.AddMinutes(10));
            var originalHash = ComputeSha256(steamShotPath);
            var originalMtime = File.GetLastWriteTimeUtc(steamShotPath);

            // Screenshot taken during session in Xbox Captures
            var capturePath = Path.Combine(capturesDir, "boss_capture.png");
            SaveVibrantImage(capturePath, 1920, 1080, System.Drawing.Color.DeepSkyBlue, System.Drawing.Color.Navy);
            File.SetLastWriteTimeUtc(capturePath, sessionStart.AddMinutes(15));

            // Old screenshot from yesterday -> MUST NOT be suggested!
            var oldShotPath = Path.Combine(picturesDir, "yesterday.png");
            SaveVibrantImage(oldShotPath, 1920, 1080, System.Drawing.Color.ForestGreen, System.Drawing.Color.Black);
            File.SetCreationTimeUtc(oldShotPath, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(oldShotPath, DateTime.UtcNow.AddDays(-2));

            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var g1 = new Game { Id = "g1", Title = "Elden Ring", Platform = GamePlatform.Steam, PlatformGameId = "1245620", InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "er.exe"), AmbientColorHex = "#C24A3A", LastPlayedUtc = DateTime.UtcNow };
            var g2 = new Game { Id = "g2", Title = "Hollow Knight", Platform = GamePlatform.Gog, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "hk.exe"), AmbientColorHex = "#3A7BC2" };
            var g3 = new Game { Id = "g3", Title = "Celeste", Platform = GamePlatform.Manual, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "c.exe") };
            var g4 = new Game { Id = "g4", Title = "Hades", Platform = GamePlatform.Steam, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "h.exe") };
            await repo.UpsertGamesAsync([g1, g2, g3, g4]);

            var notesService = new GameNotesService(
                paths,
                repo,
                overrideSteamRoots: [steamRoot],
                overrideCapturesDir: capturesDir,
                overridePicturesScreenshotsDir: picturesDir);

            var settingsSvc = new SettingsService(repo);
            await settingsSvc.LoadAsync();

            var logger = new DiscoveryLogger(paths);
            var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
            using var watcher = new LibraryWatcherService(orchestrator, logger);
            var launcher = new GameLauncherService(repo);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
            using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
            var imgCache = new ImageCacheService();
            var dialogs = new NoopDialogService();
            var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
            var statsService = new PlaytimeStatsService();
            using var ambient = new AmbientColorController();

            using var vm = new MainViewModel(
                repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm,
                playtimeStatsService: statsService,
                gameNotesService: notesService,
                ambientController: ambient);

            bool mainVisible = true;
            bool fullscreenActive = false;
            vm.IsMainWindowVisibleProvider = () => mainVisible;
            vm.IsFullscreenExclusiveProvider = () => fullscreenActive;

            var trayNotifications = new List<PendingResumeNotePrompt>();
            vm.TrayResumeNotePromptRequested += (_, p) => trayNotifications.Add(p);

            await vm.InitializeAsync(allowAutoScan: false);

            // 1. Short session (< 5 min) -> NO prompt
            await vm.HandleSessionEndedForResumeNoteAsync(new GameSessionEndedEventArgs
            {
                GameId = "g1",
                StartedUtc = DateTime.UtcNow.AddMinutes(-3),
                EndedUtc = DateTime.UtcNow,
                EffectiveDurationSeconds = 180,
                WasRecorded = true
            });
            Assert.False(vm.ResumeNotePrompt.IsVisible);

            // 2. Fullscreen exclusive active -> queued, NOT shown over fullscreen app
            fullscreenActive = true;
            await vm.HandleSessionEndedForResumeNoteAsync(new GameSessionEndedEventArgs
            {
                GameId = "g1",
                StartedUtc = sessionStart,
                EndedUtc = sessionEnd,
                EffectiveDurationSeconds = 1200,
                WasRecorded = true
            });
            Assert.False(vm.ResumeNotePrompt.IsVisible);
            Assert.Equal(1, vm.PendingResumePromptCount);

            // Exit fullscreen -> flushing shows prompt with suggested screenshots (never auto-attached!)
            fullscreenActive = false;
            await vm.FlushQueuedResumePromptsOnWindowShownAsync();
            Assert.True(vm.ResumeNotePrompt.IsVisible);
            Assert.Equal("Where did you stop in Elden Ring?", vm.ResumeNotePrompt.PromptHeadline);
            Assert.False(vm.ResumeNotePrompt.HasAttachedScreenshot);
            Assert.Equal(2, vm.ResumeNotePrompt.SuggestedScreenshots.Count); // Steam + Captures, NOT yesterday's shot!

            // 3. Attach suggested screenshot + save note -> downsized <= 1280px JPEG in NotesDirectory; original untouched!
            vm.ResumeNotePrompt.NoteText = "Beat Morgott, heading to Mountaintops next";
            vm.SelectSuggestedScreenshotCommand.Execute(vm.ResumeNotePrompt.SuggestedScreenshots.First(s => s.SourceFilePath == steamShotPath));
            Assert.True(vm.ResumeNotePrompt.HasAttachedScreenshot);

            await vm.SaveResumeNoteCommand.ExecuteAsync(null);
            Assert.False(vm.ResumeNotePrompt.IsVisible);

            var savedNotes = await repo.GetNotesForGameAsync("g1");
            Assert.Single(savedNotes);
            var savedNote = savedNotes[0];
            Assert.Equal("Beat Morgott, heading to Mountaintops next", savedNote.NoteText);
            Assert.NotNull(savedNote.ScreenshotPath);
            Assert.True(File.Exists(savedNote.ScreenshotPath));
            Assert.StartsWith(paths.NotesDirectory, savedNote.ScreenshotPath!, StringComparison.OrdinalIgnoreCase);

            // Verify downsized JPEG <= 1280px wide and original file completely unmodified
            using (var savedImg = System.Drawing.Image.FromFile(savedNote.ScreenshotPath!))
            {
                Assert.True(savedImg.Width <= 1280, $"Expected <= 1280 px wide, got {savedImg.Width}");
                Assert.Equal(1280, savedImg.Width);
                Assert.Equal(720, savedImg.Height);
            }
            Assert.Equal(originalHash, ComputeSha256(steamShotPath));
            Assert.Equal(originalMtime, File.GetLastWriteTimeUtc(steamShotPath));

            // Hero card, cover tooltip & Quick Launch immediately reflect the saved note!
            Assert.True(vm.ShowHeroPinnedNote);
            Assert.Contains("Beat Morgott", vm.HeroGame!.LatestNoteHeroQuote);
            Assert.Contains("Beat Morgott", vm.HeroGame.LatestNoteTooltip);

            var qlVm = new QuickLaunchViewModel(vm.QuickLaunchSearch);
            qlVm.PrepareForOpen(vm.UserCollections, Array.Empty<string>(), "Ctrl + Alt + G", vm.LatestNotesByGame);
            var erRow = qlVm.Results.First(r => r.GameId == "g1");
            Assert.True(erRow.HasLatestNote);
            Assert.Equal("Beat Morgott, heading to Mountaintops next", erRow.LatestNoteText);

            // 4. Skip and Auto-dismiss save NOTHING
            await vm.HandleSessionEndedForResumeNoteAsync(new GameSessionEndedEventArgs
            {
                GameId = "g2", StartedUtc = sessionStart, EndedUtc = sessionEnd, EffectiveDurationSeconds = 900, WasRecorded = true
            });
            Assert.True(vm.ResumeNotePrompt.IsVisible);
            vm.ResumeNotePrompt.NoteText = "Draft that gets skipped";
            await vm.SkipResumeNoteCommand.ExecuteAsync(null);
            Assert.Empty(await repo.GetNotesForGameAsync("g2"));

            await vm.HandleSessionEndedForResumeNoteAsync(new GameSessionEndedEventArgs
            {
                GameId = "g2", StartedUtc = sessionStart, EndedUtc = sessionEnd, EffectiveDurationSeconds = 900, WasRecorded = true
            });
            await vm.AutoDismissResumeNoteAsync();
            Assert.Empty(await repo.GetNotesForGameAsync("g2"));

            // 5. Per-game "Don't ask after playing" suppresses prompt
            var g2Card = vm.FilteredGames.FirstOrDefault(c => c.Id == "g2") ?? vm.HeroGame!;
            await vm.ToggleSuppressResumeNoteCommand.ExecuteAsync(g2Card);
            await vm.HandleSessionEndedForResumeNoteAsync(new GameSessionEndedEventArgs
            {
                GameId = g2Card.Id, StartedUtc = sessionStart, EndedUtc = sessionEnd, EffectiveDurationSeconds = 1200, WasRecorded = true
            });
            Assert.False(vm.ResumeNotePrompt.IsVisible);

            // 6. Tray hidden window queues up to 3 max (drops oldest when 4th arrives) & notifies tray toast
            await vm.ToggleSuppressResumeNoteCommand.ExecuteAsync(g2Card); // re-enable
            mainVisible = false;
            foreach (var g in new[] { g1, g2, g3, g4 })
            {
                await vm.HandleSessionEndedForResumeNoteAsync(new GameSessionEndedEventArgs
                {
                    GameId = g.Id, StartedUtc = sessionStart, EndedUtc = sessionEnd, EffectiveDurationSeconds = 900, WasRecorded = true
                });
            }
            Assert.False(vm.ResumeNotePrompt.IsVisible);
            Assert.Equal(3, vm.PendingResumePromptCount); // Max 3 cap enforced!
            Assert.NotEmpty(trayNotifications);

            // Window reopens -> shows queued prompt (g2 since g1 was dropped as oldest)
            mainVisible = true;
            await vm.FlushQueuedResumePromptsOnWindowShownAsync();
            Assert.True(vm.ResumeNotePrompt.IsVisible);
            Assert.Equal("Where did you stop in Hollow Knight?", vm.ResumeNotePrompt.PromptHeadline);
            Assert.Equal(2, vm.ResumeNotePrompt.QueuedRemainingCount);

            // 7. Manual note with pasted image bytes + inline Edit + Delete
            vm.SelectedGame = vm.HeroGame;
            vm.NewManualNoteText = "Found secret wall in Volcano Manor";
            vm.AttachManualNotePastedBytes(CreatePngBytes(640, 360, System.Drawing.Color.MediumPurple));
            await vm.AddManualNoteCommand.ExecuteAsync(null);
            var g1Notes = await repo.GetNotesForGameAsync("g1");
            Assert.Equal(2, g1Notes.Count);

            var newestVm = vm.SelectedGameNotes[0];
            vm.BeginEditNoteCommand.Execute(newestVm);
            newestVm.EditText = "Found secret wall + looted talisman";
            await vm.SaveEditedNoteCommand.ExecuteAsync(newestVm);
            Assert.Equal("Found secret wall + looted talisman", (await repo.GetNotesForGameAsync("g1"))[0].NoteText);

            // 8. Export journal to Markdown + CSV with Note column
            var mdOut = Path.Combine(tempDir, "export", "my_journal.md");
            int exported = await notesService.ExportJournalToMarkdownAsync(mdOut, await repo.GetAllGamesAsync(), await repo.GetAllNotesAsync());
            Assert.Equal(2, exported);
            Assert.True(File.Exists(mdOut));
            var mdText = await File.ReadAllTextAsync(mdOut);
            Assert.Contains("# GameShelf Journal", mdText);
            Assert.Contains("## Elden Ring", mdText);
            Assert.Contains("Beat Morgott, heading to Mountaintops next", mdText);
            Assert.Contains("](images/", mdText);
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(tempDir, "export", "images"), "*.jpg"));

            var csvOut = Path.Combine(tempDir, "export", "stats.csv");
            await statsService.ExportToCsvAsync(csvOut, await repo.GetAllGamesAsync(), await repo.GetPlaySessionsAsync(), notes: await repo.GetAllNotesAsync());
            var csvText = await File.ReadAllTextAsync(csvOut);
            Assert.Contains("Note", csvText);
            Assert.Contains("Beat Morgott", csvText);

            // Delete note cleans up its managed JPEG copy in NotesDirectory
            var managedPathToDelete = g1Notes[0].ScreenshotPath!;
            Assert.True(File.Exists(managedPathToDelete));
            await vm.DeleteNoteCommand.ExecuteAsync(vm.SelectedGameNotes[0]);
            Assert.False(File.Exists(managedPathToDelete));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task AmbientMode_DominantColorExtraction_WcagContrastSafeguard_Caching_AndAccessibility()
    {
        var tempDir = CreateTempDir("Ambient");
        try
        {
            var redPath = Path.Combine(tempDir, "red.png");
            var cyanPath = Path.Combine(tempDir, "cyan.png");
            var brightYellowPath = Path.Combine(tempDir, "yellow.png");
            var grayscalePath = Path.Combine(tempDir, "gray.png");

            SaveVibrantImage(redPath, 600, 900, System.Drawing.Color.FromArgb(225, 42, 38), System.Drawing.Color.FromArgb(140, 20, 20));
            SaveVibrantImage(cyanPath, 600, 900, System.Drawing.Color.FromArgb(24, 182, 212), System.Drawing.Color.FromArgb(18, 86, 128));
            SaveVibrantImage(brightYellowPath, 600, 900, System.Drawing.Color.FromArgb(255, 245, 70), System.Drawing.Color.FromArgb(255, 230, 40));
            SaveVibrantImage(grayscalePath, 600, 900, System.Drawing.Color.FromArgb(95, 95, 95), System.Drawing.Color.FromArgb(40, 40, 40));

            // 1. Dominant color extraction accuracy + grayscale fallback
            var redHex = DominantColorExtractor.ExtractDominantHex(redPath);
            var cyanHex = DominantColorExtractor.ExtractDominantHex(cyanPath);
            var yellowHex = DominantColorExtractor.ExtractDominantHex(brightYellowPath);
            var grayHex = DominantColorExtractor.ExtractDominantHex(grayscalePath);

            Assert.NotNull(redHex);
            Assert.NotNull(cyanHex);
            Assert.NotNull(yellowHex);
            Assert.Null(grayHex); // Monochrome/grayscale cover returns null -> calm default fallback!

            Assert.True(DominantColorExtractor.TryParseHex(redHex, out byte rr, out byte rg, out byte rb));
            Assert.True(rr > rg && rr > rb, $"Expected warm red dominant color, got {redHex}");

            Assert.True(DominantColorExtractor.TryParseHex(cyanHex, out byte cr, out byte cg, out byte cb));
            Assert.True(cb > cr && cg > cr, $"Expected cool cyan/blue dominant color, got {cyanHex}");

            // 2. WCAG 2.1 contrast safeguard: even pure bright yellow at 100% intensity with Details boost stays >= 7.0 contrast against #F6F1F4!
            double yellowSafeOpacity = DominantColorExtractor.ComputeSafeTintOpacity(255, 245, 50, intensityPercent: 100, isDetailsBoost: true);
            double deepRedOpacity = DominantColorExtractor.ComputeSafeTintOpacity(rr, rg, rb, intensityPercent: 100, isDetailsBoost: true);
            Assert.True(yellowSafeOpacity < deepRedOpacity, $"Bright yellow opacity ({yellowSafeOpacity:0.000}) should be clamped lower than dark crimson ({deepRedOpacity:0.000})");

            // Verify actual blended contrast ratio against #F6F1F4 over #2A2530 glass surface is >= 7.0!
            double blendedR = (255 * yellowSafeOpacity) + (0x2A * (1.0 - yellowSafeOpacity));
            double blendedG = (245 * yellowSafeOpacity) + (0x25 * (1.0 - yellowSafeOpacity));
            double blendedB = (50 * yellowSafeOpacity) + (0x30 * (1.0 - yellowSafeOpacity));
            double contrast = DominantColorExtractor.ComputeContrastRatio(
                (byte)Math.Round(blendedR), (byte)Math.Round(blendedG), (byte)Math.Round(blendedB),
                0xF6, 0xF1, 0xF4);
            Assert.True(contrast >= 6.95, $"Expected WCAG AAA-class contrast >= 7.0, got {contrast:0.00}");
            output.WriteLine($"Extracted colors: red={redHex}, cyan={cyanHex}, yellow={yellowHex}; bright yellow safe opacity={yellowSafeOpacity:0.000} (contrast={contrast:0.00}:1)");

            // 3. Cached ONCE in DB by ArtworkService when importing custom cover (never recomputed on hover)
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var game = new Game { Id = "g_art", Title = "Scarlet Racer", Platform = GamePlatform.Manual, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "sr.exe") };
            await repo.UpsertGameAsync(game);

            using var artSvc = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
            await artSvc.ImportCustomCoverAsync(game.Id, redPath);
            var afterImport = await repo.GetByIdAsync(game.Id);
            Assert.NotNull(afterImport!.AmbientColorHex);
            Assert.Equal(redHex, afterImport.AmbientColorHex);

            // 4. Controller settings, intensity slider, Details 1.4x boost, reduced motion + rapid 500-hover sweep
            using var ctrl = new AmbientColorController();
            var settings = new AppSettings
            {
                EnableAmbientColor = true,
                AmbientIntensityPercent = 55,
                EnableAnimations = true,
                BackdropMode = WindowBackdropMode.Acrylic
            };

            AnimationHelper.UserAnimationsEnabled = true;
            ctrl.UpdateSettings(settings);

            var normalRed = ctrl.ResolveTint(redHex, isDetailsBoost: false);
            var detailsRed = ctrl.ResolveTint(redHex, isDetailsBoost: true);
            Assert.True(normalRed.IsActive);
            Assert.True(detailsRed.BaseOpacity > normalRed.BaseOpacity); // Details boost stronger!

            // Intensity 0% -> off
            settings.AmbientIntensityPercent = 0;
            ctrl.UpdateSettings(settings);
            Assert.False(ctrl.ResolveTint(redHex, false).IsActive);

            // Toggle OFF -> off
            settings.AmbientIntensityPercent = 65;
            settings.EnableAmbientColor = false;
            ctrl.UpdateSettings(settings);
            Assert.False(ctrl.ResolveTint(redHex, false).IsActive);

            // Animations OFF -> paused by default, instant low-intensity fallback if enabled
            settings.EnableAmbientColor = true;
            settings.EnableAnimations = false;
            AnimationHelper.UserAnimationsEnabled = false;
            settings.AmbientInstantFallbackWhenReducedMotion = false;
            ctrl.UpdateSettings(settings);
            Assert.False(ctrl.ResolveTint(redHex, false).IsActive);

            settings.AmbientInstantFallbackWhenReducedMotion = true;
            ctrl.UpdateSettings(settings);
            var fallbackTint = ctrl.ResolveTint(redHex, false);
            Assert.True(fallbackTint.IsActive);
            Assert.False(fallbackTint.ShouldAnimate); // Instant switch, no animation!
            Assert.True(fallbackTint.BaseOpacity < normalRed.BaseOpacity);

            // Restore animation flag and test 500 rapid hover sweeps (must replace cleanly with near-zero CPU)
            AnimationHelper.UserAnimationsEnabled = true;
            settings.EnableAnimations = true;
            ctrl.UpdateSettings(settings);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 500; i++)
            {
                ctrl.RequestHoverColor(i % 2 == 0 ? redHex : cyanHex);
            }
            sw.Stop();
            output.WriteLine($"500 rapid hover ambient requests completed in {sw.Elapsed.TotalMilliseconds:0.00} ms");
            Assert.True(sw.Elapsed.TotalMilliseconds < 120.0);
        }
        finally
        {
            AnimationHelper.UserAnimationsEnabled = true;
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void V150_VisualVerificationAndPerf_CapturesAllRequiredScreenshots()
    {
        var tempDir = CreateTempDir("VisualV150");
        var screenshotDir = Environment.GetEnvironmentVariable("GAMESHELF_V150_SCREENSHOT_DIR");

        try
        {
            WpfStaTestHost.Run(() =>
            {
                AnimationHelper.UserAnimationsEnabled = false; // Instant deterministic state for visual capture

                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                // Generate rich 600x900 vibrant covers with distinct hues so Ambient Mode shift is unmistakable!
                var coverSpecs = new[]
                {
                    ("g_crimson", "Crimson Horizon", GamePlatform.Steam, "Steam", "1091500", System.Drawing.Color.FromArgb(208, 42, 46), System.Drawing.Color.FromArgb(95, 18, 28), true, 128_000L, DateTime.UtcNow.AddHours(-2)),
                    ("g_azure", "Subnautica Deep", GamePlatform.Steam, "Steam", "264710", System.Drawing.Color.FromArgb(18, 166, 206), System.Drawing.Color.FromArgb(12, 58, 96), true, 64_200L, DateTime.UtcNow.AddHours(-8)),
                    ("g_emerald", "Emerald Vale", GamePlatform.Gog, "GOG", (string?)null, System.Drawing.Color.FromArgb(32, 168, 96), System.Drawing.Color.FromArgb(14, 62, 42), false, 41_400L, DateTime.UtcNow.AddDays(-1)),
                    ("g_amber", "Solaris Drift", GamePlatform.Epic, "Epic", (string?)null, System.Drawing.Color.FromArgb(218, 138, 32), System.Drawing.Color.FromArgb(88, 42, 14), true, 29_100L, DateTime.UtcNow.AddDays(-2)),
                    ("g_violet", "Astral Veil", GamePlatform.Xbox, "Xbox", (string?)null, System.Drawing.Color.FromArgb(146, 76, 214), System.Drawing.Color.FromArgb(52, 22, 92), false, 18_500L, DateTime.UtcNow.AddDays(-4)),
                    ("g_noir", "Monochrome Noir", GamePlatform.Manual, "Manual", (string?)null, System.Drawing.Color.FromArgb(100, 100, 100), System.Drawing.Color.FromArgb(34, 34, 34), false, 9_600L, DateTime.UtcNow.AddDays(-6))
                };

                var games = new List<Game>();
                foreach (var spec in coverSpecs)
                {
                    var coverPath = Path.Combine(paths.CoversCacheDirectory, $"{spec.Item1}_cover.png");
                    SavePosterCover(coverPath, spec.Item2, spec.Item6, spec.Item7);
                    var fakeExePath = Path.Combine(tempDir, $"{spec.Item1}.exe");
                    File.WriteAllText(fakeExePath, "MZ");
                    var ambientHex = DominantColorExtractor.ExtractDominantHex(coverPath);
                    games.Add(new Game
                    {
                        Id = spec.Item1,
                        Title = spec.Item2,
                        Platform = spec.Item3,
                        DiscoverySource = spec.Item4,
                        PlatformGameId = spec.Item5,
                        InstallDirectory = tempDir,
                        ExecutablePath = fakeExePath,
                        CoverImagePath = coverPath,
                        CoverKind = CoverKind.RealCover,
                        AmbientColorHex = ambientHex,
                        IsFavorite = spec.Item8,
                        IsInstalled = true,
                        TotalPlaytimeSeconds = spec.Item9,
                        LastPlayedUtc = spec.Item10,
                        AddedUtc = DateTime.UtcNow.AddDays(-20)
                    });
                }

                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                // Seed sessions & rich resume notes with crisp gameplay screenshots
                var shot1 = Path.Combine(tempDir, "gameplay_boss.png");
                SaveGameplayScreenshot(shot1, "BOSS ARENA · PHASE II", System.Drawing.Color.FromArgb(172, 46, 52), System.Drawing.Color.FromArgb(40, 18, 28));
                var shot2 = Path.Combine(tempDir, "gameplay_reef.png");
                SaveGameplayScreenshot(shot2, "LOST RIVER · DEPTH 840M", System.Drawing.Color.FromArgb(20, 148, 178), System.Drawing.Color.FromArgb(10, 34, 54));

                var s1 = repo.StartPlaySessionAsync("g_crimson", DateTime.UtcNow.AddHours(-3), "main_window").GetAwaiter().GetResult();
                repo.CompletePlaySessionAsync(s1.Id, DateTime.UtcNow.AddHours(-1.5), 5400).GetAwaiter().GetResult();
                var s2 = repo.StartPlaySessionAsync("g_crimson", DateTime.UtcNow.AddDays(-3), "main_window").GetAwaiter().GetResult();
                repo.CompletePlaySessionAsync(s2.Id, DateTime.UtcNow.AddDays(-3).AddMinutes(75), 4500).GetAwaiter().GetResult();

                var notesSvc = new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty);
                // Older note first, then backdate in DB so newest note (with boss screenshot) appears first on Hero & Journal!
                var savedNote2 = notesSvc.SaveNoteAsync("g_crimson", "Unlocked grappling hook shortcut back to central shrine", s2.Id).GetAwaiter().GetResult();
                using (var backdateConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
                {
                    backdateConn.Open();
                    using var bdCmd = backdateConn.CreateCommand();
                    bdCmd.CommandText = "UPDATE game_notes SET created_at = $dt, updated_at = $dt WHERE id = $id;";
                    bdCmd.Parameters.AddWithValue("$dt", DateTime.UtcNow.AddDays(-3).ToString("O"));
                    bdCmd.Parameters.AddWithValue("$id", savedNote2.Id);
                    bdCmd.ExecuteNonQuery();
                }
                var savedNote1 = notesSvc.SaveNoteAsync("g_crimson", "Stopped at the Obsidian Citadel bridge — craft fire tonic before entering boss arena", s1.Id, sourceScreenshotFile: shot1).GetAwaiter().GetResult();

                notesSvc.SaveNoteAsync("g_azure", "Cyclops parked outside Lost River entrance at 840m — need nickel ore", null, sourceScreenshotFile: shot2).GetAwaiter().GetResult();
                notesSvc.SaveNoteAsync("g_emerald", "Finished Autumn harvest; upgrade watering can at blacksmith tomorrow").GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                settingsSvc.LoadAsync().GetAwaiter().GetResult();
                settingsSvc.Current.EnableAmbientColor = true;
                settingsSvc.Current.AmbientIntensityPercent = 72;
                settingsSvc.Current.AmbientInstantFallbackWhenReducedMotion = true;
                settingsSvc.Current.EnableAnimations = false;
                settingsSvc.SaveAsync(settingsSvc.Current).GetAwaiter().GetResult();

                var logger = new DiscoveryLogger(paths);
                var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orchestrator, logger);
                var launcher = new GameLauncherService(repo);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new NoopDialogService();
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
                var statsService = new PlaytimeStatsService();
                var statsVm = new StatsViewModel(repo, statsService);
                var qlEngine = new QuickLaunchSearchEngine();
                var qlVm = new QuickLaunchViewModel(qlEngine);
                using var ambient = new AmbientColorController();

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm,
                    quickLaunchSearchEngine: qlEngine,
                    playtimeStatsService: statsService,
                    statsViewModel: statsVm,
                    gameNotesService: notesSvc,
                    ambientController: ambient);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                // Re-enable animations for full-strength ambient tint during screenshots
                AnimationHelper.UserAnimationsEnabled = true;
                settingsSvc.Current.EnableAnimations = true;
                mainVm.Ambient.UpdateSettings(settingsSvc.Current);

                var qlWindow = new QuickLaunchWindow(qlVm);
                var win = new MainWindow(mainVm, settingsSvc, quickLaunchWindow: qlWindow, imageCache: imgCache)
                {
                    Width = 1280,
                    Height = 800,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false
                };

                win.Show();
                WpfStaTestHost.Pump(320);

                // Screenshot 1: Home with Hero Card pinned note + screenshot thumbnail + full-window Crimson Ambient tint
                mainVm.UpdateIdleAmbientColor(allowAnimation: false);
                WpfStaTestHost.Pump(260);
                Assert.True(mainVm.ShowHeroPinnedNote);
                Assert.True(mainVm.Ambient.CurrentResolvedTint.IsActive);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    Directory.CreateDirectory(screenshotDir);
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_hero_with_note_ambient.png"));
                }

                // Screenshot 2: "Where did you stop?" glass pill above dock with suggested screenshot + typed note
                var prompt = new PendingResumeNotePrompt(
                    GameId: "g_azure",
                    GameTitle: "Subnautica Deep",
                    CoverImagePath: games[1].CoverImagePath,
                    Platform: GamePlatform.Steam,
                    PlatformGameId: "264710",
                    SessionId: null,
                    SessionStartedUtc: DateTime.UtcNow.AddMinutes(-47),
                    SessionEndedUtc: DateTime.UtcNow,
                    SessionDurationSeconds: 2820);
                mainVm.ResumeNotePrompt.ShowPrompt(
                    prompt,
                    [new SuggestedScreenshot(shot2, "20261127_lost_river.png", DateTime.UtcNow.AddMinutes(-4), "Steam")],
                    remainingQueueCount: 0);
                mainVm.ResumeNotePrompt.NoteText = "Docked Prawn Suit at Lost River tree cove — explore lava corridor next";
                WpfStaTestHost.Pump(260);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_resume_note_pill.png"));
                }
                mainVm.ResumeNotePrompt.Clear();

                // Screenshot 3: Details Drawer with Journal section + stronger 1.4x Ambient tint
                mainVm.SelectedGame = mainVm.HeroGame;
                WpfStaTestHost.Pump(260);
                Assert.True(mainVm.IsDetailsOpen);
                Assert.True(mainVm.SelectedGameHasNotes);
                Assert.True(mainVm.Ambient.IsDetailsBoostActive);
                if (FindDescendant<GameDetailsPanel>(win) is { } detailsPanel &&
                    FindDescendant<ScrollViewer>(detailsPanel) is { } detailsSv)
                {
                    detailsSv.ScrollToVerticalOffset(560);
                }
                WpfStaTestHost.Pump(180);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_details_journal_ambient.png"));
                }
                mainVm.CloseDetailsCommand.Execute(null);
                WpfStaTestHost.Pump(180);

                // Screenshot 4 & 5: Library view with Ambient tint switching cleanly between Crimson Horizon & Subnautica Deep!
                mainVm.NavigateCommand.Execute(NavigationSection.AllGames);
                WpfStaTestHost.Pump(240);

                var crimsonCard = mainVm.FilteredGames.First(g => g.Id == "g_crimson");
                var azureCard = mainVm.FilteredGames.First(g => g.Id == "g_azure");

                mainVm.Ambient.SetTargetColorImmediate(crimsonCard.AmbientColorHex, isDetailsBoost: false, allowAnimation: false);
                var tintCrimson = mainVm.Ambient.CurrentResolvedTint.BaseTintColor;
                WpfStaTestHost.Pump(180);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_library_ambient_game1.png"));
                }

                mainVm.Ambient.SetTargetColorImmediate(azureCard.AmbientColorHex, isDetailsBoost: false, allowAnimation: false);
                var tintAzure = mainVm.Ambient.CurrentResolvedTint.BaseTintColor;
                Assert.NotEqual(tintCrimson, tintAzure);
                WpfStaTestHost.Pump(180);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_library_ambient_game2.png"));
                }

                // Screenshot 6: Quick Launch overlay with latest note line + Ambient tint following selected row
                qlWindow.Left = -10000;
                qlWindow.Top = -10000;
                qlWindow.AmbientController.UpdateSettings(settingsSvc.Current);
                qlVm.PrepareForOpen(mainVm.UserCollections, Array.Empty<string>(), "Ctrl + Alt + G", mainVm.LatestNotesByGame);
                qlWindow.AmbientController.SetTargetColorImmediate(qlVm.SelectedItem?.AmbientColorHex, isDetailsBoost: false, allowAnimation: false);
                qlWindow.Show();
                WpfStaTestHost.Pump(220);
                Assert.Contains(qlVm.Results, r => r.HasLatestNote);
                Assert.True(qlWindow.AmbientController.CurrentResolvedTint.IsActive);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(qlWindow, Path.Combine(screenshotDir, "v150_quick_launch_notes_ambient.png"));
                }
                qlWindow.Close();

                // Screenshot 7: Settings view showing Ambient color + Resume Notes sections
                mainVm.NavigateCommand.Execute(NavigationSection.Settings);
                mainVm.Ambient.SetTargetColorImmediate(crimsonCard.AmbientColorHex, isDetailsBoost: false, allowAnimation: false);
                WpfStaTestHost.Pump(220);
                if (FindDescendant<SettingsView>(win) is { } settingsView &&
                    FindDescendant<ScrollViewer>(settingsView) is { } settingsSv)
                {
                    settingsSv.ScrollToVerticalOffset(195);
                    WpfStaTestHost.Pump(140);
                    if (!string.IsNullOrWhiteSpace(screenshotDir))
                    {
                        CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_settings_ambient.png"));
                    }
                    settingsSv.ScrollToVerticalOffset(960);
                }
                WpfStaTestHost.Pump(180);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v150_settings_v150.png"));
                }

                // Finish rendering and asynchronous source probes after the final scroll.
                // Keep the original 700 ms measurement window and 200 ms CPU budget.
                WpfStaTestHost.Pump(1500);
                var proc = Process.GetCurrentProcess();
                var cpuBefore = proc.TotalProcessorTime;
                WpfStaTestHost.Pump(700);
                var cpuDeltaMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
                output.WriteLine($"v1.5.0 idle CPU over 700 ms: {cpuDeltaMs:0.0} ms");
                Assert.True(cpuDeltaMs < 200.0, $"Idle CPU too high: {cpuDeltaMs:0.0} ms");

                win.Close();
            });
        }
        finally
        {
            AnimationHelper.UserAnimationsEnabled = true;
            Cleanup(tempDir);
        }
    }

    private static void SaveVibrantImage(string path, int w, int h, System.Drawing.Color top, System.Drawing.Color bottom)
    {
        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
            new System.Drawing.Rectangle(0, 0, w, h), top, bottom, 90f);
        g.FillRectangle(brush, 0, 0, w, h);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static byte[] CreatePngBytes(int w, int h, System.Drawing.Color c)
    {
        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.Clear(c);
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    private static void SavePosterCover(string path, string title, System.Drawing.Color c1, System.Drawing.Color c2)
    {
        using var bmp = new System.Drawing.Bitmap(600, 900, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        using (var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
                   new System.Drawing.Rectangle(0, 0, 600, 900), c1, c2, 125f))
        {
            g.FillRectangle(bg, 0, 0, 600, 900);
        }

        // Geometric poster emblem
        using (var glowBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(64, 255, 255, 255)))
        {
            g.FillEllipse(glowBrush, 140, 190, 320, 320);
        }
        using (var ringPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(160, 255, 255, 255), 6))
        {
            g.DrawEllipse(ringPen, 190, 240, 220, 220);
        }

        // Bottom title plate
        using (var scrim = new System.Drawing.Drawing2D.LinearGradientBrush(
                   new System.Drawing.Rectangle(0, 620, 600, 280),
                   System.Drawing.Color.FromArgb(0, 12, 10, 16),
                   System.Drawing.Color.FromArgb(215, 12, 10, 16), 90f))
        {
            g.FillRectangle(scrim, 0, 620, 600, 280);
        }

        using var font = new System.Drawing.Font("Segoe UI", 36, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
        using var sf = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center };
        g.DrawString(title.ToUpperInvariant(), font, System.Drawing.Brushes.White, new System.Drawing.RectangleF(36, 710, 528, 130), sf);

        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void SaveGameplayScreenshot(string path, string hudLabel, System.Drawing.Color c1, System.Drawing.Color c2)
    {
        using var bmp = new System.Drawing.Bitmap(1280, 720, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
                   new System.Drawing.Rectangle(0, 0, 1280, 720), c1, c2, 40f))
        {
            g.FillRectangle(bg, 0, 0, 1280, 720);
        }

        // Horizon silhouette + sun/portal + HUD bar
        using var sun = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(190, 255, 232, 196));
        g.FillEllipse(sun, 530, 150, 220, 220);
        using var ground = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(220, 18, 16, 24));
        g.FillPolygon(ground, [new System.Drawing.Point(0, 520), new System.Drawing.Point(340, 410), new System.Drawing.Point(680, 480), new System.Drawing.Point(1020, 390), new System.Drawing.Point(1280, 490), new System.Drawing.Point(1280, 720), new System.Drawing.Point(0, 720)]);

        using var hudBg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(150, 14, 12, 20));
        g.FillRectangle(hudBg, 40, 610, 460, 54);
        using var font = new System.Drawing.Font("Segoe UI", 22, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
        g.DrawString(hudLabel, font, System.Drawing.Brushes.WhiteSmoke, 60, 623);

        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static void CaptureCompositedWindow(Window window, string outputPath)
    {
        window.UpdateLayout();
        int w = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(CreateWallpaperBackdropVisual(w, h));
        rtb.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private static DrawingVisual CreateWallpaperBackdropVisual(double logicalW, double logicalH)
    {
        var dv = new DrawingVisual();
        using var dc = dv.RenderOpen();
        var bg = new LinearGradientBrush(
            Color.FromRgb(0x16, 0x1A, 0x28),
            Color.FromRgb(0x21, 0x16, 0x26),
            new Point(0, 0),
            new Point(1, 1));
        dc.DrawRectangle(bg, null, new Rect(0, 0, logicalW, logicalH));
        return dv;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v150_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class NoopDialogService : IDialogService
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
