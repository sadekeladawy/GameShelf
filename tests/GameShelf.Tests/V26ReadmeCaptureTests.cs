using System.IO;
using System.IO.Compression;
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
using GameShelf.Core.Utilities;
using Microsoft.Data.Sqlite;
using Xunit;
using static GameShelf.Tests.V21ShowcaseCaptureTests;

namespace GameShelf.Tests;

/// <summary>
/// Takes the README pictures from the real windows, at twice their size, with made-up games.
/// Set GAMESHELF_README_DIR to a new folder outside your user profile and GAMESHELF_README_ART_DIR to docs/sample-art.
/// </summary>
[Collection("WPF UI")]
public sealed class V26ReadmeCaptureTests
{
    [Fact]
    public void CaptureReadmeScreenshots_WhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_README_DIR");
        var artDir = Environment.GetEnvironmentVariable("GAMESHELF_README_ART_DIR");
        if (string.IsNullOrWhiteSpace(outDir) || string.IsNullOrWhiteSpace(artDir)) return;
        var root = Path.Combine(outDir, "data");
        Directory.CreateDirectory(root);
        try
        {
            WpfStaTestHost.Run(() => Capture(outDir, artDir, root));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void Capture(string outDir, string artDir, string root)
    {
        var paths = new AppPaths(Path.Combine(root, "AppData"));
        paths.EnsureDirectoriesExist();
        var repo = new SqliteGameRepository(paths);
        repo.InitializeAsync().GetAwaiter().GetResult();
        var settingsSvc = new SettingsService(repo);
        var settings = settingsSvc.LoadAsync().GetAwaiter().GetResult();
        settings.BackdropMode = WindowBackdropMode.SolidFallback;
        settings.EnableAnimations = false;
        settings.EnableAutomaticScanning = false;
        settings.AutoFetchArtwork = false;
        settings.PreferLocalSteamArtwork = false;
        settings.UseOnlineGameInfo = false;
        settings.EnableControllerNavigation = true;
        settingsSvc.SaveAsync(settings).GetAwaiter().GetResult();

        var games = Seed(repo, artDir, root);
        var vault = new SaveVaultService(paths, repo);
        var saveFile = Path.Combine(games[0].SaveFolderPath!, "slot1.sav");
        string[] labels = ["Reached the ash gate", "Before the bridge fight", "Lit the third beacon"];
        for (int i = 0; i < labels.Length; i++)
        {
            var save = new byte[1_800_000 + i * 240_000];
            new Random(i).NextBytes(save); // Incompressible, so the snapshot sizes look like real saves.
            File.WriteAllBytes(saveFile, save);
            vault.CreateSnapshotAsync(games[0], settings, label: labels[i], isPinned: i == 1).GetAwaiter().GetResult();
        }

        var logger = new DiscoveryLogger(paths);
        var cache = new ImageCacheService();
        LazyImage.CacheService = cache;
        using var art = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
        using var queue = new ArtworkQueueService(art, settingsSvc);
        using var launcher = new GameLauncherService(repo);
        var orch = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
        using var watcher = new LibraryWatcherService(orch, logger);
        var dialog = new ModDialog();
        var settingsVm = new SettingsViewModel(settingsSvc, art, cache, dialog, logger, paths);
        var stats = new PlaytimeStatsService();
        var statsVm = new StatsViewModel(repo, stats, settingsSvc, new PlayBudgetService());
        var engine = new QuickLaunchSearchEngine();
        var quickVm = new QuickLaunchViewModel(engine);
        using var vm = new MainViewModel(
            repo, orch, watcher, logger, launcher, art, queue, cache, settingsSvc, dialog, settingsVm,
            quickLaunchSearchEngine: engine, playtimeStatsService: stats, statsViewModel: statsVm,
            gameNotesService: new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty),
            saveVaultService: vault);
        vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
        statsVm.RefreshAsync().GetAwaiter().GetResult();

        var quick = new QuickLaunchWindow(quickVm) { Left = -10000, Top = -10000, ShowInTaskbar = false };
        var window = new MainWindow(vm, settingsSvc, quickLaunchWindow: quick, imageCache: cache) { Width = 1360, Height = 850, Left = 40, Top = 40, ShowInTaskbar = false };
        window.Show();
        WpfStaTestHost.Pump(700);

        void Shot(string name, FrameworkElement? element = null)
        {
            WpfStaTestHost.Pump(600);
            Save(element ?? window, Path.Combine(outDir, name + ".png"));
        }
        void PumpUntil(Func<bool> done)
        {
            for (int i = 0; i < 100 && !done(); i++) WpfStaTestHost.Pump(50);
            Assert.True(done());
        }

        Shot("home");
        vm.OpenFitMyTimeCommand.Execute(40);
        Shot("time");
        vm.CloseFitMyTimeCommand.Execute(null);

        vm.NavigateCommand.Execute(NavigationSection.AllGames);
        Shot("library");

        vm.OpenGameDetailsById("g1");
        Shot("details");
        vm.DetailsTab = 1;
        Shot("journal");
        vm.DetailsTab = 2;
        Shot("saves");
        vm.DetailsTab = MainViewModel.DetailsTabCount - 1;
        foreach (var name in new[] { "Better Inventory", "Clean HUD", "Longer Sunsets" })
        {
            dialog.Archive = MakeMod(root, name);
            int count = vm.SelectedGameMods.Count;
            vm.AddModArchiveCommand.Execute(null);
            PumpUntil(() => vm.SelectedGameMods.Count == count + 1 && vm.CanChangeMods);
        }
        foreach (var name in new[] { "Better Inventory", "Clean HUD" })
        {
            var item = vm.SelectedGameMods.Single(m => m.Name == name);
            item.IsOn = true;
            vm.ToggleModCommand.Execute(item);
            PumpUntil(() => vm.CanChangeMods && vm.SelectedGameMods.Single(m => m.Name == name) != item);
        }
        Shot("mods");
        vm.CloseDetailsCommand.Execute(null);

        vm.NavigateCommand.Execute(NavigationSection.Stats);
        Shot("stats");

        quickVm.PrepareForOpen(vm.UserCollections, Array.Empty<string>(), "Ctrl + Alt + G", vm.LatestNotesByGame, showSourceLabels: false);
        quick.Show();
        Shot("quick-launch", quick);
        quick.Close();

        var couch = new CouchModeWindow(vm.AllGamesSnapshot, settings,
            new ControllerBatteryInfo(true, 4, ControllerBatteryLevel.Full, "Battery full") { IsPlayStation = true },
            callbacks: vm.BuildCouchModeCallbacks())
        { WindowState = WindowState.Normal, Topmost = false, Width = 1360, Height = 820, Left = 40, Top = 40 };
        couch.Show();
        couch.ViewModel.FocusGameById("g2");
        Shot("couch", couch);
        couch.CloseImmediately();
        window.CloseWithoutShutdown();
    }

