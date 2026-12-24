using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.App.Services;

[StructLayout(LayoutKind.Sequential)]
public struct XInputGamepadState
{
    public ushort Buttons;
    public byte LeftTrigger;
    public byte RightTrigger;
    public short ThumbLX;
    public short ThumbLY;
    public short ThumbRX;
    public short ThumbRY;
}

public interface IXInputReader
{
    bool TryGetState(uint slotIndex, out XInputGamepadState state);
    ControllerBatteryInfo? TryGetBattery(uint slotIndex);
    /// <summary>Lets go of any open device while GameShelf is not listening.</summary>
    void Release() { }
}

/// <summary>Xbox-style pads in slots 0 to 3, then a PlayStation pad. Tools that make a PlayStation pad look like
/// an Xbox one keep priority, so one button press never counts twice.</summary>
internal sealed class ControllerReader(IXInputReader xinput) : IXInputReader
{
    public const uint PlayStationSlot = 4;
    private readonly PlayStationControllerReader _playStation = new();

    public bool TryGetState(uint slotIndex, out XInputGamepadState state) =>
        slotIndex == PlayStationSlot ? _playStation.TryGetState(out state) : xinput.TryGetState(slotIndex, out state);

    public ControllerBatteryInfo? TryGetBattery(uint slotIndex) =>
        slotIndex == PlayStationSlot ? _playStation.TryGetBattery((int)slotIndex) : xinput.TryGetBattery(slotIndex);

    public void Release() => _playStation.Release();
}

/// <summary>
/// Zero-dependency native XInput controller service (Feature 4).
/// Uses xinput1_4.dll with automatic fallback to xinput9_1_0.dll.
/// STRICT 0% IDLE CPU GUARANTEE: polls ONLY when a GameShelf window is foregrounded AND
/// no game is running AND controller navigation is enabled. Stops immediately on deactivate,
/// game launch, or Deep Tray Hibernation.
/// </summary>
public sealed class XInputControllerService : IXInputControllerService
{
    // XInput button bitmasks
    public const ushort BtnDpadUp = 0x0001;
    public const ushort BtnDpadDown = 0x0002;
    public const ushort BtnDpadLeft = 0x0004;
    public const ushort BtnDpadRight = 0x0008;
    public const ushort BtnStart = 0x0010;
    public const ushort BtnLeftShoulder = 0x0100;
    public const ushort BtnRightShoulder = 0x0200;
    public const ushort BtnA = 0x1000;
    public const ushort BtnB = 0x2000;
    public const ushort BtnX = 0x4000;
    public const ushort BtnY = 0x8000;

    private const short StickDeadzone = 11000;
    private static readonly TimeSpan InitialRepeatDelay = TimeSpan.FromMilliseconds(360);
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(135);
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromSeconds(15);

    private readonly IXInputReader _reader;
    private readonly Func<DateTime> _utcNow;
    private readonly bool _useDispatcherTimer;
    private DispatcherTimer? _pollTimer;

    private const uint SlotCount = 5; // Four XInput pads and one PlayStation pad.
    private readonly ushort[] _prevButtons = new ushort[SlotCount];
    private GamepadAction _heldDirection = GamepadAction.None;
    private DateTime _nextRepeatUtc = DateTime.MaxValue;
    private DateTime _lastBatteryPollUtc = DateTime.MinValue;
    private int _activeSlot = -1;
    private bool _shouldBeActive;
    private bool _disposed;

    public string ParticipantName => "XInputControllerService";
    public bool IsPolling { get; private set; }
    public bool IsAnyControllerConnected => _activeSlot >= 0;
    public ControllerBatteryInfo CurrentBattery { get; private set; } =
        new(false, -1, ControllerBatteryLevel.Unknown, "Disconnected");

    public event EventHandler<GamepadInputEventArgs>? InputReceived;
    public event EventHandler<ControllerBatteryInfo>? ConnectionOrBatteryChanged;

    public XInputControllerService(
        IXInputReader? reader = null,
        Func<DateTime>? utcNowProvider = null,
        bool useDispatcherTimer = true)
    {
        _reader = reader ?? new ControllerReader(new NativeXInputReader());
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _useDispatcherTimer = useDispatcherTimer;
    }

    public void SetForegroundActive(bool isForegroundWindowActive, bool isAnyGameRunning, bool featureEnabled)
    {
        if (_disposed) return;

        _shouldBeActive = isForegroundWindowActive && !isAnyGameRunning && featureEnabled;
        if (!_shouldBeActive)
        {
            PausePolling();
            return;
        }

        if (IsPolling) return;

        // Zero-CPU idle guard: probe XInput slots ONCE on activation / device change.
        // Never spin a 40ms timer when no controller is connected (XInputGetState on
        // disconnected slots triggers HID enumeration in xinput1_4.dll!).
        ProbeAndStartTimerIfConnected();
    }

