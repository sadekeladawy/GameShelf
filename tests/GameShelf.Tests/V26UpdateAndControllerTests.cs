using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V26UpdateAndControllerTests
{
    private const string Page = "https://github.com/sadekeladawy/GameShelf/releases/tag/";

    private static string Release(string tag, bool draft = false, string? url = null) =>
        $$"""{"tag_name":"{{tag}}","html_url":"{{url ?? Page + tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(tag.Contains('-') ? "true" : "false")}}}""";

    [Theory]
    [InlineData("2.6.0", "2.5.9", 1)]
    [InlineData("v2.10.0", "2.9.0", 1)]
    [InlineData("2.6.0-preview.1", "2.6.0", -1)]
    [InlineData("2.6.0-preview.10", "2.6.0-preview.2", 1)]
    [InlineData("2.6", "2.6.0", 0)]
    [InlineData("nonsense", "2.6.0", 0)]
    public void VersionsCompareInReleaseOrder(string left, string right, int expected) =>
        Assert.Equal(expected, Math.Sign(UpdateService.Compare(left, right)));

    [Fact]
    public void NewestUsableReleaseWins_AndUntrustedLinksAreIgnored()
    {
        var json = "[" + string.Join(",",
            Release("v2.6.1"), Release("v2.7.0-preview.1"), Release("v9.0.0", draft: true),
            Release("v8.0.0", url: "https://github.com.evil.example/sadekeladawy/GameShelf/"),
            Release("v7.0.0", url: "https://github.com/sadekeladawy/GameShelf/../../evil/repo"), Release("nightly")) + "]";
        Assert.Equal("2.7.0-preview.1", UpdateService.FindNewest(json, "2.6.0")?.Version);
        Assert.Null(UpdateService.FindNewest("[" + Release("v2.5.0-preview.1") + "]", "2.5.0"));
        Assert.Null(UpdateService.FindNewest("[]", "2.6.0"));
    }

    [Fact]
    public async Task BackgroundCheckRunsOncePerDay_RespectsSkip_AndSendsNothingPersonal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "GameShelf_update_" + Guid.NewGuid().ToString("N"));
        try
        {
            var repo = new SqliteGameRepository(new AppPaths(dir));
            await repo.InitializeAsync();
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var web = new FakeWeb("[" + Release("v2.7.0") + "]");
            using var service = new UpdateService(repo, new HttpClient(web), () => now);

            Assert.Equal("2.7.0", (await service.CheckIfDueAsync("2.6.0"))?.Version);
            Assert.Null(await service.CheckIfDueAsync("2.6.0"));
            Assert.Equal(1, web.Calls);
            Assert.Equal("GameShelf", web.LastUserAgent);

            await service.SkipAsync("2.7.0");
            now = now.AddHours(25);
            Assert.Null(await service.CheckIfDueAsync("2.6.0"));
            Assert.Equal(2, web.Calls);
            Assert.NotNull((await service.CheckAsync("2.6.0")).Update); // Asking by hand still shows it.

            web.Status = HttpStatusCode.Forbidden;
            Assert.False((await service.CheckAsync("2.6.0")).Succeeded);
            web.Status = HttpStatusCode.OK;
            web.Body = "<html>";
            Assert.False((await service.CheckAsync("2.6.0")).Succeeded);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    // report id, uses Bluetooth, DualSense, stick offset, button offset, status offset, status byte, expected battery
    [Theory]
    [InlineData(0x01, false, true, 1, 8, 53, 0x08, ControllerBatteryLevel.Full)]
    [InlineData(0x31, true, true, 2, 9, 54, 0x15, ControllerBatteryLevel.Wired)]
    [InlineData(0x01, true, true, 1, 5, -1, 0, ControllerBatteryLevel.Unknown)]
    [InlineData(0x01, false, false, 1, 5, 30, 0x02, ControllerBatteryLevel.Low)]
    [InlineData(0x11, true, false, 3, 7, 32, 0x1B, ControllerBatteryLevel.Wired)]
    [InlineData(0x01, true, false, 1, 5, -1, 0, ControllerBatteryLevel.Unknown)]
    public void EveryReportLayoutMapsToTheSameButtons(int id, bool bluetooth, bool dualSense, int sticks, int buttons, int status, int statusByte, ControllerBatteryLevel battery)
    {
        int length = bluetooth ? 78 : 64;
        var report = Rest(id, length, sticks, buttons);
        if (status > 0) report[status] = (byte)statusByte;

        Assert.True(PlayStationReport.TryParse(report, dualSense, length, out var state, out var level));
        Assert.Equal((0, (short)0, (short)0, battery), (state.Buttons, state.ThumbLX, state.ThumbLY, level));

        report[sticks] = 255; report[sticks + 1] = 0;       // right and up
        report[buttons] = 0x20 | 2;                          // Cross + D-pad right
        report[buttons + 1] = 0x01 | 0x20;                   // L1 + Options
        Assert.True(PlayStationReport.TryParse(report, dualSense, length, out state, out _));
        Assert.Equal(XInputControllerService.BtnA | XInputControllerService.BtnDpadRight |
                     XInputControllerService.BtnLeftShoulder | XInputControllerService.BtnStart, state.Buttons);
        Assert.True(state.ThumbLX > 30000 && state.ThumbLY > 30000);
    }

    [Fact]
    public void ShortAndUnknownReports_AreIgnored()
    {
        Assert.False(PlayStationReport.TryParse([], true, 64, out _, out _));
        Assert.False(PlayStationReport.TryParse(new byte[9], true, 64, out _, out _));
        Assert.False(PlayStationReport.TryParse(Rest(0x05, 64, 1, 8), true, 64, out _, out _));
        Assert.False(PlayStationReport.IsSupported(0x054C, 0x0268));
        Assert.False(PlayStationReport.IsSupported(0x045E, 0x0CE6));
        Assert.True(PlayStationReport.IsSupported(0x054C, 0x0CE6));
    }

    [Fact]
    public async Task OpenPadKeepsTheNewestState_AndNoticesUnplugging()
    {
        var pipe = new Pipe();
        using var pad = new PlayStationControllerReader.Connection(pipe.Reader.AsStream(), dualSense: true, maxReportLength: 64);
        Assert.False(pad.WaitUntilReady(TimeSpan.FromMilliseconds(30))); // A silent USB device is not a pad in use.

        var pressed = Rest(0x01, 64, 1, 8);
        pressed[8] = 0x28;
        await pipe.Writer.WriteAsync(pressed);
        Assert.True(pad.WaitUntilReady(TimeSpan.FromSeconds(5)));
        Assert.True(pad.TryRead(out var state));
        Assert.Equal(XInputControllerService.BtnA, state.Buttons);

        await pipe.Writer.WriteAsync(Rest(0x01, 64, 1, 8));
        await Until(() => pad.TryRead(out var s) && s.Buttons == 0);
        await pipe.Writer.CompleteAsync();
        await Until(() => !pad.TryRead(out _));
    }

    [Fact]
    public void PlayStationPadWorksThroughTheService_AndXboxPadKeepsPriority()
    {
        var reader = new SlotReader { Connected = { 4 }, Buttons = XInputControllerService.BtnA };
        using var service = new XInputControllerService(reader, () => DateTime.UtcNow, useDispatcherTimer: false);
        var actions = new List<GamepadAction>();
        service.InputReceived += (_, e) => actions.Add(e.Action);
        service.SetForegroundActive(isForegroundWindowActive: true, isAnyGameRunning: false, featureEnabled: true);
        Assert.True(service.IsPolling);
        service.PollOnce();
        Assert.Equal([GamepadAction.ConfirmA], actions);

        service.OnEnterTrayHibernation();
        Assert.True(reader.Released);

        var both = new SlotReader { Connected = { 0, 4 }, Buttons = XInputControllerService.BtnB };
        using var second = new XInputControllerService(both, () => DateTime.UtcNow, useDispatcherTimer: false);
        int count = 0;
        second.InputReceived += (_, _) => count++;
        second.SetForegroundActive(isForegroundWindowActive: true, isAnyGameRunning: false, featureEnabled: true);
        second.PollOnce();
        Assert.Equal(1, count);
        Assert.DoesNotContain(4u, both.Asked);
    }

    [Fact]
    public void CouchModeShowsTheButtonsOnThePadInUse()
    {
        var vm = new CouchModeViewModel();
        vm.Load([new GameCardViewModel(new Game { Id = "a", Title = "A", IsInstalled = true })],
            new ControllerBatteryInfo(true, 4, ControllerBatteryLevel.Full, "Battery full") { IsPlayStation = true });
        Assert.Equal("L1", vm.LeftBumperLabel);
        Assert.Contains(vm.ActivePrompts, p => p.Glyph == "✕" && p.Label == "Play");
        vm.UpdateBattery(new ControllerBatteryInfo(true, 0, ControllerBatteryLevel.Full, "Battery full"));
        Assert.Contains(vm.ActivePrompts, p => p.Glyph == "A" && p.Label == "Play");
        Assert.Equal("RB", vm.RightBumperLabel);
    }

    [Fact]
    public void LookingForAPadOnThisComputer_IsSafeAndQuick()
    {
        using var reader = new PlayStationControllerReader();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool connected = reader.TryGetState(out _); // Real Windows device calls. Passes with or without a pad.
        Assert.True(watch.ElapsedMilliseconds < 3000);
        Assert.Equal(connected, reader.TryGetBattery(4) is not null);
        reader.Release();
        Assert.Null(reader.TryGetBattery(4));
    }

    [Fact]
    public async Task LiveGitHubAnswerCanBeRead_WhenRequested()
    {
        if (Environment.GetEnvironmentVariable("GAMESHELF_LIVE_UPDATE_CHECK") != "1") return;
        var dir = Path.Combine(Path.GetTempPath(), "GameShelf_live_" + Guid.NewGuid().ToString("N"));
        try
        {
            var repo = new SqliteGameRepository(new AppPaths(dir));
            await repo.InitializeAsync();
            using var service = new UpdateService(repo);
            var fromOld = await service.CheckAsync("0.0.1");
            Assert.True(fromOld.Succeeded, fromOld.Message);
            Assert.NotNull(fromOld.Update);
            Console.WriteLine("LIVE " + fromOld.Update);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static byte[] Rest(int id, int length, int sticks, int buttons)
    {
        var report = new byte[length];
        report[0] = (byte)id;
        for (int i = 0; i < 4; i++) report[sticks + i] = 128;
        report[buttons] = 8; // D-pad released
        return report;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class SlotReader : IXInputReader
    {
        public HashSet<uint> Connected { get; } = [];
        public List<uint> Asked { get; } = [];
        public ushort Buttons { get; set; }
        public bool Released { get; private set; }
        public bool TryGetState(uint slotIndex, out XInputGamepadState state)
        {
            Asked.Add(slotIndex);
            state = new XInputGamepadState { Buttons = Buttons };
            return Connected.Contains(slotIndex);
        }
        public ControllerBatteryInfo? TryGetBattery(uint slotIndex) => null;
        public void Release() => Released = true;
    }

    private sealed class FakeWeb(string body) : HttpMessageHandler
    {
        public string Body { get; set; } = body;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls { get; private set; }
        public string? LastUserAgent { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }
}
