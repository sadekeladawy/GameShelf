using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public enum CouchCategoryTab
{
    All = 0,
    PlayingNow = 1,
    UpNext = 2,
    Favorites = 3,
    Recent = 4
}

public enum CouchOverlayMode
{
    None = 0,
    QuickActions = 1,
    WikiChecklist = 2,
    TimeAndRoulette = 3
}

public enum CouchQuickActionId
{
    Play = 0,
    ToggleFavorite = 1,
    OpenWiki = 2,
    TakeSaveSnapshot = 3,
    CycleCompletionStatus = 4
}

public sealed partial class CouchQuickActionItem : ObservableObject
{
    public CouchQuickActionId Id { get; init; }
    public string IconGlyph { get; init; } = "\uE768";
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _subtitle = string.Empty;
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class CouchWikiChecklistItem : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class CouchTimePickItem : ObservableObject
{
    public string GameId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string? CoverImagePath { get; init; }
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImagePath);
    [ObservableProperty] private bool _isSelected;
}

public sealed record CouchPromptHint(string Glyph, string Label, bool IsCapsule = false, bool IsPrimary = false);

public sealed class CouchModeHostCallbacks
{
    public Func<string, Task<GameWikiBundle?>>? LoadWikiAsync { get; set; }
    public Func<string, string, bool, Task>? ToggleWikiChecklistAsync { get; set; }
    public Func<GameCardViewModel, Task<string>>? TakeSaveSnapshotAsync { get; set; }
    public Func<GameCardViewModel, CompletionStatus, Task>? SetCompletionStatusAsync { get; set; }
    public Func<int, GameMood?, IReadOnlyList<CouchTimePickItem>>? GetTimeMoodSuggestions { get; set; }
    public Func<int, GameMood?, IReadOnlyList<GameCardViewModel>, GameCardViewModel?>? SpinRoulette { get; set; }
}

public sealed partial class CouchModeViewModel : ObservableObject
{
    private static readonly int[] DurationPresets = [20, 40, 60, 120];
    private static readonly GameMood?[] MoodPresets = [null, GameMood.Chill, GameMood.Story, GameMood.Action, GameMood.PodcastFriendly, GameMood.CoopMulti];
    private static readonly CompletionStatus[] CompletionCycleOrder =
    [
        CompletionStatus.PlayingNow,
        CompletionStatus.UpNext,
        CompletionStatus.OnHold,
        CompletionStatus.Beaten,
        CompletionStatus.Completed100,
        CompletionStatus.Endless,
        CompletionStatus.Unset
    ];

    private IReadOnlyList<GameCardViewModel> _sourceGames = Array.Empty<GameCardViewModel>();
    private CouchModeHostCallbacks? _callbacks;
    private readonly Random _rng = new();

    public ObservableCollection<GameCardViewModel> Games { get; } = new();
    public ObservableCollection<CouchQuickActionItem> QuickActions { get; } = new();
    public ObservableCollection<CouchWikiChecklistItem> WikiChecklistItems { get; } = new();
    public ObservableCollection<CouchTimePickItem> TimeSuggestions { get; } = new();
    public ObservableCollection<CouchPromptHint> ActivePrompts { get; } = new();

