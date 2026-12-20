using System.Diagnostics;
using System.IO;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class RepositoryOrchestratorLauncherArtworkTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public RepositoryOrchestratorLauncherArtworkTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "GameShelf_IntTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(Path.Combine(_tempRoot, "AppData"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task SqliteRepository_PersistsAcrossRestartSupportsFilteringSortingPlaytimeAndLargeLibraryPerformance()
    {
        var repo1 = new SqliteGameRepository(_paths);
        await repo1.InitializeAsync();

        var g1 = new Game
        {
            Title = "Cyberpunk 2077",
            Platform = GamePlatform.Gog,
            InstallDirectory = @"D:\Games\Cyberpunk 2077",
            ExecutablePath = @"D:\Games\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe",
            IsFavorite = true,
            IsInstalled = true,
            TotalPlaytimeSeconds = 7200,
            LastPlayedUtc = DateTime.UtcNow.AddDays(-1)
        };
        var g2 = new Game
        {
            Title = "Baldur's Gate 3",
            Platform = GamePlatform.Steam,
            PlatformGameId = "1086940",
            InstallDirectory = @"E:\SteamLibrary\steamapps\common\Baldurs Gate 3",
            ExecutablePath = @"E:\SteamLibrary\steamapps\common\Baldurs Gate 3\bin\bg3.exe",
            IsFavorite = false,
            IsInstalled = true,
            TotalPlaytimeSeconds = 36000,
            LastPlayedUtc = DateTime.UtcNow.AddHours(-2)
        };

        await repo1.UpsertGamesAsync([g1, g2]);
        await repo1.RecordPlaySessionAsync(g1.Id, DateTime.UtcNow, 1800);

        // Save settings too
        var settingsSvc = new SettingsService(repo1);
        var customSettings = new AppSettings
        {
            ThemeMode = AppThemeMode.Obsidian,
            MinimizeOnGameLaunch = true,
            ScanDirectories = [@"D:\Games", @"E:\CustomGames"]
        };
        await settingsSvc.SaveAsync(customSettings);

        // Simulate app restart with brand new repository & settings instances
        var repo2 = new SqliteGameRepository(_paths);
        var loadedG1 = await repo2.GetByIdAsync(g1.Id);
        Assert.NotNull(loadedG1);
        Assert.Equal(9000, loadedG1!.TotalPlaytimeSeconds);
        Assert.True(loadedG1.IsFavorite);

        var favs = await repo2.QueryGamesAsync(new LibraryFilter { Section = NavigationSection.Favorites });
        Assert.Single(favs);
        Assert.Equal("Cyberpunk 2077", favs[0].Title);

        var mostPlayed = await repo2.QueryGamesAsync(new LibraryFilter { SortBy = GameSortOption.MostPlayed });
        Assert.Equal("Baldur's Gate 3", mostPlayed[0].Title);

        var search = await repo2.QueryGamesAsync(new LibraryFilter { SearchQuery = "baldur" });
        Assert.Single(search);

        var settingsSvc2 = new SettingsService(repo2);
        var restoredSettings = await settingsSvc2.LoadAsync();
        Assert.Equal(AppThemeMode.Obsidian, restoredSettings.ThemeMode);
        Assert.True(restoredSettings.MinimizeOnGameLaunch);
        Assert.Contains(@"E:\CustomGames", restoredSettings.ScanDirectories);

        // Large library benchmark: 2,500 games batch insert + filtered query
        var bulk = new List<Game>(2500);
        for (int i = 0; i < 2500; i++)
        {
            bulk.Add(new Game
            {
                Title = $"Benchmark Game {i:D4}",
                Platform = (GamePlatform)(i % 6),
                InstallDirectory = $@"D:\Games\Bench_{i:D4}",
                ExecutablePath = $@"D:\Games\Bench_{i:D4}\Game_{i:D4}.exe",
                IsFavorite = i % 10 == 0,
                IsInstalled = i % 5 != 0,
                TotalPlaytimeSeconds = i * 60
            });
        }

        var sw = Stopwatch.StartNew();
        await repo2.UpsertGamesAsync(bulk);
        var allCount = await repo2.GetGameCountAsync();
        var queried = await repo2.QueryGamesAsync(new LibraryFilter
        {
            Section = NavigationSection.Favorites,
            SearchQuery = "Benchmark",
            SortBy = GameSortOption.MostPlayed
        });
        sw.Stop();

        Assert.Equal(2502, allCount);
        Assert.Equal(250, queried.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Bulk 2,500 game persistence/query took {sw.Elapsed.TotalMilliseconds:0}ms");
    }

    [Fact]
    public async Task DiscoveryOrchestrator_PreventsDuplicatesAcrossRescansAndOverlappingProviders()
    {
        var repo = new SqliteGameRepository(_paths);
        await repo.InitializeAsync();

        var steamRoot = Path.Combine(_tempRoot, "Steam");
        var gameFolder = Path.Combine(steamRoot, "steamapps", "common", "Portal 2");
        Directory.CreateDirectory(gameFolder);
        var exePath = Path.Combine(gameFolder, "portal2.exe");
        File.WriteAllBytes(exePath, new byte[2_000_000]);

        await File.WriteAllTextAsync(Path.Combine(steamRoot, "steamapps", "appmanifest_620.acf"), """
            "AppState"
            {
                "appid" "620"
                "name" "Portal 2"
                "StateFlags" "4"
                "installdir" "Portal 2"
            }
            """);

        // Also point generic scanner directly at steamapps/common so BOTH providers see the exact same game!
        var detector = new ExecutableDetector();
        var orchestrator = new GameDiscoveryOrchestrator(
            [
                new SteamDiscoveryProvider(detector, [steamRoot]),
                new GenericFolderDiscoveryProvider(detector, logger: null, disableFixedDriveAutoRoots: true)
            ],
            repo);

        var settings = new AppSettings
        {
            EnableSteamScan = true,
            EnableEpicScan = false,
            EnableGenericFolderScan = true,
            ScanDirectories = [Path.Combine(steamRoot, "steamapps", "common")],
            ExcludedDirectories = []
        };

        var scan1 = await orchestrator.ScanAsync(settings);
        Assert.Single(scan1.AddedGames);
        Assert.Equal(GamePlatform.Steam, scan1.AddedGames[0].Platform);
        Assert.Equal("620", scan1.AddedGames[0].PlatformGameId);

        // Mark favorite and rename slightly to ensure rescan preserves user customizations
        var saved = scan1.AddedGames[0];
        await repo.SetFavoriteAsync(saved.Id, true);

        // Scan twice more -> ZERO duplicates!
        var scan2 = await orchestrator.ScanAsync(settings);
        var scan3 = await orchestrator.ScanAsync(settings);

        Assert.Empty(scan2.AddedGames);
        Assert.Empty(scan3.AddedGames);
        Assert.Equal(1, await repo.GetGameCountAsync());

        var afterRescan = await repo.GetByIdAsync(saved.Id);
        Assert.NotNull(afterRescan);
        Assert.True(afterRescan!.IsFavorite);
    }

    [Fact]
    public async Task GameLauncher_HandlesMissingExecutableDirectLaunchAndDuplicatePrevention()
    {
        var repo = new SqliteGameRepository(_paths);
        await repo.InitializeAsync();
        using var launcher = new GameLauncherService(repo, minimumSessionSeconds: 0);
        var settings = new AppSettings();

        // 1. Missing executable handled gracefully
        var missingGame = new Game
        {
            Title = "Ghost Game",
            InstallDirectory = Path.Combine(_tempRoot, "DoesNotExist"),
            ExecutablePath = Path.Combine(_tempRoot, "DoesNotExist", "ghost.exe"),
            LaunchMethod = LaunchMethod.DirectExecutable
        };
        await repo.UpsertGameAsync(missingGame);

        var missingResult = await launcher.LaunchAsync(missingGame, settings);
        Assert.False(missingResult.Success);
        Assert.True(missingResult.MissingExecutable);
        Assert.Contains("not found", missingResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 2. Real direct executable launch (cmd.exe with working directory containing spaces & special chars)
        var workDir = Path.Combine(_tempRoot, "Game Dir (Test & Spaces)");
        Directory.CreateDirectory(workDir);
        var markerFile = Path.Combine(workDir, "launched.txt");

        var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var liveGame = new Game
        {
            Title = "CMD Test Harness",
            InstallDirectory = workDir,
            ExecutablePath = cmdPath,
            LaunchArguments = "/c echo ok > launched.txt & ping -n 2 127.0.0.1 > nul",
            LaunchMethod = LaunchMethod.DirectExecutable
        };
        await repo.UpsertGameAsync(liveGame);

        var endedTcs = new TaskCompletionSource<GameSessionEndedEventArgs>();
        launcher.GameEnded += (_, args) =>
        {
            if (args.GameId == liveGame.Id) endedTcs.TrySetResult(args);
        };

        var launchResult = await launcher.LaunchAsync(liveGame, settings);
        Assert.True(launchResult.Success, launchResult.ErrorMessage);
        Assert.NotNull(launchResult.ProcessId);
        Assert.True(launcher.IsGameRunning(liveGame.Id));

        // Duplicate launch while running must be blocked
        var dupResult = await launcher.LaunchAsync(liveGame, settings);
        Assert.False(dupResult.Success);
        Assert.True(dupResult.AlreadyRunning);

        // Wait for process exit & playtime recording
        var completed = await Task.WhenAny(endedTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(endedTcs.Task, completed);
        Assert.False(launcher.IsGameRunning(liveGame.Id));
        Assert.True(File.Exists(markerFile), "Working directory was not set properly on launch.");

        var updated = await repo.GetByIdAsync(liveGame.Id);
        Assert.NotNull(updated?.LastPlayedUtc);
    }

    [Fact]
    public async Task ArtworkService_WorksOfflineCachesLocalSteamArtImportsCustomCoverAndClearsCache()
    {
        var repo = new SqliteGameRepository(_paths);
        await repo.InitializeAsync();

        var steamRoot = Path.Combine(_tempRoot, "SteamOffline");
        var libCache = Path.Combine(steamRoot, "appcache", "librarycache");
        Directory.CreateDirectory(libCache);
        var fakeCover = Path.Combine(libCache, "570_library_600x900.png");
        var fakeHero = Path.Combine(libCache, "570_library_hero.png");
        using (var bmpCover = new System.Drawing.Bitmap(600, 900)) bmpCover.Save(fakeCover, System.Drawing.Imaging.ImageFormat.Png);
        using (var bmpHero = new System.Drawing.Bitmap(1920, 620)) bmpHero.Save(fakeHero, System.Drawing.Imaging.ImageFormat.Png);

        var game = new Game
        {
            Title = "Dota 2",
            Platform = GamePlatform.Steam,
            PlatformGameId = "570",
            InstallDirectory = _tempRoot,
            ExecutablePath = Path.Combine(Environment.SystemDirectory, "notepad.exe")
        };
        await repo.UpsertGameAsync(game);

        using var unavailableProvider = new DirectSteamGridDbArtworkProvider(keyResolver: () => null, retryBaseDelayMs: 0);
        using var artwork = new ArtworkService(_paths, repo, new WindowsIconExtractor(), overrideSteamRoots: [steamRoot], artworkProvider: unavailableProvider);
        var settings = new AppSettings
        {
            PreferLocalSteamArtwork = true,
            AutoFetchArtwork = true
        };

        var art = await artwork.FetchArtworkAsync(game, settings);
        Assert.NotNull(art.CoverImagePath);
        Assert.True(File.Exists(art.CoverImagePath));
        Assert.Equal(CoverKind.RealCover, art.CoverKind);
        Assert.NotNull(art.BackgroundImagePath);
        Assert.True(File.Exists(art.BackgroundImagePath));

        // Import manual custom cover
        var userCover = Path.Combine(_tempRoot, "my_custom_cover.png");
        using (var bmpCustom = new System.Drawing.Bitmap(600, 900)) bmpCustom.Save(userCover, System.Drawing.Imaging.ImageFormat.Png);
        var importedPath = await artwork.ImportCustomCoverAsync(game.Id, userCover);
        Assert.True(File.Exists(importedPath));
        Assert.StartsWith(_paths.CoversCacheDirectory, importedPath, StringComparison.OrdinalIgnoreCase);

        // Clear cache frees cached Steam art/backgrounds while preserving the user's custom cover
        long freed = await artwork.ClearCacheAsync(resetDatabasePaths: true);
        Assert.True(freed > 0);
        var refreshed = await repo.GetByIdAsync(game.Id);
        Assert.Equal(importedPath, refreshed!.CoverImagePath);
        Assert.True(refreshed.UserCustomizedCover);
        Assert.Null(refreshed.BackgroundImagePath);
    }
}
