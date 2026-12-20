using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GameShelf.App.Services;

namespace GameShelf.App.Controls;

public partial class DockButton : UserControl
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(DockButton), new PropertyMetadata(string.Empty, OnVisualStateChanged));

    public static readonly DependencyProperty ActiveGlyphProperty =
        DependencyProperty.Register(nameof(ActiveGlyph), typeof(string), typeof(DockButton), new PropertyMetadata(null, OnVisualStateChanged));

    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(DockButton), new PropertyMetadata(false, OnVisualStateChanged));

    public static readonly DependencyProperty IsSpinningProperty =
        DependencyProperty.Register(nameof(IsSpinning), typeof(bool), typeof(DockButton), new PropertyMetadata(false, OnIsSpinningChanged));

    public static readonly DependencyProperty RotateOnHoverProperty =
        DependencyProperty.Register(nameof(RotateOnHover), typeof(bool), typeof(DockButton), new PropertyMetadata(false));

    public static readonly DependencyProperty BadgeCountProperty =
        DependencyProperty.Register(nameof(BadgeCount), typeof(int), typeof(DockButton), new PropertyMetadata(0, OnBadgeCountChanged));

    public static readonly DependencyProperty HasBadgeProperty =
        DependencyProperty.Register(nameof(HasBadge), typeof(bool), typeof(DockButton), new PropertyMetadata(false));

    public static readonly DependencyProperty EffectiveGlyphProperty =
        DependencyProperty.Register(nameof(EffectiveGlyph), typeof(string), typeof(DockButton), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(DockButton), new PropertyMetadata(null));

    public static readonly DependencyProperty CommandParameterProperty =
        DependencyProperty.Register(nameof(CommandParameter), typeof(object), typeof(DockButton), new PropertyMetadata(null));

    public static readonly DependencyProperty AccessibleNameProperty =
        DependencyProperty.Register(nameof(AccessibleName), typeof(string), typeof(DockButton), new PropertyMetadata(string.Empty));

    public event RoutedEventHandler? Click;

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string? ActiveGlyph
    {
        get => (string?)GetValue(ActiveGlyphProperty);
        set => SetValue(ActiveGlyphProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public bool IsSpinning
    {
        get => (bool)GetValue(IsSpinningProperty);
        set => SetValue(IsSpinningProperty, value);
    }

    public bool RotateOnHover
    {
        get => (bool)GetValue(RotateOnHoverProperty);
        set => SetValue(RotateOnHoverProperty, value);
    }

    public int BadgeCount
    {
        get => (int)GetValue(BadgeCountProperty);
        set => SetValue(BadgeCountProperty, value);
    }

    public bool HasBadge
    {
        get => (bool)GetValue(HasBadgeProperty);
        private set => SetValue(HasBadgeProperty, value);
    }

    public string EffectiveGlyph
    {
        get => (string)GetValue(EffectiveGlyphProperty);
        private set => SetValue(EffectiveGlyphProperty, value);
    }

    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    public string AccessibleName
    {
        get => (string)GetValue(AccessibleNameProperty);
        set => SetValue(AccessibleNameProperty, value);
    }

    public DockButton()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateSpinAnimation();
    }

    private void OnInnerButtonClick(object sender, RoutedEventArgs e) => Click?.Invoke(this, e);

    private (ScaleTransform? Scale, RotateTransform? Rotate, TranslateTransform? Lift) GetIconTransforms()
    {
        InnerButton.ApplyTemplate();
        if (InnerButton.Template.FindName("IconGlyph", InnerButton) is TextBlock { RenderTransform: TransformGroup tg } &&
            tg.Children.Count >= 3)
        {
            return (tg.Children[0] as ScaleTransform, tg.Children[1] as RotateTransform, tg.Children[2] as TranslateTransform);
        }
        return (null, null, null);
    }

    private void OnButtonMouseEnter(object sender, MouseEventArgs e)
    {
        var (scale, rotate, lift) = GetIconTransforms();
        int ms = AnimationHelper.GetDurationMs("AnimDockMicroMs", 150);

        if (scale is not null) AnimationHelper.AnimateScale(scale, 1.12, ms);
        if (lift is not null) AnimationHelper.AnimateDouble(lift, TranslateTransform.YProperty, -2.0, ms);
        if (rotate is not null && RotateOnHover && !IsSpinning)
        {
            AnimationHelper.AnimateDouble(rotate, RotateTransform.AngleProperty, 90.0, ms + 30);
        }
    }

    private void OnButtonMouseLeave(object sender, MouseEventArgs e)
    {
        var (scale, rotate, lift) = GetIconTransforms();
        int ms = AnimationHelper.GetDurationMs("AnimDockMicroMs", 150);

        if (scale is not null) AnimationHelper.AnimateScale(scale, 1.0, ms);
        if (lift is not null) AnimationHelper.AnimateDouble(lift, TranslateTransform.YProperty, 0.0, ms);
        if (rotate is not null && RotateOnHover && !IsSpinning)
        {
            AnimationHelper.AnimateDouble(rotate, RotateTransform.AngleProperty, 0.0, ms + 30);
        }
    }

    private void OnButtonPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var (scale, _, _) = GetIconTransforms();
        if (scale is not null) AnimationHelper.AnimateScale(scale, 0.92, 75);
    }

    private void OnButtonPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        var (scale, _, _) = GetIconTransforms();
        if (scale is not null)
        {
            double target = InnerButton.IsMouseOver ? 1.12 : 1.0;
            AnimationHelper.AnimateScale(scale, target, 170, useBackEase: true);
        }
    }

    private static void OnVisualStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockButton btn)
        {
            btn.EffectiveGlyph = btn.IsActive && !string.IsNullOrEmpty(btn.ActiveGlyph)
                ? btn.ActiveGlyph!
                : btn.Glyph;
        }
    }

    private static void OnBadgeCountChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockButton btn) btn.HasBadge = btn.BadgeCount > 0;
    }

    private static void OnIsSpinningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockButton btn) btn.UpdateSpinAnimation();
    }

    private void UpdateSpinAnimation()
    {
        if (!IsLoaded) return;

        var (_, rotate, _) = GetIconTransforms();
        if (rotate is null) return;

        if (IsSpinning && AnimationHelper.ShouldAnimate)
        {
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(950))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            rotate.BeginAnimation(RotateTransform.AngleProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = 0;
        }
    }
}
