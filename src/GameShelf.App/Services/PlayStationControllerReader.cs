using System.IO;
using System.Runtime.InteropServices;
using GameShelf.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace GameShelf.App.Services;

/// <summary>Turns DualShock 4 and DualSense input reports into the same button layout as an Xbox pad.</summary>
public static class PlayStationReport
{
    private const int UsbReportLength = 64;

    public static bool IsSupported(ushort vendor, ushort product) =>
        vendor == 0x054C && product is 0x05C4 or 0x09CC or 0x0BA0 or 0x0CE6 or 0x0DF2;

    public static bool IsDualSense(ushort product) => product is 0x0CE6 or 0x0DF2;

    /// <param name="maxReportLength">Longest report the device declares: 64 over USB, more over Bluetooth.</param>
    public static bool TryParse(
        ReadOnlySpan<byte> report,
        bool dualSense,
        int maxReportLength,
        out XInputGamepadState state,
        out ControllerBatteryLevel battery)
    {
        state = default;
        battery = ControllerBatteryLevel.Unknown;
        if (report.Length < 10) return false;

        bool usb = maxReportLength <= UsbReportLength;
        int sticks, buttons, status = -1;
        switch (report[0])
        {
            // Bluetooth pads start in a short, DualShock-style report with no battery field.
            case 0x01 when !dualSense || !usb: sticks = 1; buttons = 5; status = !dualSense && usb ? 30 : -1; break;
            case 0x01: sticks = 1; buttons = 8; status = 53; break;
            // Full Bluetooth reports, sent when another app such as Steam has switched the pad over.
            case 0x31 when dualSense: sticks = 2; buttons = 9; status = 54; break;
            case 0x11 when !dualSense: sticks = 3; buttons = 7; status = 32; break;
            default: return false;
        }
        if (report.Length < buttons + 2) return false;

        byte face = report[buttons], shoulder = report[buttons + 1];
        ushort pressed = (face & 0x0F) switch
        {
            0 => XInputControllerService.BtnDpadUp,
            1 => XInputControllerService.BtnDpadUp | XInputControllerService.BtnDpadRight,
            2 => XInputControllerService.BtnDpadRight,
            3 => XInputControllerService.BtnDpadRight | XInputControllerService.BtnDpadDown,
            4 => XInputControllerService.BtnDpadDown,
            5 => XInputControllerService.BtnDpadDown | XInputControllerService.BtnDpadLeft,
            6 => XInputControllerService.BtnDpadLeft,
            7 => XInputControllerService.BtnDpadLeft | XInputControllerService.BtnDpadUp,
            _ => 0
        };
        if ((face & 0x10) != 0) pressed |= XInputControllerService.BtnX;              // Square
        if ((face & 0x20) != 0) pressed |= XInputControllerService.BtnA;              // Cross
        if ((face & 0x40) != 0) pressed |= XInputControllerService.BtnB;              // Circle
        if ((face & 0x80) != 0) pressed |= XInputControllerService.BtnY;              // Triangle
        if ((shoulder & 0x01) != 0) pressed |= XInputControllerService.BtnLeftShoulder;
        if ((shoulder & 0x02) != 0) pressed |= XInputControllerService.BtnRightShoulder;
        if ((shoulder & 0x20) != 0) pressed |= XInputControllerService.BtnStart;      // Options

        state = new XInputGamepadState
        {
            Buttons = pressed,
            ThumbLX = Axis(report[sticks]),
            ThumbLY = (short)-Axis(report[sticks + 1]),
            ThumbRX = Axis(report[sticks + 2]),
            ThumbRY = (short)-Axis(report[sticks + 3])
        };
        if (status > 0 && report.Length > status) battery = Battery(report[status], dualSense);
        return true;
    }

    // PlayStation sticks rest at 128 and count down as they move up.
    private static short Axis(byte value) => (short)Math.Clamp((value - 128) * 257, -32767, 32767);

    private static ControllerBatteryLevel Battery(byte status, bool dualSense)
    {
        int level = status & 0x0F;
        bool powered = dualSense ? (status >> 4) is 1 or 2 : (status & 0x10) != 0;
        if (powered) return ControllerBatteryLevel.Wired;
        return level switch
        {
            0 => ControllerBatteryLevel.Empty,
            <= 3 => ControllerBatteryLevel.Low,
            <= 7 => ControllerBatteryLevel.Medium,
            _ => ControllerBatteryLevel.Full
        };
    }
}

/// <summary>
/// Reads a PlayStation pad straight from Windows' HID layer. It only listens: nothing is ever written to the pad.
/// A read loop keeps the newest state while GameShelf is polling, and Release stops it and closes the device.
/// </summary>
public sealed class PlayStationControllerReader : IDisposable
{
    private static readonly TimeSpan FirstReportTimeout = TimeSpan.FromMilliseconds(80);
    private const long SilenceMs = 2000;

    private Connection? _connection;

    public bool TryGetState(out XInputGamepadState state)
    {
        state = default;
        if (_connection is null && !TryOpen()) return false;
        if (_connection!.TryRead(out state)) return true;
        Release(); // Unplugged or switched off.
        return false;
    }

