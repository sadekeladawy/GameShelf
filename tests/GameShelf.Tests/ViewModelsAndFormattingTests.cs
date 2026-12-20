using System.IO;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class ViewModelsAndFormattingTests : IDisposable
{
    private readonly string _tempRoot;

    public ViewModelsAndFormattingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "GameShelf_VmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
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
    public void GameFormatting_FormatsPlaytimeLastPlayedBytesAndMonogramsAccurately()
    {
        Assert.Equal("Never played", GameFormatting.FormatPlaytime(0));
        Assert.Equal("< 1 min", GameFormatting.FormatPlaytime(30));
        Assert.Equal("45 min", GameFormatting.FormatPlaytime(45 * 60));
        Assert.Equal("12h 30m", GameFormatting.FormatPlaytime((long)(12.5 * 3600)));
        Assert.Equal("Never", GameFormatting.FormatLastPlayed(null));
        Assert.Equal("Today", GameFormatting.FormatLastPlayed(DateTime.UtcNow));
        Assert.Equal("Yesterday", GameFormatting.FormatLastPlayed(DateTime.UtcNow.AddDays(-1)));
        Assert.Equal("BG", GameFormatting.MakeMonogram("Baldur's Gate 3"));
        Assert.Equal("HA", GameFormatting.MakeMonogram("Hades"));
        Assert.Equal("1.5 MB", GameFormatting.FormatBytes((long)(1.5 * 1024 * 1024)));
    }

    [Fact]
    public void WindowsIconExtractor_ExtractsValidPngFromSystemExecutable()
    {
        var extractor = new WindowsIconExtractor();
        var outPng = Path.Combine(_tempRoot, "notepad_icon.png");
        var notepadPath = Path.Combine(Environment.SystemDirectory, "notepad.exe");

        bool ok = extractor.TryExtractIconToPng(notepadPath, outPng);
        Assert.True(ok);
        Assert.True(File.Exists(outPng));

        var header = File.ReadAllBytes(outPng);
        Assert.True(header.Length > 100);
        // PNG magic bytes: 89 50 4E 47
        Assert.Equal(0x89, header[0]);
        Assert.Equal(0x50, header[1]);
        Assert.Equal(0x4E, header[2]);
        Assert.Equal(0x47, header[3]);
    }

    [Fact]
    public void GameEditorViewModel_ValidatesRequiredFieldsAndBuildsGame()
    {
        var fakeDialogs = new FakeDialogService();
        var vm = new GameEditorViewModel(fakeDialogs);

        // Missing title
        vm.SaveCommand.Execute(null);
        Assert.NotNull(vm.ValidationError);
        Assert.Null(vm.ResultGame);

        // Missing executable & URI
        vm.Title = "Hollow Knight";
        vm.SaveCommand.Execute(null);
        Assert.NotNull(vm.ValidationError);
        Assert.Null(vm.ResultGame);

        // Invalid release year
        vm.ExecutablePath = @"D:\Games\Hollow Knight\hollow_knight.exe";
        vm.ReleaseYearText = "notayear";
        vm.SaveCommand.Execute(null);
        Assert.NotNull(vm.ValidationError);

        // Valid save
        vm.ReleaseYearText = "2017";
        vm.LaunchArguments = "-fullscreen";
        vm.IsFavorite = true;
        vm.SaveCommand.Execute(null);

        Assert.Null(vm.ValidationError);
        Assert.NotNull(vm.ResultGame);
        Assert.Equal("Hollow Knight", vm.ResultGame!.Title);
        Assert.Equal(2017, vm.ResultGame.ReleaseYear);
        Assert.Equal(@"D:\Games\Hollow Knight", vm.ResultGame.InstallDirectory);
        Assert.True(vm.ResultGame.IsFavorite);
    }

    [Fact]
    public async Task MainViewModel_FiltersSortsTogglesFavoriteAndHandlesLargeLibraryCleanly()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "AppData"));
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        var seed = new List<Game>
        {
            new() { Title = "Hades", Platform = GamePlatform.Steam, PlatformGameId = "1145360", InstallDirectory = @"C:\G\Hades", ExecutablePath = @"C:\G\Hades\Hades.exe", IsFavorite = true, TotalPlaytimeSeconds = 10000, LastPlayedUtc = DateTime.UtcNow.AddHours(-1) },
            new() { Title = "Alan Wake 2", Platform = GamePlatform.Epic, PlatformGameId = "aw2", InstallDirectory = @"D:\G\AW2", ExecutablePath = @"D:\G\AW2\AW2.exe", IsFavorite = false, TotalPlaytimeSeconds = 5000, LastPlayedUtc = DateTime.UtcNow.AddDays(-2) },
            new() { Title = "Celeste", Platform = GamePlatform.Custom, InstallDirectory = @"E:\G\Celeste", ExecutablePath = @"E:\G\Celeste\Celeste.exe", IsFavorite = false, IsInstalled = false, TotalPlaytimeSeconds = 2000 }
        };
        await repo.UpsertGamesAsync(seed);

        var settingsSvc = new SettingsService(repo);
        var logger = new DiscoveryLogger(paths);
        var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<GameShelf.Core.Interfaces.IDiscoveryProvider>(), repo, logger);
        using var watcher = new LibraryWatcherService(orchestrator, logger);
        var launcher = new GameLauncherService(repo);
        using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
        using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
        var imgCache = new ImageCacheService();
        var dialogs = new FakeDialogService();
        var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);

        using var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);
        await mainVm.InitializeAsync(allowAutoScan: false);

        Assert.Equal(3, mainVm.TotalGamesCount);
        Assert.Equal(1, mainVm.FavoritesCount);
        Assert.Equal(2, mainVm.InstalledCount);
        Assert.Equal(2, mainVm.RecentlyPlayedCount);

        // Navigate to AllGames -> sorted A-Z
        mainVm.NavigateCommand.Execute(NavigationSection.AllGames);
        Assert.Equal(3, mainVm.FilteredGames.Count);
        Assert.Equal("Alan Wake 2", mainVm.FilteredGames[0].Title);

        // Platform filter: Steam
        mainVm.SelectedPlatformFilter = mainVm.PlatformFilterOptions.First(o => o.Value == GamePlatform.Steam);
        Assert.Single(mainVm.FilteredGames);
        Assert.Equal("Hades", mainVm.FilteredGames[0].Title);

        // Clear filter & sort by Most Played
        mainVm.ClearFiltersCommand.Execute(null);
        mainVm.SelectedSortOption = mainVm.SortOptions.First(o => o.Value == GameSortOption.MostPlayed);
        Assert.Equal("Hades", mainVm.FilteredGames[0].Title);

        // Toggle favorite on Alan Wake 2
        var aw2Card = mainVm.FilteredGames.First(g => g.Title == "Alan Wake 2");
        await mainVm.ToggleFavoriteCommand.ExecuteAsync(aw2Card);
        Assert.True(aw2Card.IsFavorite);
        Assert.Equal(2, mainVm.FavoritesCount);

        // Navigate to Installed -> excludes Celeste
        mainVm.NavigateCommand.Execute(NavigationSection.Installed);
        Assert.Equal(2, mainVm.FilteredGames.Count);
        Assert.DoesNotContain(mainVm.FilteredGames, g => g.Title == "Celeste");
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => pendingGames;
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
