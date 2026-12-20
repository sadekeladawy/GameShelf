using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GameShelf.App.Views;
using GameShelf.Core.Interfaces;

namespace GameShelf.App.Services;

/// <summary>
/// Single authoritative controller for hiding GameShelf cleanly to the system tray when a game
/// launches and restoring it later (from tray click, tray menu, or second-instance wake).
/// Guarantees:
/// - All window mutations execute on the WPF UI dispatcher.
/// - Fade-out (150 ms, or instant when animations are disabled), then full Hide() + ShowInTaskbar = false.
/// - Tray icon is guaranteed created/attached even when "Keep running in the tray when closed" is OFF.
/// - Never activates or flashes any GameShelf window while hiding so the launched game keeps focus.
/// - Trims cached bitmaps and working set memory after hiding.
/// </summary>
public sealed class WindowTrayService : IWindowTrayService
{
    public const int HideFadeDurationMs = 150;

    private MainWindow? _mainWindow;
    private TrayIconService? _trayService;
    private QuickLaunchWindow? _quickLaunchWindow;
    private ImageCacheService? _imageCache;
    private ISettingsService? _settingsService;
    private IMemoryHibernationCoordinator? _hibernationCoordinator;
    private Action? _onWindowRestored;
    private int _transitionGeneration;

    public bool IsAttached => _mainWindow is not null;
    public IMemoryHibernationCoordinator? HibernationCoordinator => _hibernationCoordinator;

