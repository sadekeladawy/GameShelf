using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using GameShelf.App.Services;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

public sealed record SetPlaytimeDialogResult(
    bool IsResetToAutomatic,
    long TotalSeconds,
    DateTime? LastPlayedUtc,
    bool UpdateLastPlayed);

public partial class SetPlaytimeDialog : Window
{
    private readonly DateTime? _initialLocalDate;
    private bool _dateModified;

    public SetPlaytimeDialogResult? Result { get; private set; }

    public SetPlaytimeDialog(Game game, bool isDarkTheme = true)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDarkTheme);

        GameTitleText.Text = game.Title;

        long totalMinutes = (long)Math.Round(Math.Max(0, game.TotalPlaytimeSeconds) / 60.0);
        long hours = totalMinutes / 60;
        long minutes = totalMinutes % 60;

        HoursTextBox.Text = hours.ToString(CultureInfo.InvariantCulture);
        MinutesTextBox.Text = minutes.ToString(CultureInfo.InvariantCulture);

        if (game.LastPlayedUtc.HasValue)
        {
            _initialLocalDate = game.LastPlayedUtc.Value.ToLocalTime().Date;
            LastPlayedPicker.SelectedDate = _initialLocalDate;
        }

        _dateModified = false;
        ResetButton.Visibility = (game.PlaytimeLocked || game.ImportedPlaytimeSeconds > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

        Loaded += (_, _) =>
        {
            HoursTextBox.Focus();
            HoursTextBox.SelectAll();
        };
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        ValidationErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnDatePickerChanged(object? sender, SelectionChangedEventArgs e)
    {
        _dateModified = LastPlayedPicker.SelectedDate != _initialLocalDate;
    }

    private void OnClearDateClick(object sender, RoutedEventArgs e)
    {
        LastPlayedPicker.SelectedDate = null;
        _dateModified = true;
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        Result = new SetPlaytimeDialogResult(
            IsResetToAutomatic: true,
            TotalSeconds: 0,
            LastPlayedUtc: null,
            UpdateLastPlayed: false);
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string hoursText = string.IsNullOrWhiteSpace(HoursTextBox.Text) ? "0" : HoursTextBox.Text.Trim();
        string minsText = string.IsNullOrWhiteSpace(MinutesTextBox.Text) ? "0" : MinutesTextBox.Text.Trim();

        if (!long.TryParse(hoursText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long hours) || hours < 0 || hours > 100_000)
        {
            ShowError("Enter a valid number of hours (0 – 100,000).");
            return;
        }

        if (!long.TryParse(minsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long minutes) || minutes < 0 || minutes > 599_999)
        {
            ShowError("Enter a valid number of minutes (0 or greater).");
            return;
        }

        long totalSeconds = (hours * 3600L) + (minutes * 60L);
        DateTime? selectedLastPlayedUtc = null;
        if (LastPlayedPicker.SelectedDate.HasValue)
        {
            var localDt = DateTime.SpecifyKind(LastPlayedPicker.SelectedDate.Value.Date.AddHours(12), DateTimeKind.Local);
            selectedLastPlayedUtc = localDt.ToUniversalTime();
        }

        Result = new SetPlaytimeDialogResult(
            IsResetToAutomatic: false,
            TotalSeconds: totalSeconds,
            LastPlayedUtc: selectedLastPlayedUtc,
            UpdateLastPlayed: _dateModified);
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorText.Visibility = Visibility.Visible;
    }
}