    [ObservableProperty] private CouchCategoryTab _activeTab = CouchCategoryTab.All;
    [ObservableProperty] private int _selectedIndex = -1;
    [ObservableProperty] private string _clockText = DateTime.Now.ToString("t", CultureInfo.CurrentCulture);
    [ObservableProperty] private string _batteryText = string.Empty;
    [ObservableProperty] private double _batteryFraction = 1.0;
    [ObservableProperty] private bool _isControllerConnected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LeftBumperLabel), nameof(RightBumperLabel))]
    private bool _isPlayStationController;
    public string LeftBumperLabel => IsPlayStationController ? "L1" : "LB";
    public string RightBumperLabel => IsPlayStationController ? "R1" : "RB";
    partial void OnIsPlayStationControllerChanged(bool value) => RebuildPromptHints();

    private string Glyph(string xbox) => !IsPlayStationController ? xbox : xbox switch
    {
        "A" => "\u2715",
        "B" => "\u25CB",
        "X" => "\u2610",
        "Y" => "\u25B3",
        _ => xbox
    };
    [ObservableProperty] private bool _isTopBarFocused;

    // v2.1.0 Overlays: X Quick Actions & Wiki, Y Time & Roulette
    [ObservableProperty] private CouchOverlayMode _overlayMode = CouchOverlayMode.None;
    [ObservableProperty] private int _quickActionSelectedIndex;
    [ObservableProperty] private string _drawerFeedbackText = string.Empty;
    [ObservableProperty] private string _wikiMarkdownNotes = string.Empty;
    [ObservableProperty] private int _wikiChecklistSelectedIndex = -1;
    [ObservableProperty] private bool _isWikiLoading;

    [ObservableProperty] private int _selectedDurationPresetIndex = 1; // 40m
    [ObservableProperty] private int _selectedMoodPresetIndex;         // Any
    [ObservableProperty] private int _timePickerFocusRow;              // 0=Duration, 1=Mood, 2=Suggestions
    [ObservableProperty] private int _timeSuggestionSelectedIndex;
    [ObservableProperty] private string _rouletteStatusText = string.Empty;

    public GameCardViewModel? SelectedGame =>
        SelectedIndex >= 0 && SelectedIndex < Games.Count ? Games[SelectedIndex] : null;
    public bool HasGames => Games.Count > 0;
    public bool HasSelectedGame => SelectedGame is not null;

    public bool IsTabAll => ActiveTab == CouchCategoryTab.All;
    public bool IsTabPlaying => ActiveTab == CouchCategoryTab.PlayingNow;
    public bool IsTabUpNext => ActiveTab == CouchCategoryTab.UpNext;
    public bool IsTabFavorites => ActiveTab == CouchCategoryTab.Favorites;
    public bool IsTabRecent => ActiveTab == CouchCategoryTab.Recent;

    public bool IsQuickActionsOpen => OverlayMode == CouchOverlayMode.QuickActions;
    public bool IsWikiDrawerOpen => OverlayMode == CouchOverlayMode.WikiChecklist;
    public bool IsAnyRightDrawerOpen => IsQuickActionsOpen || IsWikiDrawerOpen;
    public bool IsTimePickerOpen => OverlayMode == CouchOverlayMode.TimeAndRoulette;
    public bool HasDrawerFeedback => !string.IsNullOrWhiteSpace(DrawerFeedbackText);
    public bool HasWikiNotes => !string.IsNullOrWhiteSpace(WikiMarkdownNotes);
    public bool HasWikiChecklist => WikiChecklistItems.Count > 0;
    public bool HasTimeSuggestions => TimeSuggestions.Count > 0;
    public bool HasRouletteStatus => !string.IsNullOrWhiteSpace(RouletteStatusText);

    public int SelectedDurationMinutes => DurationPresets[Math.Clamp(SelectedDurationPresetIndex, 0, DurationPresets.Length - 1)];
    public GameMood? SelectedMood => MoodPresets[Math.Clamp(SelectedMoodPresetIndex, 0, MoodPresets.Length - 1)];

    public bool IsDur20 => SelectedDurationMinutes == 20;
    public bool IsDur40 => SelectedDurationMinutes == 40;
    public bool IsDur60 => SelectedDurationMinutes == 60;
    public bool IsDur120 => SelectedDurationMinutes == 120;

    public bool IsMoodAny => SelectedMood is null;
    public bool IsMoodChill => SelectedMood == GameMood.Chill;
    public bool IsMoodStory => SelectedMood == GameMood.Story;
    public bool IsMoodAction => SelectedMood == GameMood.Action;
    public bool IsMoodPodcast => SelectedMood == GameMood.PodcastFriendly;
    public bool IsMoodCoop => SelectedMood == GameMood.CoopMulti;

    public bool IsDurationRowFocused => IsTimePickerOpen && TimePickerFocusRow == 0;
    public bool IsMoodRowFocused => IsTimePickerOpen && TimePickerFocusRow == 1;
    public bool IsSuggestionRowFocused => IsTimePickerOpen && TimePickerFocusRow == 2;

    public string WikiChecklistSummaryText
    {
        get
        {
            if (WikiChecklistItems.Count == 0) return "No checklist items yet";
            int done = WikiChecklistItems.Count(i => i.IsCompleted);
            return $"{done} / {WikiChecklistItems.Count} done";
        }
    }

    public event EventHandler<GameCardViewModel>? PlayRequested;
    public event EventHandler<GameCardViewModel>? ToggleFavoriteRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler<GameCardViewModel?>? SelectionChanged;
    public event EventHandler<CouchOverlayMode>? OverlayModeChanged;

    public CouchModeViewModel()
    {
        RebuildPromptHints();
    }

    public void Load(
        IEnumerable<GameCardViewModel> allGames,
        ControllerBatteryInfo? battery = null,
        CouchModeHostCallbacks? callbacks = null)
    {
        _callbacks = callbacks;
        _sourceGames = allGames.Where(static g => g.IsInstalled && !g.IsArchived).ToList();
        OverlayMode = CouchOverlayMode.None;
        IsTopBarFocused = false;
        DrawerFeedbackText = string.Empty;
        RouletteStatusText = string.Empty;
        UpdateClock();
        if (battery is not null) UpdateBattery(battery);
        ApplyCategoryFilter();
        RebuildPromptHints();
    }

    public void UpdateClock()
    {
        ClockText = DateTime.Now.ToString("t", CultureInfo.CurrentCulture);
    }

    public void UpdateBattery(ControllerBatteryInfo info)
    {
        IsControllerConnected = info.IsConnected;
        IsPlayStationController = info is { IsConnected: true, IsPlayStation: true };
        BatteryText = info.IsConnected ? info.DisplayText : string.Empty;
        BatteryFraction = info.Level switch
        {
            ControllerBatteryLevel.Empty => 0.10,
            ControllerBatteryLevel.Low => 0.30,
            ControllerBatteryLevel.Medium => 0.65,
            ControllerBatteryLevel.Full => 1.0,
            ControllerBatteryLevel.Wired => 1.0,
            _ => 0.80
        };
    }

    [RelayCommand]
    private void SelectTab(CouchCategoryTab tab)
    {
        if (ActiveTab == tab) return;
        ActiveTab = tab;
        ApplyCategoryFilter();
    }

    public void CycleTab(int delta)
    {
        var values = Enum.GetValues<CouchCategoryTab>();
        int idx = Array.IndexOf(values, ActiveTab);
        int next = (idx + delta + values.Length) % values.Length;
        ActiveTab = values[next];
        ApplyCategoryFilter();
    }

    public void MoveSelection(int delta)
    {
        if (Games.Count == 0) return;
        int next = SelectedIndex < 0 ? 0 : (SelectedIndex + delta + Games.Count) % Games.Count;
        SelectedIndex = next;
    }

    [RelayCommand]
    private void SelectCard(GameCardViewModel? card)
    {
        if (card is null) return;
        IsTopBarFocused = false;
        int idx = Games.IndexOf(card);
        if (idx >= 0) SelectedIndex = idx;
    }

    [RelayCommand]
    private void PlaySelected()
    {
        if (SelectedGame is not null)
        {
            PlayRequested?.Invoke(this, SelectedGame);
        }
    }

    [RelayCommand]
    private void ToggleFavoriteSelected()
    {
        if (SelectedGame is null) return;
        ToggleFavoriteRequested?.Invoke(this, SelectedGame);
        RefreshQuickActions();
    }

    [RelayCommand]
    public void ToggleQuickActionsDrawer()
    {
        if (SelectedGame is null) return;
        if (IsAnyRightDrawerOpen)
        {
            CloseOverlays();
            return;
        }

        IsTopBarFocused = false;
        DrawerFeedbackText = string.Empty;
        RefreshQuickActions();
        QuickActionSelectedIndex = 0;
        UpdateQuickActionSelectionVisuals();
        OverlayMode = CouchOverlayMode.QuickActions;
    }

    [RelayCommand]
    public void ToggleTimeAndRouletteOverlay()
    {
        if (IsTimePickerOpen)
        {
            CloseOverlays();
            return;
        }

        IsTopBarFocused = false;
        RouletteStatusText = string.Empty;
        TimePickerFocusRow = 0;
        RefreshTimeSuggestions();
        OverlayMode = CouchOverlayMode.TimeAndRoulette;
    }

    [RelayCommand]
    public void CloseOverlays()
    {
        OverlayMode = CouchOverlayMode.None;
        DrawerFeedbackText = string.Empty;
        RouletteStatusText = string.Empty;
    }

    [RelayCommand]
    public async Task ExecuteQuickActionAsync(CouchQuickActionItem? item)
    {
        var target = item ?? (QuickActionSelectedIndex >= 0 && QuickActionSelectedIndex < QuickActions.Count
            ? QuickActions[QuickActionSelectedIndex]
            : null);
        if (target is null || SelectedGame is null) return;

        switch (target.Id)
        {
            case CouchQuickActionId.Play:
                CloseOverlays();
                PlaySelected();
                break;

            case CouchQuickActionId.ToggleFavorite:
                ToggleFavoriteSelected();
                DrawerFeedbackText = SelectedGame.IsFavorite ? "Added to Favorites" : "Removed from Favorites";
                RefreshQuickActions();
                break;

            case CouchQuickActionId.OpenWiki:
                await OpenWikiDrawerForSelectedAsync();
                break;

            case CouchQuickActionId.TakeSaveSnapshot:
                if (_callbacks?.TakeSaveSnapshotAsync is not null)
                {
                    DrawerFeedbackText = "Creating Save Vault snapshot…";
                    try
                    {
                        DrawerFeedbackText = await _callbacks.TakeSaveSnapshotAsync(SelectedGame);
                    }
                    catch
                    {
                        DrawerFeedbackText = "Snapshot could not be created.";
                    }
                }
                else
                {
                    DrawerFeedbackText = "Save Vault ready when a save folder is configured.";
                }
                break;

            case CouchQuickActionId.CycleCompletionStatus:
            {
                int idx = Array.IndexOf(CompletionCycleOrder, SelectedGame.CompletionStatus);
                var nextStatus = CompletionCycleOrder[(idx + 1) % CompletionCycleOrder.Length];
                SelectedGame.CompletionStatus = nextStatus;
                SelectedGame.Model.CompletionStatus = nextStatus;
                if (_callbacks?.SetCompletionStatusAsync is not null)
                {
                    try { await _callbacks.SetCompletionStatusAsync(SelectedGame, nextStatus); } catch { }
                }
                DrawerFeedbackText = nextStatus == CompletionStatus.Unset
                    ? "Completion status cleared"
                    : $"Status: {BacklogCompassService.FormatStatusLabel(nextStatus)}";
                RefreshQuickActions();
                break;
            }
        }
    }

    [RelayCommand]
    public async Task OpenWikiDrawerForSelectedAsync()
    {
        var game = SelectedGame;
        if (game is null) return;

        OverlayMode = CouchOverlayMode.WikiChecklist;
        IsWikiLoading = true;
        WikiMarkdownNotes = string.Empty;
        WikiChecklistItems.Clear();
        WikiChecklistSelectedIndex = -1;

        try
        {
            GameWikiBundle? bundle = _callbacks?.LoadWikiAsync is not null
                ? await _callbacks.LoadWikiAsync(game.Id)
                : null;

            if (bundle is not null)
            {
                WikiMarkdownNotes = bundle.MarkdownNotes;
                foreach (var item in bundle.Checklist)
                {
                    WikiChecklistItems.Add(new CouchWikiChecklistItem
                    {
                        Id = item.Id,
                        Text = item.Text,
                        IsCompleted = item.IsCompleted
                    });
                }
                if (WikiChecklistItems.Count > 0)
                {
                    WikiChecklistSelectedIndex = 0;
                    UpdateWikiSelectionVisuals();
                }
            }
        }
        catch { }
        finally
        {
            IsWikiLoading = false;
            OnPropertyChanged(nameof(HasWikiNotes));
            OnPropertyChanged(nameof(HasWikiChecklist));
            OnPropertyChanged(nameof(WikiChecklistSummaryText));
        }
    }

    [RelayCommand]
    public async Task ToggleWikiChecklistItemAsync(CouchWikiChecklistItem? item)
    {
        var target = item ?? (WikiChecklistSelectedIndex >= 0 && WikiChecklistSelectedIndex < WikiChecklistItems.Count
            ? WikiChecklistItems[WikiChecklistSelectedIndex]
            : null);
        if (target is null || SelectedGame is null) return;

        target.IsCompleted = !target.IsCompleted;
        OnPropertyChanged(nameof(WikiChecklistSummaryText));
        if (_callbacks?.ToggleWikiChecklistAsync is not null)
        {
            try
            {
                await _callbacks.ToggleWikiChecklistAsync(SelectedGame.Id, target.Id, target.IsCompleted);
            }
            catch { }
        }
    }

    [RelayCommand]
    public void BackFromWikiToActions()
    {
        RefreshQuickActions();
        OverlayMode = CouchOverlayMode.QuickActions;
    }

    [RelayCommand]
    private void SelectDurationPreset(string? minutesText)
    {
        if (!int.TryParse(minutesText, out int minutes)) return;
        int idx = Array.IndexOf(DurationPresets, minutes);
        if (idx >= 0)
        {
            SelectedDurationPresetIndex = idx;
            RefreshTimeSuggestions();
        }
    }

    [RelayCommand]
    private void SelectMoodPreset(string? moodKey)
    {
        GameMood? mood = moodKey switch
        {
            "Chill" => GameMood.Chill,
            "Story" => GameMood.Story,
            "Action" => GameMood.Action,
            "Podcast" => GameMood.PodcastFriendly,
            "Coop" => GameMood.CoopMulti,
            _ => null
        };
        int idx = Array.IndexOf(MoodPresets, mood);
        if (idx >= 0)
        {
            SelectedMoodPresetIndex = idx;
            RefreshTimeSuggestions();
        }
    }

    [RelayCommand]
    public void PickTimeSuggestion(CouchTimePickItem? pick)
    {
        var target = pick ?? (TimeSuggestionSelectedIndex >= 0 && TimeSuggestionSelectedIndex < TimeSuggestions.Count
            ? TimeSuggestions[TimeSuggestionSelectedIndex]
            : null);
        if (target is null) return;

        FocusGameById(target.GameId);
        CloseOverlays();
    }

    [RelayCommand]
    public void SpinCouchRoulette()
    {
        GameCardViewModel? winner = null;
        if (_callbacks?.SpinRoulette is not null)
        {
            winner = _callbacks.SpinRoulette(SelectedDurationMinutes, SelectedMood, _sourceGames);
        }

        if (winner is null && _callbacks?.SpinRoulette is null)
        {
            var pool = TimeSuggestions.Count > 0
                ? TimeSuggestions
                    .Select(s => _sourceGames.FirstOrDefault(g => string.Equals(g.Id, s.GameId, StringComparison.OrdinalIgnoreCase)))
                    .Where(g => g is not null)
                    .Cast<GameCardViewModel>()
                    .ToList()
                : _sourceGames.ToList();

            if (pool.Count > 0)
            {
                winner = pool[_rng.Next(pool.Count)];
            }
        }

        if (winner is null)
        {
            RouletteStatusText = "No matching installed games found.";
            return;
        }

        FocusGameById(winner.Id);
        RouletteStatusText = $"Roulette picked: {winner.Title}";
        CloseOverlays();
    }

    public bool FocusGameById(string gameId)
    {
        int idx = IndexOfGameId(Games, gameId);
        if (idx < 0 && ActiveTab != CouchCategoryTab.All)
        {
            ActiveTab = CouchCategoryTab.All;
            ApplyCategoryFilter();
            idx = IndexOfGameId(Games, gameId);
        }

        if (idx >= 0)
        {
            SelectedIndex = idx;
            return true;
        }
        return false;
    }

    [RelayCommand]
    private void Exit()
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    public void HandleGamepadAction(GamepadAction action)
    {
        // 1. Quick Action Drawer active
        if (IsQuickActionsOpen)
        {
            switch (action)
            {
                case GamepadAction.Up:
                    if (QuickActions.Count > 0)
                    {
                        QuickActionSelectedIndex = (QuickActionSelectedIndex - 1 + QuickActions.Count) % QuickActions.Count;
                        UpdateQuickActionSelectionVisuals();
                    }
                    return;
                case GamepadAction.Down:
                    if (QuickActions.Count > 0)
                    {
                        QuickActionSelectedIndex = (QuickActionSelectedIndex + 1) % QuickActions.Count;
                        UpdateQuickActionSelectionVisuals();
                    }
                    return;
                case GamepadAction.ConfirmA:
                    _ = ExecuteQuickActionAsync(null);
                    return;
                case GamepadAction.BackB:
                case GamepadAction.DetailsOrFavoriteX:
                    CloseOverlays();
                    return;
            }
            return;
        }

        // 2. Embedded Wiki & Checklist Drawer active
        if (IsWikiDrawerOpen)
        {
            switch (action)
            {
                case GamepadAction.Up:
                    if (WikiChecklistItems.Count > 0)
                    {
                        WikiChecklistSelectedIndex = (WikiChecklistSelectedIndex - 1 + WikiChecklistItems.Count) % WikiChecklistItems.Count;
                        UpdateWikiSelectionVisuals();
                    }
                    return;
                case GamepadAction.Down:
                    if (WikiChecklistItems.Count > 0)
                    {
                        WikiChecklistSelectedIndex = (WikiChecklistSelectedIndex + 1) % WikiChecklistItems.Count;
                        UpdateWikiSelectionVisuals();
                    }
                    return;
                case GamepadAction.ConfirmA:
                    _ = ToggleWikiChecklistItemAsync(null);
                    return;
                case GamepadAction.BackB:
                    BackFromWikiToActions();
                    return;
                case GamepadAction.DetailsOrFavoriteX:
                    CloseOverlays();
                    return;
            }
            return;
        }

        // 3. Y "I Have Time" & Roulette Overlay active
        if (IsTimePickerOpen)
        {
            switch (action)
            {
                case GamepadAction.Up:
                    TimePickerFocusRow = (TimePickerFocusRow - 1 + 3) % 3;
                    return;
                case GamepadAction.Down:
                    TimePickerFocusRow = (TimePickerFocusRow + 1) % 3;
                    return;
                case GamepadAction.Left:
                    MoveTimePickerHorizontal(-1);
                    return;
                case GamepadAction.Right:
                    MoveTimePickerHorizontal(+1);
                    return;
                case GamepadAction.ConfirmA:
                    if (TimePickerFocusRow == 2 && TimeSuggestions.Count > 0)
                    {
                        PickTimeSuggestion(null);
                    }
                    else
                    {
                        SpinCouchRoulette();
                    }
                    return;
                case GamepadAction.QuickPlayStart:
                    SpinCouchRoulette();
                    return;
                case GamepadAction.BackB:
                case GamepadAction.SearchOrFitY:
                    CloseOverlays();
                    return;
            }
            return;
        }

        // 4. Main Cinema Rail / Top Bar Navigation
        switch (action)
        {
            case GamepadAction.Up:
                IsTopBarFocused = true;
                RebuildPromptHints();
                break;
            case GamepadAction.Down:
                IsTopBarFocused = false;
                RebuildPromptHints();
                break;
            case GamepadAction.Left:
                if (IsTopBarFocused) CycleTab(-1);
                else MoveSelection(-1);
                break;
            case GamepadAction.Right:
                if (IsTopBarFocused) CycleTab(+1);
                else MoveSelection(+1);
                break;
            case GamepadAction.PrevTabLB:
                CycleTab(-1);
                break;
            case GamepadAction.NextTabRB:
                CycleTab(+1);
                break;
            case GamepadAction.ConfirmA:
                if (IsTopBarFocused)
                {
                    IsTopBarFocused = false;
                    RebuildPromptHints();
                }
                else
                {
                    PlaySelected();
                }
                break;
            case GamepadAction.QuickPlayStart:
                PlaySelected();
                break;
            case GamepadAction.DetailsOrFavoriteX:
                ToggleQuickActionsDrawer();
                break;
            case GamepadAction.SearchOrFitY:
                ToggleTimeAndRouletteOverlay();
                break;
            case GamepadAction.BackB:
                if (IsTopBarFocused)
                {
                    IsTopBarFocused = false;
                    RebuildPromptHints();
                }
                else
                {
                    Exit();
                }
                break;
        }
    }

    public void Clear()
    {
        OverlayMode = CouchOverlayMode.None;
        IsTopBarFocused = false;
        Games.Clear();
        QuickActions.Clear();
        WikiChecklistItems.Clear();
        TimeSuggestions.Clear();
        _sourceGames = Array.Empty<GameCardViewModel>();
        _callbacks = null;
        SelectedIndex = -1;
        NotifyAll();
    }

    private void MoveTimePickerHorizontal(int delta)
    {
        if (TimePickerFocusRow == 0)
        {
            SelectedDurationPresetIndex = (SelectedDurationPresetIndex + delta + DurationPresets.Length) % DurationPresets.Length;
            RefreshTimeSuggestions();
        }
        else if (TimePickerFocusRow == 1)
        {
            SelectedMoodPresetIndex = (SelectedMoodPresetIndex + delta + MoodPresets.Length) % MoodPresets.Length;
            RefreshTimeSuggestions();
        }
        else if (TimeSuggestions.Count > 0)
        {
            TimeSuggestionSelectedIndex = (TimeSuggestionSelectedIndex + delta + TimeSuggestions.Count) % TimeSuggestions.Count;
            UpdateTimeSuggestionVisuals();
        }
    }

    private void RefreshTimeSuggestions()
    {
        TimeSuggestions.Clear();
        IReadOnlyList<CouchTimePickItem> picks;
        if (_callbacks?.GetTimeMoodSuggestions is not null)
        {
            picks = _callbacks.GetTimeMoodSuggestions(SelectedDurationMinutes, SelectedMood);
        }
        else
        {
            // Lightweight built-in fallback for standalone/test usage
            var query = _sourceGames.AsEnumerable();
            if (SelectedMood.HasValue)
            {
                var moodFiltered = query.Where(g =>
                    FitMyTimeService.ParseManualMoodTags(g.ManualMoodTagsJson).Contains(SelectedMood.Value)).ToList();
                if (moodFiltered.Count > 0) query = moodFiltered;
            }
            picks = query
                .Take(4)
                .Select(g => new CouchTimePickItem
                {
                    GameId = g.Id,
                    Title = g.Title,
                    Reason = $"Fits ~{SelectedDurationMinutes} min",
                    CoverImagePath = g.CoverImagePath
                })
                .ToList();
        }

        foreach (var p in picks.Take(4))
        {
            TimeSuggestions.Add(p);
        }

        TimeSuggestionSelectedIndex = TimeSuggestions.Count > 0 ? 0 : -1;
        UpdateTimeSuggestionVisuals();
        OnPropertyChanged(nameof(HasTimeSuggestions));
    }

    private void RefreshQuickActions()
    {
        var game = SelectedGame;
        QuickActions.Clear();
        if (game is null) return;

        var statusLabel = game.CompletionStatus == CompletionStatus.Unset
            ? "Unset"
            : BacklogCompassService.FormatStatusLabel(game.CompletionStatus);

        QuickActions.Add(new CouchQuickActionItem
        {
            Id = CouchQuickActionId.Play,
            IconGlyph = "\uE768",
            Title = "Play now",
            Subtitle = "Launch and hide GameShelf to tray"
        });
        QuickActions.Add(new CouchQuickActionItem
        {
            Id = CouchQuickActionId.ToggleFavorite,
            IconGlyph = "\uEB52",
            Title = game.IsFavorite ? "Remove from favorites" : "Add to favorites",
            Subtitle = game.IsFavorite ? "Currently pinned to Favorites" : "Pin to your Favorites tab"
        });
        QuickActions.Add(new CouchQuickActionItem
        {
            Id = CouchQuickActionId.OpenWiki,
            IconGlyph = "\uE736",
            Title = "Companion Wiki & Checklist",
            Subtitle = "Read cheat sheet & check off quests"
        });
        QuickActions.Add(new CouchQuickActionItem
        {
            Id = CouchQuickActionId.TakeSaveSnapshot,
            IconGlyph = "\uE74E",
            Title = "Take Save Vault Snapshot",
            Subtitle = game.HasSaveFolder ? "Back up save folder right now" : "Requires a save folder in Details"
        });
        QuickActions.Add(new CouchQuickActionItem
        {
            Id = CouchQuickActionId.CycleCompletionStatus,
            IconGlyph = "\uE7C1",
            Title = "Cycle Completion Status",
            Subtitle = $"Current: {statusLabel}"
        });

        QuickActionSelectedIndex = Math.Clamp(QuickActionSelectedIndex, 0, QuickActions.Count - 1);
        UpdateQuickActionSelectionVisuals();
    }

    private void UpdateQuickActionSelectionVisuals()
    {
        for (int i = 0; i < QuickActions.Count; i++)
        {
            QuickActions[i].IsSelected = i == QuickActionSelectedIndex;
        }
    }

    private void UpdateWikiSelectionVisuals()
    {
        for (int i = 0; i < WikiChecklistItems.Count; i++)
        {
            WikiChecklistItems[i].IsSelected = i == WikiChecklistSelectedIndex;
        }
    }

    private void UpdateTimeSuggestionVisuals()
    {
        for (int i = 0; i < TimeSuggestions.Count; i++)
        {
            TimeSuggestions[i].IsSelected = i == TimeSuggestionSelectedIndex;
        }
    }

    private void RebuildPromptHints()
    {
        ActivePrompts.Clear();
        switch (OverlayMode)
        {
            case CouchOverlayMode.QuickActions:
                ActivePrompts.Add(new(Glyph("A"), "Select", IsPrimary: true));
                ActivePrompts.Add(new("▲▼", "Move", IsCapsule: true));
                ActivePrompts.Add(new(Glyph("B"), "Close"));
                break;

            case CouchOverlayMode.WikiChecklist:
                ActivePrompts.Add(new(Glyph("A"), "Toggle item", IsPrimary: true));
                ActivePrompts.Add(new("▲▼", "Navigate", IsCapsule: true));
                ActivePrompts.Add(new(Glyph("B"), "Back"));
                break;

            case CouchOverlayMode.TimeAndRoulette:
                ActivePrompts.Add(new(Glyph("A"), "Pick / Spin", IsPrimary: true));
                ActivePrompts.Add(new("◀▶", "Choose", IsCapsule: true));
                ActivePrompts.Add(new("▲▼", "Row", IsCapsule: true));
                ActivePrompts.Add(new(Glyph("B"), "Close"));
                break;

            default:
                if (IsTopBarFocused)
                {
                    ActivePrompts.Add(new("◀▶", "Switch Tab", IsCapsule: true));
                    ActivePrompts.Add(new("▼", "Games", IsPrimary: true));
                    ActivePrompts.Add(new(Glyph("B"), "Back"));
                }
                else
                {
                    ActivePrompts.Add(new(Glyph("A"), "Play", IsPrimary: true));
                    ActivePrompts.Add(new(Glyph("X"), "Actions"));
                    ActivePrompts.Add(new(Glyph("Y"), "Pick for Me"));
                    ActivePrompts.Add(new($"{LeftBumperLabel} / {RightBumperLabel}", "Category", IsCapsule: true));
                    ActivePrompts.Add(new(Glyph("B"), "Exit"));
                }
                break;
        }
    }

    private void ApplyCategoryFilter()
    {
        IEnumerable<GameCardViewModel> query = ActiveTab switch
        {
            CouchCategoryTab.PlayingNow => _sourceGames.Where(static g => BacklogCompassService.IsPlayingNow(g.Model)),
            CouchCategoryTab.UpNext => _sourceGames.Where(static g => g.IsInPlayQueue).OrderBy(static g => g.PlayQueueOrder ?? int.MaxValue),
            CouchCategoryTab.Favorites => _sourceGames.Where(static g => g.IsFavorite),
            CouchCategoryTab.Recent => _sourceGames.Where(static g => g.LastPlayedUtc.HasValue).OrderByDescending(static g => g.LastPlayedUtc),
            _ => _sourceGames
                .OrderByDescending(static g => g.LastPlayedUtc.HasValue)
                .ThenByDescending(static g => g.LastPlayedUtc)
                .ThenByDescending(static g => g.IsFavorite)
                .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
        };

        Games.Clear();
        foreach (var g in query) Games.Add(g);
        SelectedIndex = Games.Count > 0 ? 0 : -1;
        NotifyAll();
    }

    private static int IndexOfGameId(IList<GameCardViewModel> list, string gameId)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, gameId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    partial void OnActiveTabChanged(CouchCategoryTab value)
    {
        OnPropertyChanged(nameof(IsTabAll));
        OnPropertyChanged(nameof(IsTabPlaying));
        OnPropertyChanged(nameof(IsTabUpNext));
        OnPropertyChanged(nameof(IsTabFavorites));
        OnPropertyChanged(nameof(IsTabRecent));
    }

    partial void OnSelectedIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedGame));
        OnPropertyChanged(nameof(HasSelectedGame));
        if (IsQuickActionsOpen) RefreshQuickActions();
        SelectionChanged?.Invoke(this, SelectedGame);
    }

    partial void OnOverlayModeChanged(CouchOverlayMode value)
    {
        OnPropertyChanged(nameof(IsQuickActionsOpen));
        OnPropertyChanged(nameof(IsWikiDrawerOpen));
        OnPropertyChanged(nameof(IsAnyRightDrawerOpen));
        OnPropertyChanged(nameof(IsTimePickerOpen));
        OnPropertyChanged(nameof(IsDurationRowFocused));
        OnPropertyChanged(nameof(IsMoodRowFocused));
        OnPropertyChanged(nameof(IsSuggestionRowFocused));
        RebuildPromptHints();
        OverlayModeChanged?.Invoke(this, value);
    }

    partial void OnDrawerFeedbackTextChanged(string value) => OnPropertyChanged(nameof(HasDrawerFeedback));
    partial void OnRouletteStatusTextChanged(string value) => OnPropertyChanged(nameof(HasRouletteStatus));

    partial void OnSelectedDurationPresetIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedDurationMinutes));
        OnPropertyChanged(nameof(IsDur20));
        OnPropertyChanged(nameof(IsDur40));
        OnPropertyChanged(nameof(IsDur60));
        OnPropertyChanged(nameof(IsDur120));
    }

    partial void OnSelectedMoodPresetIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedMood));
        OnPropertyChanged(nameof(IsMoodAny));
        OnPropertyChanged(nameof(IsMoodChill));
        OnPropertyChanged(nameof(IsMoodStory));
        OnPropertyChanged(nameof(IsMoodAction));
        OnPropertyChanged(nameof(IsMoodPodcast));
        OnPropertyChanged(nameof(IsMoodCoop));
    }

    partial void OnTimePickerFocusRowChanged(int value)
    {
        OnPropertyChanged(nameof(IsDurationRowFocused));
        OnPropertyChanged(nameof(IsMoodRowFocused));
        OnPropertyChanged(nameof(IsSuggestionRowFocused));
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(HasSelectedGame));
        OnPropertyChanged(nameof(SelectedGame));
        SelectionChanged?.Invoke(this, SelectedGame);
    }
}
