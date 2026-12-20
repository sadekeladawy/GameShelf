using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using GameShelf.Core.Utilities;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V21PhoneCompanionAndQrTests
{
    [Fact]
    public void QrCodeEncoder_GeneratesValidIsoMatrices_AndPrivateLanFilterRejectsPublicIps()
    {
        // 1. Pure C# QR code encoder produces valid matrix with finder patterns, timing, dark module
        var payload = "http://192.168.1.42:47821/?pair=AbCdEfGhIjKlMnOpQrStUv";
        var qr = QrCodeEncoder.Encode(payload);
        Assert.True(qr.Version >= 2 && qr.Version <= 9);
        Assert.Equal(17 + (qr.Version * 4), qr.Size);

        // Top-left 7x7 finder outer border is dark, inner 3x3 center is dark, ring at dist=2 is light
        Assert.True(qr.Get(0, 0));
        Assert.True(qr.Get(6, 0));
        Assert.True(qr.Get(3, 3));
        Assert.False(qr.Get(1, 1));
        Assert.False(qr.Get(7, 0)); // Separator

        // Top-right & bottom-left finder centers
        Assert.True(qr.Get(qr.Size - 4, 3));
        Assert.True(qr.Get(3, qr.Size - 4));

        // Fixed dark module at (8, size - 8)
        Assert.True(qr.Get(8, qr.Size - 8));

        // Timing pattern alternating on row/col 6
        Assert.True(qr.Get(8, 6));
        Assert.False(qr.Get(9, 6));
        Assert.True(qr.Get(10, 6));

        // 2. Strict RFC1918 / local LAN IP filter
        Assert.True(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Loopback));
        Assert.True(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.IPv6Loopback));
        Assert.True(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("192.168.1.55")));
        Assert.True(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("10.0.0.12")));
        Assert.True(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("172.16.5.9")));
        Assert.True(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("172.31.255.1")));

        Assert.False(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("8.8.8.8")));
        Assert.False(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("1.1.1.1")));
        Assert.False(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("172.32.0.1")));
        Assert.False(PhoneCompanionServer.IsPrivateLanAddress(IPAddress.Parse("192.169.1.1")));
    }

    [Fact]
    public async Task PhoneCompanionServer_FullLifecycle_Pairing_SecondScreen_WikiSync_MediaEtag_AndTrayHibernation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_V21_Phone_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var coverPath = Path.Combine(tempDir, "hades_cover.png");
            var coverBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            await File.WriteAllBytesAsync(coverPath, coverBytes);

            var game = new Game
            {
                Id = "g-hades",
                Title = "Hades II",
                Platform = GamePlatform.Steam,
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "hades2.exe"),
                CoverImagePath = coverPath,
                IsInstalled = true,
                IsFavorite = true,
                CompletionStatus = CompletionStatus.PlayingNow,
                TotalPlaytimeSeconds = 7200
            };
            await repo.UpsertGameAsync(game);

            var wikiSvc = new GameWikiService(repo, paths);
            var notesSvc = new GameNotesService(paths, repo);
            var chk = await wikiSvc.AddChecklistItemAsync(game.Id, "Unlock Aspect of Moros");
            await wikiSvc.SaveNotesAsync(game.Id, "# Boons\n- **Aphrodite** close-range");
            var wikiImg = await wikiSvc.ImportImageFromPngBytesAsync(game.Id, coverBytes, "Arcana");

            using var server = new PhoneCompanionServer(repo, wikiSvc, notesSvc);

            // 1. OFF by default: 0 sockets, not running
            Assert.False(server.Status.IsRunning);

            // Enable on ephemeral port 0 so test never conflicts with live ports!
            var settings = new AppSettings
            {
                EnablePhoneCompanion = true,
                PhoneCompanionPort = 0,
                KeepPhoneCompanionActiveWhileGaming = true,
                PausePhoneCompanionWhenIdleInTray = true
            };

            string? launchedGameId = null;
            bool couchEntered = false;
            bool isGameRunning = false;
            bool wikiNotified = false;
            bool noteNotified = false;

            server.ConfigureBridge(new PhoneCompanionHostBridge
            {
                GetRunningContextAsync = async () =>
                {
                    if (!isGameRunning) return null;
                    var bundle = await wikiSvc.LoadWikiAsync(game.Id);
                    return new PhoneCompanionRunningContext(
                        game.Id,
                        game.Title,
                        DateTime.UtcNow.AddMinutes(-12),
                        720,
                        new SessionHealthSummary
                        {
                            GameId = game.Id,
                            SampleCount = 2,
                            LastSystemRamPercent = 68,
                            LastGameRamBytes = 4L * 1024 * 1024 * 1024
                        },
                        "At Erebus gate",
                        bundle);
                },
                LaunchGameAsync = id => { launchedGameId = id; return Task.FromResult(true); },
                EnterCouchModeAsync = () => { couchEntered = true; return Task.FromResult(true); },
                TriggerSaveSnapshotAsync = _ => Task.FromResult((true, "Snapshot created!")),
                OnWikiChanged = _ => wikiNotified = true,
                OnNoteAdded = _ => noteNotified = true
            });

            await server.ApplySettingsAsync(settings, isAnyGameRunning: false, isHibernatedInTray: false);
            Assert.True(server.Status.IsRunning);
            int port = server.Status.Port;
            Assert.True(port > 0);
            var baseUrl = $"http://127.0.0.1:{port}";

            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 2. GET / serves lightweight mobile web app HTML without auth
            var htmlResp = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
            var html = await htmlResp.Content.ReadAsStringAsync();
            Assert.Contains("GameShelf Companion", html);
            Assert.Contains("document.visibilityState", html);

            // 3. Unauthenticated API call returns 401 Unauthorized
            var unauth = await http.GetAsync("/api/state");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // Wrong PIN returns 401
            var badPair = await http.PostAsync("/api/pair", new StringContent("{\"pin\":\"000000\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, badPair.StatusCode);

            // 4. Valid 6-digit PIN pairs and returns session token + ConnectedDeviceCount == 1
            var pin = server.Status.PairingPin;
            var goodPair = await http.PostAsync("/api/pair", new StringContent($"{{\"pin\":\"{pin}\"}}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, goodPair.StatusCode);
            using var pairDoc = JsonDocument.Parse(await goodPair.Content.ReadAsStringAsync());
            var sessionToken = pairDoc.RootElement.GetProperty("sessionToken").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(sessionToken));
            Assert.Equal(1, server.Status.ConnectedDeviceCount);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);

            // 5. Remote mode state & library query + Launch + Couch Mode
            var stateIdle = await http.GetStringAsync("/api/state");
            Assert.Contains("\"mode\":\"remote\"", stateIdle);

            var gamesJson = await http.GetStringAsync("/api/games?filter=playing&q=Hades");
            Assert.Contains("Hades II", gamesJson);

            var launchResp = await http.PostAsync($"/api/games/{game.Id}/launch", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, launchResp.StatusCode);
            Assert.Equal(game.Id, launchedGameId);

            var couchResp = await http.PostAsync("/api/couch/enter", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, couchResp.StatusCode);
            Assert.True(couchEntered);

            // 6. Automatic Live Second Screen mode when game is running
            isGameRunning = true;
            var stateLive = await http.GetStringAsync("/api/state");
            Assert.Contains("\"mode\":\"second_screen\"", stateLive);
            Assert.Contains("Unlock Aspect of Moros", stateLive);
            Assert.Contains("\"systemPercent\":68", stateLive);

            // 7. Interactive checklist toggle, add item, and voice-ready Resume Note sync to SQLite + callbacks
            var toggleResp = await http.PostAsync(
                $"/api/games/{game.Id}/checklists/{chk.Id}/toggle",
                new StringContent("{\"isCompleted\":true}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, toggleResp.StatusCode);
            Assert.True(wikiNotified);

            var updatedChecklist = await repo.GetWikiChecklistAsync(game.Id);
            Assert.True(updatedChecklist[0].IsCompleted);

            var noteResp = await http.PostAsync(
                $"/api/games/{game.Id}/notes",
                new StringContent("{\"text\":\"Stopped before Chronos fight\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, noteResp.StatusCode);
            Assert.True(noteNotified);

            var savedNotes = await repo.GetNotesForGameAsync(game.Id);
            Assert.Single(savedNotes);
            Assert.Equal("Stopped before Chronos fight", savedNotes[0].NoteText);

            // 8. Media streaming from disk with ETag + 304 Not Modified + path-safety (unknown ID -> 404)
            var coverResp = await http.GetAsync($"/api/media/cover/{game.Id}");
            Assert.Equal(HttpStatusCode.OK, coverResp.StatusCode);
            var etag = coverResp.Headers.ETag?.ToString();
            Assert.False(string.IsNullOrWhiteSpace(etag));
            Assert.Equal(coverBytes, await coverResp.Content.ReadAsByteArrayAsync());

            using var condReq = new HttpRequestMessage(HttpMethod.Get, $"/api/media/cover/{game.Id}");
            condReq.Headers.TryAddWithoutValidation("If-None-Match", etag);
            var notModResp = await http.SendAsync(condReq);
            Assert.Equal(HttpStatusCode.NotModified, notModResp.StatusCode);

            var wikiImgResp = await http.GetAsync($"/api/media/wiki/{wikiImg.Id}");
            Assert.Equal(HttpStatusCode.OK, wikiImgResp.StatusCode);

            var traversalResp = await http.GetAsync("/api/media/wiki/..%2F..%2Fwindows%2Fwin.ini");
            Assert.Equal(HttpStatusCode.NotFound, traversalResp.StatusCode);

            // 9. Disconnect all devices immediately revokes existing session token
            server.DisconnectAllDevices();
            Assert.Equal(0, server.Status.ConnectedDeviceCount);
            var revoked = await http.GetAsync("/api/state");
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

            // 10. Deep Tray Hibernation compliance:
            // - While game is running + KeepActiveWhileGaming=true -> STAYS RUNNING!
            server.NotifyRunningGamesChanged(true);
            server.OnEnterTrayHibernation();
            Assert.True(server.Status.IsRunning);
            Assert.False(server.Status.IsPausedInTray);

            // - When game stops while hibernated in tray + PauseWhenIdleInTray=true -> PAUSES (0 open sockets)!
            server.NotifyRunningGamesChanged(false);
            Assert.False(server.Status.IsRunning);
            Assert.True(server.Status.IsPausedInTray);

            // - When main window wakes from tray -> automatically resumes!
            server.OnExitTrayHibernation();
            Assert.True(server.Status.IsRunning);
            Assert.False(server.Status.IsPausedInTray);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
