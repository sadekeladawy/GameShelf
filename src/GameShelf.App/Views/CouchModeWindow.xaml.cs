using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

/// <summary>
/// Strictly lazily-created 10-foot fullscreen cinema overlay (v2.1.0 Cinema Overhaul).
/// Never instantiated at startup; dual-layer crossfading backdrops, fluid interpolated rail scroll,
/// animated category underline, X Quick Action &amp; Wiki drawer, Y Time &amp; Roulette picker, and complete
/// image/timer teardown on close, game launch, or Deep Tray Hibernation.
/// </summary>
public partial class CouchModeWindow : Window
{
    private const double TargetBackdropOpacity = 0.72;

    private static readonly DependencyProperty AnimatedRailOffsetProperty =
        DependencyProperty.Register(
            nameof(AnimatedRailOffset),
            typeof(double),
            typeof(CouchModeWindow),
            new PropertyMetadata(0.0, OnAnimatedRailOffsetChanged));

    private readonly CouchModeViewModel _viewModel;
    private readonly AmbientColorController _ambientController = new();
    private readonly IThemeAudioService? _themeAudioService;
    private readonly AppSettings _settings;
    private DispatcherTimer? _clockTimer;
    private CancellationTokenSource? _backdropLoadCts;
    private bool _backdropAIsFront;
    private string? _currentBackdropPath;
    private ScrollViewer? _carouselScrollViewer;
    private bool _isClosingAnimated;
    private bool _forceImmediateClose;

    public CouchModeViewModel ViewModel => _viewModel;

    public event EventHandler<GameCardViewModel>? PlayGameRequested;
    public event EventHandler<GameCardViewModel>? ToggleFavoriteRequested;

    private double AnimatedRailOffset
    {
        get => (double)GetValue(AnimatedRailOffsetProperty);
        set => SetValue(AnimatedRailOffsetProperty, value);
    }

