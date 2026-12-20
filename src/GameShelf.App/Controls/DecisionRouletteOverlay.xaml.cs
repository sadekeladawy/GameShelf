using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Controls;

public partial class DecisionRouletteOverlay : UserControl
{
    private MainViewModel? _boundMainVm;
    private bool _isOpen;
    private DispatcherTimer? _spinTimer;
    private int _currentStep;
    private int _totalSteps;
    private int _targetWinnerIndex;

    public DecisionRouletteOverlay()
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
            _boundMainVm.DecisionRoulette.PropertyChanged += OnRoulettePropertyChanged;
            _boundMainVm.DecisionRoulette.SpinRequested += OnSpinRequested;
            SyncOpen(_boundMainVm.DecisionRoulette.IsOpen, animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopSpinTimer();
        Unhook();
    }

    private void Unhook()
    {
        if (_boundMainVm is not null)
        {
            _boundMainVm.DecisionRoulette.PropertyChanged -= OnRoulettePropertyChanged;
            _boundMainVm.DecisionRoulette.SpinRequested -= OnSpinRequested;
        }
    }

    private void OnRoulettePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DecisionRouletteViewModel.IsOpen) && _boundMainVm is not null)
        {
            SyncOpen(_boundMainVm.DecisionRoulette.IsOpen, animate: true);
        }
    }

    private void OnSpinRequested(object? sender, int targetWinnerIndex)
    {
        if (_boundMainVm is null) return;
        var vm = _boundMainVm.DecisionRoulette;
        int count = vm.Candidates.Count;
        if (count == 0) return;

        StopSpinTimer();

        if (!AnimationHelper.ShouldAnimate || count == 1)
        {
            var picked = vm.CompleteSpin(targetWinnerIndex);
            if (picked is not null)
            {
                _boundMainVm.Ambient.SetTargetColorImmediate(picked.Game.AmbientColorHex, isDetailsBoost: false, allowAnimation: false);
            }
            return;
        }

        // Smooth cubic-eased spin deceleration across ~2 full laps + exact landing on targetWinnerIndex
        _targetWinnerIndex = targetWinnerIndex;
        _currentStep = 0;
        int laps = count <= 3 ? 3 : 2;
        _totalSteps = (laps * count) + targetWinnerIndex;

        _spinTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(55)
        };
        _spinTimer.Tick += OnSpinTimerTick;
        vm.SetHighlightedIndex(0);
        _spinTimer.Start();
    }

    private void OnSpinTimerTick(object? sender, EventArgs e)
    {
        if (_boundMainVm is null || !_boundMainVm.DecisionRoulette.IsOpen)
        {
            StopSpinTimer();
            return;
        }

        var vm = _boundMainVm.DecisionRoulette;
        int count = vm.Candidates.Count;
        if (count == 0)
        {
            StopSpinTimer();
            return;
        }

        _currentStep++;
        int slotIndex = _currentStep % count;

        if (_currentStep >= _totalSteps)
        {
            StopSpinTimer();
            var picked = vm.CompleteSpin(_targetWinnerIndex);
            if (picked is not null)
            {
                _boundMainVm.Ambient.SetTargetColorImmediate(picked.Game.AmbientColorHex, isDetailsBoost: false, allowAnimation: true);
            }
            return;
        }

        vm.SetHighlightedIndex(slotIndex);

        // Cubic ease-out interval progression: 55 ms -> 270 ms for satisfying roulette deceleration
        double progress = _currentStep / (double)Math.Max(1, _totalSteps);
        double eased = progress * progress * progress;
        double nextMs = 55.0 + (215.0 * eased);
        if (_spinTimer is not null)
        {
            _spinTimer.Interval = TimeSpan.FromMilliseconds(nextMs);
        }
    }

    private void StopSpinTimer()
    {
        if (_spinTimer is not null)
        {
            _spinTimer.Stop();
            _spinTimer.Tick -= OnSpinTimerTick;
            _spinTimer = null;
        }
    }

    private void SyncOpen(bool open, bool animate)
    {
        if (open == _isOpen) return;
        _isOpen = open;

        if (!open)
        {
            StopSpinTimer();
        }

        int ms = AnimationHelper.GetDurationMs("AnimDrawerMs", 210);
        if (open)
        {
            Visibility = Visibility.Visible;
            if (animate && AnimationHelper.ShouldAnimate)
            {
                AnimationHelper.AnimateDouble(BackdropScrim, OpacityProperty, 1.0, ms - 30, fromValue: 0.0);
                AnimationHelper.AnimateDouble(RouletteRoot, OpacityProperty, 1.0, ms, fromValue: 0.0);
                AnimationHelper.AnimateDouble(RouletteScale, ScaleTransform.ScaleXProperty, 1.0, ms, fromValue: 0.95);
                AnimationHelper.AnimateDouble(RouletteScale, ScaleTransform.ScaleYProperty, 1.0, ms, fromValue: 0.95);
                AnimationHelper.AnimateDouble(RouletteSlide, TranslateTransform.YProperty, 0.0, ms, fromValue: 12.0);
            }
            else
            {
                BackdropScrim.BeginAnimation(OpacityProperty, null);
                RouletteRoot.BeginAnimation(OpacityProperty, null);
                RouletteScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                RouletteScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                RouletteSlide.BeginAnimation(TranslateTransform.YProperty, null);
                BackdropScrim.Opacity = 1.0;
                RouletteRoot.Opacity = 1.0;
                RouletteScale.ScaleX = 1.0;
                RouletteScale.ScaleY = 1.0;
                RouletteSlide.Y = 0.0;
            }
        }
        else
        {
            if (animate && AnimationHelper.ShouldAnimate)
            {
                int closeMs = Math.Max(110, ms - 50);
                AnimationHelper.AnimateDouble(RouletteSlide, TranslateTransform.YProperty, 10.0, closeMs);
                AnimationHelper.AnimateDouble(RouletteRoot, OpacityProperty, 0.0, closeMs);
                AnimationHelper.AnimateDouble(BackdropScrim, OpacityProperty, 0.0, closeMs, completed: (_, _) =>
                {
                    if (!_isOpen) Visibility = Visibility.Collapsed;
                });
            }
            else
            {
                BackdropScrim.Opacity = 0.0;
                RouletteRoot.Opacity = 0.0;
                Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnBackdropClick(object sender, MouseButtonEventArgs e)
    {
        _boundMainVm?.CloseDecisionRouletteCommand.Execute(null);
    }

    private void OnOverlayPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _boundMainVm?.CloseDecisionRouletteCommand.Execute(null);
            e.Handled = true;
        }
    }
}
