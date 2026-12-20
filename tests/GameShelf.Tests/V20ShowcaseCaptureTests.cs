using System.Drawing;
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
public sealed class V20ShowcaseCaptureTests
{
    [Fact]
    public void CaptureV200Screenshots_WhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V200_SCREENSHOT_DIR");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        Directory.CreateDirectory(outDir);
        var tempDir = Path.Combine(Path.GetTempPath(), $"GameShelf_v200_showcase_{Guid.NewGuid():N}");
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
                settings.EnableControllerNavigation = true;
                settings.EnableThemeAudio = true;
                settings.EnableFitMyTimeHomeChip = true;
                settingsSvc.SaveAsync(settings).GetAwaiter().GetResult();

                // Generate vibrant sample covers & screenshots
                string c1 = CreateArt(Path.Combine(tempDir, "c1.png"), 600, 900, System.Drawing.Color.FromArgb(46, 30, 68), System.Drawing.Color.FromArgb(255, 111, 97), "ELDEN RING");
                string c2 = CreateArt(Path.Combine(tempDir, "c2.png"), 600, 900, System.Drawing.Color.FromArgb(20, 48, 66), System.Drawing.Color.FromArgb(82, 209, 154), "HADES II");
                string c3 = CreateArt(Path.Combine(tempDir, "c3.png"), 600, 900, System.Drawing.Color.FromArgb(62, 38, 28), System.Drawing.Color.FromArgb(245, 184, 65), "BALATRO");
                string c4 = CreateArt(Path.Combine(tempDir, "c4.png"), 600, 900, System.Drawing.Color.FromArgb(24, 54, 48), System.Drawing.Color.FromArgb(88, 166, 255), "STARDEW");
                string bg1 = CreateArt(Path.Combine(tempDir, "bg1.png"), 1280, 720, System.Drawing.Color.FromArgb(44, 24, 54), System.Drawing.Color.FromArgb(230, 95, 85), "LANDS BETWEEN");
                string shot1 = CreateArt(Path.Combine(tempDir, "shot1.png"), 640, 360, System.Drawing.Color.FromArgb(30, 34, 62), System.Drawing.Color.FromArgb(255, 138, 92), "BOSS VICTORY");
                string shot2 = CreateArt(Path.Combine(tempDir, "shot2.png"), 640, 360, System.Drawing.Color.FromArgb(22, 52, 58), System.Drawing.Color.FromArgb(82, 209, 154), "SUNSET RIDGE");

                string saveDir = Path.Combine(tempDir, "Saves");
                Directory.CreateDirectory(saveDir);
                File.WriteAllText(Path.Combine(saveDir, "ER0000.sl2"), "SAVE_V200");

