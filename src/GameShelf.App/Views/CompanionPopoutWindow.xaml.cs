using System.IO;
using System.Windows;
using System.Windows.Input;
using GameShelf.App.Controls;
using GameShelf.App.ViewModels;
using GameShelf.Core.Services;

namespace GameShelf.App.Views;

/// <summary>
/// Strictly lazily-created Second-Monitor Companion Pop-Out Window (Workstream 2).
/// Never instantiated at startup; automatically switches to any running game and closes/disposes
/// cleanly during Deep Tray Hibernation unless explicitly pinned open by the user.
/// </summary>
public partial class CompanionPopoutWindow : Window
{
    public CompanionPopoutViewModel ViewModel { get; }

    public CompanionPopoutWindow(CompanionPopoutViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        Closed += OnWindowClosed;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnChecklistInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = ViewModel.Wiki.AddChecklistItemCommand.ExecuteAsync(null);
            e.Handled = true;
        }
    }

    private void OnPopoutImageClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WikiImageItemViewModel img })
        {
            ViewModel.Wiki.ZoomImageCommand.Execute(img);
            e.Handled = true;
        }
    }

    private void OnLightboxBackdropClick(object sender, MouseButtonEventArgs e)
    {
        ViewModel.CloseLightboxCommand.Execute(null);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ViewModel.IsLightboxOpen)
            {
                ViewModel.CloseLightboxCommand.Execute(null);
            }
            else
            {
                Close();
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            TryPasteClipboardImage();
            e.Handled = true;
        }
    }

    private void TryPasteClipboardImage()
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img is not null)
                {
                    var png = ResumeNotePill.EncodeBitmapSourceToPng(img);
                    if (png is { Length: > 0 })
                    {
                        ViewModel.Wiki.SelectTab("Images");
                        _ = ViewModel.Wiki.ImportPastedPngBytesAsync(png);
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
                        ViewModel.Wiki.SelectTab("Images");
                        _ = ViewModel.Wiki.ImportImageFileAsync(f);
                        return;
                    }
                }
            }
        }
        catch { }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ViewModel.Clear();
        DataContext = null;
    }
}
