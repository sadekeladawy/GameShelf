using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GameShelf.App.Services;

/// <summary>
/// Central GPU-only animation helper that reads durations/easings from Theme.xaml and honors both
/// Windows "Animation effects" (SystemParameters.ClientAreaAnimation) and the in-app Animations toggle.
/// </summary>
public static class AnimationHelper
{
    public static bool UserAnimationsEnabled { get; set; } = true;

    public static bool ShouldAnimate
    {
        get
        {
            if (!UserAnimationsEnabled) return false;
            try
            {
                return SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
            }
            catch
            {
                return true;
            }
        }
    }

    public static IEasingFunction EaseOut =>
        Application.Current?.TryFindResource("EaseOutCubic") as IEasingFunction
        ?? FallbackEaseOut;

    public static IEasingFunction BackEaseOut =>
        Application.Current?.TryFindResource("EaseOutBack") as IEasingFunction
        ?? FallbackBackEase;

    private static readonly IEasingFunction FallbackEaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction FallbackBackEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    public static int GetDurationMs(string resourceKey, int fallbackMs)
    {
        if (Application.Current?.TryFindResource(resourceKey) is int ms && ms >= 0)
        {
            return ms;
        }
        return fallbackMs;
    }

    public static void AnimateDouble(
        IAnimatable target,
        DependencyProperty property,
        double toValue,
        int durationMs = 180,
        double? fromValue = null,
        EventHandler? completed = null,
        IEasingFunction? easing = null,
        int delayMs = 0)
    {
        if (!ShouldAnimate || durationMs <= 0)
        {
            target.BeginAnimation(property, null);
            if (target is DependencyObject dep)
            {
                dep.SetValue(property, toValue);
            }

            completed?.Invoke(target, EventArgs.Empty);
            return;
        }

        bool useStop = delayMs <= 0;
        if (target is DependencyObject depTarget)
        {
            if (!fromValue.HasValue)
            {
                fromValue = (double)depTarget.GetValue(property);
            }

            if (useStop)
            {
                depTarget.SetValue(property, toValue);
            }
            else if (fromValue.HasValue)
            {
                depTarget.SetValue(property, fromValue.Value);
            }
        }

        var anim = new DoubleAnimation
        {
            From = fromValue,
            To = toValue,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = easing ?? EaseOut,
            FillBehavior = useStop ? FillBehavior.Stop : FillBehavior.HoldEnd
        };

        if (delayMs > 0)
        {
            anim.BeginTime = TimeSpan.FromMilliseconds(delayMs);
            anim.Completed += (s, a) =>
            {
                if (target is DependencyObject dep)
                {
                    dep.SetValue(property, toValue);
                }
                target.BeginAnimation(property, null);
            };
        }

        if (completed is not null)
        {
            anim.Completed += completed;
        }

        target.BeginAnimation(property, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public static void AnimateScale(ScaleTransform scale, double toScale, int durationMs = 150, bool useBackEase = false)
    {
        var ease = useBackEase ? BackEaseOut : EaseOut;
        AnimateDouble(scale, ScaleTransform.ScaleXProperty, toScale, durationMs, easing: ease);
        AnimateDouble(scale, ScaleTransform.ScaleYProperty, toScale, durationMs, easing: ease);
    }

    /// <summary>
    /// Crisp 1.0 -> 1.32 -> 1.0 pop animation (used when toggling favorite heart).
    /// </summary>
    public static void AnimatePop(ScaleTransform scale)
    {
        if (!ShouldAnimate)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
            return;
        }

        int totalMs = GetDurationMs("AnimFavoritePopMs", 240);
        int peakMs = (int)(totalMs * 0.45);

        DoubleAnimationUsingKeyFrames BuildKeyFrames()
        {
            var kf = new DoubleAnimationUsingKeyFrames();
            kf.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            kf.KeyFrames.Add(new EasingDoubleKeyFrame(1.14, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(peakMs)), EaseOut));
            kf.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(totalMs)), EaseOut));
            return kf;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, BuildKeyFrames(), HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, BuildKeyFrames(), HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// GPU-only entrance animation: fades 0 -> 1 and slides Y from fromY -> 0 with optional stagger delay.
    /// </summary>
    public static void AnimateEntrance(UIElement element, TranslateTransform transform, double fromY = 12, int durationMs = 240, int delayMs = 0)
    {
        if (!ShouldAnimate)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            element.Opacity = 1.0;
            transform.Y = 0.0;
            return;
        }

        element.Opacity = 0.0;
        transform.Y = fromY;
        AnimateDouble(element, UIElement.OpacityProperty, 1.0, durationMs, fromValue: 0.0, delayMs: delayMs);
        AnimateDouble(transform, TranslateTransform.YProperty, 0.0, durationMs, fromValue: fromY, delayMs: delayMs);
    }
}
