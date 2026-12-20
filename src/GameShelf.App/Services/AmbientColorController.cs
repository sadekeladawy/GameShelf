using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using GameShelf.Core.Utilities;

namespace GameShelf.App.Services;

public sealed record AmbientResolvedTint(
    Color BaseTintColor,
    Color HighlightCenterColor,
    double BaseOpacity,
    double HighlightOpacity,
    bool IsActive,
    bool ShouldAnimate);

/// <summary>
/// Single-brush Ambient Mode controller:
/// - Debounces hover enter (120 ms) and hover leave (300 ms) with zero idle timers.
/// - Cancels and replaces any in-flight ColorAnimation immediately on fast sweeps (never queues).
/// - Applies WCAG contrast readability safeguard automatically per cover color.
/// - Respects EnableAmbientColor, Intensity (0-100%), global Animations toggle, Windows reduce-motion,
///   and Windows transparency effects (with optional instant low-intensity fallback).
/// </summary>
public sealed class AmbientColorController : IDisposable
{
    public const int HoverEnterDebounceMs = 120;
    public const int HoverLeaveDebounceMs = 300;
    public const int TransitionDurationMs = 450;

    private DispatcherTimer? _debounceTimer;
    private string? _pendingHex;
    private bool _pendingDetailsBoost;

    private string? _activeHex;
    private bool _activeDetailsBoost;

    private bool _enabled = true;
    private int _intensityPercent = 55;
    private bool _instantFallbackWhenReducedMotion;
    private WindowBackdropMode _backdropMode = WindowBackdropMode.Acrylic;
    private AccentColorPreset _defaultAccentPreset = AccentColorPreset.Coral;

    private SolidColorBrush? _boundSolidBrush;
    private GradientStop? _boundRadialCenterStop;
    private bool _disposed;

    public string? ActiveColorHex => _activeHex;
    public bool IsDetailsBoostActive => _activeDetailsBoost;
    public AmbientResolvedTint CurrentResolvedTint { get; private set; }

    public event EventHandler<AmbientResolvedTint>? TintChanged;

    public AmbientColorController()
    {
        CurrentResolvedTint = ResolveTint(null, false);
    }

    public void BindBrushes(SolidColorBrush solidTintBrush, GradientStop? radialCenterStop = null)
    {
        _boundSolidBrush = solidTintBrush;
        _boundRadialCenterStop = radialCenterStop;
        ApplyResolvedTint(CurrentResolvedTint, animate: false);
    }

    public void UpdateSettings(AppSettings settings)
    {
        _enabled = settings.EnableAmbientColor;
        _intensityPercent = Math.Clamp(settings.AmbientIntensityPercent, 0, 100);
        _instantFallbackWhenReducedMotion = settings.AmbientInstantFallbackWhenReducedMotion;
        _backdropMode = settings.BackdropMode;
        _defaultAccentPreset = settings.AccentPreset;

        ReapplyImmediate(animate: false);
    }

    /// <summary>
    /// Requests a hover ambient transition with ~120 ms debounce so fast cursor sweeps across 500+ covers
    /// never queue animations and only animate the latest hovered target.
    /// </summary>
    public void RequestHoverColor(string? ambientHex, bool isDetailsBoost = false)
    {
        if (_disposed) return;
        ScheduleDebounced(ambientHex, isDetailsBoost, HoverEnterDebounceMs);
    }

    /// <summary>
    /// Schedules a gentle return (~300 ms) to the idle baseline (selected game, Hero game, or default accent).
    /// </summary>
    public void RequestHoverLeave(string? fallbackHex, bool fallbackDetailsBoost = false)
    {
        if (_disposed) return;
        ScheduleDebounced(fallbackHex, fallbackDetailsBoost, HoverLeaveDebounceMs);
    }

    /// <summary>
    /// Applies a target color immediately (used for selection, Hero idle, Details open/close, Quick Launch row changes).
    /// Cancels any pending hover timer immediately.
    /// </summary>
    public void SetTargetColorImmediate(string? ambientHex, bool isDetailsBoost = false, bool allowAnimation = true)
    {
        if (_disposed) return;
        StopDebounceTimer();

        _activeHex = ambientHex;
        _activeDetailsBoost = isDetailsBoost;

        var resolved = ResolveTint(ambientHex, isDetailsBoost);
        CurrentResolvedTint = resolved;
        ApplyResolvedTint(resolved, animate: allowAnimation && resolved.ShouldAnimate);
        TintChanged?.Invoke(this, resolved);
    }

    public void ReapplyImmediate(bool animate = false)
    {
        var resolved = ResolveTint(_activeHex, _activeDetailsBoost);
        CurrentResolvedTint = resolved;
        ApplyResolvedTint(resolved, animate: animate && resolved.ShouldAnimate);
        TintChanged?.Invoke(this, resolved);
    }

