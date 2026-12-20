using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using GameShelf.App.Services;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V20GalleryWrappedAudioDiscordTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v20_gwad_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static string CreateTinyPng(string path, int w = 64, int h = 36)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Coral);
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    [Fact]
    public async Task MemoryGallery_ReadOnlyDiscovery_FavoritePersistence_AndWrappedSummaryAndPngRenderWork()
    {
        var tempDir = CreateTempDir("gallery");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var steamRoot = Path.Combine(tempDir, "Steam");
            var steamShots = Path.Combine(steamRoot, "userdata", "999", "760", "remote", "1245620", "screenshots");
            var xboxCaptures = Path.Combine(tempDir, "Videos", "Captures");
            var nvidiaDir = Path.Combine(tempDir, "Videos", "Elden Ring");

            var shot1 = CreateTinyPng(Path.Combine(steamShots, "20261128_1.png"), 128, 72);
            var shot2 = CreateTinyPng(Path.Combine(xboxCaptures, "Elden Ring 2026-11-28.png"), 128, 72);
            var shot3 = CreateTinyPng(Path.Combine(nvidiaDir, "boss_win.png"), 128, 72);

            var game1 = new Game
            {
                Id = "g_er",
                Title = "Elden Ring",
                Platform = GamePlatform.Steam,
                PlatformGameId = "1245620",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "er.exe"),
                CompletionStatus = CompletionStatus.Beaten,
                LastPlayedUtc = new DateTime(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc)
            };
            var game2 = new Game
            {
                Id = "g_hades",
                Title = "Hades",
                Platform = GamePlatform.Steam,
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "hades.exe")
            };
            await repo.UpsertGamesAsync([game1, game2]);

            // Record 3 consecutive days of sessions in November 2026
            var sessions = new List<PlaySession>();
            for (int day = 25; day <= 27; day++)
            {
                var start = new DateTime(2026, 11, day, 19, 0, 0, DateTimeKind.Local).ToUniversalTime();
                var s = await repo.StartPlaySessionAsync("g_er", start, "MainWindow");
                await repo.CompletePlaySessionAsync(s.Id, start.AddHours(2), 7200);
            }
            var hStart = new DateTime(2026, 11, 28, 19, 0, 0, DateTimeKind.Local).ToUniversalTime();
            var hs = await repo.StartPlaySessionAsync("g_hades", hStart, "MainWindow");
            await repo.CompletePlaySessionAsync(hs.Id, hStart.AddHours(1), 3600);
            sessions.AddRange(await repo.GetPlaySessionsAsync());

            // 1. Read-only screenshot discovery across Steam + Xbox Game Bar + NVIDIA
            var gallery = new MemoryGalleryService(
                repo,
                overrideSteamRoots: [steamRoot],
                overrideCapturesDir: xboxCaptures,
                overridePicturesScreenshotsDir: Path.Combine(tempDir, "Pictures", "Screenshots"),
                overrideVideosRoot: Path.Combine(tempDir, "Videos"),
                overridePicturesRoot: Path.Combine(tempDir, "Pictures"));

            var indexed = await gallery.ScanAndIndexScreenshotsAsync(game1, sessions, Array.Empty<GameNote>());
            Assert.Equal(3, indexed.Count);
            Assert.Contains(indexed, x => x.SourceLabel == "Steam" && x.Width == 128 && x.Height == 72);
            Assert.Contains(indexed, x => x.SourceLabel == "Xbox Game Bar");
            Assert.Contains(indexed, x => x.SourceLabel == "NVIDIA");
            // Original files untouched
            Assert.True(File.Exists(shot1));
            Assert.True(File.Exists(shot2));
            Assert.True(File.Exists(shot3));

            // Favorite first screenshot -> persisted & surfaced in Wrapped summary
            await repo.SetScreenshotFavoriteAsync(indexed[0].Id, true);
            var favs = await repo.GetAllFavoriteScreenshotsAsync();
            Assert.Single(favs);

            // 2. Wrapped summary computation
            var wrappedSvc = new WrappedCardService();
            var summary = wrappedSvc.BuildSummary(
                WrappedPeriod.ThisMonth,
                [game1, game2],
                sessions,
                favs,
                nowLocalOverride: new DateTime(2026, 11, 29, 12, 0, 0));

            Assert.Equal(7 * 3600, summary.TotalSeconds);
            Assert.Equal(4, summary.SessionCount);
            Assert.Equal(4, summary.LongestStreakDays); // Nov 25, 26, 27, 28
            Assert.Equal(1, summary.GamesBeatenCount);
            Assert.Equal(2, summary.TopGames.Count);
            Assert.Equal("Elden Ring", summary.TopGames[0].Title);
            Assert.Equal(indexed[0].FilePath, summary.FeaturedScreenshotPath);

            // 3. Native WPF Wrapped PNG render (runs cleanly on STA thread, produces valid PNG!)
            var outWide = Path.Combine(tempDir, "wrapped_wide.png");
            var outPortrait = Path.Combine(tempDir, "wrapped_portrait.png");
            RunOnSta(() =>
            {
                WrappedCardRenderer.RenderToPngFile(summary, portrait: false, outWide);
                WrappedCardRenderer.RenderToPngFile(summary, portrait: true, outPortrait);
            });

            Assert.True(File.Exists(outWide));
            Assert.True(new FileInfo(outWide).Length > 5_000);
            Assert.True(File.Exists(outPortrait));
            Assert.True(new FileInfo(outPortrait).Length > 5_000);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void ThemeAudio_LazilyPlaysOnlyWhenEnabled_MutesCleanly_AndStopsOnHibernation()
    {
        var tempDir = CreateTempDir("audio");
        try
        {
            var fakeTrack = Path.Combine(tempDir, "theme.mp3");
            File.WriteAllText(fakeTrack, "dummy");

            var backend = new FakeAudioBackend();
            using var svc = new ThemeAudioService(backend, useDispatcherTimer: false);
            var settings = new AppSettings { EnableThemeAudio = false, ThemeAudioMaxVolumePercent = 25 };

            // Default OFF: never opens backend
            svc.PlayForGame(fakeTrack, settings);
            Assert.False(svc.IsPlaying);
            Assert.Equal(0, backend.OpenCount);

            // Enabled: opens and plays at 0.25 volume
            settings.EnableThemeAudio = true;
            svc.PlayForGame(fakeTrack, settings);
            Assert.True(svc.IsPlaying);
            Assert.Equal(1, backend.OpenCount);
            Assert.Equal(0.25, backend.LastVolume, precision: 2);

            // Loop on MediaEnded
            backend.RaiseMediaEnded();
            Assert.Equal(1, backend.RestartCount);

            // Deep Tray Hibernation immediately stops & closes backend!
            svc.OnEnterTrayHibernation();
            Assert.False(svc.IsPlaying);
            Assert.Null(svc.CurrentTrackPath);
            Assert.True(backend.StopCount >= 1);

            // Mute prevents playback until unmuted
            svc.SetMuted(true);
            svc.PlayForGame(fakeTrack, settings);
            Assert.False(svc.IsPlaying);
            Assert.Equal(1, backend.OpenCount);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task DiscordRpc_BinaryFraming_ConnectsOnlyWhenEnabled_FailsSilently_AndDisconnectsOnExit()
    {
        var writtenFrames = new List<(int Opcode, string Json)>();
        var fakePipe = new CaptureStream(writtenFrames);

        using var rpc = new DiscordRpcService(
            pipeOpener: (slot, _) => Task.FromResult<Stream?>(slot == 0 ? fakePipe : null));

        var game = new Game { Id = "g1", Title = "Hollow Knight" };
        var settings = new AppSettings
        {
            EnableDiscordRichPresence = false,
            DiscordClientIdOverride = "123456789012345678",
            DiscordShowElapsedTime = true
        };

        // Disabled by default -> zero connection attempts!
        await rpc.SetPlayingAsync(game, settings, DateTime.UtcNow);
        Assert.False(rpc.IsConnected);
        Assert.Empty(writtenFrames);

        // Enabled -> connects, sends Handshake (op=0) and SET_ACTIVITY (op=1) with timestamps
        settings.EnableDiscordRichPresence = true;
        var started = new DateTime(2026, 11, 29, 18, 0, 0, DateTimeKind.Utc);
        await rpc.SetPlayingAsync(game, settings, started);
        Assert.True(rpc.IsConnected);
        Assert.Equal("g1", rpc.ActiveGameId);
        Assert.Equal(2, writtenFrames.Count);
        Assert.Equal(0, writtenFrames[0].Opcode);
        Assert.Contains("123456789012345678", writtenFrames[0].Json);
        Assert.Equal(1, writtenFrames[1].Opcode);
        Assert.Contains("Playing Hollow Knight", writtenFrames[1].Json);
        Assert.Contains("\"timestamps\"", writtenFrames[1].Json);

        // Exit -> clears activity (op=1), sends Close (op=2), and disconnects cleanly
        await rpc.ClearAndDisconnectAsync();
        Assert.False(rpc.IsConnected);
        Assert.Null(rpc.ActiveGameId);
        Assert.Equal(4, writtenFrames.Count);
        Assert.Equal(2, writtenFrames[3].Opcode);

        // When Discord is not running (all pipes null), fails silently with zero exceptions
        using var offlineRpc = new DiscordRpcService(pipeOpener: (_, _) => Task.FromResult<Stream?>(null));
        await offlineRpc.SetPlayingAsync(game, settings, started);
        Assert.False(offlineRpc.IsConnected);
    }

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null) throw new Exception("STA render failed", captured);
    }

    private sealed class FakeAudioBackend : IAudioPlaybackBackend
    {
        public int OpenCount { get; private set; }
        public int StopCount { get; private set; }
        public int RestartCount { get; private set; }
        public double LastVolume { get; private set; }
        public event EventHandler? MediaEnded;

        public void OpenAndPlay(string filePath, double initialVolume)
        {
            OpenCount++;
            LastVolume = initialVolume;
        }
        public void SetVolume(double volume) => LastVolume = volume;
        public void RestartLoop() => RestartCount++;
        public void StopAndClose() => StopCount++;
        public void RaiseMediaEnded() => MediaEnded?.Invoke(this, EventArgs.Empty);
        public void Dispose() => StopAndClose();
    }

    private sealed class CaptureStream : Stream
    {
        private readonly List<(int Opcode, string Json)> _frames;
        private readonly MemoryStream _readBuffer;

        public CaptureStream(List<(int Opcode, string Json)> frames)
        {
            _frames = frames;
            var ready = DiscordRpcService.EncodeFrame(1, JsonSerializer.Serialize(new { evt = "READY" }));
            _readBuffer = new MemoryStream(ready);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _readBuffer.Length;
        public override long Position { get => _readBuffer.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _readBuffer.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (DiscordRpcService.TryDecodeFrame(buffer.AsSpan(offset, count), out int op, out string json))
            {
                _frames.Add((op, json));
            }
        }
    }
}
