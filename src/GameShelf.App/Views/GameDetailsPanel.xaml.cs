using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GameShelf.App.Controls;
using GameShelf.App.ViewModels;
using GameShelf.Core.Services;

namespace GameShelf.App.Views;

public partial class GameDetailsPanel : UserControl
{
    public GameDetailsPanel()
    {
        InitializeComponent();
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e) => Body?.ScrollToTop();
    private void OpenSaves(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.DetailsTab = 2;
    }
    private async void TargetChosen(object sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is ComboBox { SelectedItem: MainViewModel.Target target } && vm.CurrentTarget != target.Id)
            await vm.ChooseTargetAsync(target);
    }
    private void PreviewSweep(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { SelectedGame: { } card } vm)
        {
            vm.NavigateCommand.Execute(GameShelf.Core.Models.NavigationSection.Settings);
            vm.Settings.OpenSweep(card.Model);
        }
    }

    private void OnLaunchMethodSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { IsDropDownOpen: true } && DataContext is MainViewModel mainVm)
        {
            _ = mainVm.SaveSelectedGameLaunchMethodCommand.ExecuteAsync(null);
        }
    }

    private void OnAddCollectionClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel mainVm || mainVm.SelectedGame is null) return;
        if (sender is not Button btn) return;

        var gameId = mainVm.SelectedGame.Id;
        var menu = new ContextMenu();

        foreach (var col in mainVm.UserCollections)
        {
            var item = new MenuItem
            {
                Header = col.Name,
                IsCheckable = true,
                IsChecked = mainVm.IsGameInCollection(gameId, col.Id)
            };
            string colId = col.Id;
            item.Click += (_, _) => _ = mainVm.ToggleGamesInCollectionAsync(colId, [gameId]);
            menu.Items.Add(item);
        }

        if (mainVm.UserCollections.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        var createItem = new MenuItem { Header = "New collection…" };
        createItem.Click += (_, _) => _ = mainVm.CreateCollectionWithGamesAsync([gameId]);
        menu.Items.Add(createItem);

        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    private void OnManualNotePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel mainVm) return;

        if (e.Key == Key.Enter)
        {
            _ = mainVm.AddManualNoteCommand.ExecuteAsync(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            try
            {
                if (Clipboard.ContainsImage())
                {
                    var img = Clipboard.GetImage();
                    if (img is not null)
                    {
                        var bytes = ResumeNotePill.EncodeBitmapSourceToPng(img);
                        if (bytes is { Length: > 0 })
                        {
                            mainVm.AttachManualNotePastedBytes(bytes);
                            e.Handled = true;
                            return;
                        }
                    }
                }
                else if (Clipboard.ContainsFileDropList())
                {
                    foreach (var f in Clipboard.GetFileDropList())
                    {
                        if (!string.IsNullOrWhiteSpace(f) && GameNotesService.IsSupportedImagePath(f) && File.Exists(f))
                        {
                            mainVm.NewManualNotePastedBytes = null;
                            mainVm.NewManualNoteScreenshotPath = f;
                            e.Handled = true;
                            return;
                        }
                    }
                }
            }
            catch { }
        }
    }

    private void OnEditNotePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel mainVm) return;
        if (sender is not FrameworkElement { DataContext: GameNoteItemViewModel item }) return;

        if (e.Key == Key.Enter)
        {
            _ = mainVm.SaveEditedNoteCommand.ExecuteAsync(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            mainVm.CancelEditNoteCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnNoteScreenshotClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel mainVm &&
            sender is FrameworkElement { DataContext: GameNoteItemViewModel item } &&
            item.HasScreenshot)
        {
            mainVm.OpenScreenshotLightboxCommand.Execute(item.ScreenshotPath);
            e.Handled = true;
        }
    }

    private void OnSuppressNoteToggleClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mainVm && mainVm.SelectedGame is not null)
        {
            _ = mainVm.ToggleSuppressResumeNoteCommand.ExecuteAsync(mainVm.SelectedGame);
        }
    }

    private void OnTypicalMinutesPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel mainVm)
        {
            _ = mainVm.SaveSelectedGameTypicalSessionCommand.ExecuteAsync(null);
            e.Handled = true;
        }
    }

    private void OnRunAsAdminToggleClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mainVm)
        {
            _ = mainVm.ToggleSelectedGameRunAsAdminCommand.ExecuteAsync(null);
        }
    }

    private void OnSuppressCrashDoctorToggleClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mainVm && mainVm.SelectedGame is not null)
        {
            _ = mainVm.ToggleSuppressCrashDoctorCommand.ExecuteAsync(mainVm.SelectedGame);
        }
    }

    private void OnWelcomeBackJumpToWikiClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel mainVm)
        {
            mainVm.JumpToCompanionWikiCommand.Execute(null);
            CompanionWikiSection?.BringIntoView();
        }
    }

    private void OnWikiChecklistInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel mainVm)
        {
            _ = mainVm.SelectedGameWiki.AddChecklistItemCommand.ExecuteAsync(null);
            e.Handled = true;
        }
    }

    private void OnWikiImageClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel mainVm &&
            sender is FrameworkElement { DataContext: WikiImageItemViewModel img })
        {
            mainVm.SelectedGameWiki.ZoomImageCommand.Execute(img);
            e.Handled = true;
        }
    }

    private void OnWikiPasteImageClick(object sender, RoutedEventArgs e)
    {
        TryPasteWikiImageFromClipboard();
    }

    private void OnWikiSectionPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            if (TryPasteWikiImageFromClipboard())
            {
                e.Handled = true;
            }
        }
    }

    private bool TryPasteWikiImageFromClipboard()
    {
        if (DataContext is not MainViewModel mainVm) return false;
        try
        {
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img is not null)
                {
                    var bytes = ResumeNotePill.EncodeBitmapSourceToPng(img);
                    if (bytes is { Length: > 0 })
                    {
                        mainVm.SelectedGameWiki.SelectTab("Images");
                        _ = mainVm.SelectedGameWiki.ImportPastedPngBytesAsync(bytes);
                        return true;
                    }
                }
            }
            else if (Clipboard.ContainsFileDropList())
            {
                foreach (var f in Clipboard.GetFileDropList())
                {
                    if (!string.IsNullOrWhiteSpace(f) && GameNotesService.IsSupportedImagePath(f) && File.Exists(f))
                    {
                        mainVm.SelectedGameWiki.SelectTab("Images");
                        _ = mainVm.SelectedGameWiki.ImportImageFileAsync(f);
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }
}
