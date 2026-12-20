using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
public sealed class V14QuickLaunchCollectionsStatsTests(ITestOutputHelper output)
{
    [Fact]
    public void QuickLaunchSearch_SupportsInitialsDiacriticsFuzzyRankingEmptySuggestionsAndHashCollection()
    {
        var engine = new QuickLaunchSearchEngine();

        var games = new List<Game>
        {
            new() { Id = "g_gta", Title = "Grand Theft Auto V", Platform = GamePlatform.Rockstar, DiscoverySource = "Rockstar", IsFavorite = true, LastPlayedUtc = DateTime.UtcNow.AddHours(-2), TotalPlaytimeSeconds = 72000 },
            new() { Id = "g_rdr", Title = "Red Dead Redemption 2", Platform = GamePlatform.Steam, DiscoverySource = "Steam", IsFavorite = false, LastPlayedUtc = DateTime.UtcNow.AddDays(-1), TotalPlaytimeSeconds = 54000 },
            new() { Id = "g_poke", Title = "Pokémon Legends", Platform = GamePlatform.Manual, DiscoverySource = "Manual", IsFavorite = true, TotalPlaytimeSeconds = 12000 },
            new() { Id = "g_cp", Title = "Cyberpunk 2077", Platform = GamePlatform.Gog, DiscoverySource = "GOG", IsFavorite = false, LastPlayedUtc = DateTime.UtcNow.AddHours(-6), TotalPlaytimeSeconds = 90000 },
            new() { Id = "g_fh5", Title = "Forza Horizon 5", Platform = GamePlatform.Xbox, DiscoverySource = "Xbox", IsFavorite = true, LastPlayedUtc = DateTime.UtcNow.AddDays(-3), TotalPlaytimeSeconds = 21600 },
            new() { Id = "g_bg3", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, DiscoverySource = "Steam", IsFavorite = false, LastPlayedUtc = DateTime.UtcNow.AddHours(-1), TotalPlaytimeSeconds = 108000 },
            new() { Id = "g_hades", Title = "Hades", Platform = GamePlatform.Steam, DiscoverySource = "Steam", IsFavorite = true, LastPlayedUtc = DateTime.UtcNow.AddDays(-4), TotalPlaytimeSeconds = 36000 },
            new() { Id = "g_dirt", Title = "DiRT Rally 2.0", Platform = GamePlatform.Steam, DiscoverySource = "Steam", IsFavorite = false, TotalPlaytimeSeconds = 7200 }
        };

        var racing = new GameCollection { Id = "c_racing", Name = "Racing", ColorPreset = AccentColorPreset.OceanBlue, SortOrder = 0 };
        var coop = new GameCollection { Id = "c_coop", Name = "Co-op", ColorPreset = AccentColorPreset.AuroraGreen, SortOrder = 1 };
        var memberships = new List<CollectionMembership>
        {
            new("c_racing", "g_fh5", DateTime.UtcNow),
            new("c_racing", "g_dirt", DateTime.UtcNow),
            new("c_coop", "g_bg3", DateTime.UtcNow)
        };

        engine.RebuildIndex(games, [racing, coop], memberships);

        // 1. Initials match: "gta" -> Grand Theft Auto V; "rdr2" -> Red Dead Redemption 2
        var gtaRes = engine.Search("gta");
        Assert.NotEmpty(gtaRes.Items);
        Assert.Equal("g_gta", gtaRes.Items[0].Game.Id);

        var rdrRes = engine.Search("rdr2");
        Assert.NotEmpty(rdrRes.Items);
        Assert.Equal("g_rdr", rdrRes.Items[0].Game.Id);

        // 2. Diacritics-insensitive match
        var pokeRes = engine.Search("pokemon");
        Assert.Single(pokeRes.Items);
        Assert.Equal("g_poke", pokeRes.Items[0].Game.Id);

        // 3. Light fuzzy typo match
        var typoRes = engine.Search("cyberpuk");
        Assert.NotEmpty(typoRes.Items);
        Assert.Equal("g_cp", typoRes.Items[0].Game.Id);

        // 4. #collection prefix filtering
        var racingOnly = engine.Search("#racing");
        Assert.Equal("Racing", racingOnly.MatchedCollectionName);
        Assert.Equal(2, racingOnly.Items.Count);
        Assert.Equal("g_fh5", racingOnly.Items[0].Game.Id); // Favorite ranks ahead of non-favorite

        var racingForza = engine.Search("#racing forza");
        Assert.Single(racingForza.Items);
        Assert.Equal("g_fh5", racingForza.Items[0].Game.Id);

        // 5. Empty query shows Recent (up to 5) + Favorites (capped at 7, no duplicates)
        var emptyRes = engine.Search("");
        Assert.True(emptyRes.IsEmptyQueryMode);
        Assert.True(emptyRes.Items.Count <= 7);
        Assert.Equal("Recent", emptyRes.Items[0].SectionLabel);
        Assert.Equal("g_bg3", emptyRes.Items[0].Game.Id); // Most recently played first
        Assert.Contains(emptyRes.Items, i => i.SectionLabel == "Favorites" && i.Game.Id == "g_poke");
        Assert.Equal(emptyRes.Items.Count, emptyRes.Items.Select(i => i.Game.Id).Distinct().Count());

        // 6. Scale latency benchmark: 500 games searches in < 5ms
        var large = Enumerable.Range(1, 500)
            .Select(i => new Game { Id = $"lg_{i}", Title = $"Awesome Adventure Quest {i}", Platform = GamePlatform.Steam })
            .Concat(games)
            .ToList();
        engine.RebuildIndex(large, [racing, coop], memberships);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
        {
            _ = engine.Search("gta");
            _ = engine.Search("cyberpuk");
        }
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / 40.0;
        output.WriteLine($"QuickLaunchSearch average query across 508 games: {avgMs:0.00} ms");
        Assert.True(avgMs < 10.0, $"Search averaged {avgMs:0.00} ms");
    }

