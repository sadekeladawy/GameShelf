using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GameShelf.App.Services;

namespace GameShelf.App.Controls;

public partial class ToastPill : UserControl
{
    public static readonly DependencyProperty IsShownProperty =
        DependencyProperty.Register(nameof(IsShown), typeof(bool), typeof(ToastPill), new PropertyMetadata(false, OnIsShownChanged));

    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.Register(nameof(Message), typeof(string), typeof(ToastPill), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IconGlyphProperty =
        DependencyProperty.Register(nameof(IconGlyph), typeof(string), typeof(ToastPill), new PropertyMetadata("\uE73E"));

    public static readonly DependencyProperty ShowProgressProperty =
        DependencyProperty.Register(nameof(ShowProgress), typeof(bool), typeof(ToastPill), new PropertyMetadata(false, OnProgressStateChanged));

    public static readonly DependencyProperty IsIndeterminateProperty =
        DependencyProperty.Register(nameof(IsIndeterminate), typeof(bool), typeof(ToastPill), new PropertyMetadata(true, OnProgressStateChanged));

    public static readonly DependencyProperty EffectiveIsIndeterminateProperty =
        DependencyProperty.Register(nameof(EffectiveIsIndeterminate), typeof(bool), typeof(ToastPill), new PropertyMetadata(false));

    public static readonly DependencyProperty ProgressPercentProperty =
        DependencyProperty.Register(nameof(ProgressPercent), typeof(double), typeof(ToastPill), new PropertyMetadata(0.0));

    public static readonly DependencyProperty ShowActionButtonProperty =
        DependencyProperty.Register(nameof(ShowActionButton), typeof(bool), typeof(ToastPill), new PropertyMetadata(true));

    public static readonly DependencyProperty ActionToolTipProperty =
        DependencyProperty.Register(nameof(ActionToolTip), typeof(string), typeof(ToastPill), new PropertyMetadata("Dismiss"));

    public static readonly DependencyProperty ActionCommandProperty =
        DependencyProperty.Register(nameof(ActionCommand), typeof(ICommand), typeof(ToastPill), new PropertyMetadata(null));

    public bool IsShown
    {
        get => (bool)GetValue(IsShownProperty);
        set => SetValue(IsShownProperty, value);
    }

    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public string IconGlyph
    {
        get => (string)GetValue(IconGlyphProperty);
        set => SetValue(IconGlyphProperty, value);
    }

    public bool ShowProgress
    {
        get => (bool)GetValue(ShowProgressProperty);
        set => SetValue(ShowProgressProperty, value);
    }

    public bool IsIndeterminate
    {
        get => (bool)GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public bool EffectiveIsIndeterminate
    {
        get => (bool)GetValue(EffectiveIsIndeterminateProperty);
        private set => SetValue(EffectiveIsIndeterminateProperty, value);
    }

    public double ProgressPercent
    {
        get => (double)GetValue(ProgressPercentProperty);
        set => SetValue(ProgressPercentProperty, value);
    }

    public bool ShowActionButton
    {
        get => (bool)GetValue(ShowActionButtonProperty);
        set => SetValue(ShowActionButtonProperty, value);
    }

    public string ActionToolTip
    {
        get => (string)GetValue(ActionToolTipProperty);
        set => SetValue(ActionToolTipProperty, value);
    }

    public ICommand? ActionCommand
    {
        get => (ICommand?)GetValue(ActionCommandProperty);
        set => SetValue(ActionCommandProperty, value);
    }

    public ToastPill()
    {
        InitializeComponent();
    }

    private static void OnIsShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ToastPill pill)
        {
            pill.UpdateEffectiveIndeterminate();
            pill.AnimateVisibility((bool)e.NewValue);
        }
    }

    private static void OnProgressStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ToastPill pill)
        {
            pill.UpdateEffectiveIndeterminate();
        }
    }

    private void UpdateEffectiveIndeterminate()
    {
        EffectiveIsIndeterminate = IsShown && ShowProgress && IsIndeterminate;
    }

    private void AnimateVisibility(bool show)
    {
        int ms = AnimationHelper.GetDurationMs("AnimToastMs", 200);
        if (show)
        {
            Visibility = Visibility.Visible;
            IsHitTestVisible = true;
            AnimationHelper.AnimateDouble(this, OpacityProperty, 1.0, ms);
            AnimationHelper.AnimateDouble(SlideTransform, System.Windows.Media.TranslateTransform.YProperty, 0.0, ms);
        }
        else
        {
            IsHitTestVisible = false;
            AnimationHelper.AnimateDouble(SlideTransform, System.Windows.Media.TranslateTransform.YProperty, 10.0, Math.Max(120, ms - 40));
            AnimationHelper.AnimateDouble(this, OpacityProperty, 0.0, Math.Max(120, ms - 40), completed: (_, _) =>
            {
                if (!IsShown)
                {
                    Visibility = Visibility.Collapsed;
                }
            });
        }
    }
}
