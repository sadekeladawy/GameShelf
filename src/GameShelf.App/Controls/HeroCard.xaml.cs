using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Controls;

public partial class HeroCard : UserControl
{
    public HeroCard()
    {
        InitializeComponent();
    }

    public UIElement HeroShellElement => HeroCardBorder;
    public TranslateTransform HeroEntranceTranslate => HeroEntranceTransform;
    public UIElement ResumeSectionElement => ResumeSectionHost;
    public TranslateTransform ResumeEntranceTranslate => ResumeEntranceTransform;

    private MainViewModel? GetMainViewModel() => DataContext as MainViewModel;

    private void ReadNote(object sender,RoutedEventArgs e)=>OpenTab(1,e);
    private void OpenVault(object sender,RoutedEventArgs e)=>OpenTab(2,e);
    private void OpenTab(int tab,RoutedEventArgs e)
    {
        e.Handled=true;
        if(GetMainViewModel() is { HeroGame: {} hero } vm)
        {
            vm.SelectedGame=hero;
            vm.DetailsTab=tab;
        }
    }
    private void OnHeroCardClick(object sender, MouseButtonEventArgs e)
    {
        if (GetMainViewModel() is { HeroGame: { } hero } vm)
        {
            if (e.ClickCount == 2)
                _ = vm.PlayHeroGameCommand.ExecuteAsync(hero);
            else
                vm.SelectGameCommand.Execute(hero);
        }
    }

    private void OnHeroNoteScreenshotClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (GetMainViewModel() is { HeroGame: { } hero } vm)
        {
            vm.SelectGameCommand.Execute(hero);
            if (!string.IsNullOrWhiteSpace(hero.LatestNoteScreenshotPath))
            {
                vm.OpenScreenshotLightboxCommand.Execute(hero.LatestNoteScreenshotPath);
            }
        }
    }

    private void OnHeroPlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        AnimationHelper.AnimateScale(HeroPlayScale, 0.95, 80);
    }

    private void OnHeroPlayMouseUp(object sender, MouseButtonEventArgs e)
    {
        AnimationHelper.AnimateScale(HeroPlayScale, 1.0, 160, useBackEase: true);
    }

    private void OnHeroPlayMouseLeave(object sender, MouseEventArgs e)
    {
        AnimationHelper.AnimateScale(HeroPlayScale, 1.0, 140);
    }

    private void OnHeroFavoriteClick(object sender, RoutedEventArgs e)
    {
        AnimationHelper.AnimatePop(HeroHeartScale);
    }

    private void OnResumeItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GameCardViewModel card } && GetMainViewModel() is { } vm)
        {
            if (e.ClickCount == 2)
                _ = vm.PlayGameFromSourcePathAsync(card, GameShelf.Core.Models.LaunchSource.MainWindow, "Resume row");
            else
                vm.SelectGameCommand.Execute(card);
        }
    }

    private void OnResumePlayClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: GameCardViewModel card } && GetMainViewModel() is { } vm)
        {
            _ = vm.PlayGameFromSourcePathAsync(card, GameShelf.Core.Models.LaunchSource.MainWindow, "Resume row");
        }
    }
}
