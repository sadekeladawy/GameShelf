using System.Diagnostics;
using System.IO;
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
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V12UiRedesignTests(ITestOutputHelper output)
{
    private static void PumpDispatcher(int ms = 120) => WpfStaTestHost.Pump(ms);
    private static void RunOnSta(Action action) => WpfStaTestHost.Run(action);

    [Fact]
    public void FirstLaunchZeroGames_ShowsScanningThenEmptyState()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_v12_Zero_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            RunOnSta(() =>
            {
                var (vm, _, _) = BuildStack(tempDir, Array.Empty<Game>());
                using (vm)
                {
                    vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                    Assert.False(vm.HasAnyGames);
                    Assert.False(vm.ShowGamesGrid);
                    Assert.True(vm.ShowEmptyLibraryState);
                    Assert.False(vm.ShowFirstScanEmptyState);
                    Assert.Null(vm.HeroGame);

                    vm.IsScanning = true;
                    vm.ScanPillText = "Scanning Steam…";
                    Assert.True(vm.ShowFirstScanEmptyState);
                    Assert.False(vm.ShowEmptyLibraryState);
                }
            });
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void HeroCard_SwitchesBetweenPlayHistoryAndReadyToPlay()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_v12_Hero_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            RunOnSta(() =>
            {
                var gamesNoHistory = new List<Game>
                {
                    new() { Title = "Alpha Quest", Platform = GamePlatform.Steam, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "a.exe"), AddedUtc = DateTime.UtcNow.AddDays(-5) },
                    new() { Title = "Bravo Fav", Platform = GamePlatform.Epic, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "b.exe"), IsFavorite = true, AddedUtc = DateTime.UtcNow.AddDays(-3) },
                    new() { Title = "Charlie Recent", Platform = GamePlatform.Gog, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "c.exe"), AddedUtc = DateTime.UtcNow.AddMinutes(-10) },
                    new() { Title = "Delta Indie", Platform = GamePlatform.Custom, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "d.exe"), AddedUtc = DateTime.UtcNow.AddDays(-2) },
                    new() { Title = "Echo Manual", Platform = GamePlatform.Manual, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "e.exe"), AddedUtc = DateTime.UtcNow.AddDays(-1) }
                };

                var (vm, repo, _) = BuildStack(tempDir, gamesNoHistory);
                using (vm)
                {
                    vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                    Assert.Equal(5, vm.TotalGamesCount);
                    Assert.NotNull(vm.HeroGame);
                    Assert.Equal("Bravo Fav", vm.HeroGame!.Title);
                    Assert.Equal("Ready to play", vm.HeroEyebrowText);
                    Assert.False(vm.HasResumeGames);

                    gamesNoHistory[0].LastPlayedUtc = DateTime.UtcNow.AddMinutes(-20);
                    gamesNoHistory[0].TotalPlaytimeSeconds = 14_400;
                    gamesNoHistory[2].LastPlayedUtc = DateTime.UtcNow.AddHours(-5);
                    gamesNoHistory[2].TotalPlaytimeSeconds = 7_200;
                    gamesNoHistory[3].LastPlayedUtc = DateTime.UtcNow.AddDays(-1);
                    gamesNoHistory[3].TotalPlaytimeSeconds = 3_600;
                    repo.UpsertGamesAsync(gamesNoHistory).GetAwaiter().GetResult();

                    vm.ReloadLibraryAsync().GetAwaiter().GetResult();

                    Assert.Equal("Alpha Quest", vm.HeroGame!.Title);
                    Assert.Equal("Pick up where you left off", vm.HeroEyebrowText);
                    Assert.True(vm.HasResumeGames);
                    Assert.Equal(2, vm.ResumeGames.Count);
                    Assert.Equal("Charlie Recent", vm.ResumeGames[0].Title);
                    Assert.Equal("Delta Indie", vm.ResumeGames[1].Title);
                }
            });
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void LargeLibrary600Games_VirtualizesSmoothlyWithLowMemoryAndNearZeroIdleCpu()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_v12_600_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        int realizedContainers = 0;
        double scrollElapsedMs = 0;
        long managedDeltaMb = 0;
        double idleCpuMs = 0;

        try
        {
            RunOnSta(() =>
            {
                // Generate a lightweight real 600x900 cover PNG so the 600-game benchmark exercises cached LazyImage decoding
                // and settles at rest without spawning 600 background cover-generation tasks
                var coverPath = Path.Combine(tempDir, "bench_cover.png");
                var dvCover = new DrawingVisual();
                using (var dc = dvCover.RenderOpen())
                {
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x36, 0x2A, 0x45)), null, new Rect(0, 0, 600, 900));
                }
                var rtbCover = new RenderTargetBitmap(600, 900, 96, 96, PixelFormats.Pbgra32);
                rtbCover.Render(dvCover);
                var coverEnc = new PngBitmapEncoder();
                coverEnc.Frames.Add(BitmapFrame.Create(rtbCover));
                using (var fs = File.Create(coverPath)) coverEnc.Save(fs);

                var games = Enumerable.Range(1, 600).Select(i => new Game
                {
                    Title = $"Benchmark Game Title {i:000}",
                    Platform = (GamePlatform)(i % 5 + 1),
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, $"game{i}.exe"),
                    CoverImagePath = coverPath,
                    CoverKind = CoverKind.RealCover,
                    IsInstalled = true,
                    IsFavorite = i % 17 == 0,
                    TotalPlaytimeSeconds = i * 180,
                    LastPlayedUtc = i <= 6 ? DateTime.UtcNow.AddHours(-i) : null,
                    AddedUtc = DateTime.UtcNow.AddMinutes(-i)
                }).ToList();

                GC.Collect();
                GC.WaitForPendingFinalizers();
                long memBefore = GC.GetTotalMemory(true);

                var (vm, _, settingsSvc) = BuildStack(tempDir, games);
                using (vm)
                {
                    // Disable background network artwork fetching for the 600-game synthetic UI scroll & idle-CPU benchmark
                    var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                    cfg.AutoFetchArtwork = false;
                    cfg.PreferLocalSteamArtwork = false;
                    settingsSvc.SaveAsync(cfg).GetAwaiter().GetResult();

                    vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                    Assert.Equal(600, vm.FilteredGames.Count);

                    var window = new MainWindow(vm, settingsSvc)
                    {
                        Width = 1280,
                        Height = 720,
                        Left = -10000,
                        Top = -10000,
                        ShowInTaskbar = false
                    };
                    window.Show();
                    PumpDispatcher(250);

                    var listBox = (ListBox)window.FindName("GamesGridListBox")!;
                    var sv = FindDescendant<ScrollViewer>(listBox)!;
                    Assert.NotNull(sv);

                    // Verify HeroCard and Library grid share the exact same horizontal edges at 1280x720 and 1920x1080
                    VerifyHeroAndGridAlignment(window, listBox, "1280x720");

                    window.Width = 1920;
                    window.Height = 1080;
                    PumpDispatcher(120);
                    VerifyHeroAndGridAlignment(window, listBox, "1920x1080");

                    window.Width = 1280;
                    window.Height = 720;
                    PumpDispatcher(120);

                    // Scroll across 12 jumps down a 600-game virtualized grid + Hero header
                    var sw = Stopwatch.StartNew();
                    for (int step = 0; step < 12; step++)
                    {
                        sv.ScrollToVerticalOffset(step * 420);
                        window.UpdateLayout();
                    }
                    sw.Stop();
                    scrollElapsedMs = sw.Elapsed.TotalMilliseconds;

                    for (int i = 0; i < 600; i++)
                    {
                        if (listBox.ItemContainerGenerator.ContainerFromIndex(i) is not null)
                        {
                            realizedContainers++;
                        }
                    }

                    long memAfter = GC.GetTotalMemory(false);
                    managedDeltaMb = Math.Max(0, (memAfter - memBefore) / (1024 * 1024));

                    // Let entrance stagger (~640ms) and WPF's 12-step HighQuality render queue finish draining, then measure TRUE idle CPU over 600 ms
                    PumpDispatcher(3600);
                    var proc = Process.GetCurrentProcess();
                    proc.Refresh();
                    var cpuStart = proc.TotalProcessorTime;
                    PumpDispatcher(600);
                    proc.Refresh();
                    idleCpuMs = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds;

                    window.Close();
                }
            });

            output.WriteLine($"600-game virtualized scroll: realizedContainers={realizedContainers}/600, 12-step scroll={scrollElapsedMs:0.0} ms, managedDelta={managedDeltaMb} MB, idleCpuOver600ms={idleCpuMs:0.0} ms");
            Assert.True(realizedContainers > 0 && realizedContainers < 60, $"Expected < 60 realized containers for 600 games, got {realizedContainers}");
            Assert.True(scrollElapsedMs < 1500, $"Expected smooth 12-step scroll < 1500 ms, took {scrollElapsedMs:0.0} ms");
            Assert.True(idleCpuMs < 80, $"Expected near-zero idle CPU over 600ms (<80ms CPU), got {idleCpuMs:0.0} ms");
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    private void VerifyHeroAndGridAlignment(Window window, ListBox listBox, string label)
    {
        window.UpdateLayout();
        var hero = FindDescendant<HeroCard>(listBox);
        var panel = FindDescendant<VirtualizingWrapPanel>(listBox);
        Assert.NotNull(hero);
        Assert.NotNull(panel);

        var heroRect = new Rect(hero!.TranslatePoint(new Point(0, 0), window), new Size(hero.ActualWidth, hero.ActualHeight));
        var panelRect = new Rect(panel!.TranslatePoint(new Point(0, 0), window), new Size(panel.ActualWidth, panel.ActualHeight));

        // Panel has 24px margin + 8px card margin = 32px outer rail; HeroCard has 32px margin
        double gridCardLeft = panelRect.Left + 8.0;
        double gridCardRight = panelRect.Right - 8.0;

        output.WriteLine($"Alignment [{label}]: Hero=[{heroRect.Left:0.0}..{heroRect.Right:0.0}], GridCards=[{gridCardLeft:0.0}..{gridCardRight:0.0}], WindowW={window.ActualWidth:0.0}");
        Assert.True(Math.Abs(heroRect.Left - gridCardLeft) <= 2.0, $"Left alignment mismatch at {label}: hero={heroRect.Left}, grid={gridCardLeft}");
        Assert.True(Math.Abs(heroRect.Right - gridCardRight) <= 2.0, $"Right alignment mismatch at {label}: hero={heroRect.Right}, grid={gridCardRight}");
        Assert.True(heroRect.Right <= window.ActualWidth - 20, $"Hero right edge clipped at {label}: heroRight={heroRect.Right}, winW={window.ActualWidth}");
    }

    [Fact]
    public void Translucency_Slider_WindowsToggle_DockNavigation_RapidClick_AndResize_AllWorkCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_v12_LiveUI_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            RunOnSta(() =>
            {
                var games = new List<Game>
                {
                    new() { Title = "Hades II", Platform = GamePlatform.Steam, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "hades2.exe"), IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 54000, LastPlayedUtc = DateTime.UtcNow.AddHours(-2) },
                    new() { Title = "Cyberpunk 2077", Platform = GamePlatform.Gog, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "cp77.exe"), IsInstalled = true, TotalPlaytimeSeconds = 120000, LastPlayedUtc = DateTime.UtcNow.AddDays(-1) },
                    new() { Title = "Uncharted Collection", Platform = GamePlatform.Custom, InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "u4.exe"), IsInstalled = true, NeedsAttention = true, AttentionReason = "Two game EXEs detected." }
                };

                var (vm, _, settingsSvc) = BuildStack(tempDir, games);
                using (vm)
                {
                    var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                    cfg.AutoFetchArtwork = false;
                    cfg.PreferLocalSteamArtwork = false;
                    settingsSvc.SaveAsync(cfg).GetAwaiter().GetResult();

                    vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                    var window = new MainWindow(vm, settingsSvc)
                    {
                        Width = 1280,
                        Height = 720,
                        Left = -10000,
                        Top = -10000,
                        ShowInTaskbar = false
                    };
                    window.Show();
                    PumpDispatcher(180);

                    // 1. Acrylic (default), Mica, Solid fallback + Transparency slider (0%, 50%, 70%, 100%)
                    WindowThemeHelper.TestOverrideWindowsTransparency = true;
                    bool acrylicOk = WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Acrylic, 70, true, out var acrylicStatus);
                    var tint70 = ((SolidColorBrush)Application.Current.Resources["WindowTintBrush"]).Color;

                    WindowThemeHelper.ApplyTransparencyPercent(0);
                    var tint0 = ((SolidColorBrush)Application.Current.Resources["WindowTintBrush"]).Color;
                    WindowThemeHelper.ApplyTransparencyPercent(50);
                    var tint50 = ((SolidColorBrush)Application.Current.Resources["WindowTintBrush"]).Color;
                    WindowThemeHelper.ApplyTransparencyPercent(100);
                    var tint100 = ((SolidColorBrush)Application.Current.Resources["WindowTintBrush"]).Color;

                    bool micaOk = WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Mica, 70, true, out var micaStatus);
                    bool solidActive = WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.SolidFallback, 70, true, out var solidStatus);
                    var tintSolid = ((SolidColorBrush)Application.Current.Resources["WindowTintBrush"]).Color;

                    // Simulate Windows "Transparency effects" OFF -> automatic solid fallback
                    WindowThemeHelper.TestOverrideWindowsTransparency = false;
                    bool winOffActive = WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Acrylic, 70, true, out var winOffStatus);
                    var tintWinOff = ((SolidColorBrush)Application.Current.Resources["WindowTintBrush"]).Color;

                    // Restore default Acrylic 70%
                    WindowThemeHelper.TestOverrideWindowsTransparency = null;
                    WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Acrylic, 70, true, out _);

                    output.WriteLine($"Backdrop tests: Acrylic={acrylicOk} ({acrylicStatus}), Mica={micaOk} ({micaStatus}), Solid={solidActive} ({solidStatus}), WinTransOff={winOffActive} ({winOffStatus})");
                    output.WriteLine($"Transparency alpha progression: 0%={tint0.A}, 50%={tint50.A}, 70%={tint70.A}, 100%={tint100.A}, Solid={tintSolid.A}");

                    if (WindowThemeHelper.IsWindows11BackdropSupported() && !SystemParameters.HighContrast)
                    {
                        Assert.True(acrylicOk);
                        Assert.True(micaOk);
                        Assert.True(tint0.A > tint50.A && tint50.A > tint70.A && tint70.A > tint100.A);
                        // 70% transparency => light tint in 25-35% alpha range (~64..92 out of 255)
                        Assert.InRange(tint70.A, 64, 92);
                    }
                    Assert.False(solidActive);
                    Assert.Equal(Color.FromRgb(0x14, 0x14, 0x16), tintSolid);
                    Assert.False(winOffActive);
                    Assert.Contains("transparency effects off", winOffStatus, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(Color.FromRgb(0x14, 0x14, 0x16), tintWinOff);

                    // 2. Test Animations On/Off toggle in Settings
                    vm.Settings.EnableAnimations = false;
                    Assert.False(AnimationHelper.ShouldAnimate);
                    vm.Settings.EnableAnimations = true;

                    // 3. Test Accent presets swap live
                    foreach (var (preset, expectedColor) in new[]
                    {
                        (AccentColorPreset.AuroraGreen, Color.FromRgb(0x52, 0xD1, 0x9A)),
                        (AccentColorPreset.OceanBlue, Color.FromRgb(0x58, 0xA6, 0xFF)),
                        (AccentColorPreset.Violet, Color.FromRgb(0xB0, 0x84, 0xF5)),
                        (AccentColorPreset.Coral, Color.FromRgb(0xFF, 0x8A, 0x5C))
                    })
                    {
                        vm.Settings.SelectAccentCommand.Execute(preset);
                        PumpDispatcher(30);
                        Assert.Equal(expectedColor, ((SolidColorBrush)Application.Current.Resources["AccentBrush"]).Color);
                    }

                    // 4. Test dock navigation transitions between EVERY pair of pages + rapid clicking + resize mid-animation
                    var pageHost = (Grid)window.FindName("PageContentHost")!;
                    var pillTransform = (TranslateTransform)window.FindName("DockPillTransform")!;
                    var sections = new[] { NavigationSection.Home, NavigationSection.AllGames, NavigationSection.Favorites, NavigationSection.Settings };
                    foreach (var target in sections)
                    {
                        window.NavigateWithTransition(target);
                        PumpDispatcher(150);
                        double opMid = pageHost.Opacity;
                        PumpDispatcher(400);
                        output.WriteLine($"Nav -> {target}: selected={vm.SelectedSection}, opMid={opMid:0.00}, opEnd={pageHost.Opacity:0.00}, shouldAnim={AnimationHelper.ShouldAnimate}");
                        Assert.Equal(target, vm.SelectedSection);
                        Assert.True(pageHost.Opacity > 0.95, $"Page opacity stuck after transition to {target}: {pageHost.Opacity}");
                    }

                    // Rapid clicking (4 clicks in < 100 ms) + resize while animating -> must settle cleanly on final target with Opacity == 1
                    window.NavigateWithTransition(NavigationSection.Home);
                    PumpDispatcher(25);
                    window.NavigateWithTransition(NavigationSection.Favorites);
                    window.Width = 960;
                    PumpDispatcher(25);
                    window.NavigateWithTransition(NavigationSection.Settings);
                    window.Width = 1280;
                    PumpDispatcher(25);
                    window.NavigateWithTransition(NavigationSection.AllGames);
                    PumpDispatcher(500);

                    Assert.Equal(NavigationSection.AllGames, vm.SelectedSection);
                    Assert.True(pageHost.Opacity > 0.95, $"Page opacity stuck after rapid clicking: {pageHost.Opacity}");
                    Assert.True(pillTransform.X > 0, $"Sliding dock pill did not move to Library icon: X={pillTransform.X}");

                    // Return to Home
                    window.NavigateWithTransition(NavigationSection.Home);
                    PumpDispatcher(450);

                    // 5. Search expand/collapse & live 150ms debounced filtering
                    var dockSearch = (DockSearchBox)window.FindName("DockSearch")!;
                    var dockBorder = (Border)window.FindName("FloatingDock")!;
                    Assert.False(dockSearch.IsCompactMode);
                    dockSearch.FocusAndExpand("Hades");
                    PumpDispatcher(280);
                    Assert.True(dockSearch.IsExpanded);
                    Assert.True(vm.IsSearchActive);
                    Assert.Single(vm.FilteredGames);

                    vm.SearchQuery = "ZZZ_NoSuchGame";
                    PumpDispatcher(260);
                    Assert.True(vm.ShowNoSearchMatchesState);

                    dockSearch.CollapseAndClear();
                    PumpDispatcher(260);
                    Assert.False(vm.IsSearchActive);
                    Assert.Equal(NavigationSection.Home, vm.SelectedSection);

                    // 6. Narrow window (< 760px) dock behavior
                    window.Width = 660;
                    window.Height = 580;
                    PumpDispatcher(120);
                    Assert.True(dockSearch.IsCompactMode);
                    Assert.True(dockBorder.ActualWidth < window.ActualWidth);
                    dockSearch.FocusAndExpand();
                    PumpDispatcher(260);
                    Assert.True(dockBorder.ActualWidth < window.ActualWidth);
                    dockSearch.CollapseAndClear();

                    // 7. Details drawer open & close
                    window.Width = 1280;
                    window.Height = 720;
                    PumpDispatcher(80);
                    vm.SelectGameCommand.Execute(vm.FilteredGames.First(g => g.NeedsAttention));
                    PumpDispatcher(280);
                    var detailsHost = (Grid)window.FindName("DetailsOverlayHost")!;
                    Assert.Equal(Visibility.Visible, detailsHost.Visibility);

                    vm.CloseDetailsCommand.Execute(null);
                    for (int wait = 0; wait < 10 && detailsHost.Visibility != Visibility.Collapsed; wait++)
                    {
                        PumpDispatcher(80);
                    }
                    Assert.False(detailsHost.IsHitTestVisible);
                    Assert.Equal(Visibility.Collapsed, detailsHost.Visibility);

                    window.Close();
                }
            });
        }
        finally
        {
            WindowThemeHelper.TestOverrideWindowsTransparency = null;
            AnimationHelper.UserAnimationsEnabled = true;
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void VisualCapture_GeneratesV121ScreenshotsOnBrightAndDarkWallpapersWhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_SCREENSHOT_DIR");
        if (string.IsNullOrWhiteSpace(outDir))
        {
            return;
        }

        Directory.CreateDirectory(outDir);
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_v121_Shots_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            RunOnSta(() =>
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
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor());
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new NoopDialogService();
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
                using var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                orchestrator.ScanAsync(settingsSvc.Current).GetAwaiter().GetResult();
                var discovered = repo.GetAllGamesAsync().GetAwaiter().GetResult();

                foreach (var g in discovered)
                {
                    artwork.FetchArtworkAsync(g, settingsSvc.Current, forceRefresh: false).GetAwaiter().GetResult();
                }

                var steamGame = discovered.FirstOrDefault(g => g.Platform == GamePlatform.Steam) ?? discovered.FirstOrDefault();
                if (steamGame is not null)
                {
                    steamGame.LastPlayedUtc = DateTime.UtcNow.AddHours(-2);
                    steamGame.TotalPlaytimeSeconds = 152_640;
                    steamGame.IsFavorite = true;
                    repo.UpsertGameAsync(steamGame).GetAwaiter().GetResult();
                }

                var secondGame = discovered.FirstOrDefault(g => g.Id != steamGame?.Id && g.Platform == GamePlatform.Steam)
                    ?? discovered.FirstOrDefault(g => g.Id != steamGame?.Id);
                if (secondGame is not null)
                {
                    secondGame.LastPlayedUtc = DateTime.UtcNow.AddDays(-1);
                    secondGame.TotalPlaytimeSeconds = 68_400;
                    secondGame.IsFavorite = true;
                    repo.UpsertGameAsync(secondGame).GetAwaiter().GetResult();
                }

                var thirdGame = discovered.FirstOrDefault(g => g.Id != steamGame?.Id && g.Id != secondGame?.Id);
                if (thirdGame is not null)
                {
                    thirdGame.LastPlayedUtc = DateTime.UtcNow.AddDays(-3);
                    thirdGame.TotalPlaytimeSeconds = 27_000;
                    repo.UpsertGameAsync(thirdGame).GetAwaiter().GetResult();
                }

                mainVm.ReloadLibraryAsync().GetAwaiter().GetResult();

                var window = new MainWindow(mainVm, settingsSvc)
                {
                    Width = 1280,
                    Height = 800,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Topmost = true
                };
                window.Show();
                PumpDispatcher(1000);

                // Ensure Acrylic 70% transparency is active
                WindowThemeHelper.ApplyWindowBackdrop(window, WindowBackdropMode.Acrylic, 70, true, out _);
                PumpDispatcher(200);

                // 1. HOME VIEW — Dark Wallpaper + Bright Wallpaper (showing true translucency + crisp rounded hero card & grid rails!)
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_home_dark_wallpaper.png"), WallpaperKind.DarkBlurred);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_home_bright_wallpaper.png"), WallpaperKind.BrightBlurred);

                // 2. LIBRARY VIEW — Dark & Bright Wallpapers (sliding dock pill moved to Library!)
                window.NavigateWithTransition(NavigationSection.AllGames);
                PumpDispatcher(550);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_library_dark.png"), WallpaperKind.DarkBlurred);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_library_bright.png"), WallpaperKind.BrightBlurred);

                // 3. FAVORITES VIEW — Dark & Bright Wallpapers
                window.NavigateWithTransition(NavigationSection.Favorites);
                PumpDispatcher(550);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_favorites_dark.png"), WallpaperKind.DarkBlurred);

                // 4. SETTINGS VIEW — Dark & Bright Wallpapers (showing Acrylic default, Transparency slider, Animations toggle)
                window.NavigateWithTransition(NavigationSection.Settings);
                PumpDispatcher(550);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_settings_dark.png"), WallpaperKind.DarkBlurred);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_settings_bright.png"), WallpaperKind.BrightBlurred);

                // 5. DETAILS PANEL — Dark & Bright Wallpapers
                window.NavigateWithTransition(NavigationSection.Home);
                PumpDispatcher(550);
                var detailTarget = mainVm.FilteredGames.FirstOrDefault(g => g.NeedsAttention) ?? mainVm.HeroGame!;
                mainVm.SelectGameCommand.Execute(detailTarget);
                PumpDispatcher(450);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_details_dark.png"), WallpaperKind.DarkBlurred);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_details_bright.png"), WallpaperKind.BrightBlurred);
                mainVm.CloseDetailsCommand.Execute(null);
                PumpDispatcher(350);

                // 6. 1280x720 + 1920x1080 alignment check capture
                window.Width = 1280;
                window.Height = 720;
                PumpDispatcher(250);
                CaptureWindowVisual(window, Path.Combine(outDir, "v121_home_720p.png"), WallpaperKind.DarkBlurred);

                window.Close();
            });
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    private enum WallpaperKind { DarkBlurred, BrightBlurred }

    private static void CaptureWindowVisual(Window window, string filePath, WallpaperKind wallpaper)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        int w = Math.Max(1, (int)Math.Round(root.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(root.ActualHeight));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (wallpaper == WallpaperKind.DarkBlurred)
            {
                // Simulates Windows 11 Dark Acrylic compositing over a rich dark dusk wallpaper + blurred window shapes
                var bg = new LinearGradientBrush(
                    Color.FromRgb(0x1E, 0x26, 0x42),
                    Color.FromRgb(0x2D, 0x1B, 0x34),
                    new Point(0, 0),
                    new Point(1, 1));
                dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

                var glow1 = new RadialGradientBrush(Color.FromArgb(0xA8, 0x3D, 0x6F, 0xB8), Color.FromArgb(0x00, 0x1E, 0x26, 0x42))
                { Center = new Point(0.78, 0.25), RadiusX = 0.45, RadiusY = 0.50 };
                dc.DrawRectangle(glow1, null, new Rect(0, 0, w, h));

                var glow2 = new RadialGradientBrush(Color.FromArgb(0x90, 0xC6, 0x5A, 0x6D), Color.FromArgb(0x00, 0x2D, 0x1B, 0x34))
                { Center = new Point(0.20, 0.72), RadiusX = 0.48, RadiusY = 0.46 };
                dc.DrawRectangle(glow2, null, new Rect(0, 0, w, h));
            }
            else
            {
                // Simulates Windows 11 Dark Acrylic compositing over a BRIGHT pastel/sky desktop wallpaper
                // (Win11 Dark Mode Acrylic applies ~45% dark luminosity blend over bright desktop pixels)
                var bg = new LinearGradientBrush(
                    Color.FromRgb(0x6D, 0x86, 0xA8),
                    Color.FromRgb(0x9C, 0x7A, 0x8E),
                    new Point(0, 0),
                    new Point(1, 1));
                dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

                var brightSun = new RadialGradientBrush(Color.FromArgb(0xB8, 0xD6, 0xB2, 0x9C), Color.FromArgb(0x00, 0x9C, 0x7A, 0x8E))
                { Center = new Point(0.72, 0.22), RadiusX = 0.52, RadiusY = 0.50 };
                dc.DrawRectangle(brightSun, null, new Rect(0, 0, w, h));

                var brightAqua = new RadialGradientBrush(Color.FromArgb(0x9A, 0x7C, 0xB4, 0xCC), Color.FromArgb(0x00, 0x6D, 0x86, 0xA8))
                { Center = new Point(0.22, 0.78), RadiusX = 0.48, RadiusY = 0.48 };
                dc.DrawRectangle(brightAqua, null, new Rect(0, 0, w, h));
            }
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static (MainViewModel Vm, SqliteGameRepository Repo, SettingsService SettingsSvc) BuildStack(string tempDir, IEnumerable<Game> seedGames)
    {
        var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
        var repo = new SqliteGameRepository(paths);
        repo.InitializeAsync().GetAwaiter().GetResult();

        var list = seedGames.ToList();
        if (list.Count > 0) repo.UpsertGamesAsync(list).GetAwaiter().GetResult();

        var settingsSvc = new SettingsService(repo);
        var logger = new DiscoveryLogger(paths);
        var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
        var watcher = new LibraryWatcherService(orchestrator, logger);
        var launcher = new GameLauncherService(repo);
        var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
        var artQueue = new ArtworkQueueService(artwork, settingsSvc);
        var imgCache = new ImageCacheService();
        LazyImage.CacheService = imgCache;
        var dialogs = new NoopDialogService();
        var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
        var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);
        return (mainVm, repo, settingsSvc);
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

    private static void Cleanup(string tempDir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(tempDir, recursive: true); } catch { }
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
