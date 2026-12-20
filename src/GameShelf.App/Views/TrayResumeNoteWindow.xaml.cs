using System.Windows;
using System.Windows.Threading;
using GameShelf.App.Services;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

/// <summary>
/// Non-focus-stealing corner toast near the system tray when a tracked session ends while GameShelf
/// is hidden in the tray. Never appears over fullscreen exclusive games.
/// </summary>
public partial class TrayResumeNoteWindow : Window
{
    private DispatcherTimer? _autoCloseTimer;

    public event EventHandler? OpenNoteRequested;
    public event EventHandler? SkipRequested;

    public TrayResumeNoteWindow(PendingResumeNotePrompt prompt)
    {
        InitializeComponent();
        HeadlineText.Text = $"Where did you stop in {prompt.GameTitle}?";
        SubText.Text = "Leave a quick note or attach a screenshot — or close to decide next time you open GameShelf.";

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyAcrylicOverlayBackdrop(this, WindowThemeHelper.CurrentTransparencyPercent);
        Loaded += (_, _) =>
        {
            PositionNearTray();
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

    private void PositionNearTray()
    {
        var work = SystemParameters.WorkArea;
        Left = Math.Max(work.Left + 12, work.Right - ActualWidth - 16);
        Top = Math.Max(work.Top + 12, work.Bottom - ActualHeight - 16);
    }

    private void OnOpenNoteClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer?.Stop();
        OpenNoteRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer?.Stop();
        SkipRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer?.Stop();
        Close();
    }
}
