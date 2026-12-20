using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;

namespace GameShelf.App.Controls;

public partial class GameCoverCard : UserControl
{
    public const string DragFormatGameIds = "GameShelf.GameIds";

    private GameCardViewModel? _boundCard;
    private bool _isHovered;
    private Point _dragStartPoint;
    private bool _isDragging;

    public GameCoverCard()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundCard is not null)
        {
            _boundCard.PropertyChanged -= OnCardPropertyChanged;
        }

        _boundCard = e.NewValue as GameCardViewModel;
        if (_boundCard is not null)
        {
            _boundCard.PropertyChanged += OnCardPropertyChanged;
        }

        _isHovered = CardRoot.IsMouseOver;
        ResetHoverStateImmediate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_boundCard is not null)
        {
            _boundCard.PropertyChanged -= OnCardPropertyChanged;
        }
    }

    private void OnCardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameCardViewModel.IsFavorite))
        {
            UpdateFavoriteVisibility(animate: true);
        }
    }

    private void ResetHoverStateImmediate()
    {
        CoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        CoverScale.ScaleX = 1.0;
        CoverScale.ScaleY = 1.0;

        HeartScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HeartScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HeartScale.ScaleX = 1.0;
        HeartScale.ScaleY = 1.0;

        HoverOverlay.BeginAnimation(OpacityProperty, null);
        HoverOverlay.Opacity = 0.0;

        QuickPlayBtn.BeginAnimation(OpacityProperty, null);
        QuickPlayBtn.Opacity = 0.0;
        QuickPlayBtn.IsHitTestVisible = false;

        NoteHoverBadge.BeginAnimation(OpacityProperty, null);
        NoteHoverBadge.Opacity = 0.0;
        NoteHoverBadge.IsHitTestVisible = false;

        CoverFrame.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        UpdateFavoriteVisibility(animate: false);
    }

    private void UpdateFavoriteVisibility(bool animate)
    {
        bool showFav = _isHovered || (_boundCard?.IsFavorite == true);
        double targetOpacity = showFav ? 1.0 : 0.0;
        FavoriteBadgeBtn.IsHitTestVisible = showFav;

        if (animate && AnimationHelper.ShouldAnimate)
        {
            AnimationHelper.AnimateDouble(FavoriteBadgeBtn, OpacityProperty, targetOpacity, AnimationHelper.GetDurationMs("AnimDockMicroMs", 150));
        }
        else
        {
            FavoriteBadgeBtn.BeginAnimation(OpacityProperty, null);
            FavoriteBadgeBtn.Opacity = targetOpacity;
        }
    }

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        _isHovered = true;
        CoverFrame.SetResourceReference(Border.BorderBrushProperty, "GlassBorderHoverBrush");
        QuickPlayBtn.IsHitTestVisible = true;

        int ms = AnimationHelper.GetDurationMs("AnimCardHoverMs", 150);
        AnimationHelper.AnimateDouble(HoverOverlay, OpacityProperty, 1.0, ms);
        AnimationHelper.AnimateDouble(QuickPlayBtn, OpacityProperty, 1.0, ms);
        if (_boundCard?.HasLatestNote == true)
        {
            NoteHoverBadge.IsHitTestVisible = true;
            AnimationHelper.AnimateDouble(NoteHoverBadge, OpacityProperty, 1.0, ms);
        }
        UpdateFavoriteVisibility(animate: true);

        if (_boundCard is not null && GetMainViewModel() is { } vm)
        {
            vm.NotifyCardHovered(_boundCard);
        }
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        _isHovered = false;
        CoverFrame.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");
        QuickPlayBtn.IsHitTestVisible = false;
        NoteHoverBadge.IsHitTestVisible = false;

        int ms = AnimationHelper.GetDurationMs("AnimCardHoverMs", 150);
        AnimationHelper.AnimateDouble(HoverOverlay, OpacityProperty, 0.0, ms);
        AnimationHelper.AnimateDouble(QuickPlayBtn, OpacityProperty, 0.0, ms);
        AnimationHelper.AnimateDouble(NoteHoverBadge, OpacityProperty, 0.0, ms);
        UpdateFavoriteVisibility(animate: true);

        GetMainViewModel()?.NotifyCardHoverLeft();
    }

    private MainViewModel? GetMainViewModel() =>
        Window.GetWindow(this)?.DataContext as MainViewModel
        ?? Application.Current?.MainWindow?.DataContext as MainViewModel;

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not GameCardViewModel card || GetMainViewModel() is not { } vm) return;

        _dragStartPoint = e.GetPosition(this);
        _isDragging = false;

        if (e.ClickCount == 2)
        {
            _ = vm.PlayGameFromSourcePathAsync(card, GameShelf.Core.Models.LaunchSource.MainWindow, "Library card");
            e.Handled = true;
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        vm.HandleCardClick(card, ctrl, shift);
        e.Handled = true;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isDragging) return;
        if (DataContext is not GameCardViewModel card || GetMainViewModel() is not { } vm) return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _isDragging = true;
        try
        {
            var gameIds = vm.GetActionTargetGameIds(card).ToArray();
            var data = new DataObject();
            data.SetData(DragFormatGameIds, gameIds);
            DragDrop.DoDragDrop(this, data, DragDropEffects.Copy);
        }
        finally
        {
            _isDragging = false;
        }
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        if (menu.DataContext is not GameCardViewModel card || GetMainViewModel() is not { } vm) return;

        var targetIds = vm.GetActionTargetGameIds(card);

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(static m => m.Name == "AddToCollectionMenuItem") is { } addSubmenu)
        {
            addSubmenu.Items.Clear();
            addSubmenu.Header = targetIds.Count > 1
                ? $"Add {targetIds.Count} games to collection"
                : "Add to collection";

            foreach (var col in vm.UserCollections)
            {
                bool allIn = targetIds.All(id => vm.IsGameInCollection(id, col.Id));
                var item = new MenuItem
                {
                    Header = col.Name,
                    IsCheckable = true,
                    IsChecked = allIn
                };
                string colId = col.Id;
                item.Click += (_, _) => _ = vm.ToggleGamesInCollectionAsync(colId, targetIds);
                addSubmenu.Items.Add(item);
            }

            if (vm.UserCollections.Count > 0)
            {
                addSubmenu.Items.Add(new Separator());
            }

            var newColItem = new MenuItem { Header = "New collection…" };
            newColItem.Click += (_, _) => _ = vm.CreateCollectionWithGamesAsync(targetIds);
            addSubmenu.Items.Add(newColItem);
        }

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(static m => m.Name == "RemoveFromCollectionMenuItem") is { } removeItem)
        {
            if (vm.IsViewingUserCollection && !string.IsNullOrWhiteSpace(vm.ActiveUserCollectionId))
            {
                removeItem.Header = $"Remove from \"{vm.ActiveUserCollectionName}\"";
                removeItem.Visibility = Visibility.Visible;
            }
            else
            {
                removeItem.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnContextRemoveFromCollectionClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm && !string.IsNullOrWhiteSpace(vm.ActiveUserCollectionId))
        {
            var targetIds = vm.GetActionTargetGameIds(card);
            _ = vm.RemoveGamesFromCollectionAsync(vm.ActiveUserCollectionId, targetIds);
        }
    }

    private void OnCardQuickPlayClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is GameCardViewModel card && GetMainViewModel() is { } vm)
        {
            _ = vm.PlayGameFromSourcePathAsync(card, GameShelf.Core.Models.LaunchSource.MainWindow, "Library card");
        }
    }

    private void OnCardFavoriteClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        AnimationHelper.AnimatePop(HeartScale);
        if (DataContext is GameCardViewModel card && GetMainViewModel() is { } vm)
        {
            _ = vm.ToggleFavoriteCommand.ExecuteAsync(card);
        }
    }

    private void OnContextPlayClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.PlayGameFromSourcePathAsync(card, GameShelf.Core.Models.LaunchSource.MainWindow, "Context menu");
    }

    private void OnContextFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.ToggleFavoriteCommand.ExecuteAsync(card);
    }

    private void OnContextEditClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.EditGameCommand.ExecuteAsync(card);
    }

    private void OnContextSetPlaytimeClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.SetGamePlaytimeCommand.ExecuteAsync(card);
    }

    private void OnContextChangeCoverClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.ChangeCoverCommand.ExecuteAsync(card);
    }

    private void OnContextRefreshArtworkClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            vm.RefreshArtworkCommand.Execute(card);
    }

    private void OnContextResetCoverClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.ResetCoverToAutomaticCommand.ExecuteAsync(card);
    }

    private void OnContextChangeExeClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.LocateExecutableCommand.ExecuteAsync(card);
    }

    private void OnContextOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            vm.OpenInstallFolderCommand.Execute(card);
    }

    private void OnContextToggleSuppressNoteClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.ToggleSuppressResumeNoteCommand.ExecuteAsync(card);
    }

    private void OnContextRemoveClick(object sender, RoutedEventArgs e)
    {
        if (ExtractCard(sender) is { } card && GetMainViewModel() is { } vm)
            _ = vm.RemoveGameCommand.ExecuteAsync(card);
    }

    private static GameCardViewModel? ExtractCard(object sender) =>
        sender is MenuItem { DataContext: GameCardViewModel card } ? card : null;
}