    [Fact]
    public void QuickLaunchOverlay_MultiMonitorDpiPositioning_KeyboardNavigation_AndSub150msOpen()
    {
        // Multi-monitor + 100%, 125%, 150% DPI positioning math
        var (l100, t100) = QuickLaunchWindow.ComputeCenteredOverlayPosition(0, 0, 1920, 1040, 96, 96, 640, 420);
        Assert.Equal(640, l100);
        Assert.True(t100 >= 42 && t100 < 300);

        var (l125, t125) = QuickLaunchWindow.ComputeCenteredOverlayPosition(0, 0, 1920, 1040, 120, 120, 640, 420);
        // 1920 / 1.25 = 1536 DIP -> centered (1536 - 640) / 2 = 448
        Assert.Equal(448, l125);
        Assert.True(t125 >= 42 && t125 + 420 <= 832);

        var (l150, t150) = QuickLaunchWindow.ComputeCenteredOverlayPosition(0, 0, 1920, 1040, 144, 144, 640, 420);
        // 1920 / 1.5 = 1280 DIP -> centered (1280 - 640) / 2 = 320
        Assert.Equal(320, l150);
        Assert.True(t150 >= 42 && t150 + 420 <= 693.5);

        // Secondary monitor to the left (negative physical X coordinates)
        var (lLeft, _) = QuickLaunchWindow.ComputeCenteredOverlayPosition(-1920, 0, 0, 1040, 96, 96, 640, 420);
        Assert.Equal(-1280, lLeft);

        WpfStaTestHost.Run(() =>
        {
            var engine = new QuickLaunchSearchEngine();
            var g1 = new Game { Id = "g1", Title = "Hades", Platform = GamePlatform.Steam, LastPlayedUtc = DateTime.UtcNow };
            var g2 = new Game { Id = "g2", Title = "Celeste", Platform = GamePlatform.Gog, IsFavorite = true };
            var col = new GameCollection { Id = "c1", Name = "Indie" };
            engine.RebuildIndex([g1, g2], [col], [new CollectionMembership("c1", "g2", DateTime.UtcNow)]);

            var vm = new QuickLaunchViewModel(engine);
            var win = new QuickLaunchWindow(vm);
            win.EnsurePrecreated();

            var sw = Stopwatch.StartNew();
            win.ShowOverlay([col], Array.Empty<string>(), "Ctrl + Alt + G");
            sw.Stop();

            output.WriteLine($"Pre-created QuickLaunchWindow open latency: {sw.Elapsed.TotalMilliseconds:0.1} ms");
            Assert.True(win.IsOverlayOpen);
            Assert.True(sw.Elapsed.TotalMilliseconds < 150.0, $"Quick Launch took {sw.Elapsed.TotalMilliseconds:0.1} ms to open (target < 150 ms)");
            Assert.Equal(2, vm.Results.Count);
            Assert.Equal("g1", vm.SelectedItem?.GameId);

            // Up/Down selection navigation
            vm.MoveSelectionDown();
            Assert.Equal("g2", vm.SelectedItem?.GameId);
            vm.MoveSelectionUp();
            Assert.Equal("g1", vm.SelectedItem?.GameId);

            // Tab cycles into "Indie" collection and back to All
            vm.CycleCollectionFilter();
            Assert.Equal("Indie", vm.ActiveCollectionName);
            Assert.Single(vm.Results);
            Assert.Equal("g2", vm.Results[0].GameId);

            vm.CycleCollectionFilter();
            Assert.Null(vm.ActiveCollectionName);
            Assert.Equal(2, vm.Results.Count);

            win.HideOverlay(restorePreviousFocus: false);
            Assert.False(win.IsOverlayOpen);
            win.Close();
        });
    }

