using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Models;

namespace GameShelf.App.Controls;

public partial class HomeHaveTimeStrip : UserControl
{
    private MainViewModel? _boundMainVm;
    private bool _stripVisible;

    public HomeHaveTimeStrip()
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
            SyncStripOpen(_boundMainVm.FitMyTime.IsHomeStripOpen, animate: false);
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
        if (_boundMainVm is null) return;

        if (e.PropertyName == nameof(FitMyTimePanelViewModel.IsHomeStripOpen))
        {
            SyncStripOpen(_boundMainVm.FitMyTime.IsHomeStripOpen, animate: true);
        }
        else if (e.PropertyName == nameof(FitMyTimePanelViewModel.IsHomeCustomInputVisible) &&
                 _boundMainVm.FitMyTime.IsHomeCustomInputVisible)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                InlineCustomBox.Focus();
                InlineCustomBox.SelectAll();
            });
        }
    }

    private void OnSurprisePicked(object? sender, FitMyTimeCardViewModel picked)
    {
        if (!AnimationHelper.ShouldAnimate) return;
        AnimationHelper.AnimatePop(SurpriseChipScale);
        if (_boundMainVm?.FitMyTime.IsHomeStripOpen == true && _boundMainVm.FitMyTime.IsSurpriseHighlightMode)
        {
            AnimationHelper.AnimateDouble(SurpriseHighlightCard, OpacityProperty, 1.0, 210, fromValue: 0.35);
            AnimationHelper.AnimateDouble(SurpriseCardScale, ScaleTransform.ScaleXProperty, 1.0, 210, fromValue: 0.96);
            AnimationHelper.AnimateDouble(SurpriseCardScale, ScaleTransform.ScaleYProperty, 1.0, 210, fromValue: 0.96);
        }
    }

    private void SyncStripOpen(bool open, bool animate)
    {
        if (open == _stripVisible)
        {
            if (open && animate && AnimationHelper.ShouldAnimate)
            {
                // Subtle content refresh fade when switching between durations while already open
                AnimationHelper.AnimateDouble(ResultStripHost, OpacityProperty, 1.0, 160, fromValue: 0.65);
            }
            return;
        }

        _stripVisible = open;
        int ms = AnimationHelper.GetDurationMs("AnimDrawerMs", 200);

        if (open)
        {
            ResultStripHost.Visibility = Visibility.Visible;
            UpdateGridColumns(ActualWidth);

            if (animate && AnimationHelper.ShouldAnimate)
            {
                AnimationHelper.AnimateDouble(ResultStripHost, OpacityProperty, 1.0, ms, fromValue: 0.0);
                AnimationHelper.AnimateDouble(ResultStripTranslate, TranslateTransform.YProperty, 0.0, ms, fromValue: -10.0);
            }
            else
            {
                ResultStripHost.BeginAnimation(OpacityProperty, null);
                ResultStripTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                ResultStripHost.Opacity = 1.0;
                ResultStripTranslate.Y = 0.0;
            }
        }
        else
        {
            if (animate && AnimationHelper.ShouldAnimate)
            {
                int closeMs = Math.Max(110, ms - 60);
                AnimationHelper.AnimateDouble(ResultStripTranslate, TranslateTransform.YProperty, -8.0, closeMs);
                AnimationHelper.AnimateDouble(ResultStripHost, OpacityProperty, 0.0, closeMs, completed: (_, _) =>
                {
                    if (!_stripVisible)
                    {
                        ResultStripHost.Visibility = Visibility.Collapsed;
                    }
                });
            }
            else
            {
                ResultStripHost.BeginAnimation(OpacityProperty, null);
                ResultStripTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                ResultStripHost.Opacity = 0.0;
                ResultStripTranslate.Y = -8.0;
                ResultStripHost.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnStripSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateGridColumns(e.NewSize.Width);
    }

    private void UpdateGridColumns(double width)
    {
        if (width <= 0) return;
        var panel = FindVisualChild<UniformGrid>(HomeSuggestionsGrid);
        if (panel is not null)
        {
            panel.Columns = width >= 960 ? 3 : (width >= 600 ? 2 : 1);
        }
    }

    private void OnCustomChipClick(object sender, RoutedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_boundMainVm?.FitMyTime.IsHomeCustomInputVisible == true)
            {
                InlineCustomBox.Focus();
                InlineCustomBox.SelectAll();
            }
        });
    }

    private void OnInlineCustomKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _boundMainVm?.ApplyHomeHaveTimeCustomCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _boundMainVm?.CloseHomeHaveTimeStripCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnBudgetIndicatorClick(object sender, RoutedEventArgs e)
    {
        _boundMainVm?.NavigateCommand.Execute(NavigationSection.Stats);
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
}