    public ControllerBatteryInfo? TryGetBattery(int slot) => _connection is not { } pad ? null : new(true, slot, pad.Battery, pad.Battery switch
    {
        ControllerBatteryLevel.Wired => "Charging",
        ControllerBatteryLevel.Empty => "Battery empty",
        ControllerBatteryLevel.Low => "Battery low",
        ControllerBatteryLevel.Medium => "Battery medium",
        ControllerBatteryLevel.Full => "Battery full",
        _ => pad.DualSense ? "DualSense" : "DualShock 4"
    })
    { IsPlayStation = true };

    private bool TryOpen()
    {
        foreach (var path in FindPaths())
        {
            var handle = CreateFileW(path, GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, FlagOverlapped, IntPtr.Zero);
            var attributes = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
            if (handle.IsInvalid || !HidD_GetAttributes(handle, ref attributes) ||
                !PlayStationReport.IsSupported(attributes.Vendor, attributes.Product) ||
                GamepadReportLength(handle) is not (> 0 and var reportLength))
            {
                handle.Dispose();
                continue;
            }

            var stream = new FileStream(handle, FileAccess.Read, bufferSize: 0, isAsync: true);
            var connection = new Connection(stream, PlayStationReport.IsDualSense(attributes.Product), reportLength);
            if (connection.WaitUntilReady(FirstReportTimeout))
            {
                _connection = connection;
                return true;
            }
            connection.Dispose();
        }
        return false;
    }

    public void Release()
    {
        _connection?.Dispose();
        _connection = null;
    }

    public void Dispose() => Release();

    /// <summary>One open pad. <paramref name="maxReportLength"/> is 64 over USB and more over Bluetooth.</summary>
    internal sealed class Connection : IDisposable
    {
        private readonly Stream _stream;
        private readonly int _reportLength;
        private readonly CancellationTokenSource _cancel = new();
        private readonly TaskCompletionSource _firstReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private readonly Task _loop;
        private XInputGamepadState _state;
        private ControllerBatteryLevel _battery = ControllerBatteryLevel.Unknown;
        private long _lastReportAt = Environment.TickCount64;

        public Connection(Stream stream, bool dualSense, int maxReportLength)
        {
            _stream = stream;
            DualSense = dualSense;
            _reportLength = maxReportLength;
            _loop = Task.Run(ReadLoopAsync);
        }

        public bool DualSense { get; }
        public ControllerBatteryLevel Battery { get { lock (_gate) return _battery; } }

        // Over USB a pad reports constantly, so silence means it is gone. Over Bluetooth an idle pad may stay quiet.
        private bool SilenceMeansGone => _reportLength <= 64;

        public bool WaitUntilReady(TimeSpan timeout)
        {
            Task.WhenAny(_firstReport.Task, _loop).Wait(timeout);
            return !_loop.IsCompleted && (_firstReport.Task.IsCompleted || !SilenceMeansGone);
        }

        public bool TryRead(out XInputGamepadState state)
        {
            state = default;
            if (_loop.IsCompleted) return false;
            lock (_gate)
            {
                bool silent = Environment.TickCount64 - _lastReportAt > SilenceMs;
                if (silent && SilenceMeansGone) return false;
                // A quiet pad reads as untouched, so losing the signal mid-press cannot keep scrolling forever.
                if (!silent) state = _state;
                return true;
            }
        }

        private async Task ReadLoopAsync()
        {
            var buffer = new byte[_reportLength];
            try
            {
                for (int length; (length = await _stream.ReadAsync(buffer, _cancel.Token).ConfigureAwait(false)) > 0;)
                {
                    if (!PlayStationReport.TryParse(buffer.AsSpan(0, length), DualSense, _reportLength, out var state, out var battery)) continue;
                    lock (_gate)
                    {
                        _state = state;
                        _battery = battery;
                        _lastReportAt = Environment.TickCount64;
                    }
                    _firstReport.TrySetResult();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            _cancel.Cancel();
            _stream.Dispose();
        }
    }

    private static List<string> FindPaths()
    {
        HidD_GetHidGuid(out var hid);
        if (CM_Get_Device_Interface_List_SizeW(out uint length, ref hid, null, 0) != 0 || length <= 1) return [];
        var buffer = new char[length];
        if (CM_Get_Device_Interface_ListW(ref hid, null, buffer, length, 0) != 0) return [];
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(static p => p.Contains("054c", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static int GamepadReportLength(SafeFileHandle handle)
    {
        if (!HidD_GetPreparsedData(handle, out var data)) return 0;
        try
        {
            var caps = new ushort[32]; // HIDP_CAPS: usage, usage page, input report length, ...
            const int success = 0x00110000;
            return HidP_GetCaps(data, caps) == success && caps[0] == 5 && caps[1] == 1 ? caps[2] : 0;
        }
        finally { HidD_FreePreparsedData(data); }
    }

    private const uint GenericRead = 0x80000000, ShareReadWrite = 3, OpenExisting = 3, FlagOverlapped = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        public int Size;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_GetAttributes(SafeFileHandle device, ref HidAttributes attributes);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClass, string? deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? deviceId, [Out] char[] buffer, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