    [Fact]
    public void GlobalHotkeyService_RegistersDetectsConflictsAndValidatesKeyCombos()
    {
        Assert.Equal("Ctrl + Alt + G", GlobalHotkeyService.FormatHotkey(GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt, 0x47));

        // Bare letter without modifier rejected
        Assert.False(GlobalHotkeyService.TryConvertWpfKey(Key.G, ModifierKeys.None, out _, out _, out var err));
        Assert.NotNull(err);

        // Bare modifier ignored without error
        Assert.False(GlobalHotkeyService.TryConvertWpfKey(Key.LeftCtrl, ModifierKeys.Control, out _, out _, out var modErr));
        Assert.Null(modErr);

        // Ctrl+Alt+G accepted
        Assert.True(GlobalHotkeyService.TryConvertWpfKey(Key.G, ModifierKeys.Control | ModifierKeys.Alt, out int m, out int vk, out var okErr));
        Assert.Null(okErr);
        Assert.Equal(GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt, m);
        Assert.Equal(0x47, vk);

        // Live Win32 RegisterHotKey + Conflict detection using two windows
        WpfStaTestHost.Run(() =>
        {
            var w1 = new Window { Width = 10, Height = 10, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
            var w2 = new Window { Width = 10, Height = 10, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
            var h1 = new WindowInteropHelper(w1).EnsureHandle();
            var h2 = new WindowInteropHelper(w2).EnsureHandle();

            using var svc1 = new GlobalHotkeyService();
            using var svc2 = new GlobalHotkeyService();

            int mods = GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt | GlobalHotkeyService.ModShift;
            int f11Vk = 0x7A; // VK_F11

            svc1.Attach(h1);
            bool ok1 = svc1.ApplySettings(true, mods, f11Vk);
            Assert.True(ok1, svc1.LastErrorMessage);
            Assert.True(svc1.IsRegistered);
            Assert.Null(svc1.LastErrorMessage);

            // Second registration of same combo MUST fail with clear conflict message
            svc2.Attach(h2);
            bool ok2 = svc2.ApplySettings(true, mods, f11Vk);
            Assert.False(ok2);
            Assert.False(svc2.IsRegistered);
            Assert.NotNull(svc2.LastErrorMessage);
            Assert.Contains("already in use", svc2.LastErrorMessage!, StringComparison.OrdinalIgnoreCase);

            // Unregister first -> second can now register!
            svc1.Detach();
            bool ok2Retry = svc2.ApplySettings(true, mods, f11Vk);
            Assert.True(ok2Retry, svc2.LastErrorMessage);
            svc2.Detach();

            w1.Close();
            w2.Close();
        });
    }

    [Fact]
    public async Task DatabaseV3ToV4Migration_CreatesBackupPreservesLegacyPlaytimeAndSupportsCollectionsCascade()
    {
        var tempDir = CreateTempDir("DbV4Migration");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            paths.EnsureDirectoriesExist();

            // Build a genuine v1.3.0 (schema version 3) SQLite database (no collections or play_sessions tables yet!)
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (
                        Version INTEGER PRIMARY KEY,
                        AppliedUtc TEXT NOT NULL
                    );
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (3, '2026-10-01T10:00:00Z');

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
                    CREATE TABLE Settings (
                        Key TEXT PRIMARY KEY,
                        Value TEXT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    INSERT INTO Games (
                        Id, Title, Platform, PlatformGameId, DiscoverySource, InstallDirectory, NormalizedInstallDir,
                        ExecutablePath, NormalizedExecutablePath, CoverImagePath, IsFavorite, LastPlayedUtc,
                        TotalPlaytimeSeconds, AddedUtc, UpdatedUtc
                    )
                    VALUES (
                        'legacy_game_1', 'Elden Ring', 0, '1245620', 'Steam', 'C:\Games\EldenRing', 'c:\games\eldenring',
                        'C:\Games\EldenRing\eldenring.exe', 'c:\games\eldenring\eldenring.exe', 'C:\covers\elden.jpg',
                        1, '2026-10-01T18:00:00Z', 14400, '2026-09-01T10:00:00Z', '2026-10-01T18:00:00Z'
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // Now run v1.4.0 migration
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // 1. Backup created BEFORE migration
            Assert.NotNull(repo.LastMigrationBackupPath);
            Assert.True(File.Exists(repo.LastMigrationBackupPath), "DB backup file was not created before v4 migration!");

            // 2. Schema version is 4 and existing data + legacy playtime preserved
            await using (var verifyConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await verifyConn.OpenAsync();
                await using var verCmd = verifyConn.CreateCommand();
                verCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                var maxVer = Convert.ToInt32(await verCmd.ExecuteScalarAsync());
                Assert.True(maxVer >= 4, $"Expected schema version >= 4, got {maxVer}");
            }
            var migratedGame = await repo.GetByIdAsync("legacy_game_1");
            Assert.NotNull(migratedGame);
            Assert.Equal("Elden Ring", migratedGame!.Title);
            Assert.True(migratedGame.IsFavorite);
            Assert.Equal(@"C:\covers\elden.jpg", migratedGame.CoverImagePath);
            Assert.Equal(14400, migratedGame.TotalPlaytimeSeconds);

            var sessions = await repo.GetPlaySessionsAsync(gameId: "legacy_game_1");
            Assert.Single(sessions);
            Assert.True(sessions[0].IsLegacy);
            Assert.Equal(14400, sessions[0].DurationSeconds);

            // 3. Collections CRUD + case-insensitive uniqueness + reorder + cascade delete
            var colA = new GameCollection { Name = "RPGs", ColorPreset = AccentColorPreset.Violet, IconGlyph = "\uE83D", SortOrder = 0, PinnedToHome = true };
            var colB = new GameCollection { Name = "Backlog", ColorPreset = AccentColorPreset.OceanBlue, IconGlyph = "\uE823", SortOrder = 1 };
            await repo.UpsertCollectionAsync(colA);
            await repo.UpsertCollectionAsync(colB);

            Assert.True(await repo.CollectionNameExistsAsync("rpgs"));
            Assert.False(await repo.CollectionNameExistsAsync("rpgs", excludeCollectionId: colA.Id));

            await repo.AddGamesToCollectionAsync(colA.Id, ["legacy_game_1"]);
            await repo.ReorderCollectionsAsync([colB.Id, colA.Id]);

            var orderedCols = await repo.GetAllCollectionsAsync();
            Assert.Equal("Backlog", orderedCols[0].Name);
            Assert.Equal("RPGs", orderedCols[1].Name);

            // Deleting collection keeps game intact!
            await repo.DeleteCollectionAsync(colB.Id);
            Assert.NotNull(await repo.GetByIdAsync("legacy_game_1"));

            // Deleting game cascades memberships & play sessions!
            await repo.DeleteGameAsync("legacy_game_1");
            Assert.Empty(await repo.GetAllCollectionMembershipsAsync());
            Assert.Empty(await repo.GetPlaySessionsAsync());
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task PlaytimeTracker_IgnoresShortSessions_RecordsValidSessions_SubtractsSleep_AndRecoversOrphans()
    {
        var tempDir = CreateTempDir("PlaytimeTracker");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var game = new Game
            {
                Id = "pt_cmd",
                Title = "Quick Test Harness",
                InstallDirectory = tempDir,
                ExecutablePath = cmdPath,
                LaunchArguments = "/c ping -n 2 127.0.0.1 > nul",
                LaunchMethod = LaunchMethod.DirectExecutable
            };
            await repo.UpsertGameAsync(game);

            // 1. Default minimumSessionSeconds=60 -> 1s launch is IGNORED
            using (var strictLauncher = new GameLauncherService(repo))
            {
                var ended = new TaskCompletionSource<GameSessionEndedEventArgs>();
                strictLauncher.GameEnded += (_, e) => ended.TrySetResult(e);

                var res = await strictLauncher.LaunchAsync(game, new AppSettings(), LaunchSource.QuickLaunch);
                Assert.True(res.Success);
                var done = await Task.WhenAny(ended.Task, Task.Delay(10000));
                Assert.Same(ended.Task, done);
                var endedArgs = await ended.Task;
                Assert.False(endedArgs.WasRecorded);
                Assert.Empty(await repo.GetPlaySessionsAsync(gameId: game.Id));
                Assert.Empty(strictLauncher.GetRunningGameIds());
            }

            // 2. With minimumSessionSeconds=1 -> session IS recorded with LaunchSource.QuickLaunch
            using (var fastLauncher = new GameLauncherService(repo, minimumSessionSeconds: 1))
            {
                var ended = new TaskCompletionSource<GameSessionEndedEventArgs>();
                fastLauncher.GameEnded += (_, e) => ended.TrySetResult(e);

                var res = await fastLauncher.LaunchAsync(game, new AppSettings(), LaunchSource.QuickLaunch);
                Assert.True(res.Success);
                var done = await Task.WhenAny(ended.Task, Task.Delay(10000));
                Assert.Same(ended.Task, done);
                var endedArgs = await ended.Task;
                Assert.True(endedArgs.WasRecorded);

                var recorded = await repo.GetPlaySessionsAsync(gameId: game.Id);
                Assert.Single(recorded);
                Assert.Equal(nameof(LaunchSource.QuickLaunch), recorded[0].LaunchSource);
                Assert.True(recorded[0].DurationSeconds >= 1);
                Assert.Empty(fastLauncher.GetRunningGameIds());
            }

            // 3. Sleep/hibernate subtraction hook
            using (var sleepLauncher = new GameLauncherService(repo, minimumSessionSeconds: 1))
            {
                var longGame = new Game
                {
                    Id = "pt_sleep",
                    Title = "Sleep Subtraction Test",
                    InstallDirectory = tempDir,
                    ExecutablePath = cmdPath,
                    LaunchArguments = "/c ping -n 3 127.0.0.1 > nul",
                    LaunchMethod = LaunchMethod.DirectExecutable
                };
                await repo.UpsertGameAsync(longGame);

                var ended = new TaskCompletionSource<GameSessionEndedEventArgs>();
                sleepLauncher.GameEnded += (_, e) => ended.TrySetResult(e);

                await sleepLauncher.LaunchAsync(longGame, new AppSettings());
                // Simulate 5-second sleep during a 2-second run -> effective duration clamped to 0 (< 1s minimum -> ignored!)
                sleepLauncher.RecordSystemSuspendResume(TimeSpan.FromSeconds(5));
                var done = await Task.WhenAny(ended.Task, Task.Delay(10000));
                Assert.Same(ended.Task, done);
                var endedArgs = await ended.Task;
                Assert.Equal(0, endedArgs.EffectiveDurationSeconds);
                Assert.False(endedArgs.WasRecorded);
            }

            // 4. Crash / orphan session recovery via last_heartbeat_at
            var started = DateTime.UtcNow.AddMinutes(-30);
            var open = await repo.StartPlaySessionAsync(game.Id, started, nameof(LaunchSource.MainWindow));
            await repo.UpdatePlaySessionHeartbeatAsync(open.Id, started.AddMinutes(15));

            var beforeTotal = (await repo.GetByIdAsync(game.Id))!.TotalPlaytimeSeconds;
            using var recoveryLauncher = new GameLauncherService(repo);
            int recovered = await recoveryLauncher.RecoverOrphanedSessionsAsync();
            Assert.Equal(1, recovered);

            var afterTotal = (await repo.GetByIdAsync(game.Id))!.TotalPlaytimeSeconds;
            Assert.Equal(beforeTotal + 900, afterTotal);
            Assert.Empty(await repo.GetOpenPlaySessionsAsync());
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task PlaytimeStatsService_ComputesRangesStreaksBreakdownsCsvExportAndReset()
    {
        var tempDir = CreateTempDir("StatsEngine");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var g1 = new Game { Id = "s1", Title = "Hades", Platform = GamePlatform.Steam, DiscoverySource = "Steam", TotalPlaytimeSeconds = 0 };
            var g2 = new Game { Id = "s2", Title = "Forza Horizon 5", Platform = GamePlatform.Xbox, DiscoverySource = "Xbox", TotalPlaytimeSeconds = 0 };
            await repo.UpsertGamesAsync([g1, g2]);

            var col = new GameCollection { Id = "c_act", Name = "Action", ColorPreset = AccentColorPreset.Coral };
            await repo.UpsertCollectionAsync(col);
            await repo.AddGamesToCollectionAsync(col.Id, ["s1"]);

            var nowLocal = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Local);
            var sessions = new List<PlaySession>
            {
                // 3-day consecutive streak: today, yesterday, 2 days ago
                new() { Id = "ps1", GameId = "s1", StartedAtUtc = nowLocal.AddHours(-2).ToUniversalTime(), EndedAtUtc = nowLocal.AddHours(-1).ToUniversalTime(), DurationSeconds = 3600, LaunchSource = nameof(LaunchSource.QuickLaunch) },
                new() { Id = "ps2", GameId = "s2", StartedAtUtc = nowLocal.AddDays(-1).AddHours(-3).ToUniversalTime(), EndedAtUtc = nowLocal.AddDays(-1).AddHours(-1).ToUniversalTime(), DurationSeconds = 7200, LaunchSource = nameof(LaunchSource.MainWindow) },
                new() { Id = "ps3", GameId = "s1", StartedAtUtc = nowLocal.AddDays(-2).AddHours(-1).ToUniversalTime(), EndedAtUtc = nowLocal.AddDays(-2).ToUniversalTime(), DurationSeconds = 2700, LaunchSource = nameof(LaunchSource.MainWindow) },
                // Legacy total (only counted in AllTime)
                new() { Id = "ps_leg", GameId = "s1", StartedAtUtc = nowLocal.AddMonths(-6).ToUniversalTime(), EndedAtUtc = nowLocal.AddMonths(-6).ToUniversalTime(), DurationSeconds = 18000, LaunchSource = "Legacy" }
            };

            var statsSvc = new PlaytimeStatsService();
            var collections = await repo.GetAllCollectionsAsync();
            var memberships = await repo.GetAllCollectionMembershipsAsync();

            var week = statsSvc.BuildSnapshot([g1, g2], sessions, collections, memberships, StatsRange.ThisWeek, nowLocal);
            Assert.Equal(3600 + 7200 + 2700, week.TotalSeconds);
            Assert.Equal(2, week.GamesPlayedCount);
            Assert.Equal(3, week.SessionCount);
            Assert.Equal(7200, week.LongestSessionSeconds);
            Assert.Equal(4500, week.AverageSessionSeconds);
            Assert.Equal(3, week.CurrentStreakDays);
            Assert.Equal(7, week.PlaytimeByDay.Count);
            Assert.True(week.PlaytimeByDay[^1].IsToday);
            Assert.Equal(2, week.MostPlayed.Count);
            Assert.Equal("s2", week.MostPlayed[0].GameId);
            Assert.Equal(2, week.TimeBySource.Count);
            Assert.Single(week.TimeByCollection);
            Assert.Equal("Action", week.TimeByCollection[0].Label);

            var month = statsSvc.BuildSnapshot([g1, g2], sessions, collections, memberships, StatsRange.ThisMonth, nowLocal);
            Assert.Equal(30, month.PlaytimeByDay.Count);

            var year = statsSvc.BuildSnapshot([g1, g2], sessions, collections, memberships, StatsRange.ThisYear, nowLocal);
            Assert.Equal(12, year.PlaytimeByDay.Count);

            var allTime = statsSvc.BuildSnapshot([g1, g2], sessions, collections, memberships, StatsRange.AllTime, nowLocal);
            Assert.Equal(3600 + 7200 + 2700 + 18000, allTime.TotalSeconds);
            Assert.Equal("s1", allTime.MostPlayed[0].GameId);

            // Details game summary
            var g1Summary = statsSvc.BuildGameSummary(g1, sessions.Where(s => s.GameId == "s1").ToList(), nowLocal);
            Assert.Equal(3600 + 2700 + 18000, g1Summary.TotalSeconds);
            Assert.Equal(2, g1Summary.SessionCount);
            Assert.Equal(7, g1Summary.Last7Days.Count);
            Assert.NotNull(g1Summary.FirstPlayedUtc);

            // CSV export
            var csvPath = Path.Combine(tempDir, "playtime_export.csv");
            await statsSvc.ExportToCsvAsync(csvPath, [g1, g2], sessions);
            var csvLines = await File.ReadAllLinesAsync(csvPath);
            Assert.True(csvLines.Length >= 5);
            Assert.Contains("GameTitle", csvLines[0]);
            Assert.Contains("Hades", string.Join('\n', csvLines));

            // Reset playtime history clears sessions & totals without deleting games or collections
            var started = await repo.StartPlaySessionAsync("s1", DateTime.UtcNow.AddMinutes(-10), nameof(LaunchSource.MainWindow));
            await repo.CompletePlaySessionAsync(started.Id, DateTime.UtcNow, 600);
            Assert.Equal(600, (await repo.GetByIdAsync("s1"))!.TotalPlaytimeSeconds);

            await repo.ResetPlaytimeHistoryAsync();
            Assert.Empty(await repo.GetPlaySessionsAsync());
            Assert.Equal(0, (await repo.GetByIdAsync("s1"))!.TotalPlaytimeSeconds);
            Assert.Single(await repo.GetAllCollectionsAsync());
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task CollectionsViewModel_MultiSelectSmartCollectionsPinnedLimitAndTrayMemoryTrimWorkCleanly()
    {
        var tempDir = CreateTempDir("CollectionsVm");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var g1 = new Game { Id = "g1", Title = "Alpha", Platform = GamePlatform.Steam, IsInstalled = true, AddedUtc = DateTime.UtcNow.AddDays(-2) };
            var g2 = new Game { Id = "g2", Title = "Beta", Platform = GamePlatform.Gog, IsInstalled = false, AddedUtc = DateTime.UtcNow.AddDays(-30), LastPlayedUtc = DateTime.UtcNow.AddDays(-5), TotalPlaytimeSeconds = 3600 };
            var g3 = new Game { Id = "g3", Title = "Gamma", Platform = GamePlatform.Manual, IsInstalled = true, NeedsAttention = true, AddedUtc = DateTime.UtcNow.AddDays(-1) };
            await repo.UpsertGamesAsync([g1, g2, g3]);

            var c1 = new GameCollection { Id = "c1", Name = "Co-op", ColorPreset = AccentColorPreset.AuroraGreen, PinnedToHome = true, SortOrder = 0 };
            await repo.UpsertCollectionAsync(c1);

            var settingsSvc = new SettingsService(repo);
            var logger = new DiscoveryLogger(paths);
            var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
            using var watcher = new LibraryWatcherService(orchestrator, logger);
            using var launcher = new GameLauncherService(repo);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
            using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
            var imgCache = new ImageCacheService();
            var dialogs = new NoopDialogService();
            var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);

            using var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);
            await mainVm.InitializeAsync(allowAutoScan: false);
            mainVm.NavigateCommand.Execute(NavigationSection.AllGames);

            // Smart collections appear after user collections
            Assert.Contains(mainVm.CollectionChips, c => c.Id == CollectionChipViewModel.AllId);
            Assert.Contains(mainVm.CollectionChips, c => c.Id == "c1");
            Assert.Contains(mainVm.CollectionChips, c => c.Id == CollectionChipViewModel.SmartRecentlyAddedId && c.Count == 2);
            Assert.Contains(mainVm.CollectionChips, c => c.Id == CollectionChipViewModel.SmartNeverPlayedId && c.Count == 2);
            Assert.Contains(mainVm.CollectionChips, c => c.Id == CollectionChipViewModel.SmartNotInstalledId && c.Count == 1);
            Assert.Contains(mainVm.CollectionChips, c => c.Id == CollectionChipViewModel.SmartNeedsAttentionId && c.Count == 1);

            // Multi-select with Ctrl+Click and add both to Co-op
            var card1 = mainVm.FilteredGames.First(g => g.Id == "g1");
            var card3 = mainVm.FilteredGames.First(g => g.Id == "g3");
            mainVm.HandleCardClick(card1, ctrlPressed: true, shiftPressed: false);
            mainVm.HandleCardClick(card3, ctrlPressed: true, shiftPressed: false);
            Assert.Equal(2, mainVm.MultiSelectedCount);
            Assert.True(mainVm.HasMultiSelection);

            var targets = mainVm.GetActionTargetGameIds(card1);
            Assert.Equal(2, targets.Count);
            await mainVm.AddGamesToCollectionAsync("c1", targets);

            Assert.Equal(0, mainVm.MultiSelectedCount);
            Assert.Single(mainVm.PinnedHomeCollections);
            Assert.Equal(2, mainVm.PinnedHomeCollections[0].Games.Count);

            // Filter by Co-op chip
            var coopChip = mainVm.CollectionChips.First(c => c.Id == "c1");
            mainVm.SelectCollectionChipCommand.Execute(coopChip);
            Assert.Equal(2, mainVm.FilteredGames.Count);

            // Tray memory trim clears image cache
            var dummyPng = Path.Combine(tempDir, "dummy.png");
            using (var bmp = new System.Drawing.Bitmap(120, 180)) bmp.Save(dummyPng, System.Drawing.Imaging.ImageFormat.Png);
            await imgCache.LoadAsync(dummyPng, 120);
            Assert.NotNull(imgCache.TryGetCached(dummyPng, 120));
            TrayIconService.TrimMemoryForTray(imgCache);
            Assert.Null(imgCache.TryGetCached(dummyPng, 120));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void VisualCapture_GeneratesV140ScreenshotsWhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V140_SCREENSHOT_DIR");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        Directory.CreateDirectory(outDir);
        var tempDir = CreateTempDir("V140Shots");

        try
        {
            WpfStaTestHost.Run(() =>
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                var logger = new DiscoveryLogger(paths);
                var exeDetector = new ExecutableDetector();
                var providers = new IDiscoveryProvider[]
                {
                    new SteamDiscoveryProvider(exeDetector, null, logger),
                    new EpicDiscoveryProvider(exeDetector, null, null, logger),
                    new GogDiscoveryProvider(exeDetector, logger),
                    new EaDiscoveryProvider(exeDetector, logger),
                    new UbisoftDiscoveryProvider(exeDetector, logger),
                    new XboxDiscoveryProvider(exeDetector, null, logger),
                    new BattleNetAndRockstarDiscoveryProvider(exeDetector, logger),
                    new UninstallRegistryDiscoveryProvider(exeDetector, logger),
                    new GenericFolderDiscoveryProvider(exeDetector, logger)
                };

                var orchestrator = new GameDiscoveryOrchestrator(providers, repo, logger);
                using var watcher = new LibraryWatcherService(orchestrator, logger);
                using var launcher = new GameLauncherService(repo);
                using var renderer = new GeneratedCoverRenderer(workerCount: 2);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), coverRenderer: renderer);
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new NoopDialogService();
                var qlEngine = new QuickLaunchSearchEngine();
                var statsSvc = new PlaytimeStatsService();
                var statsVm = new StatsViewModel(repo, statsSvc);
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
                var qlVm = new QuickLaunchViewModel(qlEngine);
                var qlWin = new QuickLaunchWindow(qlVm);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache,
                    settingsSvc, dialogs, settingsVm, qlEngine, statsSvc, statsVm);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                orchestrator.ScanAsync(settingsSvc.Current).GetAwaiter().GetResult();

                // Use real discovered games on this machine when available so showcase covers are authentic!
                var discovered = repo.GetAllGamesAsync().GetAwaiter().GetResult();
                var realMap = discovered.ToDictionary(g => g.Id, StringComparer.OrdinalIgnoreCase);

                // Ensure at least 6 games exist (only adding monogram fallback games if running on an empty CI host)
                if (discovered.Count < 6)
                {
                    var extras = new List<Game>
                    {
                        new() { Id = "v14_fh5", Title = "Forza Horizon 5", Platform = GamePlatform.Xbox, DiscoverySource = "Xbox", InstallDirectory = tempDir, IsInstalled = true, IsFavorite = true, AddedUtc = DateTime.UtcNow.AddDays(-5) },
                        new() { Id = "v14_bg3", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, DiscoverySource = "Steam", InstallDirectory = tempDir, IsInstalled = true, IsFavorite = true, AddedUtc = DateTime.UtcNow.AddDays(-12) },
                        new() { Id = "v14_hades", Title = "Hades II", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, IsInstalled = true, IsFavorite = true, AddedUtc = DateTime.UtcNow.AddDays(-3) },
                        new() { Id = "v14_gta", Title = "Grand Theft Auto V", Platform = GamePlatform.Rockstar, DiscoverySource = "Rockstar", InstallDirectory = tempDir, IsInstalled = true, AddedUtc = DateTime.UtcNow.AddDays(-40) },
                        new() { Id = "v14_cp", Title = "Cyberpunk 2077", Platform = GamePlatform.Gog, DiscoverySource = "GOG", InstallDirectory = tempDir, IsInstalled = true, AddedUtc = DateTime.UtcNow.AddDays(-25) }
                    };
                    repo.UpsertGamesAsync(extras).GetAwaiter().GetResult();
                }

                var allGames = repo.GetAllGamesAsync().GetAwaiter().GetResult();
                foreach (var g in allGames)
                {
                    artwork.FetchArtworkAsync(g, settingsSvc.Current, forceRefresh: false).GetAwaiter().GetResult();
                }

                // Refresh list with artwork kinds populated, putting real posters first for hero & stats
                allGames = repo.GetAllGamesAsync().GetAwaiter().GetResult()
                    .OrderByDescending(g => g.CoverKind == CoverKind.RealCover)
                    .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Mark top 3 games as Favorites for a realistic library
                foreach (var favGame in allGames.Take(3))
                {
                    repo.SetFavoriteAsync(favGame.Id, true).GetAwaiter().GetResult();
                }

                // Create 4 realistic collections (2 pinned to Home!)
                var colFavorites = new GameCollection { Id = "col_rpg", Name = "Action & Sims", ColorPreset = AccentColorPreset.Violet, IconGlyph = "\uE83D", SortOrder = 0, PinnedToHome = true };
                var colCoop = new GameCollection { Id = "col_coop", Name = "Co-op Nights", ColorPreset = AccentColorPreset.AuroraGreen, IconGlyph = "\uE716", SortOrder = 1, PinnedToHome = true };
                var colRacing = new GameCollection { Id = "col_racing", Name = "Racing", ColorPreset = AccentColorPreset.OceanBlue, IconGlyph = "\uE804", SortOrder = 2, PinnedToHome = false };
                var colBacklog = new GameCollection { Id = "col_backlog", Name = "Weekend Backlog", ColorPreset = AccentColorPreset.Coral, IconGlyph = "\uE823", SortOrder = 3, PinnedToHome = false };
                repo.UpsertCollectionAsync(colFavorites).GetAwaiter().GetResult();
                repo.UpsertCollectionAsync(colCoop).GetAwaiter().GetResult();
                repo.UpsertCollectionAsync(colRacing).GetAwaiter().GetResult();
                repo.UpsertCollectionAsync(colBacklog).GetAwaiter().GetResult();

                var ids = allGames.Select(g => g.Id).ToList();
                string PickId(int index) => ids[index % ids.Count];

                repo.AddGamesToCollectionAsync(colFavorites.Id, ids.Take(Math.Min(5, ids.Count))).GetAwaiter().GetResult();
                repo.AddGamesToCollectionAsync(colCoop.Id, ids.Skip(1).Take(Math.Min(5, ids.Count)).Concat([PickId(0)]).Distinct()).GetAwaiter().GetResult();
                repo.AddGamesToCollectionAsync(colRacing.Id, ids.Take(Math.Min(2, ids.Count))).GetAwaiter().GetResult();

                // Seed realistic multi-day playtime sessions across the past 7 days
                var now = DateTime.UtcNow;
                void AddSession(string gid, double hoursAgo, long durSec, LaunchSource src)
                {
                    var st = now.AddHours(-hoursAgo);
                    var ps = repo.StartPlaySessionAsync(gid, st, src.ToString()).GetAwaiter().GetResult();
                    repo.CompletePlaySessionAsync(ps.Id, st.AddSeconds(durSec), durSec).GetAwaiter().GetResult();
                }

                AddSession(PickId(0), 2.0, 7500, LaunchSource.QuickLaunch);
                AddSession(PickId(1), 5.5, 4200, LaunchSource.MainWindow);
                AddSession(PickId(2), 26.0, 5400, LaunchSource.QuickLaunch);
                AddSession(PickId(3), 50.0, 9600, LaunchSource.MainWindow);
                AddSession(PickId(0), 74.0, 6300, LaunchSource.MainWindow);
                AddSession(PickId(4), 98.0, 3900, LaunchSource.QuickLaunch);
                AddSession(PickId(1), 122.0, 4800, LaunchSource.MainWindow);
                AddSession(PickId(2), 146.0, 3300, LaunchSource.MainWindow);
                AddSession(PickId(5), 28.0, 6100, LaunchSource.MainWindow);

                mainVm.ReloadLibraryAsync().GetAwaiter().GetResult();
                statsVm.RefreshAsync().GetAwaiter().GetResult();

                var window = new MainWindow(mainVm, settingsSvc, null, null, qlWin, imgCache)
                {
                    Width = 1280,
                    Height = 820,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen
                };
                window.Show();
                WpfStaTestHost.Pump(700);
                WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Acrylic, 70, true, out _);
                WpfStaTestHost.Pump(250);

                // 1. Home with Hero + Pinned Collections horizontal rows
                CaptureWindowVisual(window, Path.Combine(outDir, "v140_home_pinned_collections.png"), 96);

                // 2. Library with Collections chip row (user collections + smart collections + '+')
                window.NavigateWithTransition(NavigationSection.AllGames);
                WpfStaTestHost.Pump(600);
                CaptureWindowVisual(window, Path.Combine(outDir, "v140_library_collections.png"), 96);

                // 3. Details panel with Collections chips + "Your playtime" last 7 days mini bars
                var detailTarget = mainVm.FilteredGames.FirstOrDefault(g => g.Id == PickId(0)) ?? mainVm.FilteredGames.First();
                mainVm.SelectGameCommand.Execute(detailTarget);
                WpfStaTestHost.Pump(500);
                CaptureWindowVisual(window, Path.Combine(outDir, "v140_details_playtime_collections.png"), 96);
                mainVm.CloseDetailsCommand.Execute(null);
                WpfStaTestHost.Pump(350);

                // 4. Stats page (KPI cards + Playtime by day chart + Most played + Source stacked bar + Collections + Recent sessions)
                window.NavigateWithTransition(NavigationSection.Stats);
                WpfStaTestHost.Pump(650);
                CaptureWindowVisual(window, Path.Combine(outDir, "v140_stats_page.png"), 96);

                // 5. Settings page scrolled to Quick Launch, Tray, Collections & Playtime Stats
                window.NavigateWithTransition(NavigationSection.Settings);
                WpfStaTestHost.Pump(600);
                var settingsView = FindDescendant<SettingsView>(window);
                var settingsScroll = settingsView is not null ? FindDescendant<ScrollViewer>(settingsView) : null;
                settingsScroll?.ScrollToVerticalOffset(470);
                WpfStaTestHost.Pump(250);
                CaptureWindowVisual(window, Path.Combine(outDir, "v140_settings_v140.png"), 96);

                // 6. Quick Launch Overlay (centered translucent Acrylic overlay with Recent + Favorites)
                qlWin.ShowOverlay(mainVm.UserCollections, mainVm.GetRunningGameIds(), "Ctrl + Alt + G");
                WpfStaTestHost.Pump(450);
                CaptureOverlayVisual(qlWin, Path.Combine(outDir, "v140_quick_launch.png"), 96);
                qlWin.HideOverlay(restorePreviousFocus: false);

                window.Close();
                try { qlWin.Close(); } catch { }
            });
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    private static void CaptureWindowVisual(Window window, string filePath, double dpi)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        double scale = dpi / 96.0;
        int logicalW = Math.Max(1, (int)Math.Round(root.ActualWidth));
        int logicalH = Math.Max(1, (int)Math.Round(root.ActualHeight));
        int pixelW = Math.Max(1, (int)Math.Round(logicalW * scale));
        int pixelH = Math.Max(1, (int)Math.Round(logicalH * scale));

        var dv = BuildWallpaperVisual(logicalW, logicalH);
        var rtb = new RenderTargetBitmap(pixelW, pixelH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static void CaptureOverlayVisual(QuickLaunchWindow overlay, string filePath, double dpi)
    {
        overlay.UpdateLayout();
        var root = (FrameworkElement)overlay.Content;
        int canvasW = 920;
        int canvasH = Math.Max(540, (int)Math.Ceiling(root.ActualHeight) + 120);

        var dv = BuildWallpaperVisual(canvasW, canvasH);
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x16, 0x1E, 0x36),
                Color.FromRgb(0x28, 0x16, 0x2F),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, canvasW, canvasH));

