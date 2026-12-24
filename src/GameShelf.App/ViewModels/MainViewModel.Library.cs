using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed record ProgressEntry(int? Percent, string Milestones, DateTime? Finished);
public sealed class LibraryPreferences
{
    public Dictionary<string, string> Preferred { get; set; } = new();
    public Dictionary<string, ProgressEntry> Progress { get; set; } = new();
    public List<string> Order { get; set; } = ["Time picker", "Spotlight", "Up next", "Collections"];
    public HashSet<string> Hidden { get; set; } = new();
    public bool SeparateCopies { get; set; }
}

public sealed partial class MainViewModel
{
    private LibraryPreferences _prefs = new();
    public LibraryPreferences Layout => _prefs;
    public event Action? LayoutChanged;
    public string FilterSummary
    {
        get
        {
            string status = SelectedSection switch
            {
                NavigationSection.Installed => "Installed",
                NavigationSection.RecentlyPlayed => "Recently played",
                NavigationSection.NeverPlayed => "Never played",
                NavigationSection.NeedsAttention => "Needs attention",
                _ => ""
            };
            string[] parts = [ActiveCollectionChip?.Name ?? "All collections",status,
                SelectedPlatformFilter?.Value?.ToString() ?? "",FilteredGames.Count+" shown"];
            return string.Join(" · ", parts.Where(p => p.Length > 0)) + "  ×";
        }
    }
    private async Task LoadPreferencesAsync()
    {
        if (await _repository.GetSettingAsync("LibraryPreferences") is string json)
        {
            try
            {
                var incoming = JsonSerializer.Deserialize<LibraryPreferences>(json) ?? new();
                var defaults = new LibraryPreferences();
                incoming.Order = (incoming.Order ?? []).Where(defaults.Order.Contains).Union(defaults.Order).ToList();
                incoming.Hidden ??= [];
                incoming.Progress ??= [];
                incoming.Preferred ??= [];
                _prefs = incoming;
            }
            catch (JsonException ex) { _discoveryLogger.LogError("Layout", "Reading library preferences", ex); }
        }
        LayoutChanged?.Invoke();
    }

    public async Task SavePreferencesAsync()
    {
        await _repository.SetSettingAsync("LibraryPreferences", JsonSerializer.Serialize(_prefs));
        UpdateCountersAndHomeSections();
        ApplyFilterAndSort();
        RebuildQuickLaunchIndex();
        LayoutChanged?.Invoke();
    }

    private static bool Ready(GameCardViewModel g) => g.IsInstalled && !g.IsArchived && !g.NeedsAttention &&
        (g.HasPlatformUri || !string.IsNullOrWhiteSpace(g.ExecutablePath));
    private static string GroupName(GameCardViewModel g) => g.Title.Trim().ToUpperInvariant();
    private IEnumerable<GameCardViewModel> GroupCopies(IEnumerable<GameCardViewModel> cards)
    {
        if (_prefs.SeparateCopies) return cards;
        return cards.GroupBy(GroupName).Select(group => group.OrderByDescending(Ready)
            .ThenByDescending(c => _prefs.Preferred.GetValueOrDefault(group.Key) == c.Id)
            .ThenByDescending(c => c.LastPlayedUtc).First());
    }

    public sealed record Target(string Id, string Label, LaunchMethod Method)
    {
        public override string ToString() => Label;
    }
    public IEnumerable<CollectionChipViewModel> VisibleChips => CollectionChips.Where(c => c.Id != CollectionChipViewModel.SmartNeedsAttentionId && c.Id != CollectionChipViewModel.SmartNeverPlayedId);
    [ObservableProperty] private string? _currentTarget;
    private string TargetKey(GameCardViewModel g) => g.Id + (GameLauncherService.ResolveLaunchMethod(g.Model, _settingsService.Current) == LaunchMethod.DirectExecutable ? ":exe" : ":store");
    [ObservableProperty] private List<Target> _targets = [];
    public const int DetailsTabCount = 5; // Overview, Journal, Saves, Launch, Mods
    [ObservableProperty] private int _detailsTab;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _milestones = "";
    [ObservableProperty] private DateTime? _finishedDate;
    private void SyncTarget(GameCardViewModel? card)
    {
        DetailsTab = 0;
        if (card == null) { Targets = []; return; }
        LoadProgress(card);
        var copies = _allGames.Where(g => GroupName(g) == GroupName(card)).ToList();
        var options = new List<Target>();
        foreach (var g in copies)
        {
            var suffix = copies.Count(x => x.Platform == g.Platform) > 1 ? " · " + g.InstallDirectory : "";
            bool showStore = ShowGameSourceLabels || copies.Count > 1;
            if (g.HasPlatformUri) options.Add(new(g.Id + ":store", showStore ? g.PlatformLabel + suffix : "Store launcher", LaunchMethod.PlatformUri));
            if (!g.HasPlatformUri || !string.IsNullOrWhiteSpace(g.ExecutablePath))
                options.Add(new(g.Id + ":exe", (showStore ? g.PlatformLabel + " · " : "") + "Direct executable" + suffix, LaunchMethod.DirectExecutable));
        }
        Targets = options;
        CurrentTarget = TargetKey(card);
        card.UpdateLabel = LibraryHealth.SteamUpdate(card.Model);
    }
    public async Task ChooseTargetAsync(Target target)
    {
        var id = target.Id[..target.Id.LastIndexOf(':')];
        if (!_gamesById.TryGetValue(id, out var card) || SelectedGame == null || GroupName(card) != GroupName(SelectedGame)) return;
        _prefs.Preferred[GroupName(card)] = id;
        int tab = DetailsTab;
        SelectedGame = card;
        DetailsTab = tab;
        card.LaunchMethod = target.Method;
        await SaveSelectedGameLaunchMethodAsync();
        CurrentTarget = TargetKey(card);
        await SavePreferencesAsync();
        ShowToast("Preferred launch option · " + target.Label);
    }
    private void ApplyProgress(GameCardViewModel card)
    {
        card.ManualProgress = _prefs.Progress.GetValueOrDefault(card.Id)?.Percent;
        card.UpdateStoryProgress(_gameMetaById.GetValueOrDefault(card.Id));
    }
    private void LoadProgress(GameCardViewModel card)
    {
        var saved = _prefs.Progress.GetValueOrDefault(card.Id);
        ProgressText = saved?.Percent?.ToString() ?? "";
        Milestones = saved?.Milestones ?? "";
        FinishedDate = saved?.Finished;
    }
    [RelayCommand]
    private async Task SaveProgressAsync()
    {
        if (SelectedGame is not { } card) return;
        int? percent = null;
        if (!string.IsNullOrWhiteSpace(ProgressText))
        {
            if (!int.TryParse(ProgressText, out var p) || p < 0 || p > 100)
            { ShowToast("Use a percentage from 0 to 100"); return; }
            percent = p;
        }
        if (FinishedDate > DateTime.Today) { ShowToast("Choose a completion date up to today"); return; }
        _prefs.Progress[card.Id] = new(percent, Milestones.Trim(), FinishedDate);
        ApplyProgress(card);
        await SavePreferencesAsync();
        if (percent == 100) await SetGameCompletionStatusAsync(card, CompletionStatus.Completed100);
        ShowToast("Progress saved for " + card.Title);
    }

    public Task<List<LibraryIssue>> CheckLibraryAsync()
    {
        var games = _allGames.Select(c => c.Model.Clone()).ToList();
        return Task.Run(() => LibraryHealth.CheckAsync(games, _repository));
    }
}
