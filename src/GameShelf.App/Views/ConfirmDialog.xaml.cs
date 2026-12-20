using System.Windows;
using GameShelf.App.Services;

namespace GameShelf.App.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmButtonText, bool isDanger, bool alertOnly = false, bool isDarkTheme = true)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmButtonText;

        if (isDanger)
        {
            ConfirmButton.Style = (Style)FindResource("DangerButtonStyle");
        }

        if (alertOnly)
        {
            CancelButton.Visibility = Visibility.Collapsed;
        }

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDarkTheme);
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