                var now = DateTime.UtcNow;
                var games = new[]
                {
                    new Game
                    {
                        Id = "g1", Title = "Elden Ring", Platform = GamePlatform.Steam, PlatformGameId = "1245620",
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "er.exe"), IsInstalled = true,
                        IsFavorite = true, CoverImagePath = c1, CoverKind = CoverKind.RealCover, BackgroundImagePath = bg1,
                        AmbientColorHex = "#FF6F61", CompletionStatus = CompletionStatus.PlayingNow,
                        TotalPlaytimeSeconds = (long)(46.5 * 3600), LastPlayedUtc = now.AddHours(-3),
                        InstalledSizeBytes = 66L * 1024 * 1024 * 1024, SizeScannedUtc = now,
                        SaveFolderPath = saveDir,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Action, GameMood.Story]),
                        LaunchRitualJson = GameRitualService.SerializeRitual(new GameLaunchRitual { IsEnabled = true, EnableFocusQuietMode = true, PowerPlanName = "High Performance" })
                    },
                    new Game
                    {
                        Id = "g2", Title = "Hades II", Platform = GamePlatform.Steam, PlatformGameId = "1145350",
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "h2.exe"), IsInstalled = true,
                        IsFavorite = true, CoverImagePath = c2, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#52D19A", CompletionStatus = CompletionStatus.UpNext, PlayQueueOrder = 1,
                        TotalPlaytimeSeconds = 18 * 3600, LastPlayedUtc = now.AddDays(-1),
                        InstalledSizeBytes = 11L * 1024 * 1024 * 1024, SizeScannedUtc = now,
                        ManualTypicalSessionMinutes = 35,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Action, GameMood.PodcastFriendly])
                    },
                    new Game
                    {
                        Id = "g3", Title = "Balatro", Platform = GamePlatform.Steam,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "b.exe"), IsInstalled = true,
                        CoverImagePath = c3, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#F5B841", CompletionStatus = CompletionStatus.UpNext, PlayQueueOrder = 2,
                        TotalPlaytimeSeconds = 14 * 3600, LastPlayedUtc = now.AddDays(-2),
                        InstalledSizeBytes = 1L * 1024 * 1024 * 1024, SizeScannedUtc = now,
                        ManualTypicalSessionMinutes = 25,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Chill, GameMood.PodcastFriendly])
                    },
                    new Game
                    {
                        Id = "g4", Title = "Stardew Valley", Platform = GamePlatform.Steam,
                        InstallDirectory = tempDir, ExecutablePath = Path.Combine(tempDir, "sv.exe"), IsInstalled = true,
                        CoverImagePath = c4, CoverKind = CoverKind.RealCover,
                        AmbientColorHex = "#58A6FF", CompletionStatus = CompletionStatus.Beaten,
                        TotalPlaytimeSeconds = 52 * 3600, LastPlayedUtc = now.AddDays(-45),
                        InstalledSizeBytes = 42L * 1024 * 1024 * 1024, SizeScannedUtc = now,
                        ManualTypicalSessionMinutes = 40,
                        ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([GameMood.Chill, GameMood.CoopMulti])
                    }
                };
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                repo.UpsertGameMetaAsync(new GameMeta
                {
                    GameId = "g1", TimeToBeatNormalSeconds = 55 * 3600, TimeToBeatFullSeconds = 110 * 3600,
                    Genres = ["Action", "RPG"], Tags = ["Story Rich", "Soulslike"], MetaSource = "igdb",
                    EstSessionMinMinutes = 45, EstSessionMaxMinutes = 90
                }).GetAwaiter().GetResult();

                // Seed sessions, note, snapshots, screenshots
                for (int d = 1; d <= 5; d++)
                {
                    var st = now.AddDays(-d);
                    var s = repo.StartPlaySessionAsync(d % 2 == 0 ? "g2" : "g1", st, "MainWindow").GetAwaiter().GetResult();
                    repo.CompletePlaySessionAsync(s.Id, st.AddMinutes(55), 3300).GetAwaiter().GetResult();
                }

                var saveVault = new SaveVaultService(paths, repo);
                var snap = saveVault.CreateSnapshotAsync(games[0], settings, label: "Before Malenia", isPinned: true).GetAwaiter().GetResult();

                var notesSvc = new GameNotesService(paths, repo);
                notesSvc.SaveNoteAsync("g1", "Reached Haligtree Roots grace — upgrade mimic tear before fog gate.", saveSnapshotId: snap.Snapshot?.Id).GetAwaiter().GetResult();

                repo.UpsertGameScreenshotAsync(new GameScreenshotEntry { Id = "sh1", GameId = "g1", FilePath = shot1, SourceLabel = "Steam", IsFavorite = true, Width = 640, Height = 360 }).GetAwaiter().GetResult();
                repo.UpsertGameScreenshotAsync(new GameScreenshotEntry { Id = "sh2", GameId = "g1", FilePath = shot2, SourceLabel = "NVIDIA", IsFavorite = false, Width = 640, Height = 360 }).GetAwaiter().GetResult();

                var logger = new DiscoveryLogger(paths);
                var cache = new ImageCacheService();
                LazyImage.CacheService = cache;
                var icon = new WindowsIconExtractor();
                using var art = new ArtworkService(paths, repo, icon);
                using var queue = new ArtworkQueueService(art, settingsSvc);
                using var launcher = new GameLauncherService(repo);
                var orch = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orch, logger);
                var dialog = new FakeDialog();
                var settingsVm = new SettingsViewModel(settingsSvc, art, cache, dialog, logger, paths);
                var statsVm = new StatsViewModel(repo, new PlaytimeStatsService(), settingsSvc, new PlayBudgetService(), new StorageRadarService(repo), new WrappedCardService(), dialog);
                using var vm = new MainViewModel(repo, orch, watcher, logger, launcher, art, queue, cache, settingsSvc, dialog, settingsVm, statsViewModel: statsVm, saveVaultService: saveVault);
                vm.InitializeAsync().GetAwaiter().GetResult();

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

                // 1. Home with Hero Story Progress + Up Next Queue + Expanded Mood + Time Picker
                vm.ToggleHomeHaveTimePresetCommand.Execute(40);
                WpfStaTestHost.Pump(250);
                CapturePng(window, Path.Combine(outDir, "v200_01_home_upnext_mood.png"));

                // 2. Glass Decision Roulette overlay
                vm.OpenDecisionRouletteCommand.Execute(null);
                WpfStaTestHost.Pump(250);
                CapturePng(window, Path.Combine(outDir, "v200_02_decision_roulette.png"));
                vm.CloseDecisionRouletteCommand.Execute(null);
                vm.CloseHomeHaveTimeStripCommand.Execute(null);
                WpfStaTestHost.Pump(150);

                // 3. Game Details Panel (Backlog Compass + Mood Tags + Gallery + Save Vault + Ritual)
                vm.OpenGameDetailsById("g1");
                WpfStaTestHost.Pump(300);
                CapturePng(window, Path.Combine(outDir, "v200_03_details_backlog_vault.png"));
                vm.CloseDetailsCommand.Execute(null);

                // 4. Stats -> Storage Radar tab
                vm.NavigateCommand.Execute(NavigationSection.Stats);
                WpfStaTestHost.Pump(250);
                vm.Stats.SelectStatsTabCommand.Execute(StatsTab.Storage);
                vm.Stats.RefreshCachedStorageCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                WpfStaTestHost.Pump(250);
                CapturePng(window, Path.Combine(outDir, "v200_04_stats_storage_radar.png"));

                // 5. GameShelf Wrapped rendered 1200x675 PNG
                var wrappedSummary = new WrappedCardService().BuildSummary(
                    WrappedPeriod.ThisMonth,
                    games,
                    repo.GetPlaySessionsAsync().GetAwaiter().GetResult(),
                    repo.GetAllFavoriteScreenshotsAsync().GetAwaiter().GetResult(),
                    DateTime.Now);
                WrappedCardRenderer.RenderToPngFile(wrappedSummary, portrait: false, Path.Combine(outDir, "v200_05_wrapped_card.png"));

                // 6. Fullscreen 10-foot Couch Mode Cinema Window
                var couch = new CouchModeWindow(
                    vm.AllGamesSnapshot,
                    settings,
                    new ControllerBatteryInfo(true, 0, ControllerBatteryLevel.Full, "Battery full"))
                {
                    WindowState = WindowState.Normal,
                    Width = 1360,
                    Height = 820,
                    Left = 40,
                    Top = 40
                };
                couch.Show();
                WpfStaTestHost.Pump(300);
                CapturePng(couch, Path.Combine(outDir, "v200_06_couch_mode.png"));
                couch.Close();

                window.CloseWithoutShutdown();
            });
        }
        finally
        {
            try { SqliteConnection.ClearAllPools(); Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static string CreateArt(string path, int w, int h, System.Drawing.Color c1, System.Drawing.Color c2, string label)
    {
        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp))
        {
            using var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, w, h), c1, c2, 45f);
            g.FillRectangle(br, 0, 0, w, h);
            using var font = new Font("Segoe UI", w / 14f, System.Drawing.FontStyle.Bold);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(label, font, System.Drawing.Brushes.White, new RectangleF(20, 20, w - 40, h - 40), sf);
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
