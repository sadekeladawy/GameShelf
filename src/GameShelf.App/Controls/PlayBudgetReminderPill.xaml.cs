using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Controls;

public partial class PlayBudgetReminderPill : UserControl
{
    private MainViewModel? _boundMainVm;
    private bool _isShown;

    public PlayBudgetReminderPill()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundMainVm = e.NewValue as MainViewModel;
        if (_boundMainVm is not null)
        {
            _boundMainVm.PlayBudgetReminder.PropertyChanged += OnReminderChanged;
            SyncVisibility(_boundMainVm.PlayBudgetReminder.IsVisible, animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

    private void Unhook()
    {
        if (_boundMainVm is not null)
        {
            _boundMainVm.PlayBudgetReminder.PropertyChanged -= OnReminderChanged;
        }
    }

    private void OnReminderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayBudgetReminderViewModel.IsVisible) && _boundMainVm is not null)
        {
            SyncVisibility(_boundMainVm.PlayBudgetReminder.IsVisible, animate: true);
        }
    }

    private void SyncVisibility(bool show, bool animate)
    {
        if (show == _isShown) return;
        _isShown = show;

        int ms = AnimationHelper.GetDurationMs("AnimToastMs", 220);
        if (show)
        {
            Visibility = Visibility.Visible;
            if (animate && AnimationHelper.ShouldAnimate)
            {
                AnimationHelper.AnimateDouble(PillRoot, OpacityProperty, 1.0, ms, fromValue: 0.0);
                AnimationHelper.AnimateDouble(PillSlide, TranslateTransform.YProperty, 0.0, ms, fromValue: 18.0);
            }
            else
            {
                PillRoot.BeginAnimation(OpacityProperty, null);
                PillSlide.BeginAnimation(TranslateTransform.YProperty, null);
                PillRoot.Opacity = 1.0;
                PillSlide.Y = 0.0;
            }
        }
        else
        {
            if (animate && AnimationHelper.ShouldAnimate)
            {
                int closeMs = Math.Max(120, ms - 40);
                AnimationHelper.AnimateDouble(PillSlide, TranslateTransform.YProperty, 14.0, closeMs);
                AnimationHelper.AnimateDouble(PillRoot, OpacityProperty, 0.0, closeMs, completed: (_, _) =>
                {
                    if (!_isShown) Visibility = Visibility.Collapsed;
                });
            }
            else
            {
                PillRoot.Opacity = 0.0;
                PillSlide.Y = 18.0;
                Visibility = Visibility.Collapsed;
            }
        }
    }
}
