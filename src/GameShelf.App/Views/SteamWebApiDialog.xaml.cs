using System.Windows;
using GameShelf.App.Services;

namespace GameShelf.App.Views;

public sealed record SteamWebApiDialogResult(string? ApiKey, string? SteamId);

public partial class SteamWebApiDialog : Window
{
    public SteamWebApiDialogResult? Result { get; private set; }

    public SteamWebApiDialog(string? currentKey, string? currentSteamId, bool isDarkTheme = true)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDarkTheme);

        ApiKeyBox.Password = currentKey ?? string.Empty;
        SteamIdBox.Text = currentSteamId ?? string.Empty;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        Result = new SteamWebApiDialogResult(null, null);
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string? key = string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? null : ApiKeyBox.Password.Trim();
        string? sid = string.IsNullOrWhiteSpace(SteamIdBox.Text) ? null : SteamIdBox.Text.Trim();
        Result = new SteamWebApiDialogResult(key, sid);
        DialogResult = true;
    }
}