    private static void Save(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)(element.ActualWidth * 2), (int)(element.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static string MakeMod(string root, string name)
    {
        var path = Path.Combine(root, name + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry(name + ".dll").Open();
        stream.Write(new byte[340_000 + name.Length * 9000]);
        return path;
    }

    private static List<Game> Seed(SqliteGameRepository repo, string artDir, string root)
    {
        (string Title, string Art, string Color, int Year, double Hours, int DaysAgo, int Session, GameMood Mood)[] list =
        [
            ("Emberfall", "emberfall", "#E8724E", 2025, 46.5, 0, 90, GameMood.Story), ("Tidewatch", "tidewatch", "#4FB3BF", 2024, 18, 1, 40, GameMood.Story),
            ("Neon Courier", "neon", "#FF5FB0", 2025, 14, 2, 25, GameMood.Action), ("Little Orchard", "orchard", "#7DBB66", 2023, 62, 3, 35, GameMood.Chill),
            ("Last Orbit", "orbit", "#E9835B", 2024, 29, 4, 40, GameMood.Action), ("Deep Quiet", "deep", "#3FB8BC", 2022, 16, 9, 30, GameMood.Chill),
            ("Lantern Bay", "lantern", "#E0584A", 2024, 21, 14, 45, GameMood.Story), ("Frostline", "frost", "#6FC3E0", 2021, 38, 20, 60, GameMood.Action),
            ("Dune Runners", "dune", "#F08F5F", 2023, 11, 26, 20, GameMood.Action), ("Clockwork Hollow", "clock", "#D99A3E", 2022, 9, 33, 40, GameMood.Story),
            ("Ace of Thorns", "thorns", "#C2394F", 2025, 33, 41, 20, GameMood.Chill), ("Coastline 88", "coast", "#F2688A", 2020, 12, 55, 15, GameMood.Action)
        ];
        var now = DateTime.UtcNow;
        var games = new List<Game>();
        for (int i = 0; i < list.Length; i++)
        {
            var g = list[i];
            var dir = Path.Combine(root, "Games", g.Title);
            Directory.CreateDirectory(Path.Combine(dir, "Mods"));
            Directory.CreateDirectory(Path.Combine(dir, "Saves"));
            File.WriteAllBytes(Path.Combine(dir, "game.exe"), [0x4D, 0x5A]);
            var wide = Path.Combine(artDir, g.Art + "-wide.jpg");
            games.Add(new Game
            {
                Id = "g" + (i + 1), Title = g.Title, Platform = (i % 3) switch { 0 => GamePlatform.Steam, 1 => GamePlatform.Gog, _ => GamePlatform.Epic },
                ReleaseYear = g.Year, InstallDirectory = dir, ExecutablePath = Path.Combine(dir, "game.exe"), IsInstalled = true, IsFavorite = i is 1 or 4 or 5,
                CoverImagePath = Path.Combine(artDir, g.Art + ".jpg"), CoverKind = CoverKind.RealCover, BackgroundImagePath = File.Exists(wide) ? wide : null,
                SaveFolderPath = i == 0 ? Path.Combine(dir, "Saves") : null, AmbientColorHex = g.Color,
                CompletionStatus = i == 0 ? CompletionStatus.PlayingNow : i is 1 or 2 or 3 ? CompletionStatus.UpNext : CompletionStatus.Unset, PlayQueueOrder = i is 1 or 2 or 3 ? i : null,
                ManualTypicalSessionMinutes = g.Session, ManualMoodTagsJson = FitMyTimeService.SerializeManualMoodTags([g.Mood]),
                TotalPlaytimeSeconds = (long)(g.Hours * 3600), LastPlayedUtc = now.AddDays(-g.DaysAgo), AddedUtc = now.AddDays(-60 - i),
                InstalledSizeBytes = (long)(48 - i * 3) << 30, SizeScannedUtc = now
            });
        }
        repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

        (string Name, string[] Ids)[] collections = [("Weekend picks", ["g1", "g2", "g5", "g7"]), ("Short sessions", ["g3", "g9", "g11", "g12"]), ("Cozy", ["g4", "g6"])];
        for (int i = 0; i < collections.Length; i++)
        {
            var c = new GameCollection { Id = "c" + i, Name = collections[i].Name, IconGlyph = "\uE7FC", SortOrder = i };
            repo.UpsertCollectionAsync(c).GetAwaiter().GetResult();
            repo.AddGamesToCollectionAsync(c.Id, collections[i].Ids).GetAwaiter().GetResult();
        }

        int[] minutes = [48, 35, 82, 40, 25, 64, 95, 30, 55, 45, 70, 38];
        for (int d = 0; d < minutes.Length; d++)
        {
            var start = now.AddDays(-d).AddMinutes(-minutes[d] - 20);
            var s = repo.StartPlaySessionAsync("g" + (d % 5 + 1), start, "MainWindow").GetAwaiter().GetResult();
            repo.CompletePlaySessionAsync(s.Id, start.AddMinutes(minutes[d]), minutes[d] * 60).GetAwaiter().GetResult();
        }

        (string Id, string Text, double DaysAgo, int Minutes)[] notes =
        [
            ("g1", "Get the key from the innkeeper before going upstairs.", 0.1, 48), ("g1", "Third beacon is lit. The bridge guard is weak to fire.", 5, 64),
            ("g1", "Left the spare cloak in the camp chest.", 9, 70), ("g2", "The lamp needs two more lenses. Check the cellar.", 1, 35)
        ];
        for (int i = 0; i < notes.Length; i++)
            repo.UpsertGameNoteAsync(new GameNote { Id = "n" + i, GameId = notes[i].Id, NoteText = notes[i].Text, CreatedAtUtc = now.AddDays(-notes[i].DaysAgo), SessionDurationSeconds = notes[i].Minutes * 60 }).GetAwaiter().GetResult();
        return games;
    }

    private sealed class ModDialog : FakeDialog, IDialogService
    {
        public string? Archive { get; set; }
        public string? PickModArchive() => Archive;
    }
}
