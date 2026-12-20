using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameShelf.App.Services;

namespace GameShelf.App.Controls;

/// <summary>
/// Lightweight smooth mouse-wheel scrolling attached behavior for ScrollViewers.
/// Uses CompositionTarget.Rendering ONLY during an active ~140ms scroll gesture and
/// immediately unsubscribes once settled so idle CPU stays strictly at 0%.
/// Respects AnimationHelper.ShouldAnimate (disables smoothing when animations are off).
/// </summary>
public static class SmoothScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScrollBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(ScrollState),
            typeof(SmoothScrollBehavior),
            new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;

        if ((bool)e.NewValue)
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.PreviewMouseWheel += OnPreviewMouseWheel;
            sv.Unloaded -= OnUnloaded;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.Unloaded -= OnUnloaded;
            StopAndDetach(sv);
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv) StopAndDetach(sv);
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || e.Handled || e.Delta == 0) return;

        // Skip horizontal-only scrollbars and non-scrollable containers (e.g., TextBox PART_ContentHost)
        if (sv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled || sv.ScrollableHeight <= 0.5)
        {
            return;
        }

        // Respect global animations toggle (and Windows reduced-motion)
        if (!AnimationHelper.ShouldAnimate)
        {
            return;
        }

        var state = (ScrollState?)sv.GetValue(StateProperty);
        if (state is null)
        {
            state = new ScrollState(sv);
            sv.SetValue(StateProperty, state);
        }

        // Smooth wheel step (~96 DIPs per standard 120-delta notch)
        double step = -(e.Delta / 120.0) * 96.0;
        double baseOffset = state.IsActive ? state.TargetOffset : sv.VerticalOffset;
        double target = Math.Clamp(baseOffset + step, 0.0, sv.ScrollableHeight);

        if (Math.Abs(target - sv.VerticalOffset) < 0.5)
        {
            return;
        }

        state.Start(sv.VerticalOffset, target);
        e.Handled = true;
    }

    private static void StopAndDetach(ScrollViewer sv)
    {
        if (sv.GetValue(StateProperty) is ScrollState state)
        {
            state.Stop();
            sv.ClearValue(StateProperty);
        }
    }

    private sealed class ScrollState(ScrollViewer scrollViewer)
    {
        private const double DurationMs = 140.0;
        private readonly Stopwatch _clock = new();
        private double _startOffset;
        private bool _subscribed;

        public double TargetOffset { get; private set; }
        public bool IsActive => _subscribed;

        public void Start(double currentOffset, double targetOffset)
        {
            _startOffset = currentOffset;
            TargetOffset = targetOffset;
            _clock.Restart();

            if (!_subscribed)
            {
                _subscribed = true;
                CompositionTarget.Rendering += OnRenderFrame;
            }
        }

        public void Stop()
        {
            if (_subscribed)
            {
                _subscribed = false;
                CompositionTarget.Rendering -= OnRenderFrame;
            }
            _clock.Stop();
        }

        private void OnRenderFrame(object? sender, EventArgs e)
        {
            if (!_subscribed || !scrollViewer.IsVisible || scrollViewer.ScrollableHeight <= 0)
            {
                Stop();
                return;
            }

            double clampedTarget = Math.Clamp(TargetOffset, 0.0, scrollViewer.ScrollableHeight);
            double t = Math.Clamp(_clock.Elapsed.TotalMilliseconds / DurationMs, 0.0, 1.0);

            // Cubic ease-out: 1 - (1 - t)^3
            double inv = 1.0 - t;
            double eased = 1.0 - (inv * inv * inv);
            double nextOffset = _startOffset + (clampedTarget - _startOffset) * eased;

            scrollViewer.ScrollToVerticalOffset(nextOffset);

            if (t >= 1.0 || Math.Abs(clampedTarget - nextOffset) < 0.4)
            {
                scrollViewer.ScrollToVerticalOffset(clampedTarget);
                Stop();
            }
        }
    }
}
