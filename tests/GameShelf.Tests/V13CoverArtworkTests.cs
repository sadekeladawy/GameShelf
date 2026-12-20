using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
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
public sealed class V13CoverArtworkTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Rule1_NeverClassifiesSmallOrSquareOrLandscapeImageAsRealCover_AndNeverUpscalessOnDecode()
    {
        var tempDir = CreateTempDir("Rule1");
        try
        {
            Assert.False(new ImageDimensionInfo(256, 256).IsRealCover);
            Assert.True(new ImageDimensionInfo(256, 256).IsIconClass);
            Assert.False(new ImageDimensionInfo(64, 64).IsRealCover);
            Assert.False(new ImageDimensionInfo(280, 420).IsRealCover); // < 300px wide
            Assert.False(new ImageDimensionInfo(460, 215).IsRealCover); // Steam landscape header
            Assert.True(new ImageDimensionInfo(600, 900).IsRealCover);
            Assert.True(new ImageDimensionInfo(342, 482).IsRealCover);

            // Verify ImageCacheService NEVER upscales a 128x128 image when a 480px decode width is requested
            var smallPng = Path.Combine(tempDir, "small_icon.png");
            SaveSolidPng(smallPng, 128, 128, System.Drawing.Color.Crimson);

            var cache = new ImageCacheService();
            var entry = await cache.LoadEntryAsync(smallPng, decodePixelWidth: 480);
            Assert.NotNull(entry);
            Assert.Equal(128, entry!.NativePixelWidth);
            Assert.Equal(128, entry.NativePixelHeight);
            Assert.True(entry.Bitmap.PixelWidth <= 128, $"Image was upscaled during decode to {entry.Bitmap.PixelWidth}px!");
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void HighResIconExtractor_Selects256pxEntryFromIcoAndExtractsFromSystemExe()
    {
        var tempDir = CreateTempDir("HighResIcon");
        try
        {
            // Build a multi-resolution .ico containing BOTH a 32x32 PNG entry and a 256x256 PNG entry
            var gameDir = Path.Combine(tempDir, "MyIndieGame");
            Directory.CreateDirectory(gameDir);
            var fakeExe = Path.Combine(gameDir, "MyIndieGame.exe");
            File.WriteAllText(fakeExe, "not-a-pe"); // Force fallback to nearby .ico!

            var icoPath = Path.Combine(gameDir, "MyIndieGame.ico");
            WriteMultiResPngIco(icoPath, 32, 256);

            var extractor = new WindowsIconExtractor();
            var outPng = Path.Combine(tempDir, "extracted.png");
            var info = extractor.ExtractBestIconToPng(
                new IconExtractionRequest("g1", "My Indie Game", fakeExe, gameDir),
                outPng);

            Assert.NotNull(info);
            Assert.True(File.Exists(info!.FilePath));
            Assert.Equal(256, info.PixelWidth);
            Assert.Equal(256, info.PixelHeight);
            Assert.Equal("Game .ico", info.Source);

            // Also verify real Windows system EXE extraction yields >= 32px valid PNG with recorded pixel size
            var explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var outSysPng = Path.Combine(tempDir, "explorer.png");
            var sysInfo = extractor.ExtractBestIconToPng(
                new IconExtractionRequest("sys", "Explorer", explorerExe, Path.GetDirectoryName(explorerExe)),
                outSysPng);

            Assert.NotNull(sysInfo);
            Assert.True(sysInfo!.PixelWidth >= 32 && sysInfo.PixelHeight >= 32);
            output.WriteLine($"Extracted explorer.exe icon: {sysInfo.PixelWidth}x{sysInfo.PixelHeight} via {sysInfo.Source}");
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task XboxManifestLogo_PicksLargestScaleVariantAsIconAndRenders600x900GeneratedCover()
    {
        var tempDir = CreateTempDir("XboxArt");
        try
        {
            var xboxGameDir = Path.Combine(tempDir, "XboxGames", "Forza Horizon 5", "Content");
            var assetsDir = Path.Combine(xboxGameDir, "Assets");
            Directory.CreateDirectory(assetsDir);

            SaveSolidPng(Path.Combine(assetsDir, "Square150x150Logo.scale-100.png"), 150, 150, System.Drawing.Color.DeepSkyBlue);
            SaveSolidPng(Path.Combine(assetsDir, "Square310x310Logo.scale-200.png"), 620, 620, System.Drawing.Color.OrangeRed);

            await File.WriteAllTextAsync(Path.Combine(xboxGameDir, "AppxManifest.xml"), """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
                  <Properties>
                    <Logo>Assets\StoreLogo.png</Logo>
                  </Properties>
                  <Applications>
                    <Application Id="Game">
                      <uap:VisualElements DisplayName="Forza Horizon 5"
                                          Square150x150Logo="Assets\Square150x150Logo.png"
                                          Square310x310Logo="Assets\Square310x310Logo.png" />
                    </Application>
                  </Applications>
                </Package>
                """);

            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var game = new Game
            {
                Id = "xbox_fh5",
                Title = "Forza Horizon 5",
                Platform = GamePlatform.Xbox,
                DiscoverySource = "Xbox",
                InstallDirectory = xboxGameDir,
                ExecutablePath = Path.Combine(xboxGameDir, "ForzaHorizon5.exe")
            };
            await repo.UpsertGameAsync(game);

            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer);

            var result = await artwork.FetchArtworkAsync(game, new AppSettings { AutoFetchArtwork = false });

            Assert.Equal(CoverKind.GeneratedCover, result.CoverKind);
            Assert.NotNull(result.CoverImagePath);
            Assert.StartsWith(paths.GeneratedCoversDirectory, result.CoverImagePath!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(620, result.IconPixelWidth);
            Assert.Equal(620, result.IconPixelHeight);

            var generatedDim = ImageMetadataHelper.InspectImageFile(result.CoverImagePath);
            Assert.NotNull(generatedDim);
            Assert.Equal(600, generatedDim!.Width);
            Assert.Equal(900, generatedDim.Height);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task SteamNestedSubfolder_AndSteamGridDbStrictMatching_AndFailureCooldown_AndOfflineWorkCleanly()
    {
        var tempDir = CreateTempDir("PriorityChain");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // 1. Steam modern hashed subfolder detection (offline)
            var steamRoot = Path.Combine(tempDir, "Steam");
            var hashedDir = Path.Combine(steamRoot, "appcache", "librarycache", "1091500", "a4f8b92c1e0d3a55");
            Directory.CreateDirectory(hashedDir);
            SaveSolidPng(Path.Combine(hashedDir, "library_600x900.png"), 600, 900, System.Drawing.Color.Gold);
            SaveSolidPng(Path.Combine(hashedDir, "library_hero.png"), 1920, 620, System.Drawing.Color.MidnightBlue);

            var steamGame = new Game
            {
                Id = "steam_cp77",
                Title = "Cyberpunk 2077",
                Platform = GamePlatform.Steam,
                PlatformGameId = "1091500",
                DiscoverySource = "Steam",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            };
            await repo.UpsertGameAsync(steamGame);

            // 2. SteamGridDB strict matching: wrong game must be REJECTED, exact/Roman match accepted, best static SFW 600x900 chosen
            byte[] sgdbGoodGrid = CreatePngBytes(600, 900, System.Drawing.Color.MediumPurple);
            byte[] sgdbHero = CreatePngBytes(1920, 620, System.Drawing.Color.DarkSlateBlue);
            int wrongGameRequests = 0;

            var handler = new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.Contains("/search/autocomplete/Blackwood"))
                {
                    wrongGameRequests++;
                    // Returns only a partial wrong match ("Blackwood Crossing") -> MUST BE REJECTED!
                    return JsonOk("""{"success":true,"data":[{"id":999,"name":"Blackwood Crossing"}]}""");
                }

                if (url.Contains("/search/autocomplete/Hades"))
                {
                    return JsonOk("""{"success":true,"data":[{"id":101,"name":"Hades"},{"id":202,"name":"Hades 2","release_date":1715040000}]}""");
                }

                if (url.Contains("/grids/game/202"))
                {
                    return JsonOk("""
                        {
                          "success": true,
                          "data": [
                            {"id":1,"score":999,"width":600,"height":900,"nsfw":true,"humor":false,"mime":"image/png","url":"https://img.test/nsfw.png"},
                            {"id":2,"score":888,"width":600,"height":900,"nsfw":false,"humor":true,"mime":"image/png","url":"https://img.test/humor.png"},
                            {"id":3,"score":50,"width":342,"height":482,"nsfw":false,"humor":false,"mime":"image/png","url":"https://img.test/small.png"},
                            {"id":4,"score":120,"width":600,"height":900,"nsfw":false,"humor":false,"mime":"image/png","url":"https://img.test/best_600x900.png"}
                          ]
                        }
                        """);
                }

                if (url.Contains("/heroes/game/202"))
                {
                    return JsonOk("""{"success":true,"data":[{"id":5,"score":75,"nsfw":false,"humor":false,"url":"https://img.test/hero.png"}]}""");
                }

                if (url == "https://img.test/best_600x900.png")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sgdbGoodGrid) };
                }

                if (url == "https://img.test/hero.png")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sgdbHero) };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var provider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "unit-test-sgdb-key", httpClient: http, retryBaseDelayMs: 0);
            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: [steamRoot], coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: provider);

            var sgdbSettings = new AppSettings { AutoFetchArtwork = true, PreferLocalSteamArtwork = true };

            // Steam nested subfolder works offline
            var steamRes = await artwork.FetchArtworkAsync(steamGame, new AppSettings { AutoFetchArtwork = false, PreferLocalSteamArtwork = true });
            Assert.Equal(CoverKind.RealCover, steamRes.CoverKind);
            Assert.Equal("Steam Local Cache", steamRes.Source);
            Assert.NotNull(steamRes.BackgroundImagePath);

            // Wrong game match ("Blackwood" vs "Blackwood Crossing") is REJECTED -> falls back to generated cover + sets 7-day cooldown
            var wrongMatchGame = new Game
            {
                Id = "wrong_bw",
                Title = "Blackwood",
                Platform = GamePlatform.Custom,
                DiscoverySource = "Folder scan",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            };
            await repo.UpsertGameAsync(wrongMatchGame);

            var bwRes1 = await artwork.FetchArtworkAsync(wrongMatchGame, sgdbSettings);
            Assert.Equal(CoverKind.GeneratedCover, bwRes1.CoverKind);
            Assert.NotNull(bwRes1.ArtworkLastFailedUtc);
            Assert.Equal(1, wrongGameRequests);

            // Second automatic fetch within 7 days MUST NOT retry remote SGDB
            var bwRes2 = await artwork.FetchArtworkAsync(wrongMatchGame, sgdbSettings, forceRefresh: false);
            Assert.Equal(1, wrongGameRequests);
            Assert.Equal(CoverKind.GeneratedCover, bwRes2.CoverKind);

            // Pressing "Refresh artwork" (forceRefresh: true) bypasses the 7-day cooldown
            _ = await artwork.FetchArtworkAsync(wrongMatchGame, sgdbSettings, forceRefresh: true);
            Assert.Equal(2, wrongGameRequests);

            // Valid match ("Hades II" -> "Hades 2") picks best SFW static 600x900 grid + hero + release year
            var hades2 = new Game
            {
                Id = "epic_hades2",
                Title = "Hades II",
                Platform = GamePlatform.Epic,
                DiscoverySource = "Epic",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            };
            await repo.UpsertGameAsync(hades2);

            var h2Res = await artwork.FetchArtworkAsync(hades2, sgdbSettings);
            Assert.Equal(CoverKind.RealCover, h2Res.CoverKind);
            Assert.Equal("SteamGridDB", h2Res.Source);
            Assert.NotNull(h2Res.BackgroundImagePath);
            Assert.Equal(2024, h2Res.ReleaseYear);

            // Offline resilience: throwing HttpClient must never crash and must still produce crisp 600x900 generated cover
            using var offlineHttp = new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("No internet")));
            using var offlineProvider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "unit-test-sgdb-key", httpClient: offlineHttp, retryBaseDelayMs: 0);
            using var offlineArtwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: offlineHttp, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: offlineProvider);
            var offlineGame = new Game
            {
                Id = "offline_1",
                Title = "Offline Adventure",
                Platform = GamePlatform.Manual,
                DiscoverySource = "Manual",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            };
            await repo.UpsertGameAsync(offlineGame);

            var offRes = await offlineArtwork.FetchArtworkAsync(offlineGame, sgdbSettings);
            Assert.Equal(CoverKind.GeneratedCover, offRes.CoverKind);
            Assert.True(File.Exists(offRes.CoverImagePath));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task CustomCover_AlwaysWins_NeverOverwritten_AndResetRestoresAutomaticCover()
    {
        var tempDir = CreateTempDir("CustomCover");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var game = new Game
            {
                Id = "custom_1",
                Title = "Custom Poster Game",
                Platform = GamePlatform.Custom,
                DiscoverySource = "Folder scan",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            };
            await repo.UpsertGameAsync(game);

            var userPoster = Path.Combine(tempDir, "my_poster.png");
            SaveSolidPng(userPoster, 600, 900, System.Drawing.Color.ForestGreen);

            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer);
            var settings = new AppSettings { AutoFetchArtwork = false };

            var importedPath = await artwork.ImportCustomCoverAsync(game.Id, userPoster);
            var loaded = (await repo.GetByIdAsync(game.Id))!;
            Assert.True(loaded.UserCustomizedCover);
            Assert.Equal(CoverKind.CustomCover, loaded.CoverKind);
            Assert.Equal(importedPath, loaded.CoverImagePath);

            // Force refresh MUST NOT overwrite custom cover
            var afterRefresh = await artwork.FetchArtworkAsync(loaded, settings, forceRefresh: true);
            Assert.Equal(importedPath, afterRefresh.CoverImagePath);
            Assert.Equal(CoverKind.CustomCover, afterRefresh.CoverKind);

            // Regenerate covers MUST NOT overwrite custom cover
            var afterRegen = await artwork.RegenerateGeneratedCoverAsync(loaded, settings, forceRegenerate: true);
            Assert.Equal(importedPath, afterRegen.CoverImagePath);
            Assert.Equal(CoverKind.CustomCover, afterRegen.CoverKind);

            // Clear cache MUST NOT delete custom cover
            await artwork.ClearCacheAsync(resetDatabasePaths: true);
            Assert.True(File.Exists(importedPath));
            var afterClear = (await repo.GetByIdAsync(game.Id))!;
            Assert.Equal(importedPath, afterClear.CoverImagePath);

            // Explicit "Reset to automatic cover" replaces it with a crisp 600x900 generated cover
            var afterReset = await artwork.ResetToAutomaticCoverAsync(afterClear, settings);
            Assert.Equal(CoverKind.GeneratedCover, afterReset.CoverKind);
            Assert.False(afterClear.UserCustomizedCover);
            Assert.NotEqual(importedPath, afterReset.CoverImagePath);
            Assert.True(File.Exists(afterReset.CoverImagePath));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task Bulk520Games_GeneratesCoversInBackgroundWithoutFreezingAndReportsProgress()
    {
        var tempDir = CreateTempDir("Bulk520");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var settingsSvc = new SettingsService(repo);
            var cfg = await settingsSvc.LoadAsync();
            cfg.AutoFetchArtwork = false;
            cfg.PreferLocalSteamArtwork = false;
            await settingsSvc.SaveAsync(cfg);

            var games = Enumerable.Range(1, 520).Select(i => new Game
            {
                Id = $"bulk_{i:000}",
                Title = $"Bulk Generated Title {i:000}",
                Platform = GamePlatform.Custom,
                DiscoverySource = "Folder scan",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            }).ToList();
            await repo.UpsertGamesAsync(games);

            using var renderer = new GeneratedCoverRenderer(workerCount: 2);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer);
            using var queue = new ArtworkQueueService(artwork, settingsSvc);

            int progressEvents = 0;
            int updatedCount = 0;
            int maxObservedTotal = 0;
            var doneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            queue.ArtworkUpdated += (_, _) => Interlocked.Increment(ref updatedCount);
            queue.ProgressChanged += (_, e) =>
            {
                Interlocked.Increment(ref progressEvents);
                if (e.TotalCount > maxObservedTotal) maxObservedTotal = e.TotalCount;
                if (!e.IsBusy && Volatile.Read(ref updatedCount) >= 520)
                {
                    doneTcs.TrySetResult();
                }
            };

            var sw = Stopwatch.StartNew();
            queue.Enqueue(games, forceRefresh: false, actionLabel: "Preparing covers");
            // Enqueue must return immediately without blocking caller thread!
            double enqueueMs = sw.Elapsed.TotalMilliseconds;
            Assert.True(enqueueMs < 500, $"Enqueue blocked caller for {enqueueMs:0.0} ms");

            var completed = await Task.WhenAny(doneTcs.Task, Task.Delay(TimeSpan.FromSeconds(45)));
            sw.Stop();

            output.WriteLine($"Bulk 520 covers: enqueue={enqueueMs:0.1} ms, total={sw.Elapsed.TotalSeconds:0.2} s, updated={updatedCount}/520, progressEvents={progressEvents}, maxTotal={maxObservedTotal}");
            Assert.Same(doneTcs.Task, completed);
            Assert.Equal(520, updatedCount);
            Assert.True(progressEvents >= 2);
            Assert.Equal(520, maxObservedTotal);

            var sampleCover = Path.Combine(paths.GeneratedCoversDirectory, "bulk_001.png");
            var dim = ImageMetadataHelper.InspectImageFile(sampleCover);
            Assert.NotNull(dim);
            Assert.Equal(600, dim!.Width);
            Assert.Equal(900, dim.Height);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void VisualCapture_GeneratesV130BeforeAfterAndMultiDpiScreenshotsWhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V130_SCREENSHOT_DIR");
        if (string.IsNullOrWhiteSpace(outDir))
        {
            return;
        }

        Directory.CreateDirectory(outDir);
        var tempDir = CreateTempDir("V130Shots");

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
                var launcher = new GameLauncherService(repo);
                using var renderer = new GeneratedCoverRenderer(workerCount: 2);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), coverRenderer: renderer);
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new NoopDialogService();
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
                using var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                orchestrator.ScanAsync(settingsSvc.Current).GetAwaiter().GetResult();

                // Add a synthetic game with NO icon at all (monogram cover) + a synthetic game with a custom cover
                var noIconGame = new Game
                {
                    Id = "v130_noicon",
                    Title = "Hollow Horizon",
                    Platform = GamePlatform.Manual,
                    DiscoverySource = "Manual",
                    InstallDirectory = tempDir,
                    ExecutablePath = string.Empty,
                    IsInstalled = true,
                    AddedUtc = DateTime.UtcNow.AddMinutes(-5)
                };
                var customCoverGame = new Game
                {
                    Id = "v130_custom",
                    Title = "Starlight Drift",
                    Platform = GamePlatform.Custom,
                    DiscoverySource = "Custom",
                    InstallDirectory = tempDir,
                    ExecutablePath = string.Empty,
                    IsInstalled = true,
                    IsFavorite = true,
                    AddedUtc = DateTime.UtcNow.AddMinutes(-3)
                };
                repo.UpsertGamesAsync([noIconGame, customCoverGame]).GetAwaiter().GetResult();

                // Create a clean high-res 600x900 custom poster artwork for "Starlight Drift"
                var customPosterSrc = Path.Combine(tempDir, "starlight_custom_poster.png");
                CreateStylizedCustomPosterPng(customPosterSrc);
                artwork.ImportCustomCoverAsync(customCoverGame.Id, customPosterSrc).GetAwaiter().GetResult();

                // Run the full v1.3.0 artwork pipeline on EVERY discovered + synthetic game!
                var allGames = repo.GetAllGamesAsync().GetAwaiter().GetResult();
                foreach (var g in allGames)
                {
                    artwork.FetchArtworkAsync(g, settingsSvc.Current, forceRefresh: false).GetAwaiter().GetResult();
                }

                // Give Hero + Resume games play history for realistic Home view
                var steamHero = allGames.FirstOrDefault(g => g.Platform == GamePlatform.Steam && g.CoverKind == CoverKind.RealCover)
                    ?? allGames.FirstOrDefault();
                if (steamHero is not null)
                {
                    steamHero.LastPlayedUtc = DateTime.UtcNow.AddHours(-2);
                    steamHero.TotalPlaytimeSeconds = 152_640;
                    steamHero.IsFavorite = true;
                    repo.UpsertGameAsync(steamHero).GetAwaiter().GetResult();
                }

                var resume1 = allGames.FirstOrDefault(g => g.Id != steamHero?.Id && g.CoverKind == CoverKind.GeneratedCover);
                if (resume1 is not null)
                {
                    resume1.LastPlayedUtc = DateTime.UtcNow.AddDays(-1);
                    resume1.TotalPlaytimeSeconds = 41_400;
                    repo.UpsertGameAsync(resume1).GetAwaiter().GetResult();
                }

                var resume2 = allGames.FirstOrDefault(g => g.Id != steamHero?.Id && g.Id != resume1?.Id && g.Id == customCoverGame.Id);
                if (resume2 is not null)
                {
                    resume2.LastPlayedUtc = DateTime.UtcNow.AddDays(-2);
                    resume2.TotalPlaytimeSeconds = 18_900;
                    repo.UpsertGameAsync(resume2).GetAwaiter().GetResult();
                }

                mainVm.ReloadLibraryAsync().GetAwaiter().GetResult();

                var window = new MainWindow(mainVm, settingsSvc)
                {
                    Width = 1280,
                    Height = 820,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Topmost = true
                };
                window.Show();
                WpfStaTestHost.Pump(900);
                WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Acrylic, 70, true, out _);
                WpfStaTestHost.Pump(250);

                // 1. Home view (Hero + Resume + mixed library of Steam real posters, Folder/Registry generated covers, No-Icon monogram, Custom cover)
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_after_home.png"), 96);

                // 2. Full Library view (clean grid showing all cover types side by side!)
                window.NavigateWithTransition(NavigationSection.AllGames);
                WpfStaTestHost.Pump(600);
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_after_library_mix.png"), 96);

                // 3. Multi-DPI crispness captures at 100%, 125%, 150%, 200% DPI (96, 120, 144, 192 DPI)
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_dpi_100.png"), 96);
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_dpi_125.png"), 120);
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_dpi_150.png"), 144);
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_dpi_200.png"), 192);

                // 4. Game Details panel showing large cover + hero backdrop
                var detailTarget = mainVm.FilteredGames.FirstOrDefault(g => g.HasDetailsHeroBackdrop) ?? mainVm.FilteredGames.First();
                mainVm.SelectGameCommand.Execute(detailTarget);
                WpfStaTestHost.Pump(450);
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_after_details_hero.png"), 96);
                mainVm.CloseDetailsCommand.Execute(null);
                WpfStaTestHost.Pump(350);

                // 5. Settings -> Artwork section (scrolled directly to the ARTWORK card)
                window.NavigateWithTransition(NavigationSection.Settings);
                WpfStaTestHost.Pump(600);
                var settingsView = FindDescendant<SettingsView>(window);
                var settingsScroll = settingsView is not null ? FindDescendant<System.Windows.Controls.ScrollViewer>(settingsView) : null;
                settingsScroll?.ScrollToVerticalOffset(1720);
                WpfStaTestHost.Pump(250);
                CaptureWindowVisual(window, Path.Combine(outDir, "v130_after_settings_artwork.png"), 96);

                window.Close();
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

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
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
        }

        var rtb = new RenderTargetBitmap(pixelW, pixelH, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static void CreateStylizedCustomPosterPng(string filePath)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var sky = new LinearGradientBrush(
                Color.FromRgb(0x14, 0x22, 0x4A),
                Color.FromRgb(0x4B, 0x21, 0x46),
                new Point(0.2, 0.0),
                new Point(0.8, 1.0));
            dc.DrawRectangle(sky, null, new Rect(0, 0, 600, 900));

            var sun = new RadialGradientBrush(Color.FromRgb(0xFF, 0xA6, 0x6B), Color.FromArgb(0x00, 0xFF, 0x6B, 0x8A))
            { Center = new Point(0.5, 0.38), RadiusX = 0.36, RadiusY = 0.28 };
            dc.DrawEllipse(sun, null, new Point(300, 340), 210, 210);

            var ridge = new PathGeometry();
            var fig = new PathFigure { StartPoint = new Point(0, 640) };
            fig.Segments.Add(new LineSegment(new Point(170, 500), true));
            fig.Segments.Add(new LineSegment(new Point(320, 580), true));
            fig.Segments.Add(new LineSegment(new Point(470, 470), true));
            fig.Segments.Add(new LineSegment(new Point(600, 590), true));
            fig.Segments.Add(new LineSegment(new Point(600, 900), true));
            fig.Segments.Add(new LineSegment(new Point(0, 900), true));
            fig.IsClosed = true;
            ridge.Figures.Add(fig);
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x14, 0x10, 0x22)), null, ridge);

            var tf = new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var title = new FormattedText("STARLIGHT\nDRIFT", System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, 56, Brushes.White, 1.0)
            {
                MaxTextWidth = 520,
                TextAlignment = TextAlignment.Center
            };
            dc.DrawText(title, new Point(40, 660));
        }

        var rtb = new RenderTargetBitmap(600, 900, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        enc.Save(fs);
    }

    private static void WriteMultiResPngIco(string filePath, params int[] sizes)
    {
        var entries = sizes.Select(s => (Size: s, Bytes: CreatePngBytes(s, s, System.Drawing.Color.CornflowerBlue))).ToList();
        using var fs = File.Create(filePath);
        Span<byte> hdr = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[0..2], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..6], (ushort)entries.Count);
        fs.Write(hdr);

        uint offset = (uint)(6 + 16 * entries.Count);
        Span<byte> dir = stackalloc byte[16];
        foreach (var e in entries)
        {
            dir.Clear();
            dir[0] = e.Size >= 256 ? (byte)0 : (byte)e.Size;
            dir[1] = e.Size >= 256 ? (byte)0 : (byte)e.Size;
            dir[2] = 0;
            dir[3] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(dir[4..6], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dir[6..8], 32);
            BinaryPrimitives.WriteUInt32LittleEndian(dir[8..12], (uint)e.Bytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(dir[12..16], offset);
            fs.Write(dir);
            offset += (uint)e.Bytes.Length;
        }

        foreach (var e in entries) fs.Write(e.Bytes);
    }

    private static void SaveSolidPng(string filePath, int width, int height, System.Drawing.Color color)
    {
        File.WriteAllBytes(filePath, CreatePngBytes(width, height, color));
    }

    private static byte[] CreatePngBytes(int width, int height, System.Drawing.Color color)
    {
        using var bmp = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(color);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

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
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v130_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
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
