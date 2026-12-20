using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.App.Views;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class WpfUiAndVirtualizationTests
{
    [Fact]
    public void VirtualizingWrapPanel_OnlyRealizesVisibleSubsetOfLargeLibrary()
    {
        int realizedCount = 0;

        WpfStaTestHost.Run(() =>
        {
            var listBox = new System.Windows.Controls.ListBox
            {
                Width = 1000,
                Height = 650,
                ItemsSource = Enumerable.Range(0, 1500).Select(i => $"Game {i}").ToList()
            };

            var template = new System.Windows.Controls.ItemsPanelTemplate(
                new FrameworkElementFactory(typeof(VirtualizingWrapPanel)));
            listBox.ItemsPanel = template;
            System.Windows.Controls.ScrollViewer.SetCanContentScroll(listBox, true);

            var hostWindow = new Window
            {
                Width = 1020,
                Height = 690,
                Left = -10000,
                Top = -10000,
                ShowInTaskbar = false,
                Content = listBox
            };
            hostWindow.Show();
            WpfStaTestHost.Pump(100);

            for (int i = 0; i < 1500; i++)
            {
                if (listBox.ItemContainerGenerator.ContainerFromIndex(i) is not null)
                {
                    realizedCount++;
                }
            }

            hostWindow.Close();
        });

        Assert.True(realizedCount > 0 && realizedCount < 100, $"Expected virtualized container count in (0, 100), got {realizedCount}");
    }

    [Fact]
    public void AllThemeResourceDictionaries_LoadCleanlyWithoutExceptions()
    {
        WpfStaTestHost.Run(() =>
        {
            var themeFiles = new[]
            {
                "Theme.xaml",
                "Accent.Coral.xaml",
                "Accent.AuroraGreen.xaml",
                "Accent.OceanBlue.xaml",
                "Accent.Violet.xaml",
                "Controls.xaml"
            };

            foreach (var file in themeFiles)
            {
                var uri = new Uri($"pack://application:,,,/GameShelf;component/Themes/{file}", UriKind.Absolute);
                var dict = new ResourceDictionary { Source = uri };
                Assert.NotEmpty(dict.Keys);
            }
        });
    }

    [Fact]
    public void ScanReviewViewModel_ManagesSelectionAndCustomExecutableOverride()
    {
        var discovered = new List<DiscoveredGame>
        {
            new()
            {
                Title = "Ambiguous Game",
                Platform = GamePlatform.Custom,
                InstallDirectory = @"D:\Games\Ambiguous",
                PrimaryExecutablePath = @"D:\Games\Ambiguous\GameA.exe",
                Confidence = DetectionConfidence.NeedsReview,
                ReviewReason = "Multiple plausible game executables found.",
                Candidates =
                [
                    new ExecutableCandidate { FullPath = @"D:\Games\Ambiguous\GameA.exe", RelativePath = "GameA.exe", FileName = "GameA.exe", FileSizeBytes = 2_000_000, Score = 50 },
                    new ExecutableCandidate { FullPath = @"D:\Games\Ambiguous\GameB.exe", RelativePath = "GameB.exe", FileName = "GameB.exe", FileSizeBytes = 2_200_000, Score = 48 }
                ]
            }
        };

        var vm = new ScanReviewViewModel(discovered, new StubDialogService(@"D:\Games\Ambiguous\CustomPick.exe"));
        Assert.Equal(1, vm.SelectedCount);

        // User chooses second candidate
        vm.Items[0].SelectedCandidate = vm.Items[0].Candidates[1];
        vm.ImportSelectedCommand.Execute(null);
        Assert.Single(vm.ApprovedGames);
        Assert.Equal(@"D:\Games\Ambiguous\GameB.exe", vm.ApprovedGames[0].PrimaryExecutablePath);

        // User browses custom exe
        vm.Items[0].BrowseCustomExecutableCommand.Execute(null);
        vm.ImportSelectedCommand.Execute(null);
        Assert.Equal(@"D:\Games\Ambiguous\CustomPick.exe", vm.ApprovedGames[0].PrimaryExecutablePath);

        // SelectNone skips all
        vm.SelectNoneCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public void MainWindow_RendersDarkCharcoalLibraryDetailsAndSettingsWithoutErrors()
    {
        int nonBlackPixels = 0;

        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_RenderTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            WpfStaTestHost.Run(() =>
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var sampleGames = new List<Game>
                {
                    new() { Title = "Hades II", Platform = GamePlatform.Steam, PlatformGameId = "1145350", InstallDirectory = @"D:\SteamLibrary\steamapps\common\Hades II", ExecutablePath = @"D:\SteamLibrary\steamapps\common\Hades II\Hades2.exe", LaunchUri = "steam://rungameid/1145350", ReleaseYear = 2024, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 52200, LastPlayedUtc = DateTime.UtcNow.AddHours(-3) },
                    new() { Title = "Alan Wake 2", Platform = GamePlatform.Epic, PlatformGameId = "aw2", InstallDirectory = @"D:\Epic Games\AlanWake2", ExecutablePath = @"D:\Epic Games\AlanWake2\AlanWake2.exe", LaunchUri = "com.epicgames.launcher://apps/aw2", ReleaseYear = 2023, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 28800, LastPlayedUtc = DateTime.UtcNow.AddDays(-1) },
                    new() { Title = "Cyberpunk 2077", Platform = GamePlatform.Gog, InstallDirectory = @"E:\Games\Cyberpunk 2077", ExecutablePath = @"E:\Games\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe", ReleaseYear = 2020, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 184000, LastPlayedUtc = DateTime.UtcNow.AddDays(-4) },
                    new() { Title = "Hollow Knight", Platform = GamePlatform.Steam, PlatformGameId = "367520", InstallDirectory = @"C:\Games\Hollow Knight", ExecutablePath = @"C:\Games\Hollow Knight\hollow_knight.exe", ReleaseYear = 2017, IsInstalled = true, TotalPlaytimeSeconds = 95400, LastPlayedUtc = DateTime.UtcNow.AddDays(-8) },
                    new() { Title = "Celeste", Platform = GamePlatform.Custom, InstallDirectory = @"D:\Games\Indie\Celeste", ExecutablePath = @"D:\Games\Indie\Celeste\Celeste.exe", ReleaseYear = 2018, IsInstalled = true, TotalPlaytimeSeconds = 19800 },
                    new() { Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940", InstallDirectory = @"E:\SteamLibrary\steamapps\common\Baldurs Gate 3", ExecutablePath = @"E:\SteamLibrary\steamapps\common\Baldurs Gate 3\bin\bg3_dx11.exe", ReleaseYear = 2023, IsFavorite = true, IsInstalled = true, TotalPlaytimeSeconds = 324000, LastPlayedUtc = DateTime.UtcNow.AddDays(-2) }
                };
                repo.UpsertGamesAsync(sampleGames).GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                var logger = new DiscoveryLogger(paths);
                var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<GameShelf.Core.Interfaces.IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orchestrator, logger);
                var launcher = new GameLauncherService(repo);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new StubDialogService("");
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
                using var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);
                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                var window = new MainWindow(mainVm, settingsSvc)
                {
                    Width = 1280,
                    Height = 800,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false
                };
                window.Show();
                WpfStaTestHost.Pump(150);

                var rootVisual = (FrameworkElement)window.Content;
                var rtb = new RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(rootVisual);

                var pixels = new byte[1280 * 800 * 4];
                rtb.CopyPixels(pixels, 1280 * 4, 0);
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if (pixels[i] > 10 || pixels[i + 1] > 10 || pixels[i + 2] > 10)
                    {
                        nonBlackPixels++;
                    }
                }

                window.Close();
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Assert.True(nonBlackPixels > 500_000, $"Expected rich rendered UI pixels, got {nonBlackPixels}");
    }

    private static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private sealed class StubDialogService(string customExe) : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false) => true;
        public void ShowAlertDialog(string title, string message) { }
        public string? PickImageFile(string title = "Select Cover Image") => null;
        public string? PickExecutableFile(string? initialDirectory = null) => customExe;
        public string? PickGameExecutableOrShortcut(string? initialDirectory = null) => customExe;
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
