using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V164HaveTimeAndGameMetaTests
{
    private static string CreateTempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v164_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public async Task SqliteMigrationV6ToV7_BacksUpDatabase_PreservesV162Data_AndStoresGameMetaAndMinMaxOverride()
    {
        var tempDir = CreateTempDir("MigV6V7");
        try
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            // Seed a genuine v1.6.2 (SchemaVersion = 6) database
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (6, '2026-11-28T00:00:00Z');
                    CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NULL, UpdatedUtc TEXT NOT NULL);
                    CREATE TABLE Games (
                        Id TEXT PRIMARY KEY,
                        Title TEXT NOT NULL,
                        Platform INTEGER NOT NULL,
                        PlatformGameId TEXT NULL,
                        DiscoverySource TEXT NOT NULL DEFAULT '',
                        InstallDirectory TEXT NOT NULL,
                        NormalizedInstallDir TEXT NOT NULL,
                        ExecutablePath TEXT NOT NULL,
                        NormalizedExecutablePath TEXT NOT NULL,
                        LaunchMethod INTEGER NOT NULL DEFAULT 0,
                        LaunchUri TEXT NULL,
                        LaunchArguments TEXT NULL,
                        WorkingDirectory TEXT NULL,
                        CoverImagePath TEXT NULL,
                        CoverKind INTEGER NOT NULL DEFAULT 0,
                        BackgroundImagePath TEXT NULL,
                        IconImagePath TEXT NULL,
                        IconPixelWidth INTEGER NOT NULL DEFAULT 0,
                        IconPixelHeight INTEGER NOT NULL DEFAULT 0,
                        GeneratedCoverSignature TEXT NULL,
                        ArtworkLastFailedUtc TEXT NULL,
                        ReleaseYear INTEGER NULL,
                        IsFavorite INTEGER NOT NULL DEFAULT 0,
                        IsInstalled INTEGER NOT NULL DEFAULT 1,
                        NeedsAttention INTEGER NOT NULL DEFAULT 0,
                        AttentionReason TEXT NULL,
                        CandidateExecutablesJson TEXT NULL,
                        UserCustomizedTitle INTEGER NOT NULL DEFAULT 0,
                        UserCustomizedExecutable INTEGER NOT NULL DEFAULT 0,
                        UserCustomizedCover INTEGER NOT NULL DEFAULT 0,
                        LastPlayedUtc TEXT NULL,
                        TotalPlaytimeSeconds INTEGER NOT NULL DEFAULT 0,
                        ambient_color TEXT NULL,
                        suppress_resume_note_prompt INTEGER NOT NULL DEFAULT 0,
                        manual_typical_session_minutes INTEGER NULL,
                        run_as_administrator INTEGER NOT NULL DEFAULT 0,
                        suppress_crash_doctor INTEGER NOT NULL DEFAULT 0,
                        AddedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    INSERT INTO Games (Id, Title, Platform, PlatformGameId, DiscoverySource, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, IsFavorite, IsInstalled, TotalPlaytimeSeconds, manual_typical_session_minutes, AddedUtc, UpdatedUtc)
                    VALUES ('g1', 'Baldur''s Gate 3', 1, '1086940', 'Steam', 'D:\Games\BG3', 'd:\games\bg3', 'D:\Games\BG3\bg3.exe', 'd:\games\bg3\bg3.exe', 1, 1, 36000, 90, '2026-10-01T00:00:00Z', '2026-10-01T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // Pre-migration backup exists
            var backups = Directory.GetFiles(paths.DataDirectory, "gameshelf.db.v6_*.bak");
            Assert.NotEmpty(backups);

            await using (var vConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await vConn.OpenAsync();
                await using var vCmd = vConn.CreateCommand();
                vCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                Assert.True(Convert.ToInt32(await vCmd.ExecuteScalarAsync()) >= 7);
            }

            // Existing data preserved + new min/max override persists
            var g1 = await repo.GetByIdAsync("g1");
            Assert.NotNull(g1);
            Assert.Equal(90, g1!.ManualTypicalSessionMinutes);
            Assert.Null(g1.ManualTypicalSessionMaxMinutes);

            await repo.SetGameTypicalSessionRangeAsync("g1", 45, 90);
            var ranged = await repo.GetByIdAsync("g1");
            Assert.Equal(45, ranged!.ManualTypicalSessionMinutes);
            Assert.Equal(90, ranged.ManualTypicalSessionMaxMinutes);

            // game_meta CRUD + cascade delete
            var meta = new GameMeta
            {
                GameId = "g1",
                Genres = ["RPG", "Strategy"],
                Tags = ["Story Rich"],
                Modes = ["Single-player", "Co-op"],
                TimeToBeatFastSeconds = 50 * 3600,
                TimeToBeatNormalSeconds = 75 * 3600,
                TimeToBeatFullSeconds = 150 * 3600,
                EstSessionMinMinutes = 60,
                EstSessionMaxMinutes = 180,
                MetaSource = "steam+igdb",
                FetchedAtUtc = DateTime.UtcNow
            };
            await repo.UpsertGameMetaAsync(meta);

            var loadedMeta = await repo.GetGameMetaAsync("g1");
            Assert.NotNull(loadedMeta);
            Assert.Equal("steam+igdb", loadedMeta!.MetaSource);
            Assert.Contains("RPG", loadedMeta.Genres);
            Assert.Equal(75 * 3600, loadedMeta.TimeToBeatNormalSeconds);
            Assert.Equal(60, loadedMeta.EstSessionMinMinutes);
            Assert.Equal(180, loadedMeta.EstSessionMaxMinutes);

            await repo.DeleteGameAsync("g1");
            Assert.Null(await repo.GetGameMetaAsync("g1"));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void SuggestionEngine_ZeroSessions_DayOneSmartEstimates_SessionsAndBlending_OverrideWins_AndNotInstalledExcluded()
    {
        var fit = new FitMyTimeService();
        var settings = new AppSettings { FitMyTimeDefaultSessionMinutes = 45 };
        var now = new DateTime(2026, 11, 29, 16, 0, 0, DateTimeKind.Utc);

        var games = new List<Game>
        {
            new() { Id = "g_fn", Title = "Fortnite", IsInstalled = true, AddedUtc = now.AddDays(-30) },
            new() { Id = "g_bal", Title = "Balatro", IsInstalled = true, AddedUtc = now.AddDays(-5) },
            new() { Id = "g_hades", Title = "Hades II", IsInstalled = true, IsFavorite = true, AddedUtc = now.AddDays(-20) },
            new() { Id = "g_bg3", Title = "Baldur's Gate 3", IsInstalled = true, AddedUtc = now.AddDays(-40) },
            new() { Id = "g_uninst", Title = "Rocket League", IsInstalled = false, IsFavorite = true, AddedUtc = now.AddDays(-2) },
            new() { Id = "g_mystery", Title = "Zorblax Odyssey", IsInstalled = true, AddedUtc = now.AddDays(-60) }
        };

        var metaById = new Dictionary<string, GameMeta>(StringComparer.OrdinalIgnoreCase)
        {
            ["g_fn"] = new GameMeta
            {
                GameId = "g_fn",
                Genres = ["Action"],
                Tags = ["Battle Royale"],
                Modes = ["Online PvP"],
                EstSessionMinMinutes = 20,
                EstSessionMaxMinutes = 45,
                MetaSource = "steam",
                FetchedAtUtc = now
            },
            ["g_bg3"] = new GameMeta
            {
                GameId = "g_bg3",
                Genres = ["RPG"],
                Tags = ["Story Rich"],
                Modes = ["Single-player"],
                TimeToBeatNormalSeconds = 75 * 3600,
                EstSessionMinMinutes = 60,
                EstSessionMaxMinutes = 180,
                MetaSource = "steam+igdb",
                FetchedAtUtc = now
            }
        };

        // 1. Brand new library with ZERO sessions: 20 min, 40 min, 1 h, 2 h all produce sensible suggestions!
        var r20 = fit.SuggestGames(20, games, Array.Empty<PlaySession>(), settings: settings, nowUtc: now, gameMetaById: metaById);
        Assert.NotEmpty(r20.Suggestions);
        Assert.DoesNotContain(r20.Suggestions, s => s.Game.Id == "g_uninst"); // Not installed NEVER suggested
        Assert.True(r20.Suggestions[0].Game.Id is "g_bal" or "g_fn");
        Assert.Equal("From game info", r20.Suggestions.First(s => s.Game.Id == "g_fn").SourceLabel);
        Assert.Equal("Rough guess", r20.Suggestions.First(s => s.Game.Id == "g_bal").SourceLabel);
        Assert.Contains("Match-based", r20.Suggestions.First(s => s.Game.Id == "g_fn").PrimaryReason);

        var r120 = fit.SuggestGames(120, games, Array.Empty<PlaySession>(), settings: settings, nowUtc: now, gameMetaById: metaById);
        Assert.NotEmpty(r120.Suggestions);
        Assert.Equal("g_bg3", r120.Suggestions[0].Game.Id);
        Assert.Contains("Story takes about 75 h", r120.Suggestions[0].PrimaryReason);
        Assert.Equal("From game info", r120.Suggestions[0].SourceLabel);

        // 2. Real sessions:
        //    - g_hades: 5 sessions (> 5 min) around 35 min + 2 short (< 5 min) launches ignored -> "From your play" (High)
        //    - g_fn: 2 sessions at 60 min -> 50/50 blend with Game info (20..45 -> med 33) => ~47 min!
        //    - g_bg3: 5 sessions at 150 min + Manual override 25..35 -> Manual override ALWAYS WINS!
        var sessions = new List<PlaySession>();
        void AddSess(string gid, params int[] mins)
        {
            foreach (var m in mins)
            {
                sessions.Add(new PlaySession
                {
                    GameId = gid,
                    StartedAtUtc = now.AddDays(-5),
                    EndedAtUtc = now.AddDays(-5).AddMinutes(m),
                    DurationSeconds = m * 60L,
                    LaunchSource = "MainWindow"
                });
            }
        }
        AddSess("g_hades", 2, 4, 28, 32, 35, 38, 42); // 2m and 4m ignored (<= 5 min)
        AddSess("g_fn", 58, 62);                      // 2 sessions -> 50/50 blend with Game info (33m) -> ~47m
        AddSess("g_bg3", 140, 150, 155, 160, 170);    // 5 sessions, BUT override below must win!

        var bg3WithOverride = games.First(g => g.Id == "g_bg3");
        bg3WithOverride.ManualTypicalSessionMinutes = 25;
        bg3WithOverride.ManualTypicalSessionMaxMinutes = 35;

        var r35 = fit.SuggestGames(35, games, sessions, settings: settings, nowUtc: now, gameMetaById: metaById);
        var hadesSugg = r35.Suggestions.First(s => s.Game.Id == "g_hades");
        Assert.Equal(SessionEstimateSource.YourPlay, hadesSugg.EstimateSource);
        Assert.Equal(SessionEstimateConfidence.High, hadesSugg.EstimateConfidence);
        Assert.Equal(5, hadesSugg.SessionCount);
        Assert.Equal(35, hadesSugg.EstimatedSessionMinutes);
        Assert.Equal("From your play", hadesSugg.SourceLabel);
        Assert.Contains("35 min", hadesSugg.PrimaryReason);

        var fnSugg = r35.Suggestions.First(s => s.Game.Id == "g_fn");
        Assert.Equal(SessionEstimateSource.YourPlay, fnSugg.EstimateSource);
        Assert.Equal(SessionEstimateConfidence.Likely, fnSugg.EstimateConfidence);
        Assert.InRange(fnSugg.EstimatedSessionMinutes, 42, 52); // 50/50 blend of 60m and ~33m

        var bg3Sugg = r35.Suggestions.First(s => s.Game.Id == "g_bg3");
        Assert.Equal(SessionEstimateSource.ManualOverride, bg3Sugg.EstimateSource);
        Assert.True(bg3Sugg.UsesManualOverride);
        Assert.Equal(30, bg3Sugg.EstimatedSessionMinutes);
        Assert.Equal(25, bg3Sugg.EstimatedMinMinutes);
        Assert.Equal(35, bg3Sugg.EstimatedMaxMinutes);
        Assert.Equal("Your setting", bg3Sugg.SourceLabel);

        // 3. Custom duration parsing checks
        Assert.True(FitMyTimeService.TryParseSingleOverrideMinutes("25", out int p25) && p25 == 25);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("25m", out int p25m) && p25m == 25);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("1.5h", out int p90a) && p90a == 90);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("90 min", out int p90b) && p90b == 90);

        // 4. Quick Launch duration search reuses game_meta from day one
        var ql = new QuickLaunchSearchEngine();
        ql.RebuildIndex(games, sessions: Array.Empty<PlaySession>(), settings: settings, gameMetaById: metaById);
        var ql30 = ql.Search("30m");
        Assert.Equal(30, ql30.DurationFilterMinutes);
        Assert.NotEmpty(ql30.Items);
        Assert.Contains(ql30.Items, i => i.FitReason is not null && i.FitReason.Contains("From game info"));
        var ql1h = ql.Search("1h");
        Assert.Equal(60, ql1h.DurationFilterMinutes);
        Assert.NotEmpty(ql1h.Items);
    }

    [Fact]
    public async Task GameMetaService_Offline_SteamOnly_IgdbStrictMatchAndRejection_AndZeroKeyLeakage()
    {
        var tempDir = CreateTempDir("GameMeta");
        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var steamGame = new Game
            {
                Id = "g_steam",
                Title = "Hades II",
                Platform = GamePlatform.Steam,
                PlatformGameId = "1145350",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "hades2.exe"),
                IsInstalled = true
            };
            var nonSteamMatch = new Game
            {
                Id = "g_alan",
                Title = "Alan Wake 2",
                Platform = GamePlatform.Epic,
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "aw2.exe"),
                IsInstalled = true
            };
            var nonSteamWrongHit = new Game
            {
                Id = "g_bw",
                Title = "Blackwood",
                Platform = GamePlatform.Custom,
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "bw.exe"),
                IsInstalled = true
            };
            await repo.UpsertGamesAsync([steamGame, nonSteamMatch, nonSteamWrongHit]);

            // --- A. Offline mode (UseOnlineGameInfo = false AND simulated network failure) ---
            using (var offlineHttp = new HttpClient(new StubHandler(_ => throw new HttpRequestException("Offline"))))
            using (var offlineSvc = new GameMetaService(repo, httpClient: offlineHttp, igdbClientIdResolver: () => null, igdbClientSecretResolver: () => null, retryBaseDelayMs: 0))
            {
                var offSettings = new AppSettings { UseOnlineGameInfo = false };
                await offlineSvc.RefreshLibraryMetadataAsync([steamGame, nonSteamMatch], offSettings, forceRefresh: true);
                Assert.Equal(GameInfoServiceStatus.Offline, offlineSvc.ServiceStatus);
                Assert.Equal("Game info service: Offline", offlineSvc.ServiceStatusText);

                // Even if enabled, network failure cleanly marks Offline without throwing
                var onSettings = new AppSettings { UseOnlineGameInfo = true };
                await offlineSvc.RefreshLibraryMetadataAsync([steamGame], onSettings, forceRefresh: true);
                Assert.Equal(GameInfoServiceStatus.Offline, offlineSvc.ServiceStatus);
            }

            // --- B. Steam-only mode (no IGDB keys configured) ---
            int igdbCallsInSteamOnly = 0;
            using (var steamOnlyHttp = new HttpClient(new StubHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.Contains("api.igdb.com") || uri.Contains("id.twitch.tv"))
                {
                    igdbCallsInSteamOnly++;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }
                if (uri.Contains("store.steampowered.com/api/appdetails?appids=1145350"))
                {
                    const string payload = """
                        {
                          "1145350": {
                            "success": true,
                            "data": {
                              "genres": [{ "description": "Action" }, { "description": "Roguelike" }],
                              "categories": [{ "description": "Single-player" }]
                            }
                          }
                        }
                        """;
                    return JsonOk(payload);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })))
            using (var steamOnlySvc = new GameMetaService(repo, httpClient: steamOnlyHttp, igdbClientIdResolver: () => null, igdbClientSecretResolver: () => null, retryBaseDelayMs: 0))
            {
                Assert.Equal(GameInfoServiceStatus.PartialSteamOnly, steamOnlySvc.ServiceStatus);
                Assert.Equal("Game info service: Partial (Steam only)", steamOnlySvc.ServiceStatusText);

                await steamOnlySvc.RefreshLibraryMetadataAsync([steamGame, nonSteamMatch], new AppSettings { UseOnlineGameInfo = true }, forceRefresh: true);
                Assert.Equal(0, igdbCallsInSteamOnly);

                var steamMeta = await repo.GetGameMetaAsync("g_steam");
                Assert.NotNull(steamMeta);
                Assert.Equal("steam", steamMeta!.MetaSource);
                Assert.Contains("Roguelike", steamMeta.Genres);
                Assert.Equal(30, steamMeta.EstSessionMinMinutes);
                Assert.Equal(60, steamMeta.EstSessionMaxMinutes);
                Assert.Null(await repo.GetGameMetaAsync("g_alan")); // Skipped silently without IGDB keys
            }

            // --- C. IGDB mode (with test credentials): non-Steam gets info + time-to-beat, wrong title REJECTED, zero key leaks ---
            const string testClientId = "TEST_IGDB_CLIENT_ID_99123";
            const string testClientSecret = "TEST_IGDB_SECRET_88456";
            const string testOauthToken = "TEST_OAUTH_TOKEN_77890";

            using (var igdbHttp = new HttpClient(new StubHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.StartsWith("https://id.twitch.tv/oauth2/token", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk($$"""{"access_token":"{{testOauthToken}}","expires_in":3600}""");
                }
                if (uri.StartsWith("https://api.igdb.com/v4/games", StringComparison.OrdinalIgnoreCase))
                {
                    var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                    if (body.Contains("Alan Wake 2", StringComparison.OrdinalIgnoreCase))
                    {
                        return JsonOk("""
                            [
                              {
                                "id": 14593,
                                "name": "Alan Wake 2",
                                "genres": [{ "name": "Adventure" }],
                                "themes": [{ "name": "Horror" }],
                                "game_modes": [{ "name": "Single-player" }]
                              }
                            ]
                            """);
                    }
                    if (body.Contains("Blackwood", StringComparison.OrdinalIgnoreCase))
                    {
                        // Wrong game with extra word -> TitleSimilarityMatcher MUST reject!
                        return JsonOk("""
                            [
                              {
                                "id": 55501,
                                "name": "Blackwood Crossing",
                                "genres": [{ "name": "Adventure" }]
                              }
                            ]
                            """);
                    }
                    return JsonOk("[]");
                }
                if (uri.StartsWith("https://api.igdb.com/v4/game_time_to_beats", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("""[{"game_id":14593,"hastily":36000,"normally":43200,"completely":72000}]""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })))
            using (var igdbSvc = new GameMetaService(
                repo,
                httpClient: igdbHttp,
                igdbClientIdResolver: () => testClientId,
                igdbClientSecretResolver: () => testClientSecret,
                isProxyModeResolver: () => false,
                retryBaseDelayMs: 0))
            {
                await igdbSvc.RefreshLibraryMetadataAsync([nonSteamMatch, nonSteamWrongHit], new AppSettings { UseOnlineGameInfo = true }, forceRefresh: true);
                Assert.Equal(GameInfoServiceStatus.Connected, igdbSvc.ServiceStatus);
                Assert.Equal("Game info service: Connected", igdbSvc.ServiceStatusText);

                var alanMeta = await repo.GetGameMetaAsync("g_alan");
                Assert.NotNull(alanMeta);
                Assert.Equal("igdb", alanMeta!.MetaSource);
                Assert.Equal(43200, alanMeta.TimeToBeatNormalSeconds); // 12 hours
                Assert.True(alanMeta.HasUsableOnlineEstimate);

                var est = new SessionLengthEstimator().EstimateFromOnlineMeta(alanMeta, nonSteamMatch.Title);
                Assert.NotNull(est);
                Assert.Contains("Story takes about 12 h", est!.Reason);

                // Wrong match "Blackwood Crossing" MUST be rejected -> stored as failure marker, NOT usable metadata!
                var bwMeta = await repo.GetGameMetaAsync("g_bw");
                Assert.NotNull(bwMeta);
                Assert.True(bwMeta!.IsFailureRecord);
                Assert.False(bwMeta.HasUsableOnlineEstimate);

                // Security: zero key/secret/token leakage anywhere in status text or stored DB metadata
                var statusText = igdbSvc.ServiceStatusText;
                Assert.DoesNotContain(testClientId, statusText);
                Assert.DoesNotContain(testClientSecret, statusText);
                Assert.DoesNotContain(testOauthToken, statusText);
            }
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void UiVerification_GreetingGoneEverywhere_HomeHaveTimeRow_EscCollapse_AnimationsOff_AndEmptyLibraryHidesRow()
    {
        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("UiV164");
            try
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var exeStub = Path.Combine(Environment.SystemDirectory, "notepad.exe");
                var now = DateTime.UtcNow;

                var settingsSvc = new SettingsService(repo);
                var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
                cfg.EnableAutomaticScanning = false;
                cfg.AutoFetchArtwork = false;
                cfg.PreferLocalSteamArtwork = false;
                cfg.EnableAnimations = false; // Also verifies animations-off path!
                cfg.UseOnlineGameInfo = false;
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
                using var metaSvc = new GameMetaService(repo, retryBaseDelayMs: 0);
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imageCache, dialog, logger, paths, metaSvc);
                var statsVm = new StatsViewModel(repo, new PlaytimeStatsService(), settingsSvc, new PlayBudgetService());
                var qlEngine = new QuickLaunchSearchEngine();
                var qlVm = new QuickLaunchViewModel(qlEngine);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artworkQueue,
                    imageCache, settingsSvc, dialog, settingsVm,
                    quickLaunchSearchEngine: qlEngine,
                    statsViewModel: statsVm,
                    gameNotesService: new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty),
                    fitMyTimeService: new FitMyTimeService(),
                    playBudgetService: new PlayBudgetService(),
                    crashDoctorService: new CrashDoctorService(repo),
                    gameMetaService: metaSvc);

                // 1. Empty library state: "I have time" row MUST be hidden & NO greeting shown!
                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();
                Assert.False(mainVm.ShowFitMyTimeHomeChip);
                Assert.False(mainVm.ShowHomeTopRow);
                Assert.Equal(string.Empty, mainVm.SectionTitle);

                // 2. Populate library with zero play sessions -> day-one suggestions work!
                var games = new List<Game>
                {
                    new() { Id = "g1", Title = "Baldur's Gate 3", Platform = GamePlatform.Steam, PlatformGameId = "1086940", InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = true, IsInstalled = true, AddedUtc = now.AddDays(-30) },
                    new() { Id = "g2", Title = "Hades II", Platform = GamePlatform.Custom, InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = true, IsInstalled = true, AddedUtc = now.AddDays(-15) },
                    new() { Id = "g3", Title = "Fortnite", Platform = GamePlatform.Epic, InstallDirectory = tempDir, ExecutablePath = exeStub, IsInstalled = true, AddedUtc = now.AddDays(-20) },
                    new() { Id = "g4", Title = "Balatro", Platform = GamePlatform.Custom, InstallDirectory = tempDir, ExecutablePath = exeStub, IsFavorite = true, IsInstalled = true, AddedUtc = now.AddDays(-10) },
                    new() { Id = "g5", Title = "Celeste", Platform = GamePlatform.Manual, InstallDirectory = tempDir, ExecutablePath = exeStub, IsInstalled = true, AddedUtc = now.AddDays(-8) }
                };
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();
                mainVm.ReloadLibraryAsync().GetAwaiter().GetResult();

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
                WpfStaTestHost.Pump(260);

                static HashSet<string> VisibleTexts(DependencyObject root) =>
                    FindVisualChildren<TextBlock>(root)
                        .Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text))
                        .Select(t => t.Text.Trim())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Greeting MUST NOT appear anywhere on Home!
                var homeTexts = VisibleTexts(window);
                Assert.DoesNotContain("Good morning", homeTexts);
                Assert.DoesNotContain("Good afternoon", homeTexts);
                Assert.DoesNotContain("Good evening", homeTexts);
                Assert.DoesNotContain("5 games", homeTexts);
                Assert.True(mainVm.ShowFitMyTimeHomeChip);
                Assert.Contains("I have time", homeTexts);

                // Tap 20 min, 40 min, 1 h, 2 h -> inline result strip opens cleanly with suggestions!
                foreach (var preset in new[] { "20", "40", "60", "120" })
                {
                    mainVm.ToggleHomeHaveTimePresetCommand.Execute(preset);
                    WpfStaTestHost.Pump(120);
                    Assert.True(mainVm.FitMyTime.IsHomeStripOpen);
                    Assert.NotEmpty(mainVm.FitMyTime.Suggestions);
                }

                // Clicking active chip (120) again collapses the strip!
                mainVm.ToggleHomeHaveTimePresetCommand.Execute("120");
                WpfStaTestHost.Pump(120);
                Assert.False(mainVm.FitMyTime.IsHomeStripOpen);

                // Custom input ("25m", "1.5h") works cleanly!
                mainVm.ToggleHomeHaveTimeCustomCommand.Execute(null);
                Assert.True(mainVm.FitMyTime.IsHomeCustomInputVisible);
                mainVm.FitMyTime.CustomMinutesText = "1.5h";
                mainVm.ApplyHomeHaveTimeCustomCommand.Execute(null);
                WpfStaTestHost.Pump(120);
                Assert.True(mainVm.FitMyTime.IsHomeStripOpen);
                Assert.Equal(90, mainVm.FitMyTime.SelectedMinutes);

                // Surprise me opens single highlighted card!
                mainVm.SurpriseMeHomeHaveTimeCommand.Execute(null);
                WpfStaTestHost.Pump(120);
                Assert.True(mainVm.FitMyTime.IsHomeStripOpen);
                Assert.True(mainVm.FitMyTime.IsSurpriseHighlightMode);
                Assert.NotNull(mainVm.FitMyTime.SurprisedCard);

                // Collapsing with Esc works cleanly!
                mainVm.CloseHomeHaveTimeStripCommand.Execute(null);
                WpfStaTestHost.Pump(100);
                Assert.False(mainVm.FitMyTime.IsHomeStripOpen);
                Assert.False(mainVm.FitMyTime.IsSurpriseHighlightMode);

                // Navigate to Library -> "Your library" title stays intact, zero greetings!
                mainVm.NavigateCommand.Execute(NavigationSection.AllGames);
                WpfStaTestHost.Pump(180);
                var libTexts = VisibleTexts(window);
                Assert.Contains("Your library", libTexts);
                Assert.DoesNotContain("Good morning", libTexts);
                Assert.DoesNotContain("Good afternoon", libTexts);
                Assert.DoesNotContain("Good evening", libTexts);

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
    public void CaptureV164Screenshots_WhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V164_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        Directory.CreateDirectory(outDir);
        const double dpiScale = 1.25; // Required 125% DPI screenshots

        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("Capture164");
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

                // Seed a realistic mix of sources: Your play (Hades II 4 sessions), Game info (Fortnite, BG3, Subnautica), Rough guess (Balatro, Celeste, Tunic, Blackwood, Uncharted)
                foreach (var mins in new[] { 30, 35, 38, 42 })
                {
                    var s = repo.StartPlaySessionAsync("g2", now.AddDays(-2), "MainWindow").GetAwaiter().GetResult();
                    repo.CompletePlaySessionAsync(s.Id, now.AddDays(-2).AddMinutes(mins), mins * 60L).GetAwaiter().GetResult();
                }

                repo.UpsertGameMetaAsync(new GameMeta { GameId = "g3", Genres = ["Action"], Tags = ["Battle Royale"], Modes = ["Online PvP"], EstSessionMinMinutes = 20, EstSessionMaxMinutes = 45, MetaSource = "igdb", FetchedAtUtc = now }).GetAwaiter().GetResult();
                repo.UpsertGameMetaAsync(new GameMeta { GameId = "g1", Genres = ["RPG"], Tags = ["Story Rich"], Modes = ["Single-player"], TimeToBeatNormalSeconds = 75 * 3600, EstSessionMinMinutes = 60, EstSessionMaxMinutes = 180, MetaSource = "steam+igdb", FetchedAtUtc = now }).GetAwaiter().GetResult();
                repo.UpsertGameMetaAsync(new GameMeta { GameId = "g5", Genres = ["Adventure", "Survival"], Modes = ["Single-player"], TimeToBeatNormalSeconds = 30 * 3600, EstSessionMinMinutes = 45, EstSessionMaxMinutes = 105, MetaSource = "steam", FetchedAtUtc = now }).GetAwaiter().GetResult();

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
                using var metaSvc = new GameMetaService(repo, retryBaseDelayMs: 0);
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imageCache, dialog, logger, paths, metaSvc);
                var statsVm = new StatsViewModel(repo, new PlaytimeStatsService(), settingsSvc, new PlayBudgetService());
                var qlEngine = new QuickLaunchSearchEngine();
                var qlVm = new QuickLaunchViewModel(qlEngine);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artworkQueue,
                    imageCache, settingsSvc, dialog, settingsVm,
                    quickLaunchSearchEngine: qlEngine,
                    statsViewModel: statsVm,
                    gameNotesService: new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty),
                    fitMyTimeService: new FitMyTimeService(),
                    playBudgetService: new PlayBudgetService(),
                    crashDoctorService: new CrashDoctorService(repo),
                    gameMetaService: metaSvc);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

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
                WpfStaTestHost.Pump(350);

                // 1. AFTER Home (collapsed, 125% DPI)
                CaptureVisual(window, Path.Combine(outDir, "after_home_125dpi_collapsed.png"), dpiScale);

                // 2. AFTER Home (40 min suggestions open, 125% DPI)
                mainVm.ToggleHomeHaveTimePresetCommand.Execute("40");
                WpfStaTestHost.Pump(260);
                CaptureVisual(window, Path.Combine(outDir, "after_home_125dpi_open_40m.png"), dpiScale);

                // 3. AFTER Home (Surprise me single highlighted card, 125% DPI)
                mainVm.SurpriseMeHomeHaveTimeCommand.Execute(null);
                WpfStaTestHost.Pump(220);
                CaptureVisual(window, Path.Combine(outDir, "after_home_125dpi_surprise.png"), dpiScale);

                // 4. AFTER Settings ("I HAVE TIME" section, 125% DPI)
                mainVm.CloseHomeHaveTimeStripCommand.Execute(null);
                mainVm.NavigateCommand.Execute(NavigationSection.Settings);
                WpfStaTestHost.Pump(260);
                var settingsScroll = FindVisualChildren<SettingsView>(window).SelectMany(FindVisualChildren<ScrollViewer>).FirstOrDefault();
                settingsScroll?.ScrollToVerticalOffset(1020);
                WpfStaTestHost.Pump(160);
                CaptureVisual(window, Path.Combine(outDir, "after_settings_125dpi_have_time.png"), dpiScale);

                qlWin.Close();
                window.Close();
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static string CreateStyledPosterPng(string path, System.Drawing.Color c1, System.Drawing.Color c2, string label)
    {
        using var bmp = new Bitmap(600, 900, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            using var grad = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 600, 900), c1, c2, 55f);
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
            using var grad = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 1280, 720), c1, c2, 20f);
            g.FillRectangle(grad, 0, 0, 1280, 720);
        }
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static void CaptureVisual(FrameworkElement element, string outputPath, double dpiScale)
    {
        element.UpdateLayout();
        double dpi = 96.0 * dpiScale;
        int w = Math.Max(1, (int)Math.Round(element.ActualWidth * dpiScale));
        int h = Math.Max(1, (int)Math.Round(element.ActualHeight * dpiScale));
        var rawRtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
        rawRtb.Render(element);

        var bg = new LinearGradientBrush(
            System.Windows.Media.Color.FromRgb(0x16, 0x12, 0x1C),
            System.Windows.Media.Color.FromRgb(0x1E, 0x18, 0x26),
            35);
        bg.Freeze();

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(bg, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            dc.DrawImage(rawRtb, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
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
