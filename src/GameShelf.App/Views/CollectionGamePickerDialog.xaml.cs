using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

public sealed partial class CollectionGamePickerItem : ObservableObject
{
    public string GameId { get; }
    public string Title { get; }
    public string PlatformLabel { get; }
    public bool ShowSourceLabel { get; }
    public string? CoverImagePath { get; }
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImagePath) && File.Exists(CoverImagePath);
    public string Monogram => GameFormatting.MakeMonogram(Title);

    [ObservableProperty] private bool _isChecked;

    public CollectionGamePickerItem(Game game, bool isChecked, bool showSourceLabel = false)
    {
        GameId = game.Id;
        Title = game.Title;
        PlatformLabel = game.EffectiveSource;
        ShowSourceLabel = showSourceLabel;
        CoverImagePath = game.CoverImagePath;
        _isChecked = isChecked;
    }
}

public partial class CollectionGamePickerDialog : Window
{
    private readonly List<CollectionGamePickerItem> _allItems;
    private readonly ObservableCollection<CollectionGamePickerItem> _visibleItems = new();

    public IReadOnlyList<string>? SelectedGameIds { get; private set; }

    public CollectionGamePickerDialog(
        string collectionName,
        IReadOnlyList<Game> allGames,
        IReadOnlySet<string> alreadyInCollection,
        bool showSourceLabels = false)
    {
        InitializeComponent();

        HeaderTitleText.Text = $"Add games to \"{collectionName}\"";
        SubtitleText.Text = "Check the games you want in this collection.";

        _allItems = allGames
            .OrderBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CollectionGamePickerItem(g, alreadyInCollection.Contains(g.Id), showSourceLabels))
            .ToList();

        GamesItemsControl.ItemsSource = _visibleItems;
        ApplyFilter(string.Empty);
        UpdateSelectionSummary();

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDark: true);
        Loaded += (_, _) => FilterBox.Focus();
    }

    private void ApplyFilter(string term)
    {
        var q = term.Trim();
        _visibleItems.Clear();
        foreach (var item in _allItems)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.PlatformLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _visibleItems.Add(item);
            }
        }
    }

    private void UpdateSelectionSummary()
    {
        int count = _allItems.Count(static x => x.IsChecked);
        SelectionSummaryText.Text = $"{count} {(count == 1 ? "game" : "games")} selected";
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter(FilterBox.Text);

    private void OnItemCheckChanged(object sender, RoutedEventArgs e) => UpdateSelectionSummary();

    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && FindAncestor<CheckBox>(fe) is not null)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: CollectionGamePickerItem item })
        {
            item.IsChecked = !item.IsChecked;
            UpdateSelectionSummary();
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        SelectedGameIds = _allItems.Where(static x => x.IsChecked).Select(static x => x.GameId).ToList();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
