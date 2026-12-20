using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V21ShowcaseCaptureTests
{
    [Fact]
    public void CaptureV210Screenshots_WhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V210_SCREENSHOT_DIR");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        Directory.CreateDirectory(outDir);
        var tempDir = Path.Combine(Path.GetTempPath(), $"GameShelf_v210_showcase_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            WpfStaTestHost.Run(() =>
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                var settings = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                settings.BackdropMode = WindowBackdropMode.SolidFallback;
                settings.EnableAnimations = false;
                settings.AutoFetchArtwork = false;
                settings.UseOnlineGameInfo = false;
                settings.EnableControllerNavigation = true;
                settings.EnableWelcomeBackCard = true;
                settings.WelcomeBackDaysThreshold = 14;
                settings.EnableSessionHealthPulse = true;
                settings.EnablePhoneCompanion = true;
                settings.PhoneCompanionPort = 47829;
                settingsSvc.SaveAsync(settings).GetAwaiter().GetResult();

                // Create placeholder executable so Details panel shows clean ready state
                File.WriteAllBytes(Path.Combine(tempDir, "er.exe"), [0x4D, 0x5A]);

                // Rich cinema art posters & widescreen hero artwork
                string c1 = CreatePoster(Path.Combine(tempDir, "c1.png"), System.Drawing.Color.FromArgb(46, 26, 62), System.Drawing.Color.FromArgb(232, 114, 78), "ELDEN RING", "SHADOW OF THE ERDTREE");
                string c2 = CreatePoster(Path.Combine(tempDir, "c2.png"), System.Drawing.Color.FromArgb(18, 46, 64), System.Drawing.Color.FromArgb(82, 209, 154), "HADES II", "UNDERWORLD");
                string c3 = CreatePoster(Path.Combine(tempDir, "c3.png"), System.Drawing.Color.FromArgb(62, 34, 24), System.Drawing.Color.FromArgb(245, 184, 65), "BALATRO", "DECKBUILDER");
                string c4 = CreatePoster(Path.Combine(tempDir, "c4.png"), System.Drawing.Color.FromArgb(26, 40, 74), System.Drawing.Color.FromArgb(128, 168, 255), "HOLLOW KNIGHT", "HALLOWNEST");
                string c5 = CreatePoster(Path.Combine(tempDir, "c5.png"), System.Drawing.Color.FromArgb(44, 24, 52), System.Drawing.Color.FromArgb(196, 122, 245), "CELESTE", "MOUNTAIN");
                string bg1 = CreateBackdrop(Path.Combine(tempDir, "bg1.png"), System.Drawing.Color.FromArgb(26, 18, 38), System.Drawing.Color.FromArgb(226, 116, 74), System.Drawing.Color.FromArgb(255, 198, 112));
                string mapImg = CreateBackdrop(Path.Combine(tempDir, "map1.png"), System.Drawing.Color.FromArgb(22, 42, 48), System.Drawing.Color.FromArgb(72, 182, 148), System.Drawing.Color.FromArgb(230, 210, 140));

                var now = DateTime.UtcNow;
                var games = new[]
                {
                    new Game
                    {
                        Id = "g1", Title = "Elden Ring", Platform = GamePlatform.Steam, PlatformGameId = "1245620",
                        ReleaseYear = 2022,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "er.exe"), IsInstalled = true,
                        IsFavorite = true, CoverImagePath = c1, CoverKind = CoverKind.RealCover, BackgroundImagePath = bg1,
                        AmbientColorHex = "#E8724E", CompletionStatus = CompletionStatus.PlayingNow,
                        TotalPlaytimeSeconds = (long)(46.5 * 3600), LastPlayedUtc = now.AddDays(-19),
                        InstalledSizeBytes = 66L * 1024 * 1024 * 1024, SizeScannedUtc = now,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Action, GameMood.Story])
                    },
                    new Game
                    {
                        Id = "g2", Title = "Hades II", Platform = GamePlatform.Steam, PlatformGameId = "1145350",
                        ReleaseYear = 2024,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "h2.exe"), IsInstalled = true,
                        IsFavorite = true, CoverImagePath = c2, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#52D19A", CompletionStatus = CompletionStatus.UpNext, PlayQueueOrder = 1,
                        TotalPlaytimeSeconds = 18 * 3600, LastPlayedUtc = now.AddDays(-2),
                        InstalledSizeBytes = 11L * 1024 * 1024 * 1024, SizeScannedUtc = now,
                        ManualTypicalSessionMinutes = 35,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Action, GameMood.PodcastFriendly])
                    },
                    new Game
                    {
                        Id = "g3", Title = "Balatro", Platform = GamePlatform.Steam, ReleaseYear = 2024,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "b.exe"), IsInstalled = true,
                        CoverImagePath = c3, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#F5B841", CompletionStatus = CompletionStatus.UpNext, PlayQueueOrder = 2,
                        TotalPlaytimeSeconds = 14 * 3600, LastPlayedUtc = now.AddDays(-4),
                        ManualTypicalSessionMinutes = 25,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Chill, GameMood.PodcastFriendly])
                    },
                    new Game
                    {
                        Id = "g4", Title = "Hollow Knight", Platform = GamePlatform.Steam, ReleaseYear = 2017,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "hk.exe"), IsInstalled = true,
                        CoverImagePath = c4, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#80A8FF", CompletionStatus = CompletionStatus.PlayingNow,
                        TotalPlaytimeSeconds = 29 * 3600, LastPlayedUtc = now.AddDays(-7)
                    },
                    new Game
                    {
                        Id = "g5", Title = "Celeste", Platform = GamePlatform.Gog, ReleaseYear = 2018,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "cel.exe"), IsInstalled = true,
                        CoverImagePath = c5, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#C47AF5", CompletionStatus = CompletionStatus.Beaten,
                        TotalPlaytimeSeconds = 16 * 3600, LastPlayedUtc = now.AddDays(-30)
                    }
                };
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                repo.UpsertGameMetaAsync(new GameMeta
                {
                    GameId = "g1", TimeToBeatNormalSeconds = 55 * 3600, TimeToBeatFullSeconds = 110 * 3600,
                    Genres = ["Action RPG", "Open World"], Tags = ["Soulslike", "Story Rich"], MetaSource = "igdb",
                    EstSessionMinMinutes = 45, EstSessionMaxMinutes = 90
                }).GetAwaiter().GetResult();

                // Seed session with RAM Health Pulse telemetry
                var sess = repo.StartPlaySessionAsync("g1", now.AddDays(-19), "MainWindow").GetAwaiter().GetResult();
                repo.CompletePlaySessionAsync(sess.Id, now.AddDays(-19).AddMinutes(75), 4500).GetAwaiter().GetResult();
                const long gb = 1024L * 1024L * 1024L;
                repo.UpdatePlaySessionHealthAsync(sess.Id, (long)(10.4 * gb), (long)(8.6 * gb), 84, false).GetAwaiter().GetResult();

                // Seed Resume Note + Personal Game Wiki (Checklists, Markdown Notes, Links, Map Image)
                var notesSvc = new GameNotesService(paths, repo);
                notesSvc.SaveNoteAsync("g1", "Reached Haligtree Roots grace — upgrade Mimic Tear +10 before Malenia fog gate.").GetAwaiter().GetResult();

                var wikiSvc = new GameWikiService(repo, paths);
                wikiSvc.SaveNotesAsync("g1", "# Malenia Phase 2\n- Keep `Frost Pot` in quick pouch to interrupt **Waterfowl Dance**\n- Dodge *forward-left* on scarlet bloom\n- Talisman swap: `Dragoncrest Greatshield`").GetAwaiter().GetResult();
                var i1 = wikiSvc.AddChecklistItemAsync("g1", "Collect Ghost Glovewort [9] in Nokstella").GetAwaiter().GetResult();
                wikiSvc.ToggleChecklistItemAsync(i1.Id, true).GetAwaiter().GetResult();
                wikiSvc.AddChecklistItemAsync("g1", "Craft 5 Freezing Pots before boss gate").GetAwaiter().GetResult();
                wikiSvc.AddChecklistItemAsync("g1", "Return Millicent's prosthesis questline").GetAwaiter().GetResult();
                wikiSvc.AddLinkAsync("g1", "Interactive Map", "https://mapgenie.io/elden-ring", "Map").GetAwaiter().GetResult();
                wikiSvc.AddLinkAsync("g1", "Build Planner", "https://eip.gg/elden-ring/build-planner/", "Build").GetAwaiter().GetResult();
                wikiSvc.ImportImageFromFileAsync("g1", mapImg, "Haligtree Shortcut Map").GetAwaiter().GetResult();

                var logger = new DiscoveryLogger(paths);
                var cache = new ImageCacheService();
                LazyImage.CacheService = cache;
                using var art = new ArtworkService(paths, repo, new WindowsIconExtractor());
                using var queue = new ArtworkQueueService(art, settingsSvc);
                using var launcher = new GameLauncherService(repo);
                var orch = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orch, logger);
                var dialog = new FakeDialog();
                var settingsVm = new SettingsViewModel(settingsSvc, art, cache, dialog, logger, paths);
                using var phoneServer = new PhoneCompanionServer(repo, wikiSvc, notesSvc);
                using var vm = new MainViewModel(
                    repo, orch, watcher, logger, launcher, art, queue, cache, settingsSvc, dialog, settingsVm,
                    gameNotesService: notesSvc,
                    wikiService: wikiSvc,
                    phoneCompanionServer: phoneServer);
                vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                var window = new MainWindow(vm, settingsSvc, imageCache: cache)
                {
                    Width = 1360,
                    Height = 860,
                    Left = 40,
                    Top = 40,
                    ShowInTaskbar = false
                };
                window.Show();
                WpfStaTestHost.Pump(350);

                // 1-3. Redesigned Cinema Couch Mode (Main, X Actions/Wiki Drawer, Y Pick-for-Me Overlay)
                var couch = new CouchModeWindow(
                    vm.AllGamesSnapshot,
                    settings,
                    new ControllerBatteryInfo(true, 0, ControllerBatteryLevel.Full, "94%"),
                    callbacks: vm.BuildCouchModeCallbacks())
                {
                    WindowState = WindowState.Normal,
                    Topmost = false,
                    Width = 1360,
                    Height = 820,
                    Left = 40,
                    Top = 40
                };
                couch.Show();
                couch.ViewModel.FocusGameById("g1");
                WpfStaTestHost.Pump(380);
                CapturePng(couch, Path.Combine(outDir, "v210_01_couch_mode_cinema.png"));

                couch.ViewModel.ToggleQuickActionsDrawerCommand.Execute(null);
                WpfStaTestHost.Pump(220);
                CapturePng(couch, Path.Combine(outDir, "v210_02_couch_mode_x_drawer.png"));

                couch.ViewModel.CloseOverlaysCommand.Execute(null);
                couch.ViewModel.ToggleTimeAndRouletteOverlayCommand.Execute(null);
                WpfStaTestHost.Pump(220);
                CapturePng(couch, Path.Combine(outDir, "v210_03_couch_mode_y_picker.png"));
                couch.CloseImmediately();

                // 4. Game Details Panel: Welcome Back + RAM Footprint + Companion Wiki
                vm.OpenGameDetailsById("g1");
                WpfStaTestHost.Pump(350);
                if (FindDescendant<GameDetailsPanel>(window) is { } detailsPanel &&
                    FindDescendant<ScrollViewer>(detailsPanel) is { } detailsSv)
                {
                    detailsSv.ScrollToVerticalOffset(300);
                    WpfStaTestHost.Pump(180);
                    CapturePng(window, Path.Combine(outDir, "v210_04_details_welcome_wiki_ram.png"));

                    detailsSv.ScrollToVerticalOffset(860);
                    WpfStaTestHost.Pump(180);
                    CapturePng(window, Path.Combine(outDir, "v210_04b_details_companion_wiki.png"));
                }

                // 5. Companion Pop-Out Second-Monitor Window (Notes preview tab + Live badge)
                var popoutVm = new CompanionPopoutViewModel(wikiSvc, dialog) { IsPinnedOpen = true };
                var popout = new CompanionPopoutWindow(popoutVm)
                {
                    Left = 100,
                    Top = 80,
                    ShowInTaskbar = false
                };
                popout.Show();
                popoutVm.BindGameAsync(vm.SelectedGame).GetAwaiter().GetResult();
                popoutVm.IsGameRunning = true;
                popoutVm.Wiki.SelectTab("Notes");
                WpfStaTestHost.Pump(280);
                CapturePng(popout, Path.Combine(outDir, "v210_05_companion_popout.png"));
                popout.Close();

                // 6. Settings -> LAN Phone Companion QR Code Pairing Card
                vm.CloseDetailsCommand.Execute(null);
                vm.NavigateCommand.Execute(NavigationSection.Settings);
                WpfStaTestHost.Pump(300);
                if (FindDescendant<SettingsView>(window) is { } settingsView &&
                    FindDescendant<ScrollViewer>(settingsView) is { } settingsSv)
                {
                    settingsSv.ScrollToVerticalOffset(settingsSv.ScrollableHeight - 460);
                }
                WpfStaTestHost.Pump(260);
                CapturePng(window, Path.Combine(outDir, "v210_06_settings_phone_qr.png"));

                window.CloseWithoutShutdown();
            });
        }
        finally
        {
            try { SqliteConnection.ClearAllPools(); Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static string CreatePoster(string path, System.Drawing.Color c1, System.Drawing.Color c2, string title, string sub)
    {
        using var bmp = new Bitmap(600, 900);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 600, 900), c1, c2, 125f);
            g.FillRectangle(br, 0, 0, 600, 900);
            using var halo = new SolidBrush(System.Drawing.Color.FromArgb(46, 255, 255, 255));
            g.FillEllipse(halo, 120, 140, 360, 360);
            using var dark = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 480, 600, 420), System.Drawing.Color.Transparent, System.Drawing.Color.FromArgb(215, 10, 8, 14), 90f);
            g.FillRectangle(dark, 0, 480, 600, 420);
            using var f1 = new Font("Segoe UI", 42f, System.Drawing.FontStyle.Bold);
            using var f2 = new Font("Segoe UI", 16f, System.Drawing.FontStyle.Regular);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(title, f1, System.Drawing.Brushes.White, new RectangleF(32, 620, 536, 120), sf);
            g.DrawString(sub, f2, new SolidBrush(System.Drawing.Color.FromArgb(210, 240, 232, 236)), new RectangleF(32, 740, 536, 48), sf);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static string CreateBackdrop(string path, System.Drawing.Color c1, System.Drawing.Color c2, System.Drawing.Color glow)
    {
        using var bmp = new Bitmap(1280, 720);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 1280, 720), c1, c2, 25f);
            g.FillRectangle(br, 0, 0, 1280, 720);
            using var sun = new SolidBrush(System.Drawing.Color.FromArgb(95, glow));
            g.FillEllipse(sun, 660, 40, 500, 500);
            using var ring = new System.Drawing.Pen(System.Drawing.Color.FromArgb(140, glow), 8f);
            g.DrawEllipse(ring, 740, 120, 340, 340);
            using var hill = new SolidBrush(System.Drawing.Color.FromArgb(140, 14, 10, 22));
            g.FillPolygon(hill, [new System.Drawing.Point(0, 720), new System.Drawing.Point(520, 460), new System.Drawing.Point(920, 540), new System.Drawing.Point(1280, 380), new System.Drawing.Point(1280, 720)]);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static void CapturePng(FrameworkElement el, string path)
    {
        el.UpdateLayout();
        int w = Math.Max(1, (int)Math.Round(el.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(el.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static T? FindDescendant<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is null) return null;
        int n = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private sealed class FakeDialog : IDialogService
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
