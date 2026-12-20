using System.Windows;
using System.Windows.Threading;
using GameShelf.App.Services;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

/// <summary>
/// Non-focus-stealing corner toast near the system tray for gentle Play Budget reminders
/// when a fullscreen game is active or GameShelf is minimized/in the tray.
/// </summary>
public partial class TrayBudgetReminderWindow : Window
{
    private DispatcherTimer? _autoCloseTimer;

    public event EventHandler? SnoozeRequested;
    public event EventHandler? TurnOffWeekRequested;

    public TrayBudgetReminderWindow(PlayBudgetReminderEvent reminder)
    {
        InitializeComponent();
        HeadlineText.Text = reminder.Headline;
        MessageText.Text = reminder.Message;
        if (!string.IsNullOrWhiteSpace(reminder.StopPointHint))
        {
            StopPointText.Text = reminder.StopPointHint;
            StopPointText.Visibility = Visibility.Visible;
        }

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyAcrylicOverlayBackdrop(this, WindowThemeHelper.CurrentTransparencyPercent);
        Loaded += (_, _) =>
        {
            var work = SystemParameters.WorkArea;
            Left = Math.Max(work.Left + 12, work.Right - ActualWidth - 16);
            Top = Math.Max(work.Top + 12, work.Bottom - ActualHeight - 16);

            _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(18) };
            _autoCloseTimer.Tick += (_, _) =>
            {
                _autoCloseTimer?.Stop();
                Close();
            };
            _autoCloseTimer.Start();
        };
        Closed += (_, _) => _autoCloseTimer?.Stop();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer?.Stop();
        Close();
    }

    private void OnSnoozeClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer?.Stop();
        SnoozeRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void OnTurnOffWeekClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer?.Stop();
        TurnOffWeekRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }
}
