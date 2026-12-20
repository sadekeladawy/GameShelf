using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.App.Converters;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.App.ViewModels;

public sealed partial class QuickLaunchRowViewModel : ObservableObject
{
    public Game Game { get; }
    public string GameId => Game.Id;
    public string Title => Game.Title;
    public string PlatformLabel => Game.EffectiveSource;
    public bool ShowSourceLabel { get; }
    public string? CoverImagePath => Game.CoverImagePath;
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImagePath) && File.Exists(CoverImagePath);
    public string Monogram => GameFormatting.MakeMonogram(Title);
    public string LastPlayedText => GameFormatting.FormatLastPlayed(Game.LastPlayedUtc);
    public string PlaytimeText => GameFormatting.FormatPlaytime(Game.TotalPlaytimeSeconds);
    public bool IsFavorite => Game.IsFavorite;
    public bool IsRunning { get; }
    public string SectionLabel { get; }
    public bool ShowSectionHeader { get; }
    public string? LatestNoteText { get; }
    public bool HasLatestNote => !string.IsNullOrWhiteSpace(LatestNoteText);
    public string? FitReasonText { get; }
    public bool HasFitReason => !string.IsNullOrWhiteSpace(FitReasonText);
    public string? SecondaryLineText => HasFitReason ? FitReasonText : LatestNoteText;
    public bool HasSecondaryLine => !string.IsNullOrWhiteSpace(SecondaryLineText);
    public string? AmbientColorHex => Game.AmbientColorHex;

    [ObservableProperty] private bool _isSelected;

    public QuickLaunchRowViewModel(
        Game game,
        string sectionLabel,
        bool showSectionHeader,
        bool isRunning,
        string? latestNoteText = null,
        string? fitReasonText = null,
        bool showSourceLabel = false)
    {
        Game = game;
        SectionLabel = sectionLabel;
        ShowSectionHeader = showSectionHeader;
        IsRunning = isRunning;
        LatestNoteText = latestNoteText;
        FitReasonText = fitReasonText;
        ShowSourceLabel = showSourceLabel;
    }
}

public sealed partial class QuickLaunchViewModel : ObservableObject
{
    private readonly QuickLaunchSearchEngine _searchEngine;
    private IReadOnlyList<GameCollection> _collections = Array.Empty<GameCollection>();
    private HashSet<string> _runningIds = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, GameNote> _latestNotes = new Dictionary<string, GameNote>(StringComparer.OrdinalIgnoreCase);
    private bool _showSourceLabels;

    public ObservableCollection<QuickLaunchRowViewModel> Results { get; } = new();

    public event EventHandler<string?>? SelectedAmbientColorChanged;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private int _selectedIndex = -1;
    [ObservableProperty] private string? _activeCollectionId;
    [ObservableProperty] private string? _activeCollectionName;
    [ObservableProperty] private string _shortcutHint = "Ctrl + Alt + G";

    public bool HasActiveCollectionFilter => !string.IsNullOrWhiteSpace(ActiveCollectionName);
    public bool HasResults => Results.Count > 0;
    public bool ShowEmptyState => Results.Count == 0;
    public bool HasCollectionsToCycle => _collections.Count > 0;

    public QuickLaunchRowViewModel? SelectedItem =>
        SelectedIndex >= 0 && SelectedIndex < Results.Count ? Results[SelectedIndex] : null;

    public string EmptyStateText =>
        string.IsNullOrWhiteSpace(SearchText)
            ? (HasActiveCollectionFilter
                ? $"No games in {ActiveCollectionName} yet."
                : "No games in your library yet.")
            : $"No games matching \"{SearchText.Trim()}\"";

    public QuickLaunchViewModel(QuickLaunchSearchEngine searchEngine)
    {
        _searchEngine = searchEngine;
    }

    public void PrepareForOpen(
        IReadOnlyList<GameCollection> collections,
        IReadOnlyCollection<string> runningGameIds,
        string shortcutHint,
        IReadOnlyDictionary<string, GameNote>? latestNotes = null,
        bool showSourceLabels = false)
    {
        _collections = collections;
        _runningIds = new HashSet<string>(runningGameIds, StringComparer.OrdinalIgnoreCase);
        _latestNotes = latestNotes ?? new Dictionary<string, GameNote>(StringComparer.OrdinalIgnoreCase);
        _showSourceLabels = showSourceLabels;
        ShortcutHint = shortcutHint;
        ActiveCollectionId = null;
        ActiveCollectionName = null;
        SearchText = string.Empty;
        RefreshResults();
        OnPropertyChanged(nameof(HasCollectionsToCycle));
    }

