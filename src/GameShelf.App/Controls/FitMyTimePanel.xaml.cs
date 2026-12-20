using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Controls;

public partial class FitMyTimePanel : UserControl
{
    private MainViewModel? _boundMainVm;
    private bool _isOpen;

    public FitMyTimePanel()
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
            _boundMainVm.FitMyTime.PropertyChanged += OnFitMyTimePropertyChanged;
            _boundMainVm.FitMyTime.SurprisePicked += OnSurprisePicked;
            SyncOpen(_boundMainVm.FitMyTime.IsOpen, animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

    private void Unhook()
    {
        if (_boundMainVm is not null)
        {
            _boundMainVm.FitMyTime.PropertyChanged -= OnFitMyTimePropertyChanged;
            _boundMainVm.FitMyTime.SurprisePicked -= OnSurprisePicked;
        }
    }

    private void OnFitMyTimePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FitMyTimePanelViewModel.IsOpen) && _boundMainVm is not null)
        {
            SyncOpen(_boundMainVm.FitMyTime.IsOpen, animate: true);
        }
    }

    private void OnSurprisePicked(object? sender, FitMyTimeCardViewModel picked)
    {
        if (!AnimationHelper.ShouldAnimate) return;
        AnimationHelper.AnimatePop(SurpriseScale);
        AnimationHelper.AnimateDouble(SuggestionsItemsControl, OpacityProperty, 1.0, 210, fromValue: 0.52);
    }

    private void SyncOpen(bool open, bool animate)
    {
        if (open == _isOpen) return;
        _isOpen = open;

        int ms = AnimationHelper.GetDurationMs("AnimDrawerMs", 220);
        if (open)
        {
            Visibility = Visibility.Visible;
            if (animate && AnimationHelper.ShouldAnimate)
            {
                AnimationHelper.AnimateDouble(BackdropScrim, OpacityProperty, 1.0, ms - 30, fromValue: 0.0);
                AnimationHelper.AnimateDouble(PanelRoot, OpacityProperty, 1.0, ms, fromValue: 0.0);
                AnimationHelper.AnimateDouble(PanelScale, ScaleTransform.ScaleXProperty, 1.0, ms, fromValue: 0.96);
                AnimationHelper.AnimateDouble(PanelScale, ScaleTransform.ScaleYProperty, 1.0, ms, fromValue: 0.96);
                AnimationHelper.AnimateDouble(PanelSlide, TranslateTransform.YProperty, 0.0, ms, fromValue: 12.0);
            }
            else
            {
                BackdropScrim.BeginAnimation(OpacityProperty, null);
                PanelRoot.BeginAnimation(OpacityProperty, null);
                PanelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                PanelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                PanelSlide.BeginAnimation(TranslateTransform.YProperty, null);
                BackdropScrim.Opacity = 1.0;
                PanelRoot.Opacity = 1.0;
                PanelScale.ScaleX = 1.0;
                PanelScale.ScaleY = 1.0;
                PanelSlide.Y = 0.0;
            }
        }
        else
        {
            if (animate && AnimationHelper.ShouldAnimate)
            {
                int closeMs = Math.Max(120, ms - 50);
                AnimationHelper.AnimateDouble(PanelSlide, TranslateTransform.YProperty, 10.0, closeMs);
                AnimationHelper.AnimateDouble(PanelRoot, OpacityProperty, 0.0, closeMs);
                AnimationHelper.AnimateDouble(BackdropScrim, OpacityProperty, 0.0, closeMs, completed: (_, _) =>
                {
                    if (!_isOpen) Visibility = Visibility.Collapsed;
                });
            }
            else
            {
                BackdropScrim.Opacity = 0.0;
                PanelRoot.Opacity = 0.0;
                Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnBackdropClick(object sender, MouseButtonEventArgs e)
    {
        _boundMainVm?.CloseFitMyTimeCommand.Execute(null);
    }

    private void OnPanelPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _boundMainVm?.CloseFitMyTimeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnCustomInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _boundMainVm?.ApplyCustomFitMinutesCommand.Execute(null);
            e.Handled = true;
        }
    }
}
