using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Views;

public partial class StatsView : UserControl
{
    private StatsViewModel? _boundVm;

    public StatsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.ChartDataRefreshed -= OnChartDataRefreshed;
        }

        _boundVm = e.NewValue as StatsViewModel;
        if (_boundVm is not null)
        {
            _boundVm.ChartDataRefreshed += OnChartDataRefreshed;
            RebuildStackedSourceBar();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.ChartDataRefreshed -= OnChartDataRefreshed;
        }
    }

    private void OnChartDataRefreshed(object? sender, EventArgs e)
    {
        RebuildStackedSourceBar();

        if (AnimationHelper.ShouldAnimate)
        {
            AnimationHelper.AnimateDouble(BarsChartScale, ScaleTransform.ScaleYProperty, 1.0, 260, fromValue: 0.08);
            AnimationHelper.AnimateDouble(DailyBarsControl, OpacityProperty, 1.0, 220, fromValue: 0.25);
        }
        else
        {
            BarsChartScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BarsChartScale.ScaleY = 1.0;
            DailyBarsControl.Opacity = 1.0;
        }
    }

    private void RebuildStackedSourceBar()
    {
        SourceStackedBarHost.Children.Clear();
        SourceStackedBarHost.ColumnDefinitions.Clear();

        if (_boundVm is null || _boundVm.TimeBySource.Count == 0) return;

        for (int i = 0; i < _boundVm.TimeBySource.Count; i++)
        {
            var slice = _boundVm.TimeBySource[i];
            SourceStackedBarHost.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(Math.Max(0.02, slice.Fraction), GridUnitType.Star)
            });

            var seg = new Border
            {
                Background = slice.ColorBrush,
                Margin = i > 0 ? new Thickness(2, 0, 0, 0) : new Thickness(0),
                ToolTip = $"{slice.Label}  ·  {slice.DurationText} ({slice.PercentText})"
            };

            Grid.SetColumn(seg, i);
            SourceStackedBarHost.Children.Add(seg);
        }
    }

    private void OnGameRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MostPlayedRowViewModel row } && _boundVm is not null)
        {
            _boundVm.OpenGameCommand.Execute(row.GameId);
            e.Handled = true;
        }
    }

    private void OnRecentSessionClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecentSessionRowViewModel row } && _boundVm is not null)
        {
            _boundVm.OpenGameCommand.Execute(row.GameId);
            e.Handled = true;
        }
    }
}
