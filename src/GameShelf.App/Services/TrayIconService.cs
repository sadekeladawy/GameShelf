using System.IO;
using System.Runtime.InteropServices;

namespace GameShelf.App.Services;

/// <summary>
/// Lightweight native Win32 system tray icon (Shell_NotifyIconW + native Win32 popup menu).
/// Requires no Windows Forms dependency, uses zero background threads or polling timers,
/// automatically survives Explorer restarts (TaskbarCreated), and cleans up on exit.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    public const int WmTrayIcon = 0x8000 + 0x140; // WM_APP + 0x140

    private const int NimAdd = 0x00000000;
    private const int NimModify = 0x00000001;
    private const int NimDelete = 0x00000002;

    private const int NifMessage = 0x00000001;
    private const int NifIcon = 0x00000002;
    private const int NifTip = 0x00000004;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int WmNull = 0x0000;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmBottomAlign = 0x0020;

    public const uint CmdOpen = 1001;
    public const uint CmdQuickLaunch = 1002;
    public const uint CmdRescan = 1003;
    public const uint CmdExit = 1004;
    public const uint CmdPlayRecent = 1005;

    private static readonly IntPtr IdiApplication = new(32512);
    private static readonly uint WmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int dwMessage, ref NotifyIconDataW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    private readonly Func<int, IntPtr, uint, IntPtr, string, bool>? _notifyIconTransport;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _isAdded;
    private string _quickLaunchShortcutHint = "Ctrl + Alt + G";
    private string? _quickPlayGameId;
    private string? _quickPlayGameTitle;

    public TrayIconService(Func<int, IntPtr, uint, IntPtr, string, bool>? notifyIconTransport = null)
    {
        _notifyIconTransport = notifyIconTransport;
    }

    public static bool HasSystemTrayShell => FindWindowW("Shell_TrayWnd", null) != IntPtr.Zero;
    public bool IsVisible => _isAdded;
    public bool IsAttached => _hwnd != IntPtr.Zero;
    public bool HasIconHandle => _hIcon != IntPtr.Zero;
    public int AttachAttemptCount { get; private set; }

    public event EventHandler? OpenRequested;
    public event EventHandler? QuickLaunchRequested;
    public event EventHandler<string>? PlayGameRequested;
    public event EventHandler? RescanRequested;
    public event EventHandler? ExitRequested;

    public void UpdateQuickPlayGame(string? gameId, string? gameTitle)
    {
        _quickPlayGameId = string.IsNullOrWhiteSpace(gameId) ? null : gameId;
        _quickPlayGameTitle = string.IsNullOrWhiteSpace(gameTitle) ? null : gameTitle.Trim();
    }

    public void Attach(IntPtr hwnd, string? quickLaunchShortcutHint = null)
    {
        if (hwnd == IntPtr.Zero) return;
        _hwnd = hwnd;
        AttachAttemptCount++;
        if (!string.IsNullOrWhiteSpace(quickLaunchShortcutHint))
        {
            _quickLaunchShortcutHint = quickLaunchShortcutHint;
        }

        EnsureIconLoaded();
        AddIconInternal();
    }

    public void UpdateQuickLaunchHint(string shortcutLabel)
    {
        if (!string.IsNullOrWhiteSpace(shortcutLabel))
        {
            _quickLaunchShortcutHint = shortcutLabel;
        }

        if (_isAdded && _hwnd != IntPtr.Zero)
        {
            _ = SendNotifyIcon(NimModify, $"GameShelf · Quick launch ({_quickLaunchShortcutHint})");
        }
    }

    public bool ProcessWndProc(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (WmTaskbarCreated != 0 && (uint)msg == WmTaskbarCreated && _hwnd != IntPtr.Zero)
        {
            _isAdded = false;
            AddIconInternal();
            return false;
        }

        if (msg != WmTrayIcon)
        {
            return false;
        }

        int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
        switch (mouseMsg)
        {
            case WmLButtonDblClk:
            case WmLButtonUp:
                OpenRequested?.Invoke(this, EventArgs.Empty);
                return true;

            case WmRButtonUp:
            case WmContextMenu:
                ShowContextMenu();
                return true;
        }

        return false;
    }

    /// <summary>
    /// Drops cached bitmaps and trims process working set when the main window hides to the tray.
    /// </summary>
    public static void TrimMemoryForTray(ImageCacheService? imageCache)
    {
        try
        {
            imageCache?.Clear();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            TrimProcessWorkingSet();
        }
        catch { }
    }

    public static void TrimProcessWorkingSet()
    {
        try
        {
            _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch { }
    }

    private void ShowContextMenu()
    {
        if (_hwnd == IntPtr.Zero) return;

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(menu, MfString, new UIntPtr(CmdOpen), "Open GameShelf");
            AppendMenuW(menu, MfString, new UIntPtr(CmdQuickLaunch), $"Quick launch\t{_quickLaunchShortcutHint}");
            if (!string.IsNullOrWhiteSpace(_quickPlayGameId) && !string.IsNullOrWhiteSpace(_quickPlayGameTitle))
            {
                string label = _quickPlayGameTitle.Length > 34
                    ? _quickPlayGameTitle[..33] + "…"
                    : _quickPlayGameTitle;
                AppendMenuW(menu, MfString, new UIntPtr(CmdPlayRecent), $"Play {label}");
            }
            AppendMenuW(menu, MfString, new UIntPtr(CmdRescan), "Rescan library");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, new UIntPtr(CmdExit), "Exit");

            _ = SetMenuDefaultItem(menu, CmdOpen, 0);

            GetCursorPos(out var pt);
            _ = SetForegroundWindow(_hwnd);
            uint selected = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd | TpmBottomAlign, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            _ = PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            ExecuteMenuCommand(selected);
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    public void ExecuteMenuCommand(uint commandId)
    {
        switch (commandId)
        {
            case CmdOpen:
                OpenRequested?.Invoke(this, EventArgs.Empty);
                break;
            case CmdQuickLaunch:
                QuickLaunchRequested?.Invoke(this, EventArgs.Empty);
                break;
            case CmdPlayRecent:
                if (!string.IsNullOrWhiteSpace(_quickPlayGameId))
                {
                    PlayGameRequested?.Invoke(this, _quickPlayGameId);
                }
                break;
            case CmdRescan:
                RescanRequested?.Invoke(this, EventArgs.Empty);
                break;
            case CmdExit:
                ExitRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void EnsureIconLoaded()
    {
        if (_hIcon != IntPtr.Zero) return;

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var small = new IntPtr[1];
                if (ExtractIconExW(exePath, 0, null, small, 1) > 0 && small[0] != IntPtr.Zero)
                {
                    _hIcon = small[0];
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch { }

        _hIcon = LoadIcon(IntPtr.Zero, IdiApplication);
        _ownsIcon = false;
    }

    private void AddIconInternal()
    {
        if (_hwnd == IntPtr.Zero || _isAdded) return;

        string tip = $"GameShelf · Quick launch ({_quickLaunchShortcutHint})";
        _isAdded = SendNotifyIcon(NimAdd, tip) || SendNotifyIcon(NimModify, tip);
    }

    private bool SendNotifyIcon(int message, string tooltip)
    {
        string safeTip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        if (_notifyIconTransport is not null)
        {
            return _notifyIconTransport(message, _hwnd, (uint)WmTrayIcon, _hIcon, safeTip);
        }

        var data = BuildData(safeTip);
        return Shell_NotifyIconW(message, ref data);
    }

    private NotifyIconDataW BuildData(string tooltip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmTrayIcon,
        hIcon = _hIcon,
        szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip
    };

    public void Remove()
    {
        if (_isAdded && _hwnd != IntPtr.Zero)
        {
            try
            {
                _ = SendNotifyIcon(NimDelete, string.Empty);
            }
            catch { }
        }
        _isAdded = false;
    }

    public void Dispose()
    {
        Remove();
        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            try { _ = DestroyIcon(_hIcon); } catch { }
        }
        _hIcon = IntPtr.Zero;
        _ownsIcon = false;
        _hwnd = IntPtr.Zero;
    }
}