    partial void OnSearchTextChanged(string value)
    {
        RefreshResults();
        OnPropertyChanged(nameof(EmptyStateText));
    }

    partial void OnSelectedIndexChanged(int value)
    {
        for (int i = 0; i < Results.Count; i++)
        {
            Results[i].IsSelected = i == value;
        }
        OnPropertyChanged(nameof(SelectedItem));
        SelectedAmbientColorChanged?.Invoke(this, SelectedItem?.AmbientColorHex);
    }

    partial void OnActiveCollectionNameChanged(string? value)
    {
        OnPropertyChanged(nameof(HasActiveCollectionFilter));
        OnPropertyChanged(nameof(EmptyStateText));
    }

    public void RefreshResults()
    {
        var searchResult = _searchEngine.Search(SearchText, ActiveCollectionId, maxResults: 7);

        // If #tag syntax resolved a collection, show its chip badge
        if (SearchText.TrimStart().StartsWith('#'))
        {
            ActiveCollectionName = searchResult.MatchedCollectionName;
        }
        else if (!string.IsNullOrWhiteSpace(ActiveCollectionId))
        {
            ActiveCollectionName = _collections
                .FirstOrDefault(c => string.Equals(c.Id, ActiveCollectionId, StringComparison.OrdinalIgnoreCase))
                ?.Name;
        }
        else
        {
            ActiveCollectionName = null;
        }

        Results.Clear();
        string? lastSection = null;
        bool isDurationMode = searchResult.DurationFilterMinutes.HasValue;
        foreach (var item in searchResult.Items)
        {
            bool showHeader = (searchResult.IsEmptyQueryMode || isDurationMode) &&
                              !string.Equals(lastSection, item.SectionLabel, StringComparison.OrdinalIgnoreCase);
            lastSection = item.SectionLabel;

            _latestNotes.TryGetValue(item.Game.Id, out var latestNote);
            Results.Add(new QuickLaunchRowViewModel(
                item.Game,
                item.SectionLabel.ToUpperInvariant(),
                showHeader,
                _runningIds.Contains(item.Game.Id),
                latestNote?.NoteText,
                item.FitReason,
                _showSourceLabels));
        }

        SelectedIndex = Results.Count > 0 ? 0 : -1;
        if (Results.Count > 0)
        {
            Results[0].IsSelected = true;
        }

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(SelectedItem));
        SelectedAmbientColorChanged?.Invoke(this, SelectedItem?.AmbientColorHex);
    }

    public void MoveSelectionUp()
    {
        if (Results.Count == 0) return;
        SelectedIndex = SelectedIndex <= 0 ? Results.Count - 1 : SelectedIndex - 1;
    }

    public void MoveSelectionDown()
    {
        if (Results.Count == 0) return;
        SelectedIndex = SelectedIndex >= Results.Count - 1 ? 0 : SelectedIndex + 1;
    }

    public void CycleCollectionFilter(bool reverse = false)
    {
        if (_collections.Count == 0) return;

        // Clear any typed #prefix when cycling via Tab
        if (SearchText.TrimStart().StartsWith('#'))
        {
            var after = SearchText.TrimStart()[1..];
            int idx = after.IndexOf(' ');
            SearchText = idx >= 0 ? after[(idx + 1)..].TrimStart() : string.Empty;
        }

        int currentIdx = -1;
        if (!string.IsNullOrWhiteSpace(ActiveCollectionId))
        {
            for (int i = 0; i < _collections.Count; i++)
            {
                if (string.Equals(_collections[i].Id, ActiveCollectionId, StringComparison.OrdinalIgnoreCase))
                {
                    currentIdx = i;
                    break;
                }
            }
        }

        int nextIdx;
        if (!reverse)
        {
            nextIdx = currentIdx + 1;
            if (nextIdx >= _collections.Count) nextIdx = -1; // wrap back to All
        }
        else
        {
            nextIdx = currentIdx < 0 ? _collections.Count - 1 : currentIdx - 1;
        }

        if (nextIdx < 0)
        {
            ActiveCollectionId = null;
            ActiveCollectionName = null;
        }
        else
        {
            ActiveCollectionId = _collections[nextIdx].Id;
            ActiveCollectionName = _collections[nextIdx].Name;
        }

        RefreshResults();
    }

    public void ClearCollectionFilter()
    {
        ActiveCollectionId = null;
        ActiveCollectionName = null;
        if (SearchText.TrimStart().StartsWith('#'))
        {
            SearchText = string.Empty;
        }
        else
        {
            RefreshResults();
        }
    }
}
