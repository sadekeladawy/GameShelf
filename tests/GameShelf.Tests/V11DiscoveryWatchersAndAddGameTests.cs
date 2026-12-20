using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V11DiscoveryWatchersAndAddGameTests : IDisposable
{
    private readonly string _tempRoot;

    public V11DiscoveryWatchersAndAddGameTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "GameShelf_V11Tests_" + Guid.NewGuid().ToString("N"));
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

    private static void CreateFakeExe(string path, int sizeBytes = 3_000_000)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[sizeBytes];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public async Task OneStepAddGameAndDragDrop_AddsExeAndLnkShortcutAndPreventsDuplicates()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "AppData"));
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        // Prepare a real Windows executable copy in a folder with spaces & non-ASCII characters
        var gameDir = Path.Combine(_tempRoot, "Portable Games", "Café & Knight's Quest");
        Directory.CreateDirectory(gameDir);
        var exePath = Path.Combine(gameDir, "KnightsQuest.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exePath);

        // Prepare a second game targeted by a real Windows .lnk shortcut
        var game2Dir = Path.Combine(_tempRoot, "Second Game Dir");
        Directory.CreateDirectory(game2Dir);
        var exe2Path = Path.Combine(game2Dir, "StarRunner.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "calc.exe"), exe2Path);
        var lnkPath = Path.Combine(_tempRoot, "Star Runner.lnk");
        CreateWindowsShortcut(lnkPath, exe2Path, game2Dir, "-windowed");

        var settingsSvc = new SettingsService(repo);
        var logger = new DiscoveryLogger(paths);
        var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
        using var watcher = new LibraryWatcherService(orchestrator, logger);
        var launcher = new GameLauncherService(repo);
        using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
        using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
        var imgCache = new ImageCacheService();
        var dialogs = new PickingDialogService(exePath);
        var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);

        using var mainVm = new MainViewModel(repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);
        await mainVm.InitializeAsync(allowAutoScan: false);

        // 1. One-step Add Game via OpenFileDialog (no form)
        await mainVm.AddGameCommand.ExecuteAsync(null);
        Assert.Equal(1, mainVm.TotalGamesCount);
        Assert.NotNull(mainVm.SelectedGame);
        Assert.Equal("Manual", mainVm.SelectedGame!.PlatformLabel);
        Assert.Equal(gameDir, mainVm.SelectedGame.InstallDirectory);
        Assert.True(File.Exists(mainVm.SelectedGame.IconImagePath));

        // 2. Picking the same EXE again selects existing entry with ZERO duplicates
        var firstId = mainVm.SelectedGame.Id;
        await mainVm.AddGameCommand.ExecuteAsync(null);
        Assert.Equal(1, mainVm.TotalGamesCount);
        Assert.Equal(firstId, mainVm.SelectedGame.Id);

        // 3. Drag-and-drop .lnk shortcut + already-added .exe
        await mainVm.AddGamesFromDroppedFilesAsync([exePath, lnkPath]);
        Assert.Equal(2, mainVm.TotalGamesCount);
        var addedFromLnk = mainVm.FilteredGames.FirstOrDefault(g => g.ExecutablePath.Equals(exe2Path, StringComparison.OrdinalIgnoreCase))
            ?? (await repo.GetAllGamesAsync()).Select(g => new GameCardViewModel(g)).First(g => g.ExecutablePath.Equals(exe2Path, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Manual", addedFromLnk.PlatformLabel);
        Assert.Equal("-windowed", addedFromLnk.LaunchArguments);
        Assert.Equal(game2Dir, addedFromLnk.InstallDirectory);
    }

    [Fact]
    public async Task LiveFileSystemWatcher_DetectsNewGameAppearingWhileRunningAndMarksRemovedNotInstalled()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "WatcherAppData"));
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        var watchedLibraryRoot = Path.Combine(_tempRoot, "PortableLib");
        Directory.CreateDirectory(watchedLibraryRoot);

        var detector = new ExecutableDetector();
        var logger = new DiscoveryLogger(paths);
        var provider = new GenericFolderDiscoveryProvider(detector, logger, disableFixedDriveAutoRoots: true);
        var orchestrator = new GameDiscoveryOrchestrator([provider], repo, logger);
        using var watcher = new LibraryWatcherService(orchestrator, logger, debounceDelay: TimeSpan.FromMilliseconds(300));

        var settings = new AppSettings
        {
            EnableAutomaticScanning = true,
            EnableGenericFolderScan = true,
            ScanDirectories = [watchedLibraryRoot],
            ExcludedDirectories = []
        };

        var changeTcs = new TaskCompletionSource<WatchedChangeEventArgs>();
        watcher.ChangeDetected += (_, args) => changeTcs.TrySetResult(args);
        watcher.Start(settings);
        Assert.True(watcher.IsWatching);

        // Simulate a brand-new portable game appearing while the app is running!
        var newGameDir = Path.Combine(watchedLibraryRoot, "Chrono Drift");
        var newGameExe = Path.Combine(newGameDir, "ChronoDrift.exe");
        CreateFakeExe(newGameExe, 4_000_000);
        CreateFakeExe(Path.Combine(newGameDir, "UnityPlayer.dll"), 200_000);

        var fired = await Task.WhenAny(changeTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(changeTcs.Task, fired);

        var eventArgs = await changeTcs.Task;
        var liveScan = await orchestrator.ScanProviderAsync(eventArgs.ProviderName, settings);
        Assert.Single(liveScan.AddedGames);
        Assert.Equal("Chrono Drift", liveScan.AddedGames[0].Title);

        // Record playtime & favorite, then remove the game folder -> must mark "Not installed" and preserve data!
        var added = liveScan.AddedGames[0];
        await repo.SetFavoriteAsync(added.Id, true);
        await repo.RecordPlaySessionAsync(added.Id, DateTime.UtcNow, 3600);

        Directory.Delete(newGameDir, recursive: true);
        var afterDeleteScan = await orchestrator.ScanAsync(settings, isIncremental: true);
        Assert.Single(afterDeleteScan.MarkedNotInstalledGames);

        var persisted = await repo.GetByIdAsync(added.Id);
        Assert.NotNull(persisted);
        Assert.False(persisted!.IsInstalled);
        Assert.True(persisted.IsFavorite);
        Assert.Equal(3600, persisted.TotalPlaytimeSeconds);
    }

    [Fact]
    public async Task AmbiguousMultiExeGame_AutoAddsToNeedsAttentionAndPreservesUserExeChoice()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "AttentionAppData"));
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        var customRoot = Path.Combine(_tempRoot, "MultiExeGames");
        var gameDir = Path.Combine(customRoot, "Legacy Collection");
        var exe1 = Path.Combine(gameDir, "PartOne.exe");
        var exe2 = Path.Combine(gameDir, "PartTwo.exe");
        CreateFakeExe(exe1, 6_000_000);
        CreateFakeExe(exe2, 6_000_000);

        var settings = new AppSettings
        {
            EnableGenericFolderScan = true,
            ScanDirectories = [customRoot],
            ExcludedDirectories = []
        };

        var logger = new DiscoveryLogger(paths);
        var orchestrator = new GameDiscoveryOrchestrator(
            [new GenericFolderDiscoveryProvider(new ExecutableDetector(), logger, disableFixedDriveAutoRoots: true)],
            repo,
            logger);

        var scan = await orchestrator.ScanAsync(settings);
        Assert.Single(scan.AddedGames);
        Assert.Single(scan.NeedsAttentionGames);

        var game = scan.AddedGames[0];
        Assert.True(game.NeedsAttention);
        Assert.False(string.IsNullOrWhiteSpace(game.CandidateExecutablesJson));

        // User switches to PartTwo.exe -> clears NeedsAttention & locks executable against future rescans
        game.ExecutablePath = exe2;
        game.UserCustomizedExecutable = true;
        game.NeedsAttention = false;
        game.AttentionReason = null;
        await repo.UpsertGameAsync(game);

        // Rescan must NOT overwrite user's chosen EXE
        await orchestrator.ScanAsync(settings, isIncremental: true);
        var reloaded = await repo.GetByIdAsync(game.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(exe2, reloaded!.ExecutablePath);
        Assert.False(reloaded.NeedsAttention);
    }

    [Fact]
    public async Task XboxDiscovery_ParsesGamingRootBinaryAndMicrosoftGameConfigXml()
    {
        var gamingRootPath = Path.Combine(_tempRoot, ".GamingRoot");
        var folderBytes = Encoding.Unicode.GetBytes("MyXboxLib\0");
        var raw = new byte[8 + folderBytes.Length];
        raw[0] = (byte)'R'; raw[1] = (byte)'G'; raw[2] = (byte)'B'; raw[3] = (byte)'X';
        raw[4] = 1;
        Buffer.BlockCopy(folderBytes, 0, raw, 8, folderBytes.Length);
        File.WriteAllBytes(gamingRootPath, raw);

        Assert.Equal("MyXboxLib", XboxDiscoveryProvider.ParseGamingRootFile(gamingRootPath));

        var xboxRoot = Path.Combine(_tempRoot, "MyXboxLib");
        var contentDir = Path.Combine(xboxRoot, "ForzaHorizon5", "Content");
        var exePath = Path.Combine(contentDir, "ForzaHorizon5.exe");
        CreateFakeExe(exePath, 15_000_000);
        await File.WriteAllTextAsync(Path.Combine(contentDir, "MicrosoftGame.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <Game configVersion="1">
              <ExecutableList>
                <Executable Name="ForzaHorizon5.exe" />
              </ExecutableList>
              <ShellVisuals DefaultDisplayName="Forza Horizon 5" />
            </Game>
            """);

        var provider = new XboxDiscoveryProvider(new ExecutableDetector(), [xboxRoot]);
        var found = await provider.DiscoverAsync(new AppSettings { EnableXboxScan = true });

        Assert.Single(found);
        Assert.Equal("Forza Horizon 5", found[0].Title);
        Assert.Equal(GamePlatform.Xbox, found[0].Platform);
        Assert.Equal("Xbox", found[0].SourceName);
        Assert.Equal(exePath, found[0].PrimaryExecutablePath);
    }

    [Fact]
    public async Task SteamCdnArtworkFallback_DownloadsAndCachesCoverWhenLocalCacheMissing()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "CdnArtAppData"));
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        var game = new Game
        {
            Title = "Euro Truck Simulator 2",
            Platform = GamePlatform.Steam,
            PlatformGameId = "227300",
            InstallDirectory = _tempRoot,
            ExecutablePath = string.Empty
        };
        await repo.UpsertGameAsync(game);

        byte[] validPosterJpg;
        using (var bmp = new System.Drawing.Bitmap(600, 900))
        using (var ms = new MemoryStream())
        {
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            validPosterJpg = ms.ToArray();
        }

        var requestedUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            if (req.RequestUri.ToString().Contains("/227300/library_600x900.jpg"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(validPosterJpg)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>());

        var result = await artwork.FetchArtworkAsync(game, new AppSettings { AutoFetchArtwork = true, PreferLocalSteamArtwork = true });

        Assert.NotNull(result.CoverImagePath);
        Assert.True(File.Exists(result.CoverImagePath));
        Assert.Equal("Steam CDN", result.Source);
        Assert.Contains(requestedUrls, u => u.Contains("cdn.cloudflare.steamstatic.com/steam/apps/227300/library_600x900.jpg"));
    }

    [Fact]
    public async Task SqliteMigration_UpgradesV100DatabaseNonDestructivelyPreservingLibrary()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "V100Upgrade"));
        paths.EnsureDirectoriesExist();

        // Create an authentic v1.0.0 schema database (WITHOUT v1.1 columns!)
        await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                INSERT INTO SchemaVersion VALUES (1, '2026-11-24T00:00:00Z');
                CREATE TABLE Games (
                    Id TEXT PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Platform INTEGER NOT NULL,
                    PlatformGameId TEXT NULL,
                    InstallDirectory TEXT NOT NULL,
                    NormalizedInstallDir TEXT NOT NULL,
                    ExecutablePath TEXT NOT NULL,
                    NormalizedExecutablePath TEXT NOT NULL,
                    LaunchMethod INTEGER NOT NULL DEFAULT 0,
                    LaunchUri TEXT NULL,
                    LaunchArguments TEXT NULL,
                    WorkingDirectory TEXT NULL,
                    CoverImagePath TEXT NULL,
                    BackgroundImagePath TEXT NULL,
                    IconImagePath TEXT NULL,
                    ReleaseYear INTEGER NULL,
                    IsFavorite INTEGER NOT NULL DEFAULT 0,
                    IsInstalled INTEGER NOT NULL DEFAULT 1,
                    LastPlayedUtc TEXT NULL,
                    TotalPlaytimeSeconds INTEGER NOT NULL DEFAULT 0,
                    AddedUtc TEXT NOT NULL,
                    UpdatedUtc TEXT NOT NULL
                );
                CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NULL, UpdatedUtc TEXT NOT NULL);
                INSERT INTO Games (Id, Title, Platform, PlatformGameId, InstallDirectory, NormalizedInstallDir,
                    ExecutablePath, NormalizedExecutablePath, IsFavorite, IsInstalled, TotalPlaytimeSeconds, AddedUtc, UpdatedUtc)
                VALUES ('v1game', 'Hades', 1, '1145360', 'D:\SteamLibrary\steamapps\common\Hades', 'D:\STEAMLIBRARY\STEAMAPPS\COMMON\HADES',
                    'D:\SteamLibrary\steamapps\common\Hades\Hades.exe', 'D:\STEAMLIBRARY\STEAMAPPS\COMMON\HADES\HADES.EXE',
                    1, 1, 14400, '2026-11-24T00:00:00Z', '2026-11-24T00:00:00Z');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Open with v1.1 repository -> must seamlessly migrate v1 -> v2 without losing any data!
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        var migrated = await repo.GetByIdAsync("v1game");
        Assert.NotNull(migrated);
        Assert.Equal("Hades", migrated!.Title);
        Assert.True(migrated.IsFavorite);
        Assert.Equal(14400, migrated.TotalPlaytimeSeconds);
        Assert.Equal("Steam", migrated.EffectiveSource);

        // Verify new v1.1 columns work cleanly
        migrated.NeedsAttention = true;
        migrated.AttentionReason = "Test";
        migrated.UserCustomizedExecutable = true;
        await repo.UpsertGameAsync(migrated);

        var reloaded = await repo.GetByIdAsync("v1game");
        Assert.True(reloaded!.NeedsAttention);
        Assert.True(reloaded.UserCustomizedExecutable);
    }

    [Fact]
    public async Task RealMachineDiscovery_RunsAllParallelDetectorsSafelyAndWritesDiscoveryLog()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "RealMachineAppData"));
        var repo = new SqliteGameRepository(paths);
        await repo.InitializeAsync();

        var logger = new DiscoveryLogger(paths);
        var detector = new ExecutableDetector();

        var providers = new IDiscoveryProvider[]
        {
            new SteamDiscoveryProvider(detector, overrideSteamRoots: null, logger: logger),
            new EpicDiscoveryProvider(detector, overrideManifestDirectories: null, overrideInstalledJsonFiles: null, logger: logger),
            new GogDiscoveryProvider(detector, logger),
            new EaDiscoveryProvider(detector, logger),
            new UbisoftDiscoveryProvider(detector, logger),
            new XboxDiscoveryProvider(detector, overrideXboxRoots: null, logger: logger),
            new BattleNetAndRockstarDiscoveryProvider(detector, logger),
            new UninstallRegistryDiscoveryProvider(detector, logger),
            new GenericFolderDiscoveryProvider(detector, logger)
        };

        var orchestrator = new GameDiscoveryOrchestrator(providers, repo, logger);
        var settings = new AppSettings();
        var result = await orchestrator.ScanAsync(settings);

        Assert.False(result.WasCancelled);
        Assert.True(File.Exists(logger.LogFilePath));
        Assert.NotNull(result.Report);
        Assert.Equal(9, result.Report!.Detectors.Count);
        Assert.All(result.Report.Detectors, d => Assert.True(d.Succeeded, $"{d.DetectorName} failed: {d.ErrorMessage}"));

        // Save detailed discovery table when env var is provided for audit inspection
        var reportOut = Environment.GetEnvironmentVariable("GAMESHELF_REAL_DISCOVERY_REPORT");
        if (!string.IsNullOrWhiteSpace(reportOut))
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== REAL MACHINE DISCOVERY ({result.Elapsed.TotalSeconds:0.00}s) ===");
            foreach (var d in result.Report.Detectors)
            {
                sb.AppendLine($"Detector: {d.DetectorName,-28} | Found: {d.FoundCount,3} | Time: {d.ElapsedMs,6:0} ms | OK: {d.Succeeded}");
            }
            sb.AppendLine();
            sb.AppendLine("=== DETECTED GAMES ===");
            foreach (var g in await repo.GetAllGamesAsync())
            {
                sb.AppendLine($"{g.Title} || {g.EffectiveSource} || {g.InstallDirectory} || {g.ExecutablePath} || NeedsAttention={g.NeedsAttention}");
            }
            sb.AppendLine();
            sb.AppendLine("=== SKIPPED / MERGED ===");
            foreach (var s in result.Report.Skipped)
            {
                sb.AppendLine($"[{s.Detector}] {s.Target} -> {s.Reason}");
            }
            await File.WriteAllTextAsync(reportOut, sb.ToString());
        }
    }

    private static void CreateWindowsShortcut(string lnkPath, string targetPath, string workingDir, string arguments)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
        object? shell = null;
        object? sc = null;
        try
        {
            shell = Activator.CreateInstance(shellType)!;
            sc = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [lnkPath])!;
            var t = sc.GetType();
            t.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, [targetPath]);
            t.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, [workingDir]);
            t.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, [arguments]);
            t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
        }
        finally
        {
            if (sc is not null && Marshal.IsComObject(sc)) Marshal.ReleaseComObject(sc);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    private sealed class PickingDialogService(string pickedPath) : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false) => true;
        public void ShowAlertDialog(string title, string message) { }
        public string? PickImageFile(string title = "Select Cover Image") => null;
        public string? PickExecutableFile(string? initialDirectory = null) => pickedPath;
        public string? PickGameExecutableOrShortcut(string? initialDirectory = null) => pickedPath;
        public string? PickFolder(string title = "Select Folder") => null;
        public string? PickSaveLogPath(string defaultFileName = "discovery.log") => null;
        public string? PickSaveCsvPath(string defaultFileName = "GameShelf_playtime.csv") => null;
        public string? PickSaveMarkdownPath(string defaultFileName = "GameShelf_journal.md") => null;
        public GameCollection? ShowCollectionEditorDialog(GameCollection? existing, Func<string, bool> isDuplicateName, bool canPinToHome) => null;
        public IReadOnlyList<string>? ShowCollectionGamePickerDialog(string collectionName, IReadOnlyList<Game> allGames, IReadOnlySet<string> alreadyInCollection) => null;
        public void OpenFolderInExplorer(string path) { }
        public void OpenFileWithDefaultApp(string filePath) { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
