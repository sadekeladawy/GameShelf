using System.Runtime.InteropServices;
using System.Windows.Input;

namespace GameShelf.App.Services;

/// <summary>
/// Event-driven Win32 global hotkey registration via RegisterHotKey / UnregisterHotKey on the main window HWND.
/// Zero low-level keyboard hooks, zero polling, and automatic fullscreen-exclusive Direct3D guard.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    public const int WmHotKey = 0x0312;
    public const int HotkeyId = 0x4753; // "GS" (Quick Launch)
    public const int CouchModeHotkeyId = 0x4754; // "GT" (Couch Mode)
    public const int CompanionPopoutHotkeyId = 0x4755; // "GU" (Companion Pop-Out)

    public const int ModAlt = 0x0001;
    public const int ModControl = 0x0002;
    public const int ModShift = 0x0004;
    public const int ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const int QunsRunningD3dFullScreen = 3;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    private IntPtr _hwnd;
    private bool _isRegistered;
    private bool _enabled = true;
    private int _modifiers = ModControl | ModAlt;
    private int _virtualKey = 0x47; // 'G'

    private bool _isCouchRegistered;
    private bool _couchEnabled = true;
    private int _couchModifiers = ModControl | ModAlt;
    private int _couchVirtualKey = 0x43; // 'C'

    private bool _isCompanionRegistered;
    private bool _companionEnabled = true;
    private int _companionModifiers = ModControl | ModAlt;
    private int _companionVirtualKey = 0x57; // 'W'

    public bool IsRegistered => _isRegistered;
    public bool IsCouchModeRegistered => _isCouchRegistered;
    public bool IsCompanionPopoutRegistered => _isCompanionRegistered;
    public string? LastErrorMessage { get; private set; }
    public string CurrentDisplayText => FormatHotkey(_modifiers, _virtualKey);
    public string CurrentCouchModeDisplayText => FormatHotkey(_couchModifiers, _couchVirtualKey);
    public string CurrentCompanionPopoutDisplayText => FormatHotkey(_companionModifiers, _companionVirtualKey);

    public event EventHandler? HotkeyPressed;
    public event EventHandler? CouchModeHotkeyPressed;
    public event EventHandler? CompanionPopoutHotkeyPressed;
    public event EventHandler? StatusChanged;

    public void Attach(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        _hwnd = hwnd;
        ApplySettings(_enabled, _modifiers, _virtualKey);
        ApplyCouchModeSettings(_couchEnabled, _couchModifiers, _couchVirtualKey);
        ApplyCompanionPopoutSettings(_companionEnabled, _companionModifiers, _companionVirtualKey);
    }

    public void Detach()
    {
        UnregisterInternal();
        UnregisterCouchInternal();
        UnregisterCompanionInternal();
        _hwnd = IntPtr.Zero;
    }

    public bool ApplyCompanionPopoutSettings(bool enabled, int modifiers, int virtualKey)
    {
        _companionEnabled = enabled;
        _companionModifiers = modifiers;
        _companionVirtualKey = virtualKey;

        UnregisterCompanionInternal();
        if (!enabled || _hwnd == IntPtr.Zero) return true;
        if (virtualKey <= 0 || (modifiers == 0 && !IsFunctionVirtualKey(virtualKey))) return false;

        uint fsMods = ((uint)modifiers & 0x000F) | ModNoRepeat;
        if (RegisterHotKey(_hwnd, CompanionPopoutHotkeyId, fsMods, (uint)virtualKey))
        {
            _isCompanionRegistered = true;
            return true;
        }
        return false;
    }

    public bool ApplyCouchModeSettings(bool enabled, int modifiers, int virtualKey)
    {
        _couchEnabled = enabled;
        _couchModifiers = modifiers;
        _couchVirtualKey = virtualKey;

        UnregisterCouchInternal();
        if (!enabled || _hwnd == IntPtr.Zero) return true;
        if (virtualKey <= 0 || (modifiers == 0 && !IsFunctionVirtualKey(virtualKey))) return false;

        uint fsMods = ((uint)modifiers & 0x000F) | ModNoRepeat;
        if (RegisterHotKey(_hwnd, CouchModeHotkeyId, fsMods, (uint)virtualKey))
        {
            _isCouchRegistered = true;
            return true;
        }
        return false;
    }

    public bool ApplySettings(bool enabled, int modifiers, int virtualKey)
    {
        _enabled = enabled;
        _modifiers = modifiers;
        _virtualKey = virtualKey;

        UnregisterInternal();
        LastErrorMessage = null;

        if (!enabled)
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (_hwnd == IntPtr.Zero)
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (virtualKey <= 0 || (modifiers == 0 && !IsFunctionVirtualKey(virtualKey)))
        {
            LastErrorMessage = "Choose a shortcut that includes Ctrl, Alt, Shift, Win, or a Function key.";
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        uint fsMods = ((uint)modifiers & 0x000F) | ModNoRepeat;
        if (RegisterHotKey(_hwnd, HotkeyId, fsMods, (uint)virtualKey))
        {
            _isRegistered = true;
            LastErrorMessage = null;
            StatusChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        int win32Error = Marshal.GetLastWin32Error();
        string label = FormatHotkey(modifiers, virtualKey);
        LastErrorMessage = win32Error == ErrorHotkeyAlreadyRegistered
            ? $"Shortcut {label} is already in use by another application or Windows."
            : $"Could not register {label} (Win32 error {win32Error}).";

        StatusChanged?.Invoke(this, EventArgs.Empty);
        return false;
    }

    public bool ProcessWndProc(int msg, IntPtr wParam)
    {
        if (msg != WmHotKey)
        {
            return false;
        }

        int id = wParam.ToInt32();
        if (id != HotkeyId && id != CouchModeHotkeyId && id != CompanionPopoutHotkeyId)
        {
            return false;
        }

        // Respect fullscreen exclusive D3D games: never hijack focus when a fullscreen exclusive game is active
        if (IsFullscreenExclusiveGameActive())
        {
            return true;
        }

        if (id == HotkeyId)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
        }
        else if (id == CouchModeHotkeyId)
        {
            CouchModeHotkeyPressed?.Invoke(this, EventArgs.Empty);
        }
        else if (id == CompanionPopoutHotkeyId)
        {
            CompanionPopoutHotkeyPressed?.Invoke(this, EventArgs.Empty);
        }
        return true;
    }

    public static bool IsFullscreenExclusiveGameActive()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                return state == QunsRunningD3dFullScreen;
            }
        }
        catch { }

        return false;
    }

    public static string FormatHotkey(int modifiers, int virtualKey)
    {
        var parts = new List<string>(4);
        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");

        if (virtualKey > 0)
        {
            parts.Add(FormatVirtualKey(virtualKey));
        }

        return parts.Count > 0 ? string.Join(" + ", parts) : "Not set";
    }

    public static bool TryConvertWpfKey(
        Key key,
        ModifierKeys modifiers,
        out int win32Modifiers,
        out int virtualKey,
        out string? validationError)
    {
        win32Modifiers = 0;
        virtualKey = 0;
        validationError = null;

        if (key == Key.System)
        {
            return false;
        }

        // Ignore bare modifier keys while recording
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.DeadCharProcessed or Key.ImeProcessed or Key.None)
        {
            return false;
        }

        if ((modifiers & ModifierKeys.Control) != 0) win32Modifiers |= ModControl;
        if ((modifiers & ModifierKeys.Alt) != 0) win32Modifiers |= ModAlt;
        if ((modifiers & ModifierKeys.Shift) != 0) win32Modifiers |= ModShift;
        if ((modifiers & ModifierKeys.Windows) != 0) win32Modifiers |= ModWin;

        virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0)
        {
            validationError = "Unsupported key. Try a letter, number, Space, or Function key.";
            return false;
        }

        if (win32Modifiers == 0 && !IsFunctionVirtualKey(virtualKey))
        {
            validationError = "Include Ctrl, Alt, Shift, or Win (or use F1–F24) so normal typing isn't interrupted.";
            return false;
        }

        return true;
    }

    private static bool IsFunctionVirtualKey(int vk) => vk is >= 0x70 and <= 0x87; // VK_F1..VK_F24

    private static string FormatVirtualKey(int vk)
    {
        if (vk is >= 0x41 and <= 0x5A) return ((char)vk).ToString(); // A-Z
        if (vk is >= 0x30 and <= 0x39) return ((char)vk).ToString(); // 0-9
        if (vk is >= 0x70 and <= 0x87) return $"F{vk - 0x6F}";        // F1-F24

        return vk switch
        {
            0x20 => "Space",
            0x09 => "Tab",
            0x0D => "Enter",
            0xC0 => "`",
            0xBD => "-",
            0xBB => "=",
            0xDB => "[",
            0xDD => "]",
            0xDC => "\\",
            0xBA => ";",
            0xDE => "'",
            0xBC => ",",
            0xBE => ".",
            0xBF => "/",
            _ => KeyInterop.KeyFromVirtualKey(vk).ToString()
        };
    }

    private void UnregisterInternal()
    {
        if (_isRegistered && _hwnd != IntPtr.Zero)
        {
            try { _ = UnregisterHotKey(_hwnd, HotkeyId); } catch { }
        }
        _isRegistered = false;
    }

    private void UnregisterCouchInternal()
    {
        if (_isCouchRegistered && _hwnd != IntPtr.Zero)
        {
            try { _ = UnregisterHotKey(_hwnd, CouchModeHotkeyId); } catch { }
        }
        _isCouchRegistered = false;
    }

    private void UnregisterCompanionInternal()
    {
        if (_isCompanionRegistered && _hwnd != IntPtr.Zero)
        {
            try { _ = UnregisterHotKey(_hwnd, CompanionPopoutHotkeyId); } catch { }
        }
        _isCompanionRegistered = false;
    }

    public void Dispose() => Detach();
}
