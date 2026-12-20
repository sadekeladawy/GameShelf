using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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
public sealed class V161BuiltInArtworkAccessTests
{
    private static string CreateTempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v161_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static byte[] CreatePngBytes(int width, int height, System.Drawing.Color color)
    {
        using var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(color);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameShelf.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public async Task DirectProvider_UsesBuiltInKey_EnvVarOverrideTakesPriority_AndBearerSentOnlyToSgdbV2()
    {
        var tempDir = CreateTempDir("DirectAndEnv");
        string? priorEnv = Environment.GetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar);
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var seenHeaders = new List<(Uri Uri, AuthenticationHeaderValue? Auth)>();
            byte[] gridPng = CreatePngBytes(600, 900, System.Drawing.Color.Coral);
            byte[] heroPng = CreatePngBytes(1920, 620, System.Drawing.Color.Indigo);

            var handler = new StubHttpHandler(req =>
            {
                seenHeaders.Add((req.RequestUri!, req.Headers.Authorization));
                var url = req.RequestUri!.ToString();
                if (url.Contains("/search/autocomplete/"))
                {
                    return JsonOk("""{"success":true,"data":[{"id":555,"name":"Hollow Knight","release_date":1487894400}]}""");
                }
                if (url.Contains("/grids/game/555"))
                {
                    return JsonOk("""{"success":true,"data":[{"id":1,"score":100,"width":600,"height":900,"nsfw":false,"humor":false,"mime":"image/png","url":"https://cdn2.steamgriddb.com/grid/hk.png"}]}""");
                }
                if (url.Contains("/heroes/game/555"))
                {
                    return JsonOk("""{"success":true,"data":[{"id":2,"score":90,"nsfw":false,"humor":false,"url":"https://cdn2.steamgriddb.com/hero/hk.png"}]}""");
                }
                if (url == "https://cdn2.steamgriddb.com/grid/hk.png")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gridPng) };
                }
                if (url == "https://cdn2.steamgriddb.com/hero/hk.png")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(heroPng) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            // 1. Test hidden advanced env var override takes priority over built-in key
            const string overrideKey = "override-env-token-9999";
            Environment.SetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar, overrideKey);
            Assert.Equal(overrideKey, DirectSteamGridDbArtworkProvider.ResolveDefaultKey());

            using var http = new HttpClient(handler);
            using var provider = new DirectSteamGridDbArtworkProvider(httpClient: http, retryBaseDelayMs: 0);
            Assert.Equal(ArtworkServiceStatus.Connected, provider.Status);
            Assert.True(provider.IsAvailable);

            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: provider);

            // Non-Steam games (Epic, Folder scan, Uninstall Registry) fetch covers automatically with NO key setting
            var epicGame = new Game { Id = "epic_hk", Title = "Hollow Knight", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            var folderGame = new Game { Id = "folder_hk", Title = "Hollow Knight", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            var regGame = new Game { Id = "reg_hk", Title = "Hollow Knight", Platform = GamePlatform.Custom, DiscoverySource = "Uninstall Registry", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            await repo.UpsertGamesAsync([epicGame, folderGame, regGame]);

            var settings = new AppSettings { AutoFetchArtwork = true };
            foreach (var g in new[] { epicGame, folderGame, regGame })
            {
                var res = await artwork.FetchArtworkAsync(g, settings);
                Assert.Equal(CoverKind.RealCover, res.CoverKind);
                Assert.Equal("SteamGridDB", res.Source);
                Assert.True(File.Exists(res.CoverImagePath));
                Assert.True(File.Exists(res.BackgroundImagePath));
            }

            // Authorization: Bearer MUST ONLY be sent to https://www.steamgriddb.com/api/v2/
            Assert.NotEmpty(seenHeaders);
            foreach (var (uri, auth) in seenHeaders)
            {
                if (uri.Host.Equals("www.steamgriddb.com", StringComparison.OrdinalIgnoreCase) &&
                    uri.AbsolutePath.StartsWith("/api/v2/", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.NotNull(auth);
                    Assert.Equal("Bearer", auth!.Scheme);
                    Assert.Equal(overrideKey, auth.Parameter);
                }
                else
                {
                    Assert.Null(auth);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar, priorEnv);
            Cleanup(tempDir);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("PASTE_KEY_HERE")]
    [InlineData("paste_key_here")]
    public async Task MissingOrPlaceholderKey_MarksUnavailable_MakesZeroHttpCalls_AndGeneratedCoversWork(string? rawKey)
    {
        var tempDir = CreateTempDir("Placeholder");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            int httpCallCount = 0;
            using var http = new HttpClient(new StubHttpHandler(_ =>
            {
                httpCallCount++;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }));

            using var provider = new DirectSteamGridDbArtworkProvider(keyResolver: () => rawKey, httpClient: http, retryBaseDelayMs: 0);
            Assert.Equal(ArtworkServiceStatus.Unavailable, provider.Status);
            Assert.False(provider.IsAvailable);

            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: provider);
            Assert.Equal(ArtworkServiceStatus.Unavailable, artwork.ArtworkServiceStatus);
            Assert.False(artwork.IsArtworkProviderAvailable);

            var game = new Game
            {
                Id = "offline_gen_1",
                Title = "Celeste",
                Platform = GamePlatform.Custom,
                DiscoverySource = "Folder scan",
                InstallDirectory = tempDir,
                ExecutablePath = string.Empty
            };
            await repo.UpsertGameAsync(game);

            var res = await artwork.FetchArtworkAsync(game, new AppSettings { AutoFetchArtwork = true });
            Assert.Equal(0, httpCallCount);
            Assert.Equal(CoverKind.GeneratedCover, res.CoverKind);
            Assert.True(File.Exists(res.CoverImagePath));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task InvalidKey401Or403_DisablesForSession_NoRetryLoop_AndFallsBackSilently(HttpStatusCode authStatus)
    {
        var tempDir = CreateTempDir($"Auth{(int)authStatus}");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            int apiHits = 0;
            using var http = new HttpClient(new StubHttpHandler(_ =>
            {
                apiHits++;
                return new HttpResponseMessage(authStatus);
            }));

            using var provider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "invalid-key-123", httpClient: http, retryBaseDelayMs: 0);
            Assert.Equal(ArtworkServiceStatus.Connected, provider.Status);

            var statusEvents = new List<ArtworkServiceStatus>();
            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: provider);
            artwork.ArtworkServiceStatusChanged += (_, s) => statusEvents.Add(s);

            var settingsSvc = new SettingsService(repo);
            var settingsVm = new SettingsViewModel(settingsSvc, artwork, new ImageCacheService(), new FakeDialogService(), new DiscoveryLogger(paths), paths);
            Assert.Equal("Artwork service: Connected", settingsVm.ArtworkServiceStatusText);
            Assert.True(settingsVm.IsArtworkServiceConnected);

            // Attempt 3 different non-Steam games -> MUST hit the server AT MOST ONCE (no retry loop!)
            for (int i = 1; i <= 3; i++)
            {
                var g = new Game
                {
                    Id = $"inv_{i}",
                    Title = $"Some Indie Game {i}",
                    Platform = GamePlatform.Epic,
                    DiscoverySource = "Epic",
                    InstallDirectory = tempDir,
                    ExecutablePath = string.Empty
                };
                await repo.UpsertGameAsync(g);

                var res = await artwork.FetchArtworkAsync(g, new AppSettings { AutoFetchArtwork = true });
                Assert.Equal(CoverKind.GeneratedCover, res.CoverKind);
                Assert.True(File.Exists(res.CoverImagePath));
                // Do not lock into a 7-day cooldown when the service itself rejected the key
                Assert.Null(res.ArtworkLastFailedUtc);
            }

            Assert.Equal(1, apiHits);
            Assert.Equal(ArtworkServiceStatus.Unavailable, artwork.ArtworkServiceStatus);
            Assert.False(artwork.IsArtworkProviderAvailable);
            Assert.Contains(ArtworkServiceStatus.Unavailable, statusEvents);
            Assert.Equal("Artwork service: Unavailable (using offline covers)", settingsVm.ArtworkServiceStatusText);
            Assert.False(settingsVm.IsArtworkServiceConnected);
            settingsVm.Dispose();
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task RateLimit429_BacksOffAndRetriesCleanly()
    {
        var tempDir = CreateTempDir("RateLimit429");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            int searchAttempts = 0;
            byte[] gridPng = CreatePngBytes(600, 900, System.Drawing.Color.SeaGreen);

            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.Contains("/search/autocomplete/"))
                {
                    searchAttempts++;
                    if (searchAttempts == 1)
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(20));
                        return r;
                    }
                    return JsonOk("""{"success":true,"data":[{"id":77,"name":"Balatro"}]}""");
                }
                if (url.Contains("/grids/game/77"))
                {
                    return JsonOk("""{"success":true,"data":[{"id":1,"score":50,"width":600,"height":900,"nsfw":false,"humor":false,"mime":"image/png","url":"https://cdn2.steamgriddb.com/grid/balatro.png"}]}""");
                }
                if (url.Contains("/heroes/game/77"))
                {
                    return JsonOk("""{"success":true,"data":[]}""");
                }
                if (url == "https://cdn2.steamgriddb.com/grid/balatro.png")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gridPng) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            using var provider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "valid-test-key", httpClient: http, retryBaseDelayMs: 10);
            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 10, artworkProvider: provider);

            var game = new Game { Id = "rl_balatro", Title = "Balatro", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            await repo.UpsertGameAsync(game);

            var res = await artwork.FetchArtworkAsync(game, new AppSettings { AutoFetchArtwork = true });
            Assert.Equal(2, searchAttempts);
            Assert.Equal(CoverKind.RealCover, res.CoverKind);
            Assert.Equal("SteamGridDB", res.Source);
            Assert.Equal(ArtworkServiceStatus.Connected, artwork.ArtworkServiceStatus);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task DirectAndProxyModes_ProduceIdenticalCoversAndHeroes_AndProxySendsNoAuthHeader()
    {
        var tempDir = CreateTempDir("DirectVsProxy");
        try
        {
            byte[] gridPng = CreatePngBytes(600, 900, System.Drawing.Color.MediumSlateBlue);
            byte[] heroPng = CreatePngBytes(1920, 620, System.Drawing.Color.DarkCyan);

            const string searchJson = """{"success":true,"data":[{"id":808,"name":"Tunic","release_date":1647388800}]}""";
            const string gridsJson = """
                {
                  "success": true,
                  "data": [
                    {"id":1,"score":999,"width":600,"height":900,"nsfw":true,"humor":false,"mime":"image/png","url":"https://cdn2.steamgriddb.com/grid/nsfw.png"},
                    {"id":2,"score":40,"width":342,"height":482,"nsfw":false,"humor":false,"mime":"image/png","url":"https://cdn2.steamgriddb.com/grid/small.png"},
                    {"id":3,"score":80,"width":600,"height":900,"nsfw":false,"humor":false,"mime":"image/png","url":"https://cdn2.steamgriddb.com/grid/tunic_600x900.png"}
                  ]
                }
                """;
            const string heroesJson = """{"success":true,"data":[{"id":9,"score":60,"nsfw":false,"humor":false,"url":"https://cdn2.steamgriddb.com/hero/tunic_hero.png"}]}""";

            var proxyRequests = new List<(string PathAndQuery, AuthenticationHeaderValue? Auth)>();

            var handler = new StubHttpHandler(req =>
            {
                var uri = req.RequestUri!;
                var url = uri.ToString();

                if (uri.Host == "127.0.0.1")
                {
                    proxyRequests.Add((uri.PathAndQuery, req.Headers.Authorization));
                    if (uri.AbsolutePath == "/search" && uri.Query.Contains("term=Tunic"))
                        return JsonOk(searchJson);
                    if (uri.AbsolutePath == "/grids/game/808" && uri.Query == "?dimensions=600x900,342x482")
                        return JsonOk(gridsJson);
                    if (uri.AbsolutePath == "/heroes/game/808" && string.IsNullOrEmpty(uri.Query))
                        return JsonOk(heroesJson);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (url.Contains("/search/autocomplete/Tunic")) return JsonOk(searchJson);
                if (url.Contains("/grids/game/808")) return JsonOk(gridsJson);
                if (url.Contains("/heroes/game/808")) return JsonOk(heroesJson);
                if (url == "https://cdn2.steamgriddb.com/grid/tunic_600x900.png")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gridPng) };
                if (url == "https://cdn2.steamgriddb.com/hero/tunic_hero.png")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(heroPng) };

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var http = new HttpClient(handler);
            using var renderer = new GeneratedCoverRenderer(workerCount: 1);

            // Direct mode run
            var directPaths = new AppPaths(Path.Combine(tempDir, "DirectData"));
            var directRepo = new SqliteGameRepository(directPaths);
            await directRepo.InitializeAsync();
            using var directProvider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "direct-key-1", httpClient: http, retryBaseDelayMs: 0);
            using var directArt = new ArtworkService(directPaths, directRepo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: directProvider);

            var gDirect = new Game { Id = "tunic_1", Title = "Tunic", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            await directRepo.UpsertGameAsync(gDirect);
            var directRes = await directArt.FetchArtworkAsync(gDirect, new AppSettings { AutoFetchArtwork = true });

            // Proxy mode run
            var proxyPaths = new AppPaths(Path.Combine(tempDir, "ProxyData"));
            var proxyRepo = new SqliteGameRepository(proxyPaths);
            await proxyRepo.InitializeAsync();
            using var proxyProvider = new ProxyArtworkProvider(proxyBaseUrl: "http://127.0.0.1:8787", httpClient: http, retryBaseDelayMs: 0);
            using var proxyArt = new ArtworkService(proxyPaths, proxyRepo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), coverRenderer: renderer, retryBaseDelayMs: 0, artworkProvider: proxyProvider);

            var gProxy = new Game { Id = "tunic_1", Title = "Tunic", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            await proxyRepo.UpsertGameAsync(gProxy);
            var proxyRes = await proxyArt.FetchArtworkAsync(gProxy, new AppSettings { AutoFetchArtwork = true });

            Assert.Equal("Proxy", proxyProvider.ModeName);
            Assert.Equal(3, proxyRequests.Count);
            Assert.All(proxyRequests, r => Assert.Null(r.Auth));
            Assert.Contains(proxyRequests, r => r.PathAndQuery == "/search?term=Tunic");
            Assert.Contains(proxyRequests, r => r.PathAndQuery == "/grids/game/808?dimensions=600x900,342x482");
            Assert.Contains(proxyRequests, r => r.PathAndQuery == "/heroes/game/808");

            // Identical cover and hero bytes + metadata
            Assert.Equal(directRes.CoverKind, proxyRes.CoverKind);
            Assert.Equal(CoverKind.RealCover, proxyRes.CoverKind);
            Assert.Equal(directRes.Source, proxyRes.Source);
            Assert.Equal(directRes.ReleaseYear, proxyRes.ReleaseYear);
            Assert.Equal(await File.ReadAllBytesAsync(directRes.CoverImagePath!), await File.ReadAllBytesAsync(proxyRes.CoverImagePath!));
            Assert.Equal(await File.ReadAllBytesAsync(directRes.BackgroundImagePath!), await File.ReadAllBytesAsync(proxyRes.BackgroundImagePath!));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task SecurityAudit_BuiltInKeyNeverAppearsInSourceFiles_GeneratedCs_CompiledDlls_Logs_Diagnostics_OrSettingsDb()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        var secretsPath = Path.Combine(repoRoot!, "Secrets.local.json");
        if (!File.Exists(secretsPath))
        {
            // Running without Secrets.local.json: verify build succeeded cleanly and embedded key is null
            Assert.Null(ArtworkSecrets.GetEmbeddedSteamGridDbKey());
            return;
        }

        string? secretKey = null;
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(secretsPath)))
        {
            if (doc.RootElement.TryGetProperty("SteamGridDbKey", out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                secretKey = DirectSteamGridDbArtworkProvider.SanitizeKey(prop.GetString());
            }
        }

        if (secretKey is null) return;

        // 1. Embedded key decodes accurately in memory
        Assert.True(ArtworkSecrets.HasEmbeddedKey);
        Assert.Equal(secretKey, ArtworkSecrets.GetEmbeddedSteamGridDbKey());

        // 2. Must NOT appear in any committed source/config/tool/test file
        foreach (var folder in new[] { "src", "tests", "tools", "installer" })
        {
            var root = Path.Combine(repoRoot!, folder);
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".cs" or ".xaml" or ".csproj" or ".json" or ".js" or ".toml" or ".md" or ".iss" or ".manifest"))
                {
                    continue;
                }

                var text = await File.ReadAllTextAsync(file);
                Assert.DoesNotContain(secretKey, text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 3. Must NOT appear in plaintext inside generated obj/.../ArtworkSecrets.g.cs
        var objDir = Path.Combine(repoRoot!, "src", "GameShelf.Core", "obj");
        var generatedFiles = Directory.EnumerateFiles(objDir, "ArtworkSecrets.g.cs", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(generatedFiles);
        foreach (var gf in generatedFiles)
        {
            var text = await File.ReadAllTextAsync(gf);
            Assert.DoesNotContain(secretKey, text, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Must NOT appear in compiled GameShelf.Core.dll or GameShelf.dll (ASCII or UTF-16LE scan)
        byte[] asciiPattern = Encoding.ASCII.GetBytes(secretKey);
        byte[] utf16Pattern = Encoding.Unicode.GetBytes(secretKey);
        foreach (var binName in new[] { "GameShelf.Core.dll", "GameShelf.dll" })
        {
            var binPath = Path.Combine(AppContext.BaseDirectory, binName);
            Assert.True(File.Exists(binPath));
            var bytes = await File.ReadAllBytesAsync(binPath);
            Assert.Equal(-1, bytes.AsSpan().IndexOf(asciiPattern));
            Assert.Equal(-1, bytes.AsSpan().IndexOf(utf16Pattern));
        }

        // 5. Must NOT appear in saved Settings SQLite JSON, Discovery logs, or Crash Doctor diagnostic report
        var tempDir = CreateTempDir("LeakCheck");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var settingsSvc = new SettingsService(repo);
            await settingsSvc.SaveAsync(new AppSettings { AutoFetchArtwork = true });
            var rawSettingsJson = await repo.GetSettingAsync("AppSettingsJson") ?? string.Empty;
            Assert.DoesNotContain(secretKey, rawSettingsJson, StringComparison.OrdinalIgnoreCase);

            var logger = new DiscoveryLogger(paths);
            logger.BeginRun("SecurityAudit");
            logger.LogInfo("Artwork", "Completed artwork check");
            if (File.Exists(logger.LogFilePath))
            {
                var logText = await File.ReadAllTextAsync(logger.LogFilePath);
                Assert.DoesNotContain(secretKey, logText, StringComparison.OrdinalIgnoreCase);
            }

            var crashService = new CrashDoctorService(repo);
            var sampleGame = new Game { Id = "g1", Title = "Test Game", Platform = GamePlatform.Epic, DiscoverySource = "Epic", ExecutablePath = @"C:\Games\Test\test.exe", InstallDirectory = @"C:\Games\Test" };
            await repo.UpsertGameAsync(sampleGame);
            var diag = await crashService.DiagnoseLaunchFailureAsync(sampleGame, LaunchResult.Fail("Elevation required", win32ErrorCode: 740, elevationRequired: true), new AppSettings { EnableCrashDoctor = true });
            Assert.NotNull(diag);
            var reportText = CrashDoctorService.FormatPlainTextReport(sampleGame, diag!.Value.Report, diag.Value.Details);
            Assert.DoesNotContain(secretKey, reportText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void SettingsUi_RemovesApiKeyControls_ShowsReadOnlyStatusAndSteamGridDbCredit_AndCapturesScreenshot()
    {
        WpfStaTestHost.Run(() =>
        {
            var tempDir = CreateTempDir("SettingsUi");
            try
            {
                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
                using var connectedProvider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "ui-test-key", httpClient: http, retryBaseDelayMs: 0);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), httpClient: http, overrideSteamRoots: Array.Empty<string>(), artworkProvider: connectedProvider);

                var cover1 = Path.Combine(tempDir, "hades2.png");
                var cover2 = Path.Combine(tempDir, "balatro.png");
                var cover3 = Path.Combine(tempDir, "celeste.png");
                File.WriteAllBytes(cover1, CreatePngBytes(600, 900, System.Drawing.Color.Crimson));
                File.WriteAllBytes(cover2, CreatePngBytes(600, 900, System.Drawing.Color.SteelBlue));
                File.WriteAllBytes(cover3, CreatePngBytes(600, 900, System.Drawing.Color.MediumPurple));

                var vm = new SettingsViewModel(settingsSvc, artwork, new ImageCacheService(), new FakeDialogService(), new DiscoveryLogger(paths), paths);
                vm.LoadFromCurrent();
                vm.UpdateArtworkSummary(
                [
                    new GameCardViewModel(new Game { Id = "g1", Title = "Hades II", CoverKind = CoverKind.RealCover, CoverImagePath = cover1 }),
                    new GameCardViewModel(new Game { Id = "g2", Title = "Balatro", CoverKind = CoverKind.RealCover, CoverImagePath = cover2 }),
                    new GameCardViewModel(new Game { Id = "g3", Title = "Celeste", CoverKind = CoverKind.GeneratedCover, CoverImagePath = cover3 })
                ]);

                var view = new SettingsView { DataContext = vm };
                var host = new Window
                {
                    Width = 1040,
                    Height = 960,
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x1A, 0x1F)),
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };

                host.Show();
                WpfStaTestHost.Pump(120);

                // Inspect entire visual tree
                var allText = CollectAllText(view);
                var passwordBoxes = FindVisualChildren<PasswordBox>(view).ToList();

                // 1. Manual API key UI MUST be completely gone
                Assert.Empty(passwordBoxes);
                Assert.DoesNotContain("SteamGridDB API key", allText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Save key", allText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Get a free key", allText, StringComparison.OrdinalIgnoreCase);

                // 2. Read-only status line, kept controls, and About credit MUST be present
                Assert.Contains("Artwork service: Connected", allText, StringComparison.Ordinal);
                Assert.Contains("Fetch artwork automatically", allText, StringComparison.Ordinal);
                Assert.Contains("Refresh artwork for all games", allText, StringComparison.Ordinal);
                Assert.Contains("Regenerate covers", allText, StringComparison.Ordinal);
                Assert.Contains("Clear artwork cache", allText, StringComparison.Ordinal);
                Assert.Contains("Artwork by SteamGridDB", allText, StringComparison.Ordinal);

                // Capture clean Settings screenshot framing the complete ARTWORK + LAUNCHING + STORAGE & ABOUT sections
                var screenshotDir = Environment.GetEnvironmentVariable("GAMESHELF_V161_SCREENSHOT_DIR");
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    Directory.CreateDirectory(screenshotDir);
                    var scroll = FindVisualChildren<ScrollViewer>(view).FirstOrDefault();
                    if (scroll is not null)
                    {
                        var artworkHeader = FindVisualChildren<TextBlock>(view)
                            .FirstOrDefault(tb => string.Equals(tb.Text, "ARTWORK", StringComparison.Ordinal));
                        if (artworkHeader is not null)
                        {
                            var topOffset = artworkHeader.TranslatePoint(new System.Windows.Point(0, 0), scroll.Content as UIElement ?? view).Y;
                            scroll.ScrollToVerticalOffset(Math.Max(0, topOffset - 20));
                        }
                        else
                        {
                            scroll.ScrollToBottom();
                        }
                        WpfStaTestHost.Pump(120);
                    }
                    CaptureElementPng(host, Path.Combine(screenshotDir, "v161_settings_artwork_and_about.png"));
                }

                vm.Dispose();
                host.Close();
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    private static void EnsureThemeResourcesLoaded(Application app)
    {
        if (app.Resources.MergedDictionaries.Count > 0) return;

        foreach (var uri in new[]
        {
            "pack://application:,,,/GameShelf;component/Themes/Theme.xaml",
            "pack://application:,,,/GameShelf;component/Themes/Accent.Coral.xaml",
            "pack://application:,,,/GameShelf;component/Themes/Controls.xaml"
        })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.Absolute) });
        }

        app.Resources["BoolToVisibility"] = new GameShelf.App.Converters.BoolToVisibilityConverter();
        app.Resources["InverseBoolToVisibility"] = new GameShelf.App.Converters.BoolToVisibilityConverter { Invert = true };
        app.Resources["InverseBool"] = new GameShelf.App.Converters.InverseBoolConverter();
        app.Resources["NonEmptyToVisibility"] = new GameShelf.App.Converters.NullOrEmptyToVisibilityConverter();
        app.Resources["EmptyToVisibility"] = new GameShelf.App.Converters.NullOrEmptyToVisibilityConverter { Invert = true };
        app.Resources["EnumEqualsBool"] = new GameShelf.App.Converters.EnumEqualsBoolConverter();
        app.Resources["NegateDouble"] = new GameShelf.App.Converters.NegateDoubleConverter();
    }

    private static void PumpDispatcher(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static string CollectAllText(DependencyObject root)
    {
        var sb = new StringBuilder();
        foreach (var tb in FindVisualChildren<TextBlock>(root))
        {
            if (!string.IsNullOrWhiteSpace(tb.Text)) sb.AppendLine(tb.Text);
        }
        foreach (var btn in FindVisualChildren<Button>(root))
        {
            if (btn.Content is string s && !string.IsNullOrWhiteSpace(s)) sb.AppendLine(s);
        }
        foreach (var cb in FindVisualChildren<CheckBox>(root))
        {
            if (cb.Content is string s && !string.IsNullOrWhiteSpace(s)) sb.AppendLine(s);
        }
        return sb.ToString();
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

    private static void CaptureElementPng(FrameworkElement element, string outputPath)
    {
        element.UpdateLayout();
        int w = Math.Max(1, (int)Math.Round(element.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(element.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        enc.Save(fs);
    }

    [Fact]
    public async Task LiveEndToEnd_DirectAndWranglerProxy_FetchIdenticalNonSteamCovers_AndLiveInvalidKeyDisablesCleanly()
    {
        var proxyUrl = Environment.GetEnvironmentVariable("GAMESHELF_LIVE_PROXY_URL");
        if (string.IsNullOrWhiteSpace(proxyUrl)) return;

        var tempDir = CreateTempDir("LiveDirectVsProxy");
        string? priorKeyEnv = Environment.GetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar, null);

            // 1. Live Direct mode using built-in obfuscated key from ArtworkSecrets (no manual setup!)
            var directPaths = new AppPaths(Path.Combine(tempDir, "DirectData"));
            var directRepo = new SqliteGameRepository(directPaths);
            await directRepo.InitializeAsync();
            using var renderer = new GeneratedCoverRenderer(workerCount: 1);
            using var directArtwork = new ArtworkService(
                directPaths,
                directRepo,
                new WindowsIconExtractor(),
                httpClient: null,
                overrideSteamRoots: Array.Empty<string>(),
                coverRenderer: renderer);

            Assert.Equal(ArtworkServiceStatus.Connected, directArtwork.ArtworkServiceStatus);

            var liveGames = new[]
            {
                new Game { Id = "live_epic", Title = "Fortnite", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = string.Empty },
                new Game { Id = "live_folder", Title = "Hades II", Platform = GamePlatform.Custom, DiscoverySource = "Folder scan", InstallDirectory = tempDir, ExecutablePath = string.Empty },
                new Game { Id = "live_reg", Title = "Balatro", Platform = GamePlatform.Custom, DiscoverySource = "Uninstall Registry", InstallDirectory = tempDir, ExecutablePath = string.Empty }
            };
            await directRepo.UpsertGamesAsync(liveGames);

            var settings = new AppSettings { AutoFetchArtwork = true, PreferLocalSteamArtwork = false };
            var directResults = new Dictionary<string, ArtworkResult>();
            foreach (var g in liveGames)
            {
                var r = await directArtwork.FetchArtworkAsync(g, settings, forceRefresh: true);
                Assert.Equal(CoverKind.RealCover, r.CoverKind);
                Assert.Equal("SteamGridDB", r.Source);
                Assert.True(File.Exists(r.CoverImagePath));
                directResults[g.Id] = r;
            }

            // 2. Live Proxy mode against local wrangler dev
            var proxyPaths = new AppPaths(Path.Combine(tempDir, "ProxyData"));
            var proxyRepo = new SqliteGameRepository(proxyPaths);
            await proxyRepo.InitializeAsync();
            using var proxyProvider = new ProxyArtworkProvider(proxyBaseUrl: proxyUrl);
            using var proxyArtwork = new ArtworkService(
                proxyPaths,
                proxyRepo,
                new WindowsIconExtractor(),
                httpClient: null,
                overrideSteamRoots: Array.Empty<string>(),
                coverRenderer: renderer,
                artworkProvider: proxyProvider);

            Assert.Equal(ArtworkServiceStatus.Connected, proxyArtwork.ArtworkServiceStatus);

            var proxyGames = liveGames.Select(g => g.Clone()).ToArray();
            await proxyRepo.UpsertGamesAsync(proxyGames);

            foreach (var g in proxyGames)
            {
                var pr = await proxyArtwork.FetchArtworkAsync(g, settings, forceRefresh: true);
                var dr = directResults[g.Id];
                Assert.Equal(CoverKind.RealCover, pr.CoverKind);
                Assert.Equal("SteamGridDB", pr.Source);
                Assert.True(File.Exists(pr.CoverImagePath));
                Assert.Equal(await File.ReadAllBytesAsync(dr.CoverImagePath!), await File.ReadAllBytesAsync(pr.CoverImagePath!));
            }

            // 3. Live invalid key test -> real HTTP 401 from SteamGridDB disables for session cleanly with fallback
            var badPaths = new AppPaths(Path.Combine(tempDir, "BadKeyData"));
            var badRepo = new SqliteGameRepository(badPaths);
            await badRepo.InitializeAsync();
            using var badProvider = new DirectSteamGridDbArtworkProvider(keyResolver: () => "00000000000000000000000000000000");
            using var badArtwork = new ArtworkService(
                badPaths,
                badRepo,
                new WindowsIconExtractor(),
                httpClient: null,
                overrideSteamRoots: Array.Empty<string>(),
                coverRenderer: renderer,
                artworkProvider: badProvider);

            var badGame = new Game { Id = "bad_1", Title = "Hollow Knight", Platform = GamePlatform.Epic, DiscoverySource = "Epic", InstallDirectory = tempDir, ExecutablePath = string.Empty };
            await badRepo.UpsertGameAsync(badGame);
            var badRes = await badArtwork.FetchArtworkAsync(badGame, settings, forceRefresh: true);
            Assert.Equal(CoverKind.GeneratedCover, badRes.CoverKind);
            Assert.True(File.Exists(badRes.CoverImagePath));
            Assert.Equal(ArtworkServiceStatus.Unavailable, badArtwork.ArtworkServiceStatus);
            Assert.False(badArtwork.IsArtworkProviderAvailable);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar, priorKeyEnv);
            Cleanup(tempDir);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeDialogService : IDialogService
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