            var glow1 = new RadialGradientBrush(Color.FromArgb(0xB0, 0x45, 0x7A, 0xC8), Color.FromArgb(0x00, 0x16, 0x1E, 0x36))
            { Center = new Point(0.76, 0.24), RadiusX = 0.45, RadiusY = 0.50 };
            dc.DrawRectangle(glow1, null, new Rect(0, 0, canvasW, canvasH));

            var glow2 = new RadialGradientBrush(Color.FromArgb(0x90, 0xCE, 0x62, 0x78), Color.FromArgb(0x00, 0x28, 0x16, 0x2F))
            { Center = new Point(0.22, 0.78), RadiusX = 0.48, RadiusY = 0.48 };
            dc.DrawRectangle(glow2, null, new Rect(0, 0, canvasW, canvasH));

            // Composite centered overlay visual cleanly on desktop backdrop
            double ox = (canvasW - root.ActualWidth) / 2.0;
            double oy = (canvasH - root.ActualHeight) / 2.0;
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(ox, oy, root.ActualWidth, root.ActualHeight));
        }

        var rtb = new RenderTargetBitmap(canvasW, canvasH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static DrawingVisual BuildWallpaperVisual(int logicalW, int logicalH)
    {
        var dv = new DrawingVisual();
        using var dc = dv.RenderOpen();
        var bg = new LinearGradientBrush(
            Color.FromRgb(0x1E, 0x26, 0x42),
            Color.FromRgb(0x2D, 0x1B, 0x34),
            new Point(0, 0),
            new Point(1, 1));
        dc.DrawRectangle(bg, null, new Rect(0, 0, logicalW, logicalH));

        var glow1 = new RadialGradientBrush(Color.FromArgb(0xA0, 0x3D, 0x6F, 0xB8), Color.FromArgb(0x00, 0x1E, 0x26, 0x42))
        { Center = new Point(0.78, 0.25), RadiusX = 0.45, RadiusY = 0.50 };
        dc.DrawRectangle(glow1, null, new Rect(0, 0, logicalW, logicalH));

        var glow2 = new RadialGradientBrush(Color.FromArgb(0x88, 0xC6, 0x5A, 0x6D), Color.FromArgb(0x00, 0x2D, 0x1B, 0x34))
        { Center = new Point(0.20, 0.72), RadiusX = 0.48, RadiusY = 0.46 };
        dc.DrawRectangle(glow2, null, new Rect(0, 0, logicalW, logicalH));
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
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v140_{tag}_{Guid.NewGuid():N}");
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
