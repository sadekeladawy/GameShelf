using System.IO;
using System.IO.Compression;
using System.Text.Json;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;
namespace GameShelf.Tests;

public sealed class V25ReliabilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("GameShelf25-").FullName;
    private readonly Game _game;
    private readonly AppPaths _paths;
    private readonly SqliteGameRepository _repo;
    private readonly SaveVaultService _vault;
    private readonly AppSettings _settings = new() { SaveVaultMaxAutoSnapshotsPerGame = 1 };
    private string A => Path.Combine(_game.SaveFolderPath!, "a.sav");
    private string B => Path.Combine(_game.SaveFolderPath!, "b.sav");
    public V25ReliabilityTests()
    {
        _paths = new AppPaths(Path.Combine(_root, "data"));
        _repo = new SqliteGameRepository(_paths);
        _game = new Game { Id = "demo", Title = "Review", InstallDirectory = _root, SaveFolderPath = Directory.CreateDirectory(Path.Combine(_root, "live")).FullName };
        _vault = new SaveVaultService(_paths, _repo);
        File.WriteAllText(A, "alpha"); File.WriteAllText(B, "beta");
    }
    private async Task<SaveSnapshot> Seed()
    {
        await _repo.UpsertGameAsync(_game);
        var result = await _vault.CreateSnapshotAsync(_game, _settings);
        Assert.True(result.Created, result.Message);
        return result.Snapshot!;
    }
    [Fact]
    public async Task LockedFileNeverPublishesOrPrunes()
    {
        var good = await Seed();
        File.WriteAllText(A, "modified");
        using var exclusive = File.Open(B, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var snapshot = await _vault.CreateSnapshotAsync(_game, _settings);
        Assert.False(snapshot.Created);
        Assert.True(File.Exists(good.ZipPath));
        Assert.Single(await _repo.GetSaveSnapshotsForGameAsync(_game.Id));
    }
    [Fact]
    public async Task FailedSafetyCopyLeavesAllLiveBytesAlone()
    {
        var good = await Seed();
        File.WriteAllText(A, "liveA"); File.WriteAllText(B, "liveB");
        using (var exclusive = File.Open(B, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False((await _vault.RestoreSnapshotAsync(_game, good, _settings)).Success);
        Assert.Equal("liveA", File.ReadAllText(A));
        Assert.Equal("liveB", File.ReadAllText(B));
    }
    [Fact]
    public async Task LateReplacementFailureRollsBack()
    {
        var good = await Seed();
        File.WriteAllText(A, "liveA"); File.WriteAllText(B, "liveB");
        using (var read = File.Open(B, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var res = await _vault.RestoreSnapshotAsync(_game, good, _settings);
            Assert.False(res.Success);
            Assert.True(File.Exists(res.SafetyBackupZipPath));
        }
        Assert.Equal("liveA", File.ReadAllText(A));
        Assert.Equal("liveB", File.ReadAllText(B));
    }
    [Fact]
    public async Task DetectsCorruptionWrongGameAndCancellation()
    {
        var good = await Seed();
        File.WriteAllText(A, "liveA");
        good.GameId = "other";
        Assert.False((await _vault.RestoreSnapshotAsync(_game, good, _settings)).Success);
        good.GameId = _game.Id;
        File.WriteAllText(good.ZipPath, "corrupt");
        Assert.False((await _vault.RestoreSnapshotAsync(_game, good, _settings)).Success);
        Assert.Equal("liveA", File.ReadAllText(A));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _vault.CreateSnapshotAsync(_game, _settings, cancellationToken: new CancellationToken(true)));
    }
    [Fact]
    public async Task ZeroLengthSourceAndChangedLargeFile()
    {
        File.WriteAllBytes(A, new byte[5 * 1024 * 1024]); File.WriteAllText(B, "");
        var snap = await Seed();
        var time = File.GetLastWriteTimeUtc(A);
        using (var f = File.OpenWrite(A)) { f.Position = 123456; f.WriteByte(43); }
        File.SetLastWriteTimeUtc(A, time);
        var next = await _vault.CreateSnapshotAsync(_game, _settings);
        Assert.True(next.Created);
        Assert.NotEqual(snap.ContentHash, next.Snapshot!.ContentHash);
        File.WriteAllText(B, "now nonempty");
        Assert.True((await _vault.RestoreSnapshotAsync(_game, next.Snapshot, _settings)).Success);
        Assert.Empty(File.ReadAllBytes(B));
    }
    [Fact]
    public void RestartRollsBackPendingReplacement()
    {
        _paths.EnsureDirectoriesExist();
        var ws = Path.Combine(_root, ".gameshelf-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(ws, "old")); Directory.CreateDirectory(Path.Combine(ws, "stage"));
        File.Move(A, Path.Combine(ws, "old", "a.sav")); File.WriteAllText(A, "partial");
        var journal = Path.Combine(_paths.DataDirectory, "pending-restore.json");
        File.WriteAllText(journal, JsonSerializer.Serialize(new { Root = _game.SaveFolderPath, Workspace = ws, Original = new[] { "a.sav" }, Entries = new[] { "a.sav" } }));
        SaveVaultService.RecoverPendingRestore(_paths, [_game]);
        Assert.Equal("alpha", File.ReadAllText(A));
        Assert.False(File.Exists(journal));
    }
    [Fact]
    public async Task TransferRemapsPathsAndRestoresAssetsIntoSeparateProfile()
    {
        _game.CoverImagePath = Path.Combine(_root, "cover.png"); File.WriteAllText(_game.CoverImagePath, "art");
        _game.LaunchRitualJson = "private-ritual";
        await Seed();
        await _repo.UpsertGameNoteAsync(new GameNote { GameId = _game.Id, NoteText = "next step", ScreenshotPath = _game.CoverImagePath });
        await _repo.UpsertGameWikiNotesAsync(_game.Id, "wiki");
        await _repo.UpsertCollectionAsync(new GameCollection { Id = "weekend", Name = "Weekend" });
        await _repo.SetSettingAsync("AppSettingsJson", "private-credentials");
        await _repo.SetSettingAsync("LibraryPreferences", "{}");
        await _repo.RecordPlaySessionAsync(_game.Id, DateTime.UtcNow, 360);
        string archive = Path.Combine(_root, "test.gshelf");
        var info = LibraryTransfer.Export(_paths, archive, true);
        Assert.Equal(1, info.Snapshots);
        Assert.Equal(1, LibraryTransfer.Preview(archive).Games);
        string profile = Path.Combine(_root, "imported");
        await LibraryTransfer.ImportAsync(archive, profile, new Dictionary<string, string> { { _root, @"Z:\Games" } });
        var copy = new SqliteGameRepository(new AppPaths(profile));
        Assert.Null(await copy.GetSettingAsync("AppSettingsJson"));
        var game = Assert.Single(await copy.GetAllGamesAsync());
        Assert.Null(game.LaunchRitualJson);
        Assert.Equal(@"Z:\Games", game.InstallDirectory);
        Assert.Equal("art", File.ReadAllText(game.CoverImagePath!));
        Assert.Single(await copy.GetAllCollectionsAsync());
        Assert.Equal("next step", (await copy.GetLatestNotesByGameAsync())[game.Id].NoteText);
        Assert.True(SaveVaultService.Verify(Assert.Single(await copy.GetSaveSnapshotsForGameAsync(game.Id))));
        Assert.Equal("wiki", (await copy.GetGameWikiEntryAsync(game.Id))!.MarkdownNotes);
        await Assert.ThrowsAsync<IOException>(() => LibraryTransfer.ImportAsync(archive, profile, new Dictionary<string, string>()));
        Assert.Equal(_root, (await _repo.GetByIdAsync(_game.Id))!.InstallDirectory);
    }
    [Fact]
    public async Task SettingsMigrateKeyAndSupportClear()
    {
        await _repo.SetSettingAsync("AppSettingsJson", "{\"SteamWebApiKey\":\"fake-test-123\"}");
        var svc = new SettingsService(_repo);
        Assert.Equal("fake-test-123", (await svc.LoadAsync()).SteamWebApiKey);
        Assert.DoesNotContain("fake-test-123", await _repo.GetSettingAsync("AppSettingsJson") ?? "");
        Assert.Equal("fake-test-123", (await svc.LoadAsync()).SteamWebApiKey);
        svc.Current.SteamWebApiKey = null;
        await svc.SaveAsync(svc.Current);
        Assert.Null((await svc.LoadAsync()).SteamWebApiKey);
    }
    [Fact]
    public void FixedNativeEngine()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Assert.True(Version.Parse(db.ServerVersion) >= new Version(3, 50, 2), db.ServerVersion);
    }
    [Fact]
    public async Task SameTitleDifferentStoresRemainDistinctOnRescan()
    {
        var provider = new SampleProvider(_root);
        var scan = new GameDiscoveryOrchestrator([provider], _repo);
        Assert.Equal(2, (await scan.ScanAsync(_settings)).AddedGames.Count);
        Assert.Empty((await scan.ScanAsync(_settings)).AddedGames);
        Assert.Equal(2, (await _repo.GetAllGamesAsync()).Select(g => g.LaunchUri).Distinct().Count());
    }
    private sealed class SampleProvider(string root) : IDiscoveryProvider
    {
        public string Name => "Test";
        public string SourceName => "Test";
        public int Priority => 10;
        public Task<IReadOnlyList<DiscoveredGame>> DiscoverAsync(AppSettings settings, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            DiscoveredGame Store(GamePlatform p, string id, int rank)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
                var exe = Path.Combine(dir, "test.exe"); File.WriteAllText(exe, "demo");
                return new() { Title = "Shared", Platform = p, PlatformGameId = id, InstallDirectory = dir, PrimaryExecutablePath = exe, SourcePriority = rank, SourceName = p.ToString(), LaunchUri = p + "://test" };
            }
            return Task.FromResult<IReadOnlyList<DiscoveredGame>>([Store(GamePlatform.Steam, "123", 10), Store(GamePlatform.Epic, "456", 20), Store(GamePlatform.Steam, "123", 10)]);
        }
    }
    [Fact]
    public async Task HandoffWithoutProcessNeverStartsPresence()
    {
        await Seed();
        _game.Platform = GamePlatform.Steam;
        _game.LaunchUri = "steam://rungameid/123";
        using var launcher = new GameLauncherService(_repo, uriDiscoveryTimeoutSeconds: 1, uriDiscoveryIntervalSeconds: 0, uriProcessStarter: _ => null);
        bool started = false;
        var ended = new TaskCompletionSource<GameSessionEndedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.GameStarted += (_, _) => started = true;
        launcher.GameEnded += (_, args) => ended.TrySetResult(args);
        Assert.True((await launcher.LaunchAsync(_game, _settings)).Success);
        Assert.True(launcher.IsLaunchPending(_game.Id));
        Assert.False(launcher.IsGameRunning(_game.Id));
        Assert.True((await launcher.LaunchAsync(_game, _settings)).AlreadyRunning);
        Assert.True((await ended.Task.WaitAsync(TimeSpan.FromSeconds(5))).LaunchTimedOut);
        Assert.False(started);
        Assert.Empty(await _repo.GetPlaySessionsAsync());
    }
    [Fact]
    public async Task DelayedStoreProcessStartsExactlyOneSession()
    {
        await Seed();
        _game.Platform = GamePlatform.Steam;
        _game.LaunchUri = "steam://rungameid/123";
        int checks = 0, events = 0;
        using var launcher = new GameLauncherService(_repo, uriDiscoveryTimeoutSeconds: 5,
            uriDiscoveryIntervalSeconds: 0, uriProcessStarter: _ => null,
            processFinder: (_, _) => Interlocked.Increment(ref checks) < 3 ? null : System.Diagnostics.Process.GetCurrentProcess());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.GameStarted += (_, _) => { Interlocked.Increment(ref events); started.TrySetResult(); };
        Assert.True((await launcher.LaunchAsync(_game, _settings)).Success);
        Assert.True(launcher.IsLaunchPending(_game.Id));
        Assert.False(launcher.IsGameRunning(_game.Id));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(launcher.IsLaunchPending(_game.Id));
        Assert.True(launcher.IsGameRunning(_game.Id));
        Assert.Equal(1, events);
        Assert.True((await launcher.LaunchAsync(_game, _settings)).AlreadyRunning);
    }
    [Fact]
    public void TimeLimitTakesPriority()
    {
        var a = new Game { Title = "Long", IsFavorite = true, ManualTypicalSessionMinutes = 55, CompletionStatus = CompletionStatus.PlayingNow, IsInstalled = true };
        var b = new Game { Title = "Short", ManualTypicalSessionMinutes = 35, IsInstalled = true };
        var fit = new FitMyTimeService();
        Assert.Equal("Short", fit.SuggestGames(40, [a, b], []).Suggestions[0].Game.Title);
        _settings.StrictTimeLimit = true;
        Assert.Single(fit.SuggestGames(40, [a, b], [], settings: _settings).Suggestions);
        Assert.Empty(fit.SuggestGames(15, [a, b], [], settings: _settings).Suggestions);
    }
    [Fact]
    public void ReadsSteamDownloadProgress()
    {
        _game.Platform = GamePlatform.Steam; _game.PlatformGameId = "42";
        _game.InstallDirectory = Directory.CreateDirectory(Path.Combine(_root, "common", "Game")).FullName;
        File.WriteAllText(Path.Combine(_root, "appmanifest_42.acf"), "\"AppState\" { \"BytesDownloaded\" \"16\" \"BytesToDownload\" \"32\" }");
        Assert.Contains("50", LibraryHealth.SteamUpdate(_game));
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