    public bool IsMainWindowVisible
    {
        get
        {
            var win = _mainWindow;
            if (win is null) return false;
            if (win.Dispatcher.CheckAccess())
            {
                return win.IsVisible;
            }
            try
            {
                return win.Dispatcher.Invoke(() => win.IsVisible);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool IsTrayIconVisible => _trayService?.IsVisible == true;

    public bool IsInTaskbar
    {
        get
        {
            var win = _mainWindow;
            if (win is null) return false;
            if (win.Dispatcher.CheckAccess())
            {
                return win.ShowInTaskbar;
            }
            try
            {
                return win.Dispatcher.Invoke(() => win.ShowInTaskbar);
            }
            catch
            {
                return false;
            }
        }
    }

    public void Attach(
        MainWindow mainWindow,
        TrayIconService? trayService,
        QuickLaunchWindow? quickLaunchWindow,
        ImageCacheService? imageCache,
        ISettingsService settingsService,
        Action? onWindowRestored = null,
        IMemoryHibernationCoordinator? hibernationCoordinator = null)
    {
        _mainWindow = mainWindow;
        _trayService = trayService;
        _quickLaunchWindow = quickLaunchWindow;
        _imageCache = imageCache;
        _settingsService = settingsService;
        _onWindowRestored = onWindowRestored;
        _hibernationCoordinator = hibernationCoordinator;
    }

    public void EnsureTrayIconVisible()
    {
        var win = _mainWindow;
        if (win is null || _trayService is null) return;

        if (win.Dispatcher.CheckAccess())
        {
            EnsureTrayIconVisibleOnUiThread(win);
        }
        else
        {
            try
            {
                win.Dispatcher.Invoke(() => EnsureTrayIconVisibleOnUiThread(win));
            }
            catch { }
        }
    }

    public void CloseQuickLaunchOverlayWithoutActivatingMain()
    {
        var ql = _quickLaunchWindow;
        if (ql is null) return;

        void CloseAction()
        {
            IntPtr mainHwnd = IntPtr.Zero;
            if (_mainWindow is not null)
            {
                try { mainHwnd = new WindowInteropHelper(_mainWindow).Handle; } catch { }
            }

            ql.AvoidActivatingHwnd = mainHwnd;
            if (ql.IsOverlayOpen || ql.IsVisible)
            {
                ql.HideOverlay(restorePreviousFocus: false);
            }
        }

        if (ql.Dispatcher.CheckAccess())
        {
            CloseAction();
        }
        else
        {
            try
            {
                ql.Dispatcher.Invoke(CloseAction);
            }
            catch { }
        }
    }

    /// <summary>
    /// Hides the main window cleanly to the system tray after a game launch succeeds.
    /// Always runs on the UI dispatcher, never activates or flashes any GameShelf window.
    /// </summary>
    public Task<bool> HideForGameAsync(bool animate = true)
    {
        var win = _mainWindow;
        if (win is null) return Task.FromResult(false);

        if (win.Dispatcher.CheckAccess())
        {
            return HideForGameOnUiThreadAsync(win, animate);
        }

        try
        {
            var operation = win.Dispatcher.InvokeAsync(() => HideForGameOnUiThreadAsync(win, animate));
            return operation.Task.Unwrap();
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Convenience fire-and-forget wrapper matching the HideForGame() spec naming.
    /// </summary>
    public void HideForGame(bool animate = true)
    {
        _ = HideForGameAsync(animate);
    }

    public void HideImmediateToTray()
    {
        var win = _mainWindow;
        if (win is null) return;

        void HideNow()
        {
            Interlocked.Increment(ref _transitionGeneration);
            EnsureTrayIconVisibleOnUiThread(win);
            if (!IsTrayIconVisible) { MinimizeSafely(win); return; }
            win.BeginAnimation(UIElement.OpacityProperty, null);
            win.IsHitTestVisible = true;
            if (win.IsVisible)
            {
                win.Hide();
            }
            win.ShowInTaskbar = false;
            win.Opacity = 1.0;
            TriggerHibernationFireAndForget();
        }

        if (win.Dispatcher.CheckAccess())
        {
            HideNow();
        }
        else
        {
            try { win.Dispatcher.Invoke(HideNow); } catch { }
        }
    }

    public void RestoreFromTray()
    {
        var win = _mainWindow;
        if (win is null) return;

        void RestoreNow()
        {
            // Cancel any in-flight hide fade-out animation immediately and wake from Deep Tray Hibernation
            Interlocked.Increment(ref _transitionGeneration);
            _hibernationCoordinator?.ExitHibernation();
            win.BeginAnimation(UIElement.OpacityProperty, null);
            win.Opacity = 1.0;
            win.IsHitTestVisible = true;
            win.ShowInTaskbar = true;
            if (!win.IsVisible)
            {
                win.Show();
            }
            if (win.WindowState == WindowState.Minimized)
            {
                win.WindowState = WindowState.Normal;
            }
            win.Activate();
            win.Topmost = true;
            win.Topmost = false;
            win.Focus();
            _onWindowRestored?.Invoke();
        }

        if (win.Dispatcher.CheckAccess())
        {
            RestoreNow();
        }
        else
        {
            try { win.Dispatcher.Invoke(RestoreNow); } catch { }
        }
    }

    private async Task<bool> HideForGameOnUiThreadAsync(MainWindow win, bool animate)
    {
        int gen = Interlocked.Increment(ref _transitionGeneration);

        // Always guarantee the tray icon exists before hiding — even if "Keep running in tray when closed" is OFF.
        EnsureTrayIconVisibleOnUiThread(win);
        if (!IsTrayIconVisible) { MinimizeSafely(win); return false; }

        // Ensure Quick Launch overlay is closed without bringing MainWindow forward.
        CloseQuickLaunchOverlayWithoutActivatingMain();

        if (!win.IsVisible)
        {
            win.ShowInTaskbar = false;
            win.Opacity = 1.0;
            win.IsHitTestVisible = true;
            await TriggerHibernationAsync().ConfigureAwait(true);
            return true;
        }

        bool allowAnim = animate &&
                         (_settingsService?.Current.EnableAnimations ?? true) &&
                         AnimationHelper.ShouldAnimate &&
                         win.WindowState != WindowState.Minimized;

        if (allowAnim)
        {
            win.IsHitTestVisible = false;
            await FadeOutWindowAsync(win, gen).ConfigureAwait(true);

            // If RestoreFromTray() or another transition preempted us during the fade, abort cleanly.
            if (gen != Volatile.Read(ref _transitionGeneration))
            {
                return false;
            }
        }

        // Hide BEFORE removing from taskbar so Windows never flashes or re-activates the window.
        win.Hide();
        win.ShowInTaskbar = false;

        // Clear fade animation & reset opacity so future RestoreFromTray() is immediately opaque.
        win.BeginAnimation(UIElement.OpacityProperty, null);
        win.Opacity = 1.0;
        win.IsHitTestVisible = true;

        await TriggerHibernationAsync().ConfigureAwait(true);
        return true;
    }

    private Task TriggerHibernationAsync()
    {
        if (_hibernationCoordinator is not null)
        {
            return _hibernationCoordinator.EnterHibernationAsync();
        }

        TrayIconService.TrimMemoryForTray(_imageCache);
        return Task.CompletedTask;
    }

    private void TriggerHibernationFireAndForget()
    {
        if (_hibernationCoordinator is not null)
        {
            _ = _hibernationCoordinator.EnterHibernationAsync();
        }
        else
        {
            TrayIconService.TrimMemoryForTray(_imageCache);
        }
    }

    private Task FadeOutWindowAsync(MainWindow win, int expectedGen)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var anim = new DoubleAnimation
        {
            From = win.Opacity,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(HideFadeDurationMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };

        // Fallback timer guarantees completion even if WPF skips animation ticks (RDP / locked screen / tests).
        var safetyTimer = new DispatcherTimer(DispatcherPriority.Send, win.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(HideFadeDurationMs + 60)
        };

        void Complete()
        {
            safetyTimer.Stop();
            tcs.TrySetResult(true);
        }

        anim.Completed += (_, _) => Complete();
        safetyTimer.Tick += (_, _) => Complete();

        if (expectedGen != Volatile.Read(ref _transitionGeneration))
        {
            Complete();
            return tcs.Task;
        }

        safetyTimer.Start();
        win.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
        return tcs.Task;
    }

    private static void MinimizeSafely(MainWindow win)
    {
        win.ShowInTaskbar = true;
        win.Opacity = 1;
        win.WindowState = WindowState.Minimized;
        if (!win.IsVisible) win.Show();
    }

    private void EnsureTrayIconVisibleOnUiThread(MainWindow win)
    {
        if (_trayService is null) return;

        try
        {
            var hwnd = new WindowInteropHelper(win).EnsureHandle();
            if (hwnd == IntPtr.Zero) return;

            var s = _settingsService?.Current;
            var shortcut = s is not null
                ? GlobalHotkeyService.FormatHotkey(s.QuickLaunchHotkeyModifiers, s.QuickLaunchHotkeyKey)
                : "Ctrl + Alt + G";

            if (!_trayService.IsVisible)
            {
                _trayService.Attach(hwnd, shortcut);
            }
        }
        catch { }
    }
}
