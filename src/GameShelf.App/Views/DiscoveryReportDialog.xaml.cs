using System.IO;
using System.Windows;
using GameShelf.App.Services;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

public partial class DiscoveryReportDialog : Window
{
    private readonly string _logFilePath;
    private readonly IDialogService _dialogService;

    public DiscoveryReportDialog(DiscoveryReport? report, string logFilePath, IDialogService dialogService, bool isDarkTheme)
    {
        InitializeComponent();
        _logFilePath = logFilePath;
        _dialogService = dialogService;

        LogPathText.Text = $"Log: {_logFilePath}";

        if (report is null)
        {
            SummaryText.Text = "No discovery run has completed in this session yet. Click 'Scan for Games' to generate a report.";
        }
        else
        {
            var mode = report.IsIncremental ? "Incremental scan" : "Full scan";
            SummaryText.Text = $"{mode} finished at {report.CompletedUtc.ToLocalTime():HH:mm:ss} in {report.Elapsed.TotalSeconds:0.00}s · {report.Items.Count} matched game(s) · {report.Skipped.Count} skipped/merged entry(ies).";
            DetectorsList.ItemsSource = report.Detectors;
            DetectedGamesList.ItemsSource = report.Items;
            SkippedItemsList.ItemsSource = report.Skipped;
        }

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDarkTheme);
    }

    private void OnOpenLogClick(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_logFilePath))
        {
            _dialogService.OpenFileWithDefaultApp(_logFilePath);
        }
        else
        {
            _dialogService.ShowAlertDialog("Log Not Found", "No discovery.log file exists yet.");
        }
    }

    private void OnExportLogClick(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_logFilePath))
        {
            _dialogService.ShowAlertDialog("Log Not Found", "No discovery.log file exists yet.");
            return;
        }

        var dest = _dialogService.PickSaveLogPath($"GameShelf_discovery_{DateTime.Now:yyyyMMdd_HHmm}.log");
        if (!string.IsNullOrWhiteSpace(dest))
        {
            try
            {
                File.Copy(_logFilePath, dest, overwrite: true);
                _dialogService.ShowAlertDialog("Export Complete", $"Discovery log exported to:\n{dest}");
            }
            catch (Exception ex)
            {
                _dialogService.ShowAlertDialog("Export Failed", ex.Message);
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
