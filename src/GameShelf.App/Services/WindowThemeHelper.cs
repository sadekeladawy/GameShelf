using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using GameShelf.Core.Models;
using Microsoft.Win32;

namespace GameShelf.App.Services;

public static class WindowThemeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmwcpRound = 2;

    // DWM_SYSTEMBACKDROP_TYPE values (Windows 11 22H2+, build 22621+)
    private const int DwmsbtNone = 1;
    private const int DwmsbtMainWindow = 2;       // Mica
    private const int DwmsbtTransientWindow = 3;  // Acrylic

    // Windows 10 SetWindowCompositionAttribute Acrylic fallback
    private const int WcaAccentPolicy = 19;
    private const int AccentDisabled = 0;
    private const int AccentEnableAcrylicBlurBehind = 4;

    // Win32 style constants for hiding DWM's native ghost caption buttons under custom translucent title bars
    private const int GwlStyle = -16;
    private const long WsSysMenu = 0x00080000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private static readonly Color FallbackColor = Color.FromRgb(0x14, 0x14, 0x16);
    private static readonly Color PlumTintRgb = Color.FromRgb(0x18, 0x18, 0x1B);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("user32.dll", PreserveSig = true)]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static ResourceDictionary? _currentAccentDictionary;

    public static WindowBackdropMode CurrentBackdropMode { get; private set; } = WindowBackdropMode.Acrylic;
    public static int CurrentTransparencyPercent { get; private set; } = 70;
    public static AccentColorPreset CurrentAccentPreset { get; private set; } = AccentColorPreset.Coral;
    public static bool IsSystemBackdropActive { get; private set; }
    public static bool IsResizeSuspended { get; private set; }
    public static string ActiveBackdropStatusText { get; private set; } = "Windows 11 Acrylic active";

    /// <summary>
    /// Optional test hook so automated tests can simulate Windows "Transparency effects" ON/OFF
    /// without mutating the user's real Windows Registry.
    /// </summary>
    public static bool? TestOverrideWindowsTransparency { get; set; }

    public static bool IsWindows11BackdropSupported()
    {
        var ver = Environment.OSVersion.Version;
        return OperatingSystem.IsWindows() && ver.Major >= 10 && ver.Build >= 22621;
    }

    /// <summary>
    /// Reads Windows Settings -> Personalization -> Colors -> "Transparency effects" (EnableTransparency).
    /// </summary>
    public static bool IsWindowsTransparencyEnabled()
    {
        if (TestOverrideWindowsTransparency.HasValue)
        {
            return TestOverrideWindowsTransparency.Value;
        }

        try
        {
            if (SystemParameters.HighContrast) return false;

            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);

            if (key?.GetValue("EnableTransparency") is int enabled)
            {
                return enabled != 0;
            }
        }
        catch
        {
            // Default to enabled if registry cannot be read
        }

        return true;
    }

    /// <summary>
    /// Maps the 0-100% Transparency slider to a plum-charcoal tint alpha:
    /// 0% -> 0.90 (nearly solid), 50% -> 0.49, 70% (default) -> 0.31 (~31% plum tint), 100% -> 0.08.
    /// </summary>
    public static byte ComputeTintAlpha(int transparencyPercent)
    {
        int clamped = Math.Clamp(transparencyPercent, 0, 100);
        double opacity = Math.Clamp(0.90 - (clamped / 100.0) * 0.82, 0.08, 0.90);
        return (byte)Math.Round(opacity * 255.0);
    }

    public static void ApplyAccentPreset(AccentColorPreset preset)
    {
        CurrentAccentPreset = preset;

        var uriString = preset switch
        {
            AccentColorPreset.AuroraGreen => "Themes/Accent.AuroraGreen.xaml",
            AccentColorPreset.OceanBlue => "Themes/Accent.OceanBlue.xaml",
            AccentColorPreset.Violet => "Themes/Accent.Violet.xaml",
            _ => "Themes/Accent.Coral.xaml"
        };

        RunOnUiThread(app =>
        {
            var merged = app.Resources.MergedDictionaries;
            var newDict = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/GameShelf;component/{uriString}", UriKind.Absolute)
            };

            int idx = _currentAccentDictionary is not null ? merged.IndexOf(_currentAccentDictionary) : -1;
            if (idx < 0)
            {
                var existing = merged.FirstOrDefault(static d =>
                    d.Source is not null && d.Source.OriginalString.Contains("Accent.", StringComparison.OrdinalIgnoreCase));
                if (existing is not null) idx = merged.IndexOf(existing);
            }

            if (idx >= 0) merged[idx] = newDict;
            else merged.Insert(Math.Min(1, merged.Count), newDict);

            _currentAccentDictionary = newDict;
        });
    }

    public static void ApplyBackdropSettings(WindowBackdropMode mode, int transparencyPercent)
    {
        CurrentBackdropMode = mode;
        CurrentTransparencyPercent = Math.Clamp(transparencyPercent, 0, 100);

        RunOnUiThread(app =>
        {
            bool anyActive = false;
            string? resolvedLabel = null;

            foreach (Window window in app.Windows)
            {
                if (window is Views.MainWindow)
                {
                    if (ApplyWindowBackdrop(window, mode, CurrentTransparencyPercent, extendGlassIntoClient: true, out var label))
                    {
                        anyActive = true;
                    }
                    resolvedLabel = label;
                }
                else if (window is Views.QuickLaunchWindow)
                {
                    ApplyAcrylicOverlayBackdrop(window, CurrentTransparencyPercent);
                }
                else
                {
                    ApplyWindowBackdrop(window, mode, CurrentTransparencyPercent, extendGlassIntoClient: false, out _);
                }
            }

            if (app.Windows.Count == 0)
            {
                bool winTrans = IsWindowsTransparencyEnabled();
                anyActive = mode != WindowBackdropMode.SolidFallback && winTrans;
                resolvedLabel = BuildStatusLabel(mode, anyActive, winTrans, usedWin10Fallback: !IsWindows11BackdropSupported());
            }

            UpdateWindowTintBrush(app, mode, CurrentTransparencyPercent, anyActive, resolvedLabel);
        });
    }

    public static void ApplyBackdropMode(WindowBackdropMode mode) =>
        ApplyBackdropSettings(mode, CurrentTransparencyPercent);

    public static void ApplyTransparencyPercent(int transparencyPercent)
    {
        CurrentTransparencyPercent = Math.Clamp(transparencyPercent, 0, 100);
        RunOnUiThread(app =>
        {
            if (!IsResizeSuspended)
            {
                UpdateWindowTintBrush(app, CurrentBackdropMode, CurrentTransparencyPercent, IsSystemBackdropActive, ActiveBackdropStatusText);
            }
        });
    }

    /// <summary>
    /// Temporarily switches the tint brush to opaque solid during active drag-resizing to avoid
    /// Acrylic/DWM compositor lag, then restores translucency immediately on resize end.
    /// </summary>
    public static void SuspendBackdropForResize(Window window)
    {
        if (IsResizeSuspended || !IsSystemBackdropActive) return;
        IsResizeSuspended = true;

        if (Application.Current is { } app)
        {
            var solidBrush = new SolidColorBrush(FallbackColor);
            solidBrush.Freeze();
            app.Resources["WindowTintBrush"] = solidBrush;
        }
    }

    public static void RestoreBackdropAfterResize(Window window)
    {
        if (!IsResizeSuspended) return;
        IsResizeSuspended = false;

        if (Application.Current is { } app)
        {
            UpdateWindowTintBrush(app, CurrentBackdropMode, CurrentTransparencyPercent, IsSystemBackdropActive, ActiveBackdropStatusText);
        }
    }

    public static bool ApplyWindowBackdrop(Window window, WindowBackdropMode mode, bool extendGlassIntoClient = true) =>
        ApplyWindowBackdrop(window, mode, CurrentTransparencyPercent, extendGlassIntoClient, out _);

    /// <summary>
    /// Applies transient Windows 11 Acrylic (or Win10 Acrylic / solid dark fallback) to the Quick Launch overlay
    /// without altering MainWindow's global tint brush or status text.
    /// </summary>
    public static bool ApplyAcrylicOverlayBackdrop(Window window, int transparencyPercent)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return false;

            ApplyWindowChromeDarkMode(window, isDark: true);

            int cornerPref = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));

            bool wantAcrylic = CurrentBackdropMode != WindowBackdropMode.SolidFallback && IsWindowsTransparencyEnabled();
            if (wantAcrylic)
            {
                var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                int hrExtend = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                if (IsWindows11BackdropSupported())
                {
                    DisableWin10AccentPolicy(hwnd);
                    int backdropVal = DwmsbtTransientWindow;
                    int hrBackdrop = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdropVal, sizeof(int));
                    if (hrExtend == 0 && hrBackdrop == 0)
                    {
                        SetWindowTransparentSurface(window, hwnd);
                        return true;
                    }
                }

                if (TryEnableWin10Acrylic(hwnd))
                {
                    SetWindowTransparentSurface(window, hwnd);
                    return true;
                }
            }

            if (IsWindows11BackdropSupported())
            {
                int noneVal = DwmsbtNone;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref noneVal, sizeof(int));
            }
            DisableWin10AccentPolicy(hwnd);

            var fallbackBrush = new SolidColorBrush(FallbackColor);
            fallbackBrush.Freeze();
            window.Background = fallbackBrush;
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            {
                target.BackgroundColor = FallbackColor;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Applies Windows 11 Acrylic/Mica via DWMWA_SYSTEMBACKDROP_TYPE, falls back to Windows 10
    /// SetWindowCompositionAttribute (ACCENT_ENABLE_ACRYLICBLURBEHIND), and finally falls back to
    /// solid dark plum (#1E1A1F) if unsupported or if Windows "Transparency effects" is disabled.
    /// </summary>
    public static bool ApplyWindowBackdrop(
        Window window,
        WindowBackdropMode mode,
        int transparencyPercent,
        bool extendGlassIntoClient,
        out string statusLabel)
    {
        CurrentBackdropMode = mode;
        CurrentTransparencyPercent = Math.Clamp(transparencyPercent, 0, 100);

        bool winTransparencyOn = IsWindowsTransparencyEnabled();
        statusLabel = BuildStatusLabel(mode, backdropActive: false, winTransparencyOn, usedWin10Fallback: false);

        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return false;

            ApplyWindowChromeDarkMode(window, isDark: true);

            // Prevent DWM from drawing faint native caption glyphs behind our custom translucent title bar buttons
            if (extendGlassIntoClient && window is Views.MainWindow)
            {
                SuppressNativeCaptionButtons(hwnd);
            }

            // Request Windows 11 rounded corners
            int cornerPref = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));

            bool wantBackdrop = extendGlassIntoClient &&
                                mode != WindowBackdropMode.SolidFallback &&
                                winTransparencyOn;

            if (wantBackdrop)
            {
                // Always extend frame across full client area for true window-wide translucency
                var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                int hrExtend = DwmExtendFrameIntoClientArea(hwnd, ref margins);

                // Path A: Native Windows 11 22H2+ DWMWA_SYSTEMBACKDROP_TYPE (Acrylic or Mica)
                if (IsWindows11BackdropSupported())
                {
                    DisableWin10AccentPolicy(hwnd);

                    int backdropVal = mode == WindowBackdropMode.Mica ? DwmsbtMainWindow : DwmsbtTransientWindow;
                    int hrBackdrop = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdropVal, sizeof(int));

                    if (hrExtend == 0 && hrBackdrop == 0)
                    {
                        SetWindowTransparentSurface(window, hwnd);
                        statusLabel = BuildStatusLabel(mode, backdropActive: true, winTransparencyOn: true, usedWin10Fallback: false);
                        if (window is Views.MainWindow && Application.Current is not null)
                        {
                            UpdateWindowTintBrush(Application.Current, mode, CurrentTransparencyPercent, backdropActive: true, statusLabel);
                        }
                        return true;
                    }
                }

                // Path B: Windows 10 / legacy Acrylic fallback via SetWindowCompositionAttribute
                if (TryEnableWin10Acrylic(hwnd))
                {
                    SetWindowTransparentSurface(window, hwnd);
                    statusLabel = BuildStatusLabel(mode, backdropActive: true, winTransparencyOn: true, usedWin10Fallback: true);
                    if (window is Views.MainWindow && Application.Current is not null)
                    {
                        UpdateWindowTintBrush(Application.Current, mode, CurrentTransparencyPercent, backdropActive: true, statusLabel);
                    }
                    return true;
                }
            }

            // Path C: Clean solid dark fallback (#1E1A1F)
            if (IsWindows11BackdropSupported())
            {
                int noneVal = DwmsbtNone;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref noneVal, sizeof(int));
            }
            DisableWin10AccentPolicy(hwnd);

            if (extendGlassIntoClient)
            {
                var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }

            var fallbackBrush = new SolidColorBrush(FallbackColor);
            fallbackBrush.Freeze();
            window.Background = fallbackBrush;

            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } fallbackTarget)
            {
                fallbackTarget.BackgroundColor = FallbackColor;
            }

            statusLabel = BuildStatusLabel(mode, backdropActive: false, winTransparencyOn, usedWin10Fallback: false);
            if (window is Views.MainWindow && Application.Current is not null)
            {
                UpdateWindowTintBrush(Application.Current, mode, CurrentTransparencyPercent, backdropActive: false, statusLabel);
            }

            return false;
        }
        catch
        {
            var fallbackBrush = new SolidColorBrush(FallbackColor);
            fallbackBrush.Freeze();
            window.Background = fallbackBrush;
            statusLabel = "Solid dark fallback (#141416)";
            if (window is Views.MainWindow && Application.Current is not null)
            {
                UpdateWindowTintBrush(Application.Current, mode, CurrentTransparencyPercent, backdropActive: false, statusLabel);
            }
            return false;
        }
    }

    private static void SetWindowTransparentSurface(Window window, IntPtr hwnd)
    {
        window.Background = Brushes.Transparent;
        if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
        {
            target.BackgroundColor = Colors.Transparent;
        }
    }

    private static void SuppressNativeCaptionButtons(IntPtr hwnd)
    {
        try
        {
            long style = IntPtr.Size == 8
                ? GetWindowLongPtr64(hwnd, GwlStyle).ToInt64()
                : GetWindowLong32(hwnd, GwlStyle);

            if ((style & WsSysMenu) != 0)
            {
                long updated = style & ~WsSysMenu;
                if (IntPtr.Size == 8)
                {
                    _ = SetWindowLongPtr64(hwnd, GwlStyle, new IntPtr(updated));
                }
                else
                {
                    _ = SetWindowLong32(hwnd, GwlStyle, (int)updated);
                }

                _ = SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
        }
        catch
        {
            // Non-critical fallback
        }
    }

    private static bool TryEnableWin10Acrylic(IntPtr hwnd)
    {
        try
        {
            var policy = new AccentPolicy
            {
                AccentState = AccentEnableAcrylicBlurBehind,
                AccentFlags = 2,
                // Low-alpha ABGR tint so WPF WindowTintBrush controls exact live transparency
                GradientColor = 0x1A1B1818
            };

            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, fDeleteOld: false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = ptr,
                    SizeOfData = size
                };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            return false;
        }
    }

    private static void DisableWin10AccentPolicy(IntPtr hwnd)
    {
        try
        {
            var policy = new AccentPolicy { AccentState = AccentDisabled };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, fDeleteOld: false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = ptr,
                    SizeOfData = size
                };
                _ = SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    public static void ApplyWindowChromeDarkMode(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int useDark = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }
        }
        catch { }
    }

    public static void ApplyTheme(AppThemeMode _) => ApplyBackdropMode(CurrentBackdropMode);

    private static string BuildStatusLabel(WindowBackdropMode mode, bool backdropActive, bool winTransparencyOn, bool usedWin10Fallback)
    {
        if (mode == WindowBackdropMode.SolidFallback)
            return "Solid dark background (#141416)";
        if (!winTransparencyOn)
            return "Solid fallback (Windows transparency effects off)";
        if (!backdropActive)
            return "Solid dark fallback (system backdrop unavailable)";
        if (usedWin10Fallback)
            return "Windows 10 Acrylic blur active";

        return mode == WindowBackdropMode.Mica
            ? "Windows 11 Mica active"
            : "Windows 11 Acrylic active";
    }

    private static void UpdateWindowTintBrush(
        Application app,
        WindowBackdropMode mode,
        int transparencyPercent,
        bool backdropActive,
        string? statusLabel)
    {
        IsSystemBackdropActive = backdropActive;
        if (!string.IsNullOrWhiteSpace(statusLabel))
        {
            ActiveBackdropStatusText = statusLabel;
        }

        Color tintColor = backdropActive && mode != WindowBackdropMode.SolidFallback
            ? Color.FromArgb(ComputeTintAlpha(transparencyPercent), PlumTintRgb.R, PlumTintRgb.G, PlumTintRgb.B)
            : FallbackColor;

        var brush = new SolidColorBrush(tintColor);
        brush.Freeze();
        app.Resources["WindowTintBrush"] = brush;
    }

    private static void RunOnUiThread(Action<Application> action)
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            return;

        if (app.Dispatcher.CheckAccess())
        {
            action(app);
        }
        else
        {
            try { _ = app.Dispatcher.BeginInvoke(() => action(app)); } catch { }
        }
    }
}
