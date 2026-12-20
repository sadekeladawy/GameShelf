using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Models;
using Xunit;

namespace GameShelf.Tests;

public sealed class V20XInputAndCouchTests
{
    [Fact]
    public void XInputControllerService_PollsOnlyWhenForegroundAndIdle_HandlesDeadzoneRepeat_AndPausesOnHibernation()
    {
        var now = new DateTime(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);
        var reader = new FakeXInputReader();
        using var svc = new XInputControllerService(reader, utcNowProvider: () => now, useDispatcherTimer: false);

        var received = new List<GamepadInputEventArgs>();
        svc.InputReceived += (_, e) => received.Add(e);

        // 1. Background, game running, disabled, OR no controller plugged in -> strictly NOT polling (0% CPU!)
        svc.SetForegroundActive(isForegroundWindowActive: false, isAnyGameRunning: false, featureEnabled: true);
        Assert.False(svc.IsPolling);
        svc.SetForegroundActive(isForegroundWindowActive: true, isAnyGameRunning: true, featureEnabled: true);
        Assert.False(svc.IsPolling);
        svc.SetForegroundActive(isForegroundWindowActive: true, isAnyGameRunning: false, featureEnabled: false);
        Assert.False(svc.IsPolling);
        svc.SetForegroundActive(isForegroundWindowActive: true, isAnyGameRunning: false, featureEnabled: true);
        Assert.False(svc.IsPolling); // Zero timer when no gamepad connected!

        // 2. Controller plugged in (WM_DEVICECHANGE) -> polling starts and reads battery + button edges
        reader.Connected = true;
        reader.Battery = new ControllerBatteryInfo(true, 0, ControllerBatteryLevel.Full, "Battery full");
        reader.State = new XInputGamepadState { Buttons = XInputControllerService.BtnA };
        svc.NotifyDeviceChange();
        Assert.True(svc.IsPolling);
        svc.PollOnce();

        Assert.True(svc.IsAnyControllerConnected);
        Assert.Equal("Battery full", svc.CurrentBattery.DisplayText);
        Assert.Single(received);
        Assert.Equal(GamepadAction.ConfirmA, received[0].Action);

        // Holding A does NOT re-trigger rising edge
        svc.PollOnce();
        Assert.Single(received);

        // 3. Stick within deadzone is ignored; pushing right triggers Right + repeats after 360ms
        reader.State = new XInputGamepadState { ThumbLX = 4000, ThumbLY = -3000 };
        svc.PollOnce();
        Assert.Single(received);

        reader.State = new XInputGamepadState { ThumbLX = 26000 };
        svc.PollOnce();
        Assert.Equal(2, received.Count);
        Assert.Equal(GamepadAction.Right, received[1].Action);
        Assert.False(received[1].IsRepeat);

        now = now.AddMilliseconds(400);
        svc.PollOnce();
        Assert.Equal(3, received.Count);
        Assert.Equal(GamepadAction.Right, received[2].Action);
        Assert.True(received[2].IsRepeat);

        // 4. Deep Tray Hibernation immediately pauses polling (0% CPU in tray!)
        svc.OnEnterTrayHibernation();
        Assert.False(svc.IsPolling);
        reader.State = new XInputGamepadState { Buttons = XInputControllerService.BtnB };
        svc.PollOnce();
        Assert.Equal(3, received.Count); // Ignored while hibernated!
    }

    [Fact]
    public void CouchModeViewModel_NavigatesCarousel_CyclesCategories_TriggersPlay_AndClearsOnExit()
    {
        var g1 = new GameCardViewModel(new Game { Id = "c1", Title = "Alpha", IsInstalled = true, IsFavorite = true, CompletionStatus = CompletionStatus.PlayingNow });
        var g2 = new GameCardViewModel(new Game { Id = "c2", Title = "Beta", IsInstalled = true, CompletionStatus = CompletionStatus.UpNext, PlayQueueOrder = 1 });
        var gArchived = new GameCardViewModel(new Game { Id = "c3", Title = "Archived", IsInstalled = true, IsArchived = true });

        var vm = new CouchModeViewModel();
        vm.Load([g1, g2, gArchived], new ControllerBatteryInfo(true, 0, ControllerBatteryLevel.Wired, "Wired"));

        Assert.Equal(2, vm.Games.Count); // Archived excluded
        Assert.True(vm.IsControllerConnected);
        Assert.Equal("Wired", vm.BatteryText);
        Assert.Equal("c1", vm.SelectedGame?.Id);

        // Navigate Right -> selects Beta
        vm.HandleGamepadAction(GamepadAction.Right);
        Assert.Equal("c2", vm.SelectedGame?.Id);

        // RB -> switches to PlayingNow tab -> only Alpha
        vm.HandleGamepadAction(GamepadAction.NextTabRB);
        Assert.Equal(CouchCategoryTab.PlayingNow, vm.ActiveTab);
        Assert.Single(vm.Games);
        Assert.Equal("c1", vm.SelectedGame?.Id);

        // Confirm A -> raises PlayRequested for Alpha
        GameCardViewModel? launched = null;
        vm.PlayRequested += (_, card) => launched = card;
        vm.HandleGamepadAction(GamepadAction.ConfirmA);
        Assert.Equal("c1", launched?.Id);

        // Back B -> raises ExitRequested, and Clear releases all references
        bool exited = false;
        vm.ExitRequested += (_, _) => exited = true;
        vm.HandleGamepadAction(GamepadAction.BackB);
        Assert.True(exited);

        vm.Clear();
        Assert.Empty(vm.Games);
        Assert.Null(vm.SelectedGame);
    }

    private sealed class FakeXInputReader : IXInputReader
    {
        public bool Connected { get; set; }
        public XInputGamepadState State { get; set; }
        public ControllerBatteryInfo? Battery { get; set; }

        public bool TryGetState(uint slotIndex, out XInputGamepadState state)
        {
            if (Connected && slotIndex == 0)
            {
                state = State;
                return true;
            }
            state = default;
            return false;
        }

        public ControllerBatteryInfo? TryGetBattery(uint slotIndex) =>
            Connected && slotIndex == 0 ? Battery : null;
    }
}
