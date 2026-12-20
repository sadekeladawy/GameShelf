using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

public partial class QuickLaunchWindow : Window
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int MdtEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HwndBottom = new(1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpHideWindow = 0x0080;

    private readonly QuickLaunchViewModel _viewModel;
    private readonly AmbientColorController _ambientController = new();
    private IntPtr _previousForegroundHwnd;
    private bool _isShowingOverlay;
    private bool _isClosingOrOpening;
    private DateTime _openedAtUtc;

    public QuickLaunchViewModel ViewModel => _viewModel;
    public AmbientColorController AmbientController => _ambientController;
    public bool IsOverlayOpen => _isShowingOverlay;

    /// <summary>
    /// Optional HWND (typically MainWindow) that must NOT be brought to the foreground when
    /// closing the overlay to launch a game.
    /// </summary>
    public IntPtr AvoidActivatingHwnd { get; set; }

    public event EventHandler<Game>? LaunchGameRequested;
    public event EventHandler<Game>? OpenDetailsRequested;
    public event EventHandler<Game>? OpenFolderRequested;

    public QuickLaunchWindow(QuickLaunchViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _ambientController.BindBrushes(QuickLaunchAmbientBrush, QuickLaunchAmbientHighlight);
        _viewModel.SelectedAmbientColorChanged += (_, hex) =>
            _ambientController.SetTargetColorImmediate(hex, isDetailsBoost: false, allowAnimation: IsVisible);

        SourceInitialized += (_, _) =>
        {
            WindowThemeHelper.ApplyAcrylicOverlayBackdrop(this, WindowThemeHelper.CurrentTransparencyPercent);
        };

        Closed += (_, _) => _ambientController.Dispose();
    }

    /// <summary>
    /// Pre-creates the underlying HWND & visual layout at startup so opening Quick Launch takes &lt; 150 ms.
    /// </summary>
    public void EnsurePrecreated()
    {
        try
        {
            var helper = new WindowInteropHelper(this);
            if (helper.Handle == IntPtr.Zero)
            {
                helper.EnsureHandle();
            }
        }
        catch { }
    }

    public void ShowOverlay(
        IReadOnlyList<GameCollection> collections,
        IReadOnlyCollection<string> runningGameIds,
        string shortcutHint,
        IReadOnlyDictionary<string, GameNote>? latestNotes = null,
        AppSettings? settings = null)
    {
        if (_isShowingOverlay)
        {
            HideOverlay(restorePreviousFocus: true);
            return;
        }

        _isClosingOrOpening = true;
        try
        {
            _previousForegroundHwnd = GetForegroundWindow();
            if (settings is not null)
            {
                _ambientController.UpdateSettings(settings);
            }
            _viewModel.PrepareForOpen(
                collections,
                runningGameIds,
                shortcutHint,
                latestNotes,
                settings?.ShowGameSourceLabels ?? false);
            _ambientController.SetTargetColorImmediate(_viewModel.SelectedItem?.AmbientColorHex, isDetailsBoost: false, allowAnimation: false);

            EnsurePrecreated();
            WindowThemeHelper.ApplyAcrylicOverlayBackdrop(this, WindowThemeHelper.CurrentTransparencyPercent);

            // Position on the monitor currently under the cursor (multi-monitor + DPI aware)
            PositionCenteredOnCursorMonitor();

            OverlayShell.Opacity = AnimationHelper.ShouldAnimate ? 0.0 : 1.0;
            OverlayScale.ScaleX = AnimationHelper.ShouldAnimate ? 0.96 : 1.0;
            OverlayScale.ScaleY = AnimationHelper.ShouldAnimate ? 0.96 : 1.0;

            Topmost = true;
            _isShowingOverlay = true;
            _openedAtUtc = DateTime.UtcNow;

            Show();
            AcquireReliableForegroundFocus();

            SearchInputBox.Focus();
            Keyboard.Focus(SearchInputBox);
            SearchInputBox.CaretIndex = SearchInputBox.Text.Length;

            if (AnimationHelper.ShouldAnimate)
            {
                const int animMs = 175;
                AnimationHelper.AnimateDouble(OverlayShell, OpacityProperty, 1.0, animMs, fromValue: 0.0);
                AnimationHelper.AnimateDouble(OverlayScale, ScaleTransform.ScaleXProperty, 1.0, animMs, fromValue: 0.96);
                AnimationHelper.AnimateDouble(OverlayScale, ScaleTransform.ScaleYProperty, 1.0, animMs, fromValue: 0.96);
            }
        }
        finally
        {
            _isClosingOrOpening = false;
        }
    }

    public void HideOverlay(bool restorePreviousFocus)
    {
        if (!_isShowingOverlay && !IsVisible) return;

        _isClosingOrOpening = true;
        _isShowingOverlay = false;

        try
        {
            var myHwnd = new WindowInteropHelper(this).Handle;

            // When hiding to launch a game (restorePreviousFocus == false), prevent Windows from
            // automatically activating a sibling window in our process (MainWindow).
            if (!restorePreviousFocus && myHwnd != IntPtr.Zero)
            {
                if (_previousForegroundHwnd != IntPtr.Zero &&
                    _previousForegroundHwnd != myHwnd &&
                    _previousForegroundHwnd != AvoidActivatingHwnd &&
                    IsWindow(_previousForegroundHwnd))
                {
                    _ = SetForegroundWindow(_previousForegroundHwnd);
                }

                _ = SetWindowPos(myHwnd, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpHideWindow);
            }

            Hide();
            OverlayShell.BeginAnimation(OpacityProperty, null);
            OverlayScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            OverlayScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            OverlayShell.Opacity = 1.0;
            OverlayScale.ScaleX = 1.0;
            OverlayScale.ScaleY = 1.0;

            if (restorePreviousFocus && _previousForegroundHwnd != IntPtr.Zero)
            {
                if (_previousForegroundHwnd != myHwnd && IsWindow(_previousForegroundHwnd))
                {
                    _ = SetForegroundWindow(_previousForegroundHwnd);
                }
            }
        }
        finally
        {
            _previousForegroundHwnd = IntPtr.Zero;
            _isClosingOrOpening = false;
        }
    }

    private void AcquireReliableForegroundFocus()
    {
        var myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd == IntPtr.Zero)
        {
            Activate();
            return;
        }

        IntPtr fgHwnd = GetForegroundWindow();
        uint currentThread = GetCurrentThreadId();
        uint fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;

        bool attached = false;
        try
        {
            if (fgThread != 0 && fgThread != currentThread)
            {
                attached = AttachThreadInput(fgThread, currentThread, true);
            }

            Topmost = false;
            Topmost = true;
            _ = SetForegroundWindow(myHwnd);
            Activate();
        }
        finally
        {
            if (attached)
            {
                _ = AttachThreadInput(fgThread, currentThread, false);
            }
        }
    }

    private void PositionCenteredOnCursorMonitor()
    {
        try
        {
            if (!GetCursorPos(out var cursor))
            {
                CenterOnPrimaryWorkArea();
                return;
            }

            IntPtr monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
            var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            {
                CenterOnPrimaryWorkArea();
                return;
            }

            uint dpiX = 96;
            uint dpiY = 96;
            try
            {
                if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                {
                    dpiX = dx;
                    dpiY = dy;
                }
            }
            catch { }

            double estimatedHeight = Math.Clamp(118 + (_viewModel.Results.Count * 66), 170, 540);
            var (left, top) = ComputeCenteredOverlayPosition(
                info.rcWork.Left,
                info.rcWork.Top,
                info.rcWork.Right,
                info.rcWork.Bottom,
                dpiX,
                dpiY,
                Width,
                estimatedHeight);

            Left = left;
            Top = top;
        }
        catch
        {
            CenterOnPrimaryWorkArea();
        }
    }

    public static (double LeftDip, double TopDip) ComputeCenteredOverlayPosition(
        int workLeftPx,
        int workTopPx,
        int workRightPx,
        int workBottomPx,
        uint dpiX,
        uint dpiY,
        double overlayWidthDip,
        double overlayHeightDip)
    {
        double scaleX = Math.Max(0.5, dpiX / 96.0);
        double scaleY = Math.Max(0.5, dpiY / 96.0);

        double workLeft = workLeftPx / scaleX;
        double workTop = workTopPx / scaleY;
        double workWidth = Math.Max(320, (workRightPx - workLeftPx) / scaleX);
        double workHeight = Math.Max(240, (workBottomPx - workTopPx) / scaleY);

        double left = workLeft + Math.Max(12, (workWidth - overlayWidthDip) / 2.0);
        double top = workTop + Math.Max(42, (workHeight - overlayHeightDip) * 0.28);

        // Keep fully inside monitor work area even on 720p / 150% DPI screens
        if (left + overlayWidthDip > workLeft + workWidth - 8)
        {
            left = Math.Max(workLeft + 8, workLeft + workWidth - overlayWidthDip - 8);
        }
        if (top + overlayHeightDip > workTop + workHeight - 16)
        {
            top = Math.Max(workTop + 16, workTop + workHeight - overlayHeightDip - 16);
        }

        return (Math.Round(left), Math.Round(top));
    }

    private void CenterOnPrimaryWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Max(12, (area.Width - Width) / 2.0);
        Top = area.Top + Math.Max(48, (area.Height - 420) * 0.28);
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // Guard against immediate focus-handoff flicker within first 120ms of opening
        if (_isClosingOrOpening || !_isShowingOverlay) return;
        if ((DateTime.UtcNow - _openedAtUtc).TotalMilliseconds < 120) return;

        HideOverlay(restorePreviousFocus: false);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideOverlay(restorePreviousFocus: true);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down)
        {
            _viewModel.MoveSelectionDown();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up)
        {
            _viewModel.MoveSelectionUp();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab)
        {
            bool reverse = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            _viewModel.CycleCollectionFilter(reverse);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Back &&
            string.IsNullOrEmpty(SearchInputBox.Text) &&
            _viewModel.HasActiveCollectionFilter)
        {
            _viewModel.ClearCollectionFilter();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            ExecuteSelectedAction(Keyboard.Modifiers);
            e.Handled = true;
        }
    }

    public void ConfirmSelectedItem(ModifierKeys modifiers = ModifierKeys.None)
    {
        ExecuteSelectedAction(modifiers);
    }

    public void HandleGamepadInput(GamepadAction action)
    {
        switch (action)
        {
            case GamepadAction.Up:
                _viewModel.MoveSelectionUp();
                break;
            case GamepadAction.Down:
                _viewModel.MoveSelectionDown();
                break;
            case GamepadAction.PrevTabLB:
                _viewModel.CycleCollectionFilter(reverse: true);
                break;
            case GamepadAction.NextTabRB:
                _viewModel.CycleCollectionFilter(reverse: false);
                break;
            case GamepadAction.ConfirmA:
            case GamepadAction.QuickPlayStart:
                ExecuteSelectedAction(ModifierKeys.None);
                break;
            case GamepadAction.DetailsOrFavoriteX:
                ExecuteSelectedAction(ModifierKeys.Shift);
                break;
            case GamepadAction.BackB:
                HideOverlay(restorePreviousFocus: true);
                break;
        }
    }

    private void ExecuteSelectedAction(ModifierKeys modifiers)
    {
        var selected = _viewModel.SelectedItem;
        if (selected is null) return;

        var game = selected.Game;
        HideOverlay(restorePreviousFocus: false);

        if ((modifiers & ModifierKeys.Shift) != 0)
        {
            OpenDetailsRequested?.Invoke(this, game);
        }
        else if ((modifiers & ModifierKeys.Control) != 0)
        {
            OpenFolderRequested?.Invoke(this, game);
        }
        else
        {
            LaunchGameRequested?.Invoke(this, game);
        }
    }

    private void OnResultRowMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: QuickLaunchRowViewModel row })
        {
            int idx = _viewModel.Results.IndexOf(row);
            if (idx >= 0) _viewModel.SelectedIndex = idx;
        }
    }

    private void OnResultRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: QuickLaunchRowViewModel row })
        {
            int idx = _viewModel.Results.IndexOf(row);
            if (idx >= 0) _viewModel.SelectedIndex = idx;
            ExecuteSelectedAction(Keyboard.Modifiers);
            e.Handled = true;
        }
    }

    private void OnClearCollectionChipClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ClearCollectionFilter();
        SearchInputBox.Focus();
    }
}
