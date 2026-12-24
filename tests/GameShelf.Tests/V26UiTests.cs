using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
using static GameShelf.Tests.V21ShowcaseCaptureTests;

namespace GameShelf.Tests;

/// <summary>Drives the 2.6 screens in the real window. Set GAMESHELF_V26_SCREENSHOT_DIR to also save pictures.</summary>
[Collection("WPF UI")]
public sealed class V26UiTests
{
    [Fact]
    public void ModsTab_UpdateNotice_AndPlayStationPrompts_WorkInTheWindow()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V26_SCREENSHOT_DIR");
        var temp = Path.Combine(Path.GetTempPath(), $"GameShelf_v26_ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        if (!string.IsNullOrWhiteSpace(outDir)) Directory.CreateDirectory(outDir);
        var bindingErrors = new StringWriter();
        var listener = new TextWriterTraceListener(bindingErrors);
        try
        {
            WpfStaTestHost.Run(() =>
            {
                PresentationTraceSources.Refresh();
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                PresentationTraceSources.DataBindingSource.Listeners.Add(listener);

                var paths = new AppPaths(Path.Combine(temp, "AppData"));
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
                settingsSvc.SaveAsync(settings).GetAwaiter().GetResult();

                Seed(repo, temp);
                var gameDir = Path.Combine(temp, "Elden Ring");

                var logger = new DiscoveryLogger(paths);
                var cache = new ImageCacheService();
                LazyImage.CacheService = cache;
                using var art = new ArtworkService(paths, repo, new WindowsIconExtractor());
                using var queue = new ArtworkQueueService(art, settingsSvc);
                using var launcher = new GameLauncherService(repo);
                var orch = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orch, logger);
                var dialog = new ModDialog();
                var settingsVm = new SettingsViewModel(settingsSvc, art, cache, dialog, logger, paths);
                var updates = new FakeUpdates();
                using var vm = new MainViewModel(
                    repo, orch, watcher, logger, launcher, art, queue, cache, settingsSvc, dialog, settingsVm,
                    gameNotesService: new GameNotesService(paths, repo),
                    updateService: updates);
                vm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                var window = new MainWindow(vm, settingsSvc, imageCache: cache) { Width = 1360, Height = 860, Left = 40, Top = 40, ShowInTaskbar = false };
                window.Show();
                WpfStaTestHost.Pump(400);

                void Shot(string name, FrameworkElement? element = null)
                {
                    WpfStaTestHost.Pump(250);
                    if (!string.IsNullOrWhiteSpace(outDir)) CapturePng(element ?? window, Path.Combine(outDir, name + ".png"));
                }
                void PumpUntil(Func<bool> done)
                {
                    for (int i = 0; i < 100 && !done(); i++) WpfStaTestHost.Pump(50);
                    Assert.True(done());
                }

                Assert.Equal(0, updates.Calls); // Opening the window without background work never contacts GitHub.
                Shot("01_home");

                // Update notice: shown after a check, gone after "Skip".
                vm.Settings.CheckForUpdatesNowCommand.Execute(null);
                PumpUntil(() => vm.IsUpdateNoticeOpen);
                var pill = FindDescendant<UpdatePill>(window)!;
                Assert.Equal(Visibility.Visible, pill.Visibility);
                Shot("02_update_notice");
                vm.ShowPlaytimeImportPrompt = true;
                WpfStaTestHost.Pump(50);
                Assert.Equal(Visibility.Collapsed, pill.Visibility);
                vm.ShowPlaytimeImportPrompt = false;
                vm.SkipUpdateCommand.Execute(null);
                PumpUntil(() => updates.Skipped == "2.7.0");
                WpfStaTestHost.Pump(50);
                Assert.Equal(Visibility.Collapsed, pill.Visibility);
                Assert.NotNull(vm.AvailableUpdate); // "View release" in Settings still works after closing the notice.

                vm.NavigateCommand.Execute(NavigationSection.AllGames);
                Shot("03_library");
                var grid = (ListBox)window.FindName("GamesGridListBox");
                grid.ScrollIntoView(grid.Items[^1]);
                WpfStaTestHost.Pump(200);
                var lastCard = (FrameworkElement)grid.ItemContainerGenerator.ContainerFromIndex(grid.Items.Count - 1);
                var dock = (FrameworkElement)window.FindName("FloatingDock");
                Assert.True(lastCard.TranslatePoint(new Point(0, lastCard.ActualHeight), window).Y <= dock.TranslatePoint(new Point(), window).Y,
                    "The last row must stop above the dock.");
                Shot("03b_library_end");

                // Mods tab: add, turn on, turn off, all through the view model the buttons use.
                vm.OpenGameDetailsById("g1");
                Shot("04_details");
                var panel = FindDescendant<GameDetailsPanel>(window)!;
                FindScroll(panel, "Body")!.ScrollToVerticalOffset(420);
                Shot("04b_details_scrolled");
                var picker = FindDescendant<DatePicker>(panel)!;
                picker.IsDropDownOpen = true;
                WpfStaTestHost.Pump(100);
                var popup = (System.Windows.Controls.Primitives.Popup)picker.Template.FindName("PART_Popup", picker);
                Assert.IsType<System.Windows.Controls.Calendar>(popup.Child);
                Shot("04c_calendar", (FrameworkElement)popup.Child);
                picker.IsDropDownOpen = false;
                vm.DetailsTab = MainViewModel.DetailsTabCount - 1;
                WpfStaTestHost.Pump(100);
                Assert.Equal(MainViewModel.DetailsTabCount, ((ListBox)panel.FindName("DetailTabs")).Items.Count);
                Assert.Equal(Visibility.Visible, FindDescendant<ModsTab>(panel)!.Visibility);
                Assert.True(vm.HasNoMods);
                Shot("05_mods_empty");

                foreach (var name in new[] { "Better Inventory", "Clean HUD", "Seamless Co-op 1.9" })
                {
                    dialog.Archive = MakeMod(temp, name);
                    int count = vm.SelectedGameMods.Count;
                    vm.AddModArchiveCommand.Execute(null);
                    PumpUntil(() => vm.SelectedGameMods.Count == count + 1 && vm.CanChangeMods);
                }
                void Toggle(string name, bool on)
                {
                    var item = vm.SelectedGameMods.Single(m => m.Name == name);
                    item.IsOn = on;
                    vm.ToggleModCommand.Execute(item);
                    PumpUntil(() => vm.CanChangeMods && vm.SelectedGameMods.Single(m => m.Name == name) != item);
                    Assert.Equal(on, vm.SelectedGameMods.Single(m => m.Name == name).IsOn);
                }
                Toggle("Better Inventory", true);
                Toggle("Clean HUD", true);
                Assert.True(File.Exists(Path.Combine(gameDir, "Mods", "Clean HUD.dll")));
                Assert.Equal("2 of 3 on", vm.ModsSummary);
                Shot("06_mods");
                Toggle("Clean HUD", false);
                Assert.False(File.Exists(Path.Combine(gameDir, "Mods", "Clean HUD.dll")));
                vm.CloseDetailsCommand.Execute(null);

                vm.NavigateCommand.Execute(NavigationSection.Stats);
                Shot("07_stats");
                vm.NavigateCommand.Execute(NavigationSection.Settings);
                Shot("08_settings");
                var settingsScroll = FindScroll(FindDescendant<SettingsView>(window)!, "Scroller")!;
                settingsScroll.ScrollToVerticalOffset(settingsScroll.ScrollableHeight);
                Shot("09_settings_updates");
                // The new switch must survive the settings page's own save.
                vm.Settings.CheckForUpdates = false;
                PumpUntil(() => !settingsSvc.Current.CheckForUpdates);

                var couch = new CouchModeWindow(vm.AllGamesSnapshot, settings,
                    new ControllerBatteryInfo(true, 4, ControllerBatteryLevel.Full, "Battery full") { IsPlayStation = true },
                    callbacks: vm.BuildCouchModeCallbacks())
                { WindowState = WindowState.Normal, Topmost = false, Width = 1360, Height = 820, Left = 40, Top = 40 };
                couch.Show();
                couch.ViewModel.FocusGameById("g1");
                Assert.Contains(couch.ViewModel.ActivePrompts, p => p.Glyph == "✕");
                Shot("10_couch_playstation", couch);
                couch.CloseImmediately();
                window.CloseWithoutShutdown();

                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
            });
            var errors = bindingErrors.ToString().Split('\n').Where(l => l.Contains("BindingExpression path error")).Distinct().ToList();
            Assert.True(errors.Count == 0, string.Join("\n", errors));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void RealServiceSetup_ConnectsModsUpdatesAndControllers()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"GameShelf_v26_di_{Guid.NewGuid():N}");
        try
        {
            WpfStaTestHost.Run(() =>
            {
                var paths = new AppPaths(temp);
                var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
                GameShelf.App.App.ConfigureServices(services, paths);
                using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
                var vm = (MainViewModel)provider.GetService(typeof(MainViewModel))!;
                object? Field(string name) => typeof(MainViewModel).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(vm);
                Assert.IsType<UpdateService>(Field("_updateService"));
                Assert.Same(provider.GetService(typeof(IModManagerService)), Field("_modManager"));
                Assert.IsType<XInputControllerService>(provider.GetService(typeof(IXInputControllerService)));
                Assert.StartsWith(temp, paths.ModsDirectory);
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static ScrollViewer? FindScroll(FrameworkElement owner, string name) => owner.FindName(name) as ScrollViewer;

    private static string MakeMod(string temp, string name)
    {
        var path = Path.Combine(temp, name + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry(name + ".dll").Open();
        stream.Write(new byte[340_000 + name.Length * 9000]);
        return path;
    }

    private static void Seed(SqliteGameRepository repo, string temp)
    {
        (string Title, string Dark, string Light, double Hours, int DaysAgo)[] list =
        [
            ("Elden Ring", "#2E1A3E", "#E8724E", 46.5, 1), ("Hades II", "#122E40", "#52D19A", 18, 2), ("Balatro", "#3E2218", "#F5B841", 14, 4),
            ("Hollow Knight", "#1A284A", "#80A8FF", 29, 7), ("Celeste", "#2C1834", "#C47AF5", 16, 30), ("Portal 2", "#14282E", "#46B4D2", 11, 40),
            ("Dead Cells", "#321420", "#E65A78", 33, 45), ("Stardew Valley", "#1E3218", "#A0C850", 120, 50), ("Disco Elysium", "#302418", "#DC8C46", 38, 60),
            ("Outer Wilds", "#141A34", "#F0965A", 22, 70), ("Hi-Fi Rush", "#3A1430", "#F05A96", 12, 80), ("Subnautica", "#0A2A3C", "#32BEC8", 41, 90)
        ];
        var now = DateTime.UtcNow;
        var games = new List<Game>();
        for (int i = 0; i < list.Length; i++)
        {
            var (title, dark, light, hours, days) = list[i];
            var c1 = System.Drawing.ColorTranslator.FromHtml(dark);
            var c2 = System.Drawing.ColorTranslator.FromHtml(light);
            var dir = Path.Combine(temp, title.Replace(":", ""));
            Directory.CreateDirectory(Path.Combine(dir, "Mods"));
            File.WriteAllBytes(Path.Combine(dir, "game.exe"), [0x4D, 0x5A]);
            games.Add(new Game
            {
                Id = "g" + (i + 1), Title = title, Platform = i % 4 == 3 ? GamePlatform.Gog : GamePlatform.Steam, ReleaseYear = 2013 + i,
                InstallDirectory = dir, ExecutablePath = Path.Combine(dir, "game.exe"), IsInstalled = true, IsFavorite = i < 3,
                CoverImagePath = CreatePoster(Path.Combine(temp, $"c{i}.png"), c1, c2, title.ToUpperInvariant(), ""), CoverKind = CoverKind.RealCover,
                BackgroundImagePath = i < 2 ? CreateBackdrop(Path.Combine(temp, $"b{i}.png"), c1, c2, System.Drawing.Color.FromArgb(255, 198, 112)) : null,
                AmbientColorHex = light, CompletionStatus = i == 0 ? CompletionStatus.PlayingNow : i < 3 ? CompletionStatus.UpNext : CompletionStatus.Unset,
                TotalPlaytimeSeconds = (long)(hours * 3600), LastPlayedUtc = now.AddDays(-days),
                InstalledSizeBytes = (long)(66 - i * 4) << 30, SizeScannedUtc = now
            });
        }
        repo.UpsertGamesAsync(games).GetAwaiter().GetResult();
        for (int d = 0; d < 12; d++)
        {
            var id = "g" + (d % 5 + 1);
            var start = now.AddDays(-d).AddHours(-3);
            var session = repo.StartPlaySessionAsync(id, start, "MainWindow").GetAwaiter().GetResult();
            repo.CompletePlaySessionAsync(session.Id, start.AddMinutes(35 + d * 9), (35 + d * 9) * 60).GetAwaiter().GetResult();
        }
    }

    private sealed class ModDialog : FakeDialog, IDialogService
    {
        public string? Archive { get; set; }
        public string? PickModArchive() => Archive;
    }

    private sealed class FakeUpdates : IUpdateService
    {
        public int Calls { get; private set; }
        public string? Skipped { get; private set; }
        public Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
        {
            Calls++;
            var release = new ReleaseInfo("2.7.0", UpdateService.RepositoryUrl + "releases/tag/v2.7.0", false);
            return Task.FromResult(new UpdateCheckResult(true, release, "GameShelf 2.7.0 is available"));
        }
        public Task<ReleaseInfo?> CheckIfDueAsync(string currentVersion, CancellationToken cancellationToken = default) => Task.FromResult<ReleaseInfo?>(null);
        public Task SkipAsync(string version) { Skipped = version; return Task.CompletedTask; }
    }
}