    private static void OnAnimatedRailOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CouchModeWindow win && win._carouselScrollViewer is not null && e.NewValue is double offset)
        {
            win._carouselScrollViewer.ScrollToHorizontalOffset(offset);
        }
    }

    public CouchModeWindow(
        IEnumerable<GameCardViewModel> allGames,
        AppSettings settings,
        ControllerBatteryInfo? battery = null,
        IThemeAudioService? themeAudioService = null,
        CouchModeHostCallbacks? callbacks = null)
    {
        InitializeComponent();
        _settings = settings;
        _themeAudioService = themeAudioService;

        if (_settings.EnableAnimations)
        {
            Opacity = 0.0;
        }

        _viewModel = new CouchModeViewModel();
        DataContext = _viewModel;

        _ambientController.BindBrushes(CouchAmbientTintBrush, CouchAmbientHighlightStop);
        _ambientController.UpdateSettings(settings);

        _viewModel.SelectionChanged += OnSelectionChanged;
        _viewModel.PlayRequested += OnPlayRequested;
        _viewModel.ToggleFavoriteRequested += OnToggleFavoriteRequested;
        _viewModel.ExitRequested += OnExitRequested;
        _viewModel.OverlayModeChanged += OnOverlayModeChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        _viewModel.Load(allGames, battery, callbacks);

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _clockTimer.Tick += OnClockTick;
        _clockTimer.Start();

        Closed += OnWindowClosed;
    }

    public void HandleGamepadInput(GamepadAction action) => _viewModel.HandleGamepadAction(action);

    public void UpdateBatteryInfo(ControllerBatteryInfo info) => _viewModel.UpdateBattery(info);

    /// <summary>Immediately closes without fade-out (used for tray hibernation or app shutdown).</summary>
    public void CloseImmediately()
    {
        _forceImmediateClose = true;
        Close();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _carouselScrollViewer = FindVisualChild<ScrollViewer>(CarouselListBox);
        UpdateActiveTabUnderline(animate: false);

        if (_settings.EnableAnimations)
        {
            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            Opacity = 1.0;
        }

        // Trigger initial backdrop load & rail positioning now that visual tree is measured
        if (_viewModel.SelectedGame is { } initial)
        {
            _ = CrossfadeBackdropAsync(initial.HeroBackdropPath, animate: false);
            ScrollRailSmoothToSelected(animate: false);
        }
    }

    private void OnClockTick(object? sender, EventArgs e) => _viewModel.UpdateClock();

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CouchModeViewModel.ActiveTab))
        {
            Dispatcher.BeginInvoke(() => UpdateActiveTabUnderline(animate: IsLoaded && _settings.EnableAnimations));
        }
    }

    private void OnOverlayModeChanged(object? sender, CouchOverlayMode mode)
    {
        if (!_settings.EnableAnimations || !IsLoaded) return;

        if (mode is CouchOverlayMode.QuickActions or CouchOverlayMode.WikiChecklist)
        {
            var slide = new DoubleAnimation(36.0, 0.0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            RightDrawerTranslate.BeginAnimation(TranslateTransform.XProperty, slide);
        }
        else if (mode == CouchOverlayMode.TimeAndRoulette)
        {
            var rise = new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            TimePickerTranslate.BeginAnimation(TranslateTransform.YProperty, rise);
        }
    }

    private void OnSelectionChanged(object? sender, GameCardViewModel? card)
    {
        _ambientController.SetTargetColorImmediate(card?.AmbientColorHex, isDetailsBoost: true, allowAnimation: IsVisible && _settings.EnableAnimations);
        _ = CrossfadeBackdropAsync(card?.HeroBackdropPath, animate: IsVisible && _settings.EnableAnimations);
        AnimateHeroContentTransition();

        if (card is not null && !string.IsNullOrWhiteSpace(card.ThemeAudioPath))
        {
            _themeAudioService?.PlayForGame(card.ThemeAudioPath, _settings);
        }
        else
        {
            _themeAudioService?.StopAndClose();
        }
    }

    private async Task CrossfadeBackdropAsync(string? path, bool animate)
    {
        if (string.Equals(_currentBackdropPath, path, StringComparison.OrdinalIgnoreCase) &&
            (_backdropAIsFront ? BackdropA.Source : BackdropB.Source) is not null)
        {
            return;
        }

        _currentBackdropPath = path;

        _backdropLoadCts?.Cancel();
        _backdropLoadCts?.Dispose();
        _backdropLoadCts = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            FadeBackdropLayer(BackdropA, 0.0, animate ? 200 : 0);
            FadeBackdropLayer(BackdropB, 0.0, animate ? 200 : 0);
            return;
        }

        var cts = new CancellationTokenSource();
        _backdropLoadCts = cts;
        var token = cts.Token;

        BitmapSource? bitmap = null;
        try
        {
            var cache = LazyImage.CacheService;
            if (cache is not null)
            {
                bitmap = await cache.LoadAsync(path, 1280, token).ConfigureAwait(true);
            }
            else if (System.IO.File.Exists(path))
            {
                bitmap = await Task.Run(() =>
                {
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.DecodePixelWidth = 1280;
                    img.UriSource = new Uri(path, UriKind.Absolute);
                    img.EndInit();
                    img.Freeze();
                    return (BitmapSource)img;
                }, token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (token.IsCancellationRequested || !ReferenceEquals(_backdropLoadCts, cts)) return;

        var incoming = _backdropAIsFront ? BackdropB : BackdropA;
        var outgoing = _backdropAIsFront ? BackdropA : BackdropB;
        _backdropAIsFront = !_backdropAIsFront;

        incoming.Source = bitmap;
        Panel.SetZIndex(incoming, 1);
        Panel.SetZIndex(outgoing, 0);

        int durMs = animate ? 260 : 0;
        FadeBackdropLayer(incoming, bitmap is not null ? TargetBackdropOpacity : 0.0, durMs);
        FadeBackdropLayer(outgoing, 0.0, durMs);
    }

    private static void FadeBackdropLayer(Image layer, double toOpacity, int durationMs)
    {
        if (durationMs <= 0)
        {
            layer.BeginAnimation(OpacityProperty, null);
            layer.Opacity = toOpacity;
            if (toOpacity <= 0.001) layer.Source = null;
            return;
        }

        var anim = new DoubleAnimation(toOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        if (toOpacity <= 0.001)
        {
            anim.Completed += (_, _) =>
            {
                if (layer.Opacity <= 0.01) layer.Source = null;
            };
        }
        layer.BeginAnimation(OpacityProperty, anim);
    }

    private void AnimateHeroContentTransition()
    {
        if (!IsVisible || !_settings.EnableAnimations) return;

        var fade = new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var settle = new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        HeroContentPanel.BeginAnimation(OpacityProperty, fade);
        HeroContentTranslate.BeginAnimation(TranslateTransform.YProperty, settle);
    }

    private void UpdateActiveTabUnderline(bool animate)
    {
        if (!IsLoaded) return;

        Button activeBtn = _viewModel.ActiveTab switch
        {
            CouchCategoryTab.PlayingNow => TabBtnPlaying,
            CouchCategoryTab.UpNext => TabBtnUpNext,
            CouchCategoryTab.Favorites => TabBtnFavorites,
            CouchCategoryTab.Recent => TabBtnRecent,
            _ => TabBtnAll
        };

        try
        {
            var pt = activeBtn.TransformToAncestor(TabsStripHost).Transform(new Point(0, 0));
            double targetX = pt.X + 12;
            double targetW = Math.Max(22, activeBtn.ActualWidth - 24);

            if (animate)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(220);
                ActiveTabUnderlineTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, dur) { EasingFunction = ease });
                ActiveTabUnderline.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, dur) { EasingFunction = ease });
            }
            else
            {
                ActiveTabUnderlineTransform.BeginAnimation(TranslateTransform.XProperty, null);
                ActiveTabUnderline.BeginAnimation(WidthProperty, null);
                ActiveTabUnderlineTransform.X = targetX;
                ActiveTabUnderline.Width = targetW;
            }
        }
        catch { }
    }

    private void OnCarouselSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ScrollRailSmoothToSelected(animate: IsLoaded && _settings.EnableAnimations);
    }

    private void ScrollRailSmoothToSelected(bool animate)
    {
        _carouselScrollViewer ??= FindVisualChild<ScrollViewer>(CarouselListBox);
        if (_carouselScrollViewer is null || _viewModel.SelectedIndex < 0) return;

        const double cardStep = 174.0; // 156 width + 18 right margin
        double viewport = _carouselScrollViewer.ViewportWidth;
        if (viewport <= 0) viewport = ActualWidth;

        // PS5-style comfortable left-third anchor (~18% from left edge)
        double anchorLead = Math.Max(24.0, viewport * 0.16);
        double desired = Math.Max(0.0, (_viewModel.SelectedIndex * cardStep) - anchorLead);
        double maxOffset = Math.Max(0.0, _carouselScrollViewer.ScrollableWidth);
        double target = Math.Clamp(desired, 0.0, maxOffset);

        if (!animate)
        {
            BeginAnimation(AnimatedRailOffsetProperty, null);
            AnimatedRailOffset = target;
            _carouselScrollViewer.ScrollToHorizontalOffset(target);
            return;
        }

        double current = _carouselScrollViewer.HorizontalOffset;
        var anim = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(AnimatedRailOffsetProperty, anim);
    }

    private void OnCarouselPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _carouselScrollViewer ??= FindVisualChild<ScrollViewer>(CarouselListBox);
        if (_carouselScrollViewer is null) return;

        double target = Math.Clamp(
            _carouselScrollViewer.HorizontalOffset - (e.Delta * 0.9),
            0.0,
            Math.Max(0.0, _carouselScrollViewer.ScrollableWidth));

        BeginAnimation(AnimatedRailOffsetProperty, null);
        _carouselScrollViewer.ScrollToHorizontalOffset(target);
        e.Handled = true;
    }

    private void OnCarouselDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _viewModel.PlaySelectedCommand.Execute(null);
    }

    private void OnOverlayScrimClick(object sender, MouseButtonEventArgs e)
    {
        _viewModel.CloseOverlaysCommand.Execute(null);
    }

    private void OnPlayRequested(object? sender, GameCardViewModel card)
    {
        // Drop Topmost immediately before launching so UAC prompts & game splash screens are never obscured!
        Topmost = false;
        _themeAudioService?.StopAndClose();
        PlayGameRequested?.Invoke(this, card);
        CloseImmediately();
    }

    private void OnToggleFavoriteRequested(object? sender, GameCardViewModel card)
    {
        ToggleFavoriteRequested?.Invoke(this, card);
    }

    private void OnExitRequested(object? sender, EventArgs e)
    {
        CloseGracefully();
    }

    private void CloseGracefully()
    {
        if (_forceImmediateClose || !_settings.EnableAnimations || !IsVisible)
        {
            Close();
            return;
        }

        if (_isClosingAnimated) return;
        _isClosingAnimated = true;

        var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            try { Close(); } catch { }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left:
                _viewModel.HandleGamepadAction(GamepadAction.Left);
                e.Handled = true;
                break;
            case Key.Right:
                _viewModel.HandleGamepadAction(GamepadAction.Right);
                e.Handled = true;
                break;
            case Key.Up:
                _viewModel.HandleGamepadAction(GamepadAction.Up);
                e.Handled = true;
                break;
            case Key.Down:
                _viewModel.HandleGamepadAction(GamepadAction.Down);
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.Space:
                _viewModel.HandleGamepadAction(GamepadAction.ConfirmA);
                e.Handled = true;
                break;
            case Key.X:
                _viewModel.HandleGamepadAction(GamepadAction.DetailsOrFavoriteX);
                e.Handled = true;
                break;
            case Key.Y:
                _viewModel.HandleGamepadAction(GamepadAction.SearchOrFitY);
                e.Handled = true;
                break;
            case Key.Tab:
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                _viewModel.CycleTab(shift ? -1 : +1);
                e.Handled = true;
                break;
            case Key.Escape:
            case Key.Back:
                _viewModel.HandleGamepadAction(GamepadAction.BackB);
                e.Handled = true;
                break;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_clockTimer is not null)
        {
            _clockTimer.Stop();
            _clockTimer.Tick -= OnClockTick;
            _clockTimer = null;
        }

        _backdropLoadCts?.Cancel();
        _backdropLoadCts?.Dispose();
        _backdropLoadCts = null;

        // Release both backdrop bitmap references immediately for zero memory retention
        BackdropA.BeginAnimation(OpacityProperty, null);
        BackdropB.BeginAnimation(OpacityProperty, null);
        BackdropA.Source = null;
        BackdropB.Source = null;
        _currentBackdropPath = null;

        _themeAudioService?.StopAndClose();
        _viewModel.SelectionChanged -= OnSelectionChanged;
        _viewModel.PlayRequested -= OnPlayRequested;
        _viewModel.ToggleFavoriteRequested -= OnToggleFavoriteRequested;
        _viewModel.ExitRequested -= OnExitRequested;
        _viewModel.OverlayModeChanged -= OnOverlayModeChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Clear();
        _ambientController.Dispose();
        _carouselScrollViewer = null;
        DataContext = null;
    }

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is null) return null;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
}