    public AmbientResolvedTint ResolveTint(string? ambientHex, bool isDetailsBoost)
    {
        if (!_enabled || _intensityPercent <= 0)
        {
            return new AmbientResolvedTint(Colors.Transparent, Colors.Transparent, 0.0, 0.0, IsActive: false, ShouldAnimate: false);
        }

        bool animationsOn = AnimationHelper.ShouldAnimate;
        bool transparencyOn = WindowThemeHelper.IsWindowsTransparencyEnabled() &&
                              _backdropMode != WindowBackdropMode.SolidFallback;

        bool reducedMode = !animationsOn || !transparencyOn;
        if (reducedMode && !_instantFallbackWhenReducedMotion)
        {
            return new AmbientResolvedTint(Colors.Transparent, Colors.Transparent, 0.0, 0.0, IsActive: false, ShouldAnimate: false);
        }

        byte r, g, b;
        if (!DominantColorExtractor.TryParseHex(ambientHex, out r, out g, out b))
        {
            // Calm fallback to current theme accent when a cover is grayscale/monochrome or no cover exists
            var fallbackHex = PlaytimeStatsService.AccentPresetToHex(_defaultAccentPreset);
            DominantColorExtractor.TryParseHex(fallbackHex, out r, out g, out b);
        }

        double safeOpacity = DominantColorExtractor.ComputeSafeTintOpacity(
            r, g, b,
            _intensityPercent,
            isDetailsBoost: isDetailsBoost,
            isReducedFallback: reducedMode);

        if (safeOpacity <= 0.001)
        {
            return new AmbientResolvedTint(Colors.Transparent, Colors.Transparent, 0.0, 0.0, IsActive: false, ShouldAnimate: false);
        }

        double highlightOpacity = Math.Min(0.42, safeOpacity * 1.35);
        byte baseAlpha = (byte)Math.Clamp(Math.Round(safeOpacity * 255.0), 0, 255);
        byte hlAlpha = (byte)Math.Clamp(Math.Round(highlightOpacity * 255.0), 0, 255);

        return new AmbientResolvedTint(
            BaseTintColor: Color.FromArgb(baseAlpha, r, g, b),
            HighlightCenterColor: Color.FromArgb(hlAlpha, r, g, b),
            BaseOpacity: safeOpacity,
            HighlightOpacity: highlightOpacity,
            IsActive: true,
            ShouldAnimate: !reducedMode);
    }

    private void ScheduleDebounced(string? targetHex, bool isDetailsBoost, int delayMs)
    {
        _pendingHex = targetHex;
        _pendingDetailsBoost = isDetailsBoost;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            SetTargetColorImmediate(targetHex, isDetailsBoost, allowAnimation: false);
            return;
        }

        if (_debounceTimer is null)
        {
            _debounceTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
            _debounceTimer.Tick += OnDebounceTick;
        }
        else
        {
            _debounceTimer.Stop();
        }

        _debounceTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _debounceTimer.Start();
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        StopDebounceTimer();
        SetTargetColorImmediate(_pendingHex, _pendingDetailsBoost, allowAnimation: true);
    }

    private void StopDebounceTimer()
    {
        if (_debounceTimer is not null)
        {
            _debounceTimer.Stop();
        }
    }

    private void ApplyResolvedTint(AmbientResolvedTint tint, bool animate)
    {
        if (_boundSolidBrush is not null)
        {
            AnimateOrSetColor(_boundSolidBrush, SolidColorBrush.ColorProperty, tint.BaseTintColor, animate);
        }

        if (_boundRadialCenterStop is not null)
        {
            AnimateOrSetColor(_boundRadialCenterStop, GradientStop.ColorProperty, tint.HighlightCenterColor, animate);
        }
    }

    private static void AnimateOrSetColor(Animatable target, DependencyProperty property, Color toColor, bool animate)
    {
        if (!animate || !AnimationHelper.ShouldAnimate)
        {
            target.BeginAnimation(property, null);
            target.SetValue(property, toColor);
            return;
        }

        var fromColor = (Color)target.GetValue(property);
        if (fromColor == toColor) return;

        // SnapshotAndReplace cancels any in-flight animation cleanly without ever queueing!
        target.SetValue(property, toColor);
        var anim = new ColorAnimation
        {
            From = fromColor,
            To = toColor,
            Duration = TimeSpan.FromMilliseconds(TransitionDurationMs),
            EasingFunction = AnimationHelper.EaseOut,
            FillBehavior = FillBehavior.Stop
        };
        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_debounceTimer is not null)
        {
            _debounceTimer.Stop();
            _debounceTimer.Tick -= OnDebounceTick;
            _debounceTimer = null;
        }
    }
}
