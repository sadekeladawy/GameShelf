using System.Diagnostics;
using System.IO;
using GameShelf.App.ViewModels;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V20BacklogStorageMoodTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v20_bsm_{tag}_{Guid.NewGuid():N}");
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

    [Fact]
    public async Task BacklogCompass_StoryProgress_EndlessSuppression_SmartFilters_AndQueueReorderWork()
    {
        var tempDir = CreateTempDir("backlog");
        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var now = DateTime.UtcNow;

            var gPlaying = new Game
            {
                Id = "g_play",
                Title = "Chrono Blade",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "a.exe"),
                CompletionStatus = CompletionStatus.PlayingNow,
                TotalPlaytimeSeconds = (long)(17.5 * 3600), // 17.5h played of 20h main story -> 2.5h remaining (Almost Done!)
                AddedUtc = now.AddDays(-10)
            };
            var gEndless = new Game
            {
                Id = "g_endless",
                Title = "Balatro",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "b.exe"),
                CompletionStatus = CompletionStatus.Endless,
                TotalPlaytimeSeconds = 30 * 3600,
                AddedUtc = now.AddDays(-20)
            };
            var gDusty = new Game
            {
                Id = "g_dusty",
                Title = "Dusty Relic",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "c.exe"),
                IsInstalled = true,
                TotalPlaytimeSeconds = 0,
                AddedUtc = now.AddDays(-95)
            };
            var gQueue1 = new Game
            {
                Id = "g_q1",
                Title = "Queue First",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "d.exe"),
                CompletionStatus = CompletionStatus.UpNext,
                PlayQueueOrder = 1
            };
            var gQueue2 = new Game
            {
                Id = "g_q2",
                Title = "Queue Second",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "e.exe"),
                CompletionStatus = CompletionStatus.UpNext,
                PlayQueueOrder = 2
            };
            var gArchived = new Game
            {
                Id = "g_arch",
                Title = "Archived Gem",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "f.exe"),
                IsInstalled = true,
                IsArchived = true,
                CompletionStatus = CompletionStatus.Beaten
            };

            await repo.UpsertGamesAsync([gPlaying, gEndless, gDusty, gQueue1, gQueue2, gArchived]);

            var metaPlaying = new GameMeta { GameId = "g_play", TimeToBeatNormalSeconds = 20 * 3600, TimeToBeatFullSeconds = 45 * 3600, MetaSource = "igdb" };
            var metaEndless = new GameMeta { GameId = "g_endless", TimeToBeatNormalSeconds = 10 * 3600, MetaSource = "igdb" };

            // Story progress bar: normal playing game shows ~88% + ~2.5h remaining and IsAlmostDone = true
            var prog = BacklogCompassService.ComputeStoryProgress(gPlaying, metaPlaying);
            Assert.NotNull(prog);
            Assert.Equal(88, prog!.Percent);
            Assert.True(prog.IsAlmostDone);
            Assert.Contains("2.5h remaining", prog.SummaryText);

            // Endless game gracefully hides story progress bar
            Assert.Null(BacklogCompassService.ComputeStoryProgress(gEndless, metaEndless));
            Assert.Null(BacklogCompassService.ComputeStoryProgress(gDusty, null));

            // Smart filters
            Assert.True(BacklogCompassService.IsPlayingNow(gPlaying));
            Assert.True(BacklogCompassService.IsAlmostDone(gPlaying, metaPlaying));
            Assert.True(BacklogCompassService.IsDustyShelf(gDusty, now));
            Assert.False(BacklogCompassService.IsDustyShelf(gArchived, now));
            Assert.False(BacklogCompassService.IsPlayingNow(gArchived));

            // Queue ordering & SQLite persistence
            var queue = BacklogCompassService.GetOrderedPlayQueue([gQueue2, gQueue1, gArchived]);
            Assert.Equal(["g_q1", "g_q2"], queue.Select(static g => g.Id).ToArray());

            var swapped = BacklogCompassService.BuildReorderedQueue(["g_q1", "g_q2"], "g_q2", -1);
            await repo.ReorderPlayQueueAsync(swapped);
            var reloaded = await repo.GetAllGamesAsync();
            Assert.Equal(1, reloaded.First(g => g.Id == "g_q2").PlayQueueOrder);
            Assert.Equal(2, reloaded.First(g => g.Id == "g_q1").PlayQueueOrder);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task StorageRadar_OnDemandStreamingScan_PersistsSizes_BuildsInsights_AndUsesNonDestructiveUninstall()
    {
        var tempDir = CreateTempDir("storage");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var gameDir1 = Path.Combine(tempDir, "GameLarge");
            var gameDir2 = Path.Combine(tempDir, "GameSmall");
            Directory.CreateDirectory(gameDir1);
            Directory.CreateDirectory(gameDir2);

            await File.WriteAllBytesAsync(Path.Combine(gameDir1, "pak0.bin"), new byte[256 * 1024]);
            await File.WriteAllBytesAsync(Path.Combine(gameDir2, "data.bin"), new byte[64 * 1024]);

            var now = DateTime.UtcNow;
            var g1 = new Game
            {
                Id = "s1",
                Title = "Big Beaten Game",
                Platform = GamePlatform.Steam,
                PlatformGameId = "227300",
                InstallDirectory = gameDir1,
                ExecutablePath = Path.Combine(gameDir1, "game.exe"),
                CompletionStatus = CompletionStatus.Beaten,
                IsInstalled = true,
                AddedUtc = now.AddDays(-120)
            };
            var g2 = new Game
            {
                Id = "s2",
                Title = "Small Active Game",
                Platform = GamePlatform.Custom,
                InstallDirectory = gameDir2,
                ExecutablePath = Path.Combine(gameDir2, "small.exe"),
                CompletionStatus = CompletionStatus.PlayingNow,
                LastPlayedUtc = now.AddDays(-2),
                IsInstalled = true,
                AddedUtc = now.AddDays(-10)
            };
            await repo.UpsertGamesAsync([g1, g2]);

            var startedCommands = new List<string>();
            var radar = new StorageRadarService(
                repo,
                utcNowProvider: () => now,
                processStarter: psi => { startedCommands.Add(psi.FileName); return null; });

            // Before scan: cached report does ZERO disk crawl (unscanned = 2)
            var cachedBefore = await radar.BuildCachedReportAsync([g1, g2]);
            Assert.Equal(0, cachedBefore.ScannedGameCount);
            Assert.Equal(2, cachedBefore.UnscannedGameCount);

            // Explicit on-demand streaming scan measures exact bytes and persists to SQLite
            var scanned = await radar.ScanInstalledGamesAsync([g1, g2]);
            Assert.Equal(2, scanned.ScannedGameCount);
            Assert.Equal(0, scanned.UnscannedGameCount);
            Assert.Equal(256 * 1024, scanned.Games[0].SizeBytes);
            Assert.Equal("s1", scanned.Games[0].GameId);
            Assert.Equal(64 * 1024, scanned.Games[1].SizeBytes);

            var reloadedG1 = await repo.GetByIdAsync("s1");
            Assert.Equal(256 * 1024, reloadedG1!.InstalledSizeBytes);

            // Verify Space-Saver insight triggers cleanly for >= 1 GB beaten/untouched games
            await repo.SetGameInstalledSizeAsync("s1", 65L * 1024 * 1024 * 1024, now);
            g1.InstalledSizeBytes = 65L * 1024 * 1024 * 1024;
            g1.SizeScannedUtc = now;
            var insightReport = await radar.BuildCachedReportAsync([g1, g2]);
            Assert.NotNull(insightReport.PrimaryInsight);
            Assert.Equal(1, insightReport.PrimaryInsight!.CandidateGameCount);
            Assert.True(insightReport.Games[0].IsSpaceSaverCandidate);

            // Official uninstaller launches steam://uninstall/227300 and NEVER deletes the directory itself
            Assert.True(radar.LaunchOfficialUninstaller(g1));
            Assert.Contains("steam://uninstall/227300", startedCommands);
            Assert.True(Directory.Exists(gameDir1));

            // Hibernating StatsViewModel clears transient Storage Radar collections
            var statsVm = new StatsViewModel(repo, new PlaytimeStatsService(), null, null, radar);
            await statsVm.RefreshCachedStorageCommand.ExecuteAsync(null);
            Assert.NotEmpty(statsVm.StorageGames);
            statsVm.OnEnterTrayHibernation();
            Assert.Empty(statsVm.StorageGames);
            Assert.Empty(statsVm.StorageDrives);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void MoodAndDecisionRoulette_RanksMatchingMoodsFirst_ExcludesArchived_AndSpinsNonRepeatingWinner()
    {
        var fit = new FitMyTimeService();
        var now = new DateTime(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

        var chillGame = new Game
        {
            Id = "m_chill",
            Title = "Stardew Valley",
            IsInstalled = true,
            ManualTypicalSessionMinutes = 40
        };
        var actionGame = new Game
        {
            Id = "m_action",
            Title = "DOOM Eternal",
            IsInstalled = true,
            ManualTypicalSessionMinutes = 40
        };
        var manualTaggedGame = new Game
        {
            Id = "m_custom_chill",
            Title = "Mystery Sandbox",
            IsInstalled = true,
            ManualTypicalSessionMinutes = 40,
            ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Chill, GameMood.PodcastFriendly])
        };
        var archivedGame = new Game
        {
            Id = "m_archived",
            Title = "Cozy Farming Archived",
            IsInstalled = true,
            IsArchived = true,
            ManualTypicalSessionMinutes = 40
        };

        var metaById = new Dictionary<string, GameMeta>
        {
            ["m_chill"] = new() { GameId = "m_chill", Genres = ["Simulation", "Casual"], Tags = ["Relaxing", "Farming"], MetaSource = "steam", EstSessionMinMinutes = 30, EstSessionMaxMinutes = 60 },
            ["m_action"] = new() { GameId = "m_action", Genres = ["Action"], Tags = ["FPS", "Shooter", "Fast-Paced"], MetaSource = "steam", EstSessionMinMinutes = 30, EstSessionMaxMinutes = 60 }
        };

        // 1. Chill mood surfaces manual-tagged + cozy games above DOOM Eternal and excludes archived
        var chillRes = fit.SuggestGames(
            40,
            [chillGame, actionGame, manualTaggedGame, archivedGame],
            Array.Empty<PlaySession>(),
            nowUtc: now,
            gameMetaById: metaById,
            mood: GameMood.Chill);

        Assert.DoesNotContain(chillRes.Suggestions, s => s.Game.Id == "m_archived");
        Assert.Equal(3, chillRes.Suggestions.Count);
        Assert.NotEqual("m_action", chillRes.Suggestions[0].Game.Id);
        Assert.Equal("m_action", chillRes.Suggestions[^1].Game.Id);

        // 2. Action mood ranks DOOM Eternal #1
        var actionRes = fit.SuggestGames(
            40,
            [chillGame, actionGame, manualTaggedGame],
            Array.Empty<PlaySession>(),
            nowUtc: now,
            gameMetaById: metaById,
            mood: GameMood.Action);
        Assert.Equal("m_action", actionRes.Suggestions[0].Game.Id);

        // 3. DecisionRouletteViewModel populates shortlisted reel, completes spin, avoids repeating winner, and clears cleanly on Close()
        var roulette = new DecisionRouletteViewModel();
        int? requestedTarget = null;
        roulette.SpinRequested += (_, idx) => requestedTarget = idx;
        roulette.OpenWithCandidates(chillRes.Suggestions, 40, GameMood.Chill);

        Assert.True(roulette.IsOpen);
        Assert.Equal(3, roulette.Candidates.Count);
        Assert.NotNull(requestedTarget);
        var winner1 = roulette.CompleteSpin(requestedTarget!.Value);
        Assert.NotNull(winner1);
        Assert.True(roulette.HasWinner);

        // Next pick avoids immediate repeat
        var rng = new Random(42);
        int nextIdx = roulette.PickWinnerIndex(rng);
        Assert.NotEqual(winner1!.GameId, roulette.Candidates[nextIdx].GameId);

        // Close clears candidates & winner (tray hibernation safety)
        roulette.Close();
        Assert.False(roulette.IsOpen);
        Assert.Empty(roulette.Candidates);
        Assert.Null(roulette.Winner);
    }
}
