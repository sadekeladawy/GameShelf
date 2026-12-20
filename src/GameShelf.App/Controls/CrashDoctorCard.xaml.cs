using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Controls;

public partial class CrashDoctorCard : UserControl
{
    private MainViewModel? _boundMainVm;
    private bool _isShown;

    public CrashDoctorCard()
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
            _boundMainVm.CrashDoctorCard.PropertyChanged += OnCardPropertyChanged;
            SyncVisibility(_boundMainVm.CrashDoctorCard.IsVisible, animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

    private void Unhook()
    {
        if (_boundMainVm is not null)
        {
            _boundMainVm.CrashDoctorCard.PropertyChanged -= OnCardPropertyChanged;
        }
    }

    private void OnCardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CrashDoctorCardViewModel.IsVisible) && _boundMainVm is not null)
        {
            SyncVisibility(_boundMainVm.CrashDoctorCard.IsVisible, animate: true);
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
                AnimationHelper.AnimateDouble(CardRoot, OpacityProperty, 1.0, ms, fromValue: 0.0);
                AnimationHelper.AnimateDouble(CardSlide, TranslateTransform.YProperty, 0.0, ms, fromValue: 18.0);
            }
            else
            {
                CardRoot.BeginAnimation(OpacityProperty, null);
                CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
                CardRoot.Opacity = 1.0;
                CardSlide.Y = 0.0;
            }
        }
        else
        {
            if (animate && AnimationHelper.ShouldAnimate)
            {
                int closeMs = Math.Max(120, ms - 40);
                AnimationHelper.AnimateDouble(CardSlide, TranslateTransform.YProperty, 14.0, closeMs);
                AnimationHelper.AnimateDouble(CardRoot, OpacityProperty, 0.0, closeMs, completed: (_, _) =>
                {
                    if (!_isShown) Visibility = Visibility.Collapsed;
                });
            }
            else
            {
                CardRoot.Opacity = 0.0;
                CardSlide.Y = 18.0;
                Visibility = Visibility.Collapsed;
            }
        }
    }
}
