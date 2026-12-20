using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
using Xunit;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V162CaptureHarness
{
    private static string CreateTempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v162_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static string CreateStyledPosterPng(string path, System.Drawing.Color c1, System.Drawing.Color c2, string label)
    {
        using var bmp = new Bitmap(600, 900, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            using var grad = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, 600, 900), c1, c2, 55f);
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
            using var grad = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, 1280, 720), c1, c2, 20f);
            g.FillRectangle(grad, 0, 0, 1280, 720);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    [Fact]
    public void CaptureV162Screenshots_WhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V162_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        var prefix = Environment.GetEnvironmentVariable("GAMESHELF_V162_CAPTURE_PREFIX") ?? "shot";
        bool forceShowSources = string.Equals(Environment.GetEnvironmentVariable("GAMESHELF_V162_SHOW_SOURCES"), "1", StringComparison.Ordinal);
        double dpiScale = double.TryParse(Environment.GetEnvironmentVariable("GAMESHELF_V162_DPI_SCALE"), out var d) ? d : 1.0;
        int winW = int.TryParse(Environment.GetEnvironmentVariable("GAMESHELF_V162_WIDTH"), out var w) ? w : 1280;
        int winH = int.TryParse(Environment.GetEnvironmentVariable("GAMESHELF_V162_HEIGHT"), out var h) ? h : 800;
        string wallpaperMode = Environment.GetEnvironmentVariable("GAMESHELF_V162_WALLPAPER") ?? "dark";

        Directory.CreateDirectory(outDir);

        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("Capture");
            try
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var postersDir = Path.Combine(tempDir, "posters");
                Directory.CreateDirectory(postersDir);

                var cBg3 = CreateStyledPosterPng(Path.Combine(postersDir, "bg3.png"), System.Drawing.Color.FromArgb(148, 84, 42), System.Drawing.Color.FromArgb(46, 26, 22), "BALDUR'S\nGATE 3");
                var cBg3Hero = CreateBackdropPng(Path.Combine(postersDir, "bg3_hero.png"), System.Drawing.Color.FromArgb(124, 68, 34), System.Drawing.Color.FromArgb(30, 18, 26));
                var cHades = CreateStyledPosterPng(Path.Combine(postersDir, "hades.png"), System.Drawing.Color.FromArgb(172, 46, 56), System.Drawing.Color.FromArgb(48, 16, 28), "HADES II");
                var cFortnite = CreateStyledPosterPng(Path.Combine(postersDir, "fortnite.png"), System.Drawing.Color.FromArgb(44, 114, 192), System.Drawing.Color.FromArgb(24, 38, 86), "FORTNITE");
                var cBalatro = CreateStyledPosterPng(Path.Combine(postersDir, "balatro.png"), System.Drawing.Color.FromArgb(128, 56, 178), System.Drawing.Color.FromArgb(34, 22, 62), "BALATRO");
                var cSubnautica = CreateStyledPosterPng(Path.Combine(postersDir, "subnautica.png"), System.Drawing.Color.FromArgb(28, 134, 146), System.Drawing.Color.FromArgb(14, 42, 58), "SUBNAUTICA");
                var cCeleste = CreateStyledPosterPng(Path.Combine(postersDir, "celeste.png"), System.Drawing.Color.FromArgb(182, 74, 128), System.Drawing.Color.FromArgb(42, 22, 54), "CELESTE");
                var cBlackwood = CreateStyledPosterPng(Path.Combine(postersDir, "blackwood.png"), System.Drawing.Color.FromArgb(72, 118, 86), System.Drawing.Color.FromArgb(24, 38, 32), "BLACKWOOD");
                var cTunic = CreateStyledPosterPng(Path.Combine(postersDir, "tunic.png"), System.Drawing.Color.FromArgb(164, 124, 48), System.Drawing.Color.FromArgb(44, 34, 20), "TUNIC");
                var cUncharted = CreateStyledPosterPng(Path.Combine(postersDir, "uncharted.png"), System.Drawing.Color.FromArgb(118, 86, 62), System.Drawing.Color.FromArgb(34, 26, 22), "UNCHARTED");

                var now = DateTime.UtcNow;
                var exeStub = Path.Combine(Environment.SystemDirectory, "notepad.exe");

                var games = new List<Game>
                {
                    new() { Id = "g1", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940", DiscoverySource = "Steam", InstallDirectory = tempDir, ExecutablePath = exeStub, LaunchUri = "steam://rungameid/1086940", CoverImagePath = cBg3, CoverKind = CoverKind.RealCover, BackgroundImagePath = cBg3Hero, ReleaseYear = 2023, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 73 * 3600 + 40 * 60, LastPlayedUtc = now.AddHours(-18), AddedUtc = now.AddDays(-60) },
                    new() { Id = "g2", Title = "Hades II", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cHades, CoverKind = CoverKind.RealCover, ReleaseYear = 2024, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 22 * 3600 + 15 * 60, LastPlayedUtc = now.AddDays(-1), AddedUtc = now.AddDays(-30) },
                    new() { Id = "g3", Title = "Fortnite", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cFortnite, CoverKind = CoverKind.RealCover, ReleaseYear = 2017, IsFavorite = false, IsInstalled = true, TotalPlaytimeSeconds = 14 * 3600 + 30 * 60, LastPlayedUtc = now.AddDays(-2), AddedUtc = now.AddDays(-45) },
                    new() { Id = "g4", Title = "Balatro", Platform = GamePlatform.Custom, DiscoverySource = "Uninstall Registry", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cBalatro, CoverKind = CoverKind.RealCover, ReleaseYear = 2024, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 18 * 3600, LastPlayedUtc = now.AddDays(-3), AddedUtc = now.AddDays(-20) },
                    new() { Id = "g5", Title = "Subnautica", Platform = GamePlatform.Steam, PlatformGameId = "264710", DiscoverySource = "Steam", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cSubnautica, CoverKind = CoverKind.RealCover, ReleaseYear = 2018, IsFavorite = false, IsInstalled = true, TotalPlaytimeSeconds = 9 * 3600 + 10 * 60, LastPlayedUtc = now.AddDays(-5), AddedUtc = now.AddDays(-50) },
                    new() { Id = "g6", Title = "Celeste", Platform = GamePlatform.Manual, DiscoverySource = "Manual", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cCeleste, CoverKind = CoverKind.RealCover, ReleaseYear = 2018, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 6 * 3600 + 45 * 60, LastPlayedUtc = now.AddDays(-8), AddedUtc = now.AddDays(-40) },
                    new() { Id = "g7", Title = "Blackwood", Platform = GamePlatform.Custom, DiscoverySource = "Uninstall Registry", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cBlackwood, CoverKind = CoverKind.RealCover, IsFavorite = false, IsInstalled = true, TotalPlaytimeSeconds = 2 * 3600 + 20 * 60, LastPlayedUtc = now.AddDays(-10), AddedUtc = now.AddDays(-12) },
                    new() { Id = "g8", Title = "Tunic", Platform = GamePlatform.Gog, DiscoverySource = "GOG", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cTunic, CoverKind = CoverKind.RealCover, ReleaseYear = 2022, IsFavorite = false, IsInstalled = true, TotalPlaytimeSeconds = 5 * 3600, LastPlayedUtc = now.AddDays(-12), AddedUtc = now.AddDays(-18) },
                    new() { Id = "g9", Title = "Uncharted: Legacy of Thieves Collection", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan", InstallDirectory = tempDir, ExecutablePath = exeStub, CoverImagePath = cUncharted, CoverKind = CoverKind.RealCover, ReleaseYear = 2022, IsFavorite = false, IsInstalled = true, NeedsAttention = true, AttentionReason = "Multiple executables found in game folder.", CandidateExecutablesJson = System.Text.Json.JsonSerializer.Serialize(new[] { exeStub, Path.Combine(Environment.SystemDirectory, "calc.exe") }), TotalPlaytimeSeconds = 3 * 3600, LastPlayedUtc = now.AddDays(-15), AddedUtc = now.AddDays(-10) }
                };
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                // Seed a collection & play sessions & resume note so Stats, Details, Quick Launch look rich
                var col = new GameCollection { Id = "col_cozy", Name = "Weekend Picks", IconGlyph = "\uE7FC", SortOrder = 0 };
                repo.UpsertCollectionAsync(col).GetAwaiter().GetResult();
                repo.AddGamesToCollectionAsync(col.Id, ["g1", "g2", "g4"]).GetAwaiter().GetResult();

                var sessions = new[]
                {
                    ("g1", now.AddHours(-22), 5400L),
                    ("g2", now.AddDays(-1).AddHours(-3), 3600L),
                    ("g3", now.AddDays(-2).AddHours(-2), 4200L),
                    ("g4", now.AddDays(-3).AddHours(-4), 2700L),
                    ("g5", now.AddDays(-4).AddHours(-2), 3000L),
                    ("g6", now.AddDays(-5).AddHours(-1), 2400L)
                };
                foreach (var (gid, startUtc, dur) in sessions)
                {
                    var s = repo.StartPlaySessionAsync(gid, startUtc, "MainWindow").GetAwaiter().GetResult();
                    repo.CompletePlaySessionAsync(s.Id, startUtc.AddSeconds(dur), dur).GetAwaiter().GetResult();
                }

                repo.UpsertGameNoteAsync(new GameNote
                {
                    Id = "note_bg3",
                    GameId = "g1",
                    NoteText = "Entered Moonrise Towers courtyard — talk to Jaheira before going upstairs",
                    CreatedAtUtc = now.AddHours(-18),
                    SessionDurationSeconds = 5400
                }).GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                cfg.EnableAutomaticScanning = false;
                cfg.AutoFetchArtwork = false;
                cfg.PreferLocalSteamArtwork = false;
                cfg.EnableAnimations = false;
                cfg.EnablePlayBudget = true;
                cfg.PlayBudgetWeeklyHours = 20;
                // Set ShowGameSourceLabels via reflection so this harness compiles both BEFORE and AFTER adding the property!
                var showSrcProp = typeof(AppSettings).GetProperty("ShowGameSourceLabels");
                showSrcProp?.SetValue(cfg, forceShowSources);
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
                var notesSvc = new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty);
                var fitSvc = new FitMyTimeService();
                var budgetSvc = new PlayBudgetService();
                var statsVm = new StatsViewModel(repo, statsSvc, settingsSvc, budgetSvc);
                var crashSvc = new CrashDoctorService(repo);
                using var ambient = new AmbientColorController();
                var qlEngine = new QuickLaunchSearchEngine();
                var qlVm = new QuickLaunchViewModel(qlEngine);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artworkQueue,
                    imageCache, settingsSvc, dialog, settingsVm,
                    quickLaunchSearchEngine: qlEngine,
                    playtimeStatsService: statsSvc,
                    statsViewModel: statsVm,
                    gameNotesService: notesSvc,
                    ambientController: ambient,
                    fitMyTimeService: fitSvc,
                    playBudgetService: budgetSvc,
                    crashDoctorService: crashSvc);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                statsVm.RefreshAsync().GetAwaiter().GetResult();

                bool isBrightWallpaper = wallpaperMode.Equals("bright", StringComparison.OrdinalIgnoreCase);

                var qlWin = new QuickLaunchWindow(qlVm)
                {
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false
                };

                var window = new MainWindow(mainVm, settingsSvc, quickLaunchWindow: qlWin, imageCache: imageCache)
                {
                    Width = winW,
                    Height = winH,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false
                };

                window.Show();
                WpfStaTestHost.Pump(350);

                // 1. Home
                CaptureVisual(window, Path.Combine(outDir, $"{prefix}_01_home.png"), dpiScale, isBrightWallpaper);

                // Only capture single Home shot when running extra DPI/wallpaper matrix passes
                if (Environment.GetEnvironmentVariable("GAMESHELF_V162_HOME_ONLY") == "1")
                {
                    qlWin.Close();
                    window.Close();
                    return;
                }

                // 2. Library
                mainVm.NavigateCommand.Execute(NavigationSection.AllGames);
                WpfStaTestHost.Pump(260);
                CaptureVisual(window, Path.Combine(outDir, $"{prefix}_02_library.png"), dpiScale, isBrightWallpaper);

                // 9. Dropdown (Sort ComboBox open on Library!)
                var sortCombo = FindVisualChildren<ComboBox>(window)
                    .FirstOrDefault(c => c.IsVisible && Equals(c.ToolTip, "Sort games"));
                if (sortCombo is not null)
                {
                    sortCombo.IsDropDownOpen = true;
                    WpfStaTestHost.Pump(160);
                    var popup = sortCombo.Template?.FindName("Popup", sortCombo) as Popup;
                    CaptureWindowWithPopup(window, sortCombo, popup?.Child as FrameworkElement,
                        Path.Combine(outDir, $"{prefix}_09_dropdown.png"), dpiScale, isBrightWallpaper, offsetX: -8, offsetY: sortCombo.ActualHeight);
                    sortCombo.IsDropDownOpen = false;
                    WpfStaTestHost.Pump(80);
                }

                // 8. Context menu (right-click on first cover card)
                var firstCard = FindVisualChildren<GameCoverCard>(window).FirstOrDefault(c => c.IsVisible);
                if (firstCard?.FindName("CardRoot") is Border cardBorder && cardBorder.ContextMenu is { } ctxMenu)
                {
                    ctxMenu.PlacementTarget = cardBorder;
                    ctxMenu.DataContext = firstCard.DataContext;
                    ctxMenu.IsOpen = true;
                    WpfStaTestHost.Pump(160);
                    CaptureWindowWithPopup(window, cardBorder, ctxMenu,
                        Path.Combine(outDir, $"{prefix}_08_context_menu.png"), dpiScale, isBrightWallpaper, offsetX: 54, offsetY: 54);
                    ctxMenu.IsOpen = false;
                    WpfStaTestHost.Pump(80);
                }

                // 3. Favorites
                mainVm.NavigateCommand.Execute(NavigationSection.Favorites);
                WpfStaTestHost.Pump(240);
                CaptureVisual(window, Path.Combine(outDir, $"{prefix}_03_favorites.png"), dpiScale, isBrightWallpaper);

                // 4. Stats
                mainVm.NavigateCommand.Execute(NavigationSection.Stats);
                WpfStaTestHost.Pump(280);
                var statsScroll = FindVisualChildren<StatsView>(window)
                    .SelectMany(FindVisualChildren<ScrollViewer>).FirstOrDefault();
                statsScroll?.ScrollToVerticalOffset(220);
                WpfStaTestHost.Pump(140);
                CaptureVisual(window, Path.Combine(outDir, $"{prefix}_04_stats.png"), dpiScale, isBrightWallpaper);

                // 5. Settings
                mainVm.NavigateCommand.Execute(NavigationSection.Settings);
                WpfStaTestHost.Pump(260);
                CaptureVisual(window, Path.Combine(outDir, $"{prefix}_05_settings.png"), dpiScale, isBrightWallpaper);

                var settingsView=FindVisualChildren<SettingsView>(window).First();
                var search=(TextBox)settingsView.FindName("Search");
                search.Text="focus sweep";
                WpfStaTestHost.Pump(120);
                Assert.True(((FrameworkElement)settingsView.FindName("FocusSweepSettingsCard")).IsVisible);
                Assert.False(((FrameworkElement)settingsView.FindName("ProfileName")).IsVisible);
                CaptureVisual(window,Path.Combine(outDir,$"{prefix}_search_settings.png"),dpiScale,isBrightWallpaper);
                search.Clear();
                WpfStaTestHost.Pump(120);
                Assert.True(((FrameworkElement)settingsView.FindName("ProfileName")).IsVisible);
                if (Environment.GetEnvironmentVariable("GAMESHELF_V162_CAPTURE_ADVANCED") == "1")
                {
                    var settingsScroll = FindVisualChildren<SettingsView>(window)
                        .SelectMany(FindVisualChildren<ScrollViewer>).FirstOrDefault();
                    settingsScroll?.ScrollToEnd();
                    WpfStaTestHost.Pump(160);
                    CaptureVisual(window, Path.Combine(outDir, $"{prefix}_settings_advanced.png"), dpiScale, isBrightWallpaper);
                }

                // 6. Details panel (back to Home, open BG3 details)
                mainVm.NavigateCommand.Execute(NavigationSection.Home);
                WpfStaTestHost.Pump(200);
                var bg3Card = mainVm.HeroGame ?? mainVm.FilteredGames.First();
                mainVm.SelectGameCommand.Execute(bg3Card);
                WpfStaTestHost.Pump(320);
                CaptureVisual(window, Path.Combine(outDir, $"{prefix}_06_details.png"), dpiScale, isBrightWallpaper);
                for(int tab=1;tab<=3;tab++)
                {
                    mainVm.DetailsTab=tab;
                    WpfStaTestHost.Pump(150);
                    CaptureVisual(window,Path.Combine(outDir,$"{prefix}_details{tab}.png"),dpiScale,isBrightWallpaper);
                }
                mainVm.CloseDetailsCommand.Execute(null);
                WpfStaTestHost.Pump(120);
                for(int tab=0;tab<4;tab++)
                {
                    var tools=new LibraryTools(mainVm,tab){Owner=window};
                    tools.Show();
                    WpfStaTestHost.Pump(300);
                    CaptureVisual(tools,Path.Combine(outDir,$"{prefix}_tools{tab}.png"),dpiScale,isBrightWallpaper);
                    tools.Close();
                }

                // 7. Quick launch overlay
                qlVm.PrepareForOpen(mainVm.UserCollections, Array.Empty<string>(), "Ctrl + Alt + G", mainVm.LatestNotesByGame, showSourceLabels: forceShowSources);
                qlWin.Show();
                WpfStaTestHost.Pump(220);
                CaptureVisual(qlWin, Path.Combine(outDir, $"{prefix}_07_quick_launch.png"), dpiScale, isBrightWallpaper);
                qlWin.Close();

                window.Close();
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    [Fact]
    public void SourceLabelsHiddenByDefault_AndReturnWhenSettingEnabled_AndPolishChecksPass()
    {
        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("VerifyV162");
            try
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var now = DateTime.UtcNow;
                var exeStub = Path.Combine(Environment.SystemDirectory, "notepad.exe");
                var games = new List<Game>
                {
                    new() { Id = "g1", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940", DiscoverySource = "Steam", InstallDirectory = tempDir, ExecutablePath = exeStub, LaunchUri = "steam://rungameid/1086940", IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 73 * 3600, LastPlayedUtc = now.AddHours(-4), AddedUtc = now.AddDays(-20) },
                    new() { Id = "g2", Title = "Hades II", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan", InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 22 * 3600, LastPlayedUtc = now.AddDays(-1), AddedUtc = now.AddDays(-10) },
                    new() { Id = "g3", Title = "Fortnite", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = false, IsInstalled = true, TotalPlaytimeSeconds = 10 * 3600, LastPlayedUtc = now.AddDays(-2), AddedUtc = now.AddDays(-15) },
                    new() { Id = "g4", Title = "Balatro", Platform = GamePlatform.Custom, DiscoverySource = "Uninstall Registry", InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 8 * 3600, LastPlayedUtc = now.AddDays(-3), AddedUtc = now.AddDays(-12) },
                    new() { Id = "g5", Title = "Celeste", Platform = GamePlatform.Manual, DiscoverySource = "Manual", InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = false, IsInstalled = true, TotalPlaytimeSeconds = 4 * 3600, LastPlayedUtc = now.AddDays(-4), AddedUtc = now.AddDays(-8) }
                };
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                var s = repo.StartPlaySessionAsync("g1", now.AddHours(-5), "MainWindow").GetAwaiter().GetResult();
                repo.CompletePlaySessionAsync(s.Id, now.AddHours(-4), 3600).GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                Assert.False(cfg.ShowGameSourceLabels); // Default must be OFF
                cfg.EnableAutomaticScanning = false;
                cfg.AutoFetchArtwork = false;
                cfg.PreferLocalSteamArtwork = false;
                cfg.EnableAnimations = false;
                settingsSvc.SaveAsync(cfg).GetAwaiter().GetResult();

                var logger = new DiscoveryLogger(paths);
                var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orchestrator, logger);
                using var launcher = new GameLauncherService(repo);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>(),
                    artworkProvider: new DirectSteamGridDbArtworkProvider(keyResolver: () => "test-key", retryBaseDelayMs: 0));
                var imageCache = new ImageCacheService();
                LazyImage.CacheService = imageCache;
                using var artworkQueue = new ArtworkQueueService(artwork, settingsSvc);
                var dialog = new DummyDialogService();
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imageCache, dialog, logger, paths);
                var statsSvc = new PlaytimeStatsService();
                var notesSvc = new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty);
                var statsVm = new StatsViewModel(repo, statsSvc, settingsSvc, new PlayBudgetService());
                var qlEngine = new QuickLaunchSearchEngine();
                var qlVm = new QuickLaunchViewModel(qlEngine);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artworkQueue,
                    imageCache, settingsSvc, dialog, settingsVm,
                    quickLaunchSearchEngine: qlEngine,
                    playtimeStatsService: statsSvc,
                    statsViewModel: statsVm,
                    gameNotesService: notesSvc,
                    fitMyTimeService: new FitMyTimeService(),
                    playBudgetService: new PlayBudgetService(),
                    crashDoctorService: new CrashDoctorService(repo));

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                statsVm.RefreshAsync().GetAwaiter().GetResult();

                var qlWin = new QuickLaunchWindow(qlVm) { Left = -10000, Top = -10000, ShowInTaskbar = false };
                var window = new MainWindow(mainVm, settingsSvc, quickLaunchWindow: qlWin, imageCache: imageCache)
                {
                    Width = 1280,
                    Height = 800,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false
                };
                window.Show();
                WpfStaTestHost.Pump(300);

                // --- 1. Pixel-perfection & typography checks ---
                Assert.True(window.UseLayoutRounding);
                Assert.True(window.SnapsToDevicePixels);
                Assert.Equal(TextFormattingMode.Ideal, TextOptions.GetTextFormattingMode(window));
                Assert.Equal(TextRenderingMode.ClearType, TextOptions.GetTextRenderingMode(window));

                // Contrast ratio check for TextPrimaryBrush against dark and bright translucent window surfaces (>= 4.5:1)
                var textPrimary = ((SolidColorBrush)System.Windows.Application.Current.Resources["TextPrimaryBrush"]).Color;
                Assert.True(ContrastRatio(textPrimary, System.Windows.Media.Color.FromRgb(0x1E, 0x1A, 0x1F)) >= 4.5);
                Assert.True(ContrastRatio(textPrimary, System.Windows.Media.Color.FromRgb(0x52, 0x4A, 0x5C)) >= 4.5);

                // Hero card height must stay compact (~256px + Resume row) and Play / Details / Heart buttons must share exact 40px height
                var heroCard = FindVisualChildren<HeroCard>(window).First();
                Assert.InRange(heroCard.ActualHeight, 240.0, 420.0);
                var heroButtons = FindVisualChildren<System.Windows.Controls.Button>(heroCard)
                    .Where(b => b.IsVisible && b.ActualHeight >= 36 && b.ActualHeight <= 44).ToList();
                Assert.True(heroButtons.Count >= 3);
                foreach (var btn in heroButtons)
                {
                    Assert.InRange(btn.ActualHeight, 39.5, 40.5);
                }

                static HashSet<string> VisibleTexts(DependencyObject root) =>
                    FindVisualChildren<TextBlock>(root)
                        .Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text))
                        .Select(t => t.Text.Trim())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                string[] forbiddenSources = ["Folder scan", "Uninstall Registry", "Manual", "Steam", "Epic", "GOG", "EA", "Ubisoft", "Xbox", "All Sources", "Time by source"];

                // --- 2. Default OFF: ZERO source labels across Home, Library, Favorites, Stats, Details, Quick launch ---
                Assert.False(mainVm.ShowGameSourceLabels);
                Assert.False(mainVm.ShowSourceFilterDropdown);
                Assert.False(statsVm.ShowTimeBySource);

                // Home
                var homeTexts = VisibleTexts(window);
                foreach (var f in forbiddenSources) Assert.DoesNotContain(f, homeTexts);

                // Library
                mainVm.NavigateCommand.Execute(NavigationSection.AllGames);
                WpfStaTestHost.Pump(200);
                var libTexts = VisibleTexts(window);
                foreach (var f in forbiddenSources) Assert.DoesNotContain(f, libTexts);
                var visibleCombos = FindVisualChildren<ComboBox>(window).Where(c => c.IsVisible).ToList();
                Assert.Single(visibleCombos); // Only Sort dropdown is visible; "All Sources" dropdown is hidden!

                // Favorites
                mainVm.NavigateCommand.Execute(NavigationSection.Favorites);
                WpfStaTestHost.Pump(160);
                var favTexts = VisibleTexts(window);
                foreach (var f in forbiddenSources) Assert.DoesNotContain(f, favTexts);

                // Stats
                mainVm.NavigateCommand.Execute(NavigationSection.Stats);
                WpfStaTestHost.Pump(200);
                var statsTexts = VisibleTexts(window);
                Assert.DoesNotContain("Time by source", statsTexts);
                Assert.DoesNotContain("Folder scan", statsTexts);
                Assert.DoesNotContain("Uninstall Registry", statsTexts);

                // Details panel
                mainVm.NavigateCommand.Execute(NavigationSection.Home);
                WpfStaTestHost.Pump(140);
                mainVm.SelectGameCommand.Execute(mainVm.HeroGame!);
                WpfStaTestHost.Pump(220);
                var detailsPanel = FindVisualChildren<GameDetailsPanel>(window).First();
                var detailsTexts = VisibleTexts(detailsPanel);
                foreach (var f in forbiddenSources) Assert.DoesNotContain(f, detailsTexts);
                Assert.DoesNotContain("Auto (Steam)", detailsTexts);
                mainVm.CloseDetailsCommand.Execute(null);
                WpfStaTestHost.Pump(100);

                // Quick launch overlay
                qlVm.PrepareForOpen(mainVm.UserCollections, Array.Empty<string>(), "Ctrl + Alt + G", mainVm.LatestNotesByGame, showSourceLabels: mainVm.ShowGameSourceLabels);
                qlWin.Show();
                WpfStaTestHost.Pump(180);
                var qlTexts = VisibleTexts(qlWin);
                foreach (var f in forbiddenSources) Assert.DoesNotContain(f, qlTexts);
                qlWin.Hide();

                // --- 3. Toggle Settings -> Advanced -> "Show game source labels" ON: labels return everywhere! ---
                settingsVm.ShowGameSourceLabels = true;
                WpfStaTestHost.Pump(220);

                Assert.True(mainVm.ShowGameSourceLabels);
                Assert.False(mainVm.ShowSourceFilterDropdown); // Still on Home, where Library filter bar is hidden
                Assert.True(statsVm.ShowTimeBySource);

                // Library now shows both Source Filter dropdown AND source labels on cover cards
                mainVm.NavigateCommand.Execute(NavigationSection.AllGames);
                WpfStaTestHost.Pump(200);
                Assert.True(mainVm.ShowSourceFilterDropdown);
                var libCombosOn = FindVisualChildren<ComboBox>(window).Where(c => c.IsVisible).ToList();
                Assert.Equal(2, libCombosOn.Count);
                var libTextsOn = VisibleTexts(window);
                Assert.Contains("Steam", libTextsOn);
                Assert.Contains("Folder scan", libTextsOn);
                Assert.Contains("Uninstall Registry", libTextsOn);

                // Stats now shows "Time by source"
                mainVm.NavigateCommand.Execute(NavigationSection.Stats);
                WpfStaTestHost.Pump(200);
                Assert.Contains("Time by source", VisibleTexts(window));

                // Details panel now shows source pill again
                mainVm.NavigateCommand.Execute(NavigationSection.Home);
                WpfStaTestHost.Pump(140);
                mainVm.SelectGameCommand.Execute(mainVm.HeroGame!);
                WpfStaTestHost.Pump(220);
                Assert.Contains("Steam", VisibleTexts(detailsPanel));
                mainVm.CloseDetailsCommand.Execute(null);

                // Quick launch now shows source labels again
                qlVm.PrepareForOpen(mainVm.UserCollections, Array.Empty<string>(), "Ctrl + Alt + G", mainVm.LatestNotesByGame, showSourceLabels: mainVm.ShowGameSourceLabels);
                qlWin.Show();
                WpfStaTestHost.Pump(180);
                Assert.Contains("Steam", VisibleTexts(qlWin));

                // Internal data remained completely untouched throughout!
                var persisted = repo.GetAllGamesAsync().GetAwaiter().GetResult();
                Assert.Equal("Folder scan", persisted.First(g => g.Id == "g2").DiscoverySource);
                Assert.Equal("Uninstall Registry", persisted.First(g => g.Id == "g4").DiscoverySource);
                Assert.Equal(GamePlatform.Steam, persisted.First(g => g.Id == "g1").Platform);

                qlWin.Close();
                window.Close();
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    private static double ContrastRatio(System.Windows.Media.Color a, System.Windows.Media.Color b)
    {
        static double RelLum(System.Windows.Media.Color c)
        {
            static double Lin(byte channel)
            {
                double v = channel / 255.0;
                return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
        }
        double l1 = RelLum(a);
        double l2 = RelLum(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static System.Windows.Media.Brush CreateSimulatedDesktopBrush(bool isBrightWallpaper)
    {
        if (isBrightWallpaper)
        {
            // Simulated Windows 11 dark-mode Acrylic luminosity blend over a bright sunlit desktop wallpaper
            var grad = new LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(0x52, 0x4A, 0x5C),
                System.Windows.Media.Color.FromRgb(0x46, 0x4C, 0x5E),
                35);
            grad.Freeze();
            return grad;
        }
        else
        {
            // Simulated Windows 11 dark-mode Acrylic backdrop over a dark dusk desktop wallpaper
            var grad = new LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(0x16, 0x12, 0x1C),
                System.Windows.Media.Color.FromRgb(0x1E, 0x18, 0x26),
                35);
            grad.Freeze();
            return grad;
        }
    }

    private static void CaptureVisual(FrameworkElement element, string outputPath, double dpiScale = 1.0, bool isBrightWallpaper = false)
    {
        element.UpdateLayout();
        double dpi = 96.0 * Math.Clamp(dpiScale, 1.0, 2.0);
        int w = Math.Max(1, (int)Math.Round(element.ActualWidth * dpiScale));
        int h = Math.Max(1, (int)Math.Round(element.ActualHeight * dpiScale));
        var rawRtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
        rawRtb.Render(element);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(CreateSimulatedDesktopBrush(isBrightWallpaper), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            dc.DrawImage(rawRtb, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }

        var finalRtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
        finalRtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(finalRtb));
        using var fs = File.Create(outputPath);
        enc.Save(fs);
    }

    private static void CaptureWindowWithPopup(
        Window window,
        FrameworkElement anchor,
        FrameworkElement? popupVisual,
        string outputPath,
        double dpiScale,
        bool isBrightWallpaper,
        double offsetX = 0,
        double offsetY = 0)
    {
        window.UpdateLayout();
        double dpi = 96.0 * Math.Clamp(dpiScale, 1.0, 2.0);
        int w = Math.Max(1, (int)Math.Round(window.ActualWidth * dpiScale));
        int h = Math.Max(1, (int)Math.Round(window.ActualHeight * dpiScale));

        var baseRtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
        baseRtb.Render(window);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(CreateSimulatedDesktopBrush(isBrightWallpaper), null, new Rect(0, 0, window.ActualWidth, window.ActualHeight));
            dc.DrawImage(baseRtb, new Rect(0, 0, window.ActualWidth, window.ActualHeight));

            if (popupVisual is not null)
            {
                popupVisual.UpdateLayout();
                double pw = popupVisual.ActualWidth > 1 ? popupVisual.ActualWidth : 200;
                double ph = popupVisual.ActualHeight > 1 ? popupVisual.ActualHeight : 220;
                var popRtb = new RenderTargetBitmap(
                    Math.Max(1, (int)Math.Round(pw * dpiScale)),
                    Math.Max(1, (int)Math.Round(ph * dpiScale)),
                    dpi, dpi, PixelFormats.Pbgra32);
                popRtb.Render(popupVisual);

                var pt = anchor.TranslatePoint(new System.Windows.Point(offsetX, offsetY), window);
                double drawX = Math.Clamp(pt.X, 12, Math.Max(12, window.ActualWidth - pw - 12));
                double drawY = Math.Clamp(pt.Y, 12, Math.Max(12, window.ActualHeight - ph - 12));
                dc.DrawImage(popRtb, new Rect(drawX, drawY, pw, ph));
            }
        }

        var finalRtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
        finalRtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(finalRtb));
        using var fs = File.Create(outputPath);
        enc.Save(fs);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var grand in FindVisualChildren<T>(child)) yield return grand;
        }
    }

    private sealed class DummyDialogService : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false) => false;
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