    public void NotifyDeviceChange()
    {
        if (_disposed || !_shouldBeActive) return;
        if (!IsPolling)
        {
            ProbeAndStartTimerIfConnected();
        }
    }

    private void ProbeAndStartTimerIfConnected()
    {
        int foundSlot = -1;
        for (uint slot = 0; slot < SlotCount; slot++)
        {
            if (_reader.TryGetState(slot, out _))
            {
                foundSlot = (int)slot;
                break;
            }
        }

        if (foundSlot < 0)
        {
            if (_activeSlot >= 0)
            {
                _activeSlot = -1;
                CurrentBattery = new ControllerBatteryInfo(false, -1, ControllerBatteryLevel.Unknown, "Disconnected");
                ConnectionOrBatteryChanged?.Invoke(this, CurrentBattery);
            }
            return;
        }

        IsPolling = true;
        ResetInputState();

        if (_useDispatcherTimer && Application.Current?.Dispatcher is not null)
        {
            _pollTimer ??= new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(40)
            };
            _pollTimer.Tick -= OnPollTick;
            _pollTimer.Tick += OnPollTick;
            _pollTimer.Start();
        }
    }

    public void PausePolling()
    {
        IsPolling = false;
        if (_pollTimer is not null)
        {
            _pollTimer.Stop();
            _pollTimer.Tick -= OnPollTick;
        }
        _reader.Release();
        ResetInputState();
    }

    public void OnEnterTrayHibernation()
    {
        _shouldBeActive = false;
        PausePolling();
    }

    public void OnExitTrayHibernation()
    {
        // Polling resumes only when SetForegroundActive(true, ...) is called by an active window.
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (!IsPolling || _disposed) return;
        PollOnce();
    }

    /// <summary>Executes a single deterministic XInput poll step (also directly callable by unit tests).</summary>
    public void PollOnce()
    {
        if (_disposed || !IsPolling) return;

        var now = _utcNow();
        int connectedSlot = -1;
        XInputGamepadState activeState = default;

        // Stay with the pad in use. Asking about empty XInput slots every 40 ms is what makes idle polling expensive.
        if (_activeSlot >= 0 && _reader.TryGetState((uint)_activeSlot, out var current))
        {
            connectedSlot = _activeSlot;
            activeState = current;
        }
        else
        {
            Array.Clear(_prevButtons);
            for (uint slot = 0; slot < SlotCount && connectedSlot < 0; slot++)
            {
                if (!_reader.TryGetState(slot, out activeState)) continue;
                connectedSlot = (int)slot;
            }
        }

        bool connectionChanged = connectedSlot != _activeSlot;
        _activeSlot = connectedSlot;

        if (connectedSlot < 0)
        {
            _heldDirection = GamepadAction.None;
            // Immediately stop the 40ms timer when the controller is unplugged (0% CPU until WM_DEVICECHANGE)
            PausePolling();
            if (connectionChanged)
            {
                CurrentBattery = new ControllerBatteryInfo(false, -1, ControllerBatteryLevel.Unknown, "Disconnected");
                ConnectionOrBatteryChanged?.Invoke(this, CurrentBattery);
            }
            return;
        }

        if (connectionChanged || (now - _lastBatteryPollUtc) >= BatteryPollInterval)
        {
            _lastBatteryPollUtc = now;
            var battery = _reader.TryGetBattery((uint)connectedSlot)
                ?? new ControllerBatteryInfo(true, connectedSlot, ControllerBatteryLevel.Unknown, "Controller");
            if (battery != CurrentBattery)
            {
                CurrentBattery = battery;
                ConnectionOrBatteryChanged?.Invoke(this, CurrentBattery);
            }
        }

        ushort prev = _prevButtons[connectedSlot];
        ushort cur = activeState.Buttons;
        ushort newlyPressed = (ushort)(cur & ~prev);
        _prevButtons[connectedSlot] = cur;

        // 1. Face & shoulder buttons (strict rising edge)
        if ((newlyPressed & BtnA) != 0) Raise(GamepadAction.ConfirmA, connectedSlot, false);
        else if ((newlyPressed & BtnB) != 0) Raise(GamepadAction.BackB, connectedSlot, false);
        else if ((newlyPressed & BtnX) != 0) Raise(GamepadAction.DetailsOrFavoriteX, connectedSlot, false);
        else if ((newlyPressed & BtnY) != 0) Raise(GamepadAction.SearchOrFitY, connectedSlot, false);
        else if ((newlyPressed & BtnLeftShoulder) != 0) Raise(GamepadAction.PrevTabLB, connectedSlot, false);
        else if ((newlyPressed & BtnRightShoulder) != 0) Raise(GamepadAction.NextTabRB, connectedSlot, false);
        else if ((newlyPressed & BtnStart) != 0) Raise(GamepadAction.QuickPlayStart, connectedSlot, false);

        // 2. D-Pad + Left Analog Stick with deadzone & clean auto-repeat
        GamepadAction dir = ResolveDirection(activeState);
        if (dir == GamepadAction.None)
        {
            _heldDirection = GamepadAction.None;
            _nextRepeatUtc = DateTime.MaxValue;
        }
        else if (dir != _heldDirection)
        {
            _heldDirection = dir;
            _nextRepeatUtc = now + InitialRepeatDelay;
            Raise(dir, connectedSlot, isRepeat: false);
        }
        else if (now >= _nextRepeatUtc)
        {
            _nextRepeatUtc = now + RepeatInterval;
            Raise(dir, connectedSlot, isRepeat: true);
        }
    }

    private static GamepadAction ResolveDirection(XInputGamepadState s)
    {
        if ((s.Buttons & BtnDpadUp) != 0) return GamepadAction.Up;
        if ((s.Buttons & BtnDpadDown) != 0) return GamepadAction.Down;
        if ((s.Buttons & BtnDpadLeft) != 0) return GamepadAction.Left;
        if ((s.Buttons & BtnDpadRight) != 0) return GamepadAction.Right;

        int lx = s.ThumbLX;
        int ly = s.ThumbLY;
        if (Math.Abs(lx) < StickDeadzone && Math.Abs(ly) < StickDeadzone)
        {
            return GamepadAction.None;
        }

        if (Math.Abs(lx) >= Math.Abs(ly))
        {
            return lx > 0 ? GamepadAction.Right : GamepadAction.Left;
        }
        return ly > 0 ? GamepadAction.Up : GamepadAction.Down;
    }

    private void Raise(GamepadAction action, int slot, bool isRepeat)
    {
        InputReceived?.Invoke(this, new GamepadInputEventArgs
        {
            Action = action,
            ControllerSlot = slot,
            IsRepeat = isRepeat
        });
    }

    private void ResetInputState()
    {
        Array.Clear(_prevButtons);
        _heldDirection = GamepadAction.None;
        _nextRepeatUtc = DateTime.MaxValue;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PausePolling();
        _pollTimer = null;
    }

    private sealed class NativeXInputReader : IXInputReader
    {
        private const uint ErrorSuccess = 0;
        private const byte BatteryDevTypeGamepad = 0x00;
        private const byte BatteryTypeWired = 0x01;
        private const byte BatteryTypeDisconnected = 0x00;

        private bool _useFallback910;
        private bool _nativeUnavailable;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeXInputState
        {
            public uint PacketNumber;
            public XInputGamepadState Gamepad;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeBatteryInfo
        {
            public byte BatteryType;
            public byte BatteryLevel;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInput14GetState(uint dwUserIndex, out NativeXInputState pState);

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInput14GetBatteryInformation(uint dwUserIndex, byte devType, out NativeBatteryInfo pBatteryInfo);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInput910GetState(uint dwUserIndex, out NativeXInputState pState);

        public bool TryGetState(uint slotIndex, out XInputGamepadState state)
        {
            state = default;
            if (_nativeUnavailable) return false;

            if (!_useFallback910)
            {
                try
                {
                    if (XInput14GetState(slotIndex, out var native) == ErrorSuccess)
                    {
                        state = native.Gamepad;
                        return true;
                    }
                    return false;
                }
                catch (DllNotFoundException)
                {
                    _useFallback910 = true;
                }
                catch (EntryPointNotFoundException)
                {
                    _useFallback910 = true;
                }
                catch
                {
                    return false;
                }
            }

            try
            {
                if (XInput910GetState(slotIndex, out var native) == ErrorSuccess)
                {
                    state = native.Gamepad;
                    return true;
                }
                return false;
            }
            catch (DllNotFoundException)
            {
                _nativeUnavailable = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        public ControllerBatteryInfo? TryGetBattery(uint slotIndex)
        {
            if (_nativeUnavailable || _useFallback910)
            {
                return new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Unknown, "Controller");
            }

            try
            {
                if (XInput14GetBatteryInformation(slotIndex, BatteryDevTypeGamepad, out var info) != ErrorSuccess)
                {
                    return new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Unknown, "Controller");
                }

                if (info.BatteryType == BatteryTypeDisconnected)
                {
                    return new ControllerBatteryInfo(false, (int)slotIndex, ControllerBatteryLevel.Unknown, "Disconnected");
                }

                if (info.BatteryType == BatteryTypeWired)
                {
                    return new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Wired, "Wired");
                }

                return info.BatteryLevel switch
                {
                    0 => new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Empty, "Battery empty"),
                    1 => new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Low, "Battery low"),
                    2 => new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Medium, "Battery medium"),
                    3 => new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Full, "Battery full"),
                    _ => new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Unknown, "Controller")
                };
            }
            catch
            {
                return new ControllerBatteryInfo(true, (int)slotIndex, ControllerBatteryLevel.Unknown, "Controller");
            }
        }
    }
}
