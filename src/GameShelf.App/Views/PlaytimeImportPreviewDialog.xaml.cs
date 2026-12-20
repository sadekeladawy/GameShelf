using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using GameShelf.App.Services;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.Views;

public sealed class PlaytimeImportPreviewRowViewModel : INotifyPropertyChanged
{
    private bool _isSelected;

    public PlaytimeImportPreviewItem Item { get; }

    public string GameTitle => Item.GameTitle;
    public string SourceBadgeText => Item.IsEstimate ? "Estimate" : Item.SourceLabel;
    public bool IsEstimate => Item.IsEstimate;
    public bool WillChange => Item.WillChange;
    public string CurrentText => Item.CurrentTotalSeconds > 0
        ? PlaytimeStatsService.FormatCompactDuration(Item.CurrentTotalSeconds)
        : "0 min";
    public string FoundText => PlaytimeStatsService.FormatCompactDuration(Item.FoundPlaytimeSeconds);
    public string ResultingText => Item.ResultingTotalSeconds > 0
        ? PlaytimeStatsService.FormatCompactDuration(Item.ResultingTotalSeconds)
        : "0 min";
    public string? NoteText => Item.NoteText;
    public bool HasNote => !string.IsNullOrWhiteSpace(Item.NoteText);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            Item.IsSelected = value;
            OnPropertyChanged();
        }
    }

    public PlaytimeImportPreviewRowViewModel(PlaytimeImportPreviewItem item)
    {
        Item = item;
        _isSelected = item.IsSelected;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class PlaytimeImportPreviewDialog : Window
{
    private readonly Func<PlaytimeConflictStrategy, bool, Task<PlaytimeImportPreview>>? _rebuildPreviewAsync;
    private readonly ObservableCollection<PlaytimeImportPreviewRowViewModel> _rows = new();
    private PlaytimeImportPreview _currentPreview;
    private bool _isInitializing = true;

    public PlaytimeImportPreview? ConfirmedPreview { get; private set; }

    public PlaytimeImportPreviewDialog(
        PlaytimeImportPreview initialPreview,
        Func<PlaytimeConflictStrategy, bool, Task<PlaytimeImportPreview>>? rebuildPreviewAsync = null,
        bool isDarkTheme = true)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDarkTheme);

        _currentPreview = initialPreview;
        _rebuildPreviewAsync = rebuildPreviewAsync;
        ItemsList.ItemsSource = _rows;

        SelectComboStrategy(initialPreview.Strategy);
        ReplaceManualCheckBox.IsChecked = initialPreview.ReplaceManualValues;
        ApplyPreview(initialPreview);
        _isInitializing = false;
    }

    private void SelectComboStrategy(PlaytimeConflictStrategy strategy)
    {
        string targetTag = strategy.ToString();
        foreach (var obj in ConflictModeCombo.Items)
        {
            if (obj is ComboBoxItem cbi && string.Equals(cbi.Tag as string, targetTag, StringComparison.OrdinalIgnoreCase))
            {
                ConflictModeCombo.SelectedItem = cbi;
                break;
            }
        }
    }

    private PlaytimeConflictStrategy GetSelectedStrategy()
    {
        if (ConflictModeCombo.SelectedItem is ComboBoxItem cbi &&
            Enum.TryParse<PlaytimeConflictStrategy>(cbi.Tag as string, ignoreCase: true, out var parsed))
        {
            return parsed;
        }
        return PlaytimeConflictStrategy.KeepHigher;
    }

    private void ApplyPreview(PlaytimeImportPreview preview, Dictionary<string, bool>? preservedSelection = null)
    {
        _currentPreview = preview;
        _rows.Clear();

        foreach (var item in preview.Items)
        {
            if (preservedSelection is not null && preservedSelection.TryGetValue(item.GameId, out bool prev))
            {
                item.IsSelected = prev;
            }
            _rows.Add(new PlaytimeImportPreviewRowViewModel(item));
        }

        if (preview.Warnings.Count > 0)
        {
            WarningsText.Text = string.Join(Environment.NewLine, preview.Warnings);
            WarningsBanner.Visibility = Visibility.Visible;
        }
        else
        {
            WarningsBanner.Visibility = Visibility.Collapsed;
        }

        EmptyStateText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int selectedCount = _rows.Count(static r => r.IsSelected);
        long selectedFoundSeconds = _rows.Where(static r => r.IsSelected).Sum(static r => r.Item.FoundPlaytimeSeconds);
        int changingCount = _rows.Count(static r => r.IsSelected && r.WillChange);

        double totalHours = selectedFoundSeconds / 3600.0;
        string hoursText = totalHours >= 10
            ? $"{Math.Round(totalHours):0} h"
            : (totalHours >= 1 ? $"{totalHours:0.#} h" : PlaytimeStatsService.FormatCompactDuration(selectedFoundSeconds));

        SummaryText.Text = $"{selectedCount} {(selectedCount == 1 ? "game" : "games")}, {hoursText} total";
        SelectionCountText.Text = _rows.Count == 0
            ? "No matched games"
            : $"{selectedCount} of {_rows.Count} selected · {changingCount} will update";

        SelectAllCheckBox.IsChecked = _rows.Count > 0 && selectedCount == _rows.Count
            ? true
            : (selectedCount == 0 ? false : null);

        ConfirmImportButton.IsEnabled = selectedCount > 0;
    }

    private async void OnConflictModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var strategy = GetSelectedStrategy();
        if (strategy == PlaytimeConflictStrategy.SkipManual)
        {
            ReplaceManualCheckBox.IsChecked = false;
            ReplaceManualCheckBox.IsEnabled = false;
        }
        else
        {
            ReplaceManualCheckBox.IsEnabled = true;
        }

        await RebuildPreviewInternalAsync();
    }

    private async void OnReplaceManualToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        await RebuildPreviewInternalAsync();
    }

    private async Task RebuildPreviewInternalAsync()
    {
        if (_rebuildPreviewAsync is null) return;

        var preserved = _rows.ToDictionary(static r => r.Item.GameId, static r => r.IsSelected, StringComparer.OrdinalIgnoreCase);
        var strategy = GetSelectedStrategy();
        bool replaceManual = ReplaceManualCheckBox.IsChecked == true;

        try
        {
            IsEnabled = false;
            var rebuilt = await _rebuildPreviewAsync(strategy, replaceManual);
            ApplyPreview(rebuilt, preserved);
        }
        catch { }
        finally
        {
            IsEnabled = true;
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        bool checkAll = SelectAllCheckBox.IsChecked == true;
        foreach (var row in _rows)
        {
            row.IsSelected = checkAll;
        }
        UpdateSummary();
    }

    private void OnRowCheckClick(object sender, RoutedEventArgs e)
    {
        UpdateSummary();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ConfirmedPreview = _currentPreview;
        DialogResult = true;
    }
}
