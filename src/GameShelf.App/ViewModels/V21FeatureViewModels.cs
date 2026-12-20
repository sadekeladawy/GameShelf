using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Services;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public enum WikiSubTab
{
    Checklist = 0,
    Notes = 1,
    Links = 2,
    Images = 3
}

public sealed partial class WikiChecklistItemViewModel : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string GameId { get; init; } = string.Empty;
    [ObservableProperty] private string _text = string.Empty;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private int _sortOrder;
}

public sealed partial class WikiLinkItemViewModel : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string GameId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Category { get; init; } = "Wiki";

    public string CategoryGlyph => Category switch
    {
        "Map" => "\uE707",
        "Build" => "\uE90F",
        "Mods" => "\uEA86",
        "Guide" => "\uE736",
        _ => "\uE774"
    };
}

public sealed partial class WikiImageItemViewModel : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string GameId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public bool Exists => !string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath);
}

/// <summary>
/// Reusable Personal Game Wiki ViewModel shared cleanly by both GameDetailsPanel and CompanionPopoutWindow.
/// Zero memory held when cleared on Details close or Deep Tray Hibernation.
/// </summary>
public sealed partial class GameWikiPanelViewModel : ObservableObject
{
    private readonly IGameWikiService _wikiService;
    private readonly IDialogService? _dialogService;

    public ObservableCollection<WikiChecklistItemViewModel> Checklist { get; } = new();
    public ObservableCollection<WikiLinkItemViewModel> Links { get; } = new();
    public ObservableCollection<WikiImageItemViewModel> Images { get; } = new();

    public IReadOnlyList<string> CategoryOptions { get; } = GameWikiService.LinkCategories;

    [ObservableProperty] private string _gameId = string.Empty;
    [ObservableProperty] private string _gameTitle = string.Empty;
    [ObservableProperty] private WikiSubTab _activeTab = WikiSubTab.Checklist;

    [ObservableProperty] private string _markdownNotes = string.Empty;
    [ObservableProperty] private bool _isEditingNotes;
    [ObservableProperty] private string _newChecklistText = string.Empty;

    [ObservableProperty] private bool _isAddLinkOpen;
    [ObservableProperty] private string _newLinkLabel = string.Empty;
    [ObservableProperty] private string _newLinkUrl = string.Empty;
    [ObservableProperty] private string _newLinkCategory = "Wiki";
    [ObservableProperty] private string _statusFeedback = string.Empty;

    public bool IsChecklistTab => ActiveTab == WikiSubTab.Checklist;
    public bool IsNotesTab => ActiveTab == WikiSubTab.Notes;
    public bool IsLinksTab => ActiveTab == WikiSubTab.Links;
    public bool IsImagesTab => ActiveTab == WikiSubTab.Images;

    public bool HasChecklist => Checklist.Count > 0;
    public bool HasLinks => Links.Count > 0;
    public bool HasImages => Images.Count > 0;
    public bool HasStatusFeedback => !string.IsNullOrWhiteSpace(StatusFeedback);
    public bool CanAddChecklist => !string.IsNullOrWhiteSpace(NewChecklistText);

    public string ChecklistProgressBadge => Checklist.Count == 0
        ? "0 items"
        : $"{Checklist.Count(i => i.IsCompleted)} / {Checklist.Count} done";

    public event EventHandler<string>? WikiMutated;
    public event EventHandler<string>? ImageZoomRequested;

    public GameWikiPanelViewModel(IGameWikiService wikiService, IDialogService? dialogService = null)
    {
        _wikiService = wikiService;
        _dialogService = dialogService;
    }

    public async Task LoadForGameAsync(string gameId, string gameTitle, CancellationToken cancellationToken = default)
    {
        GameId = gameId;
        GameTitle = gameTitle;
        IsEditingNotes = false;
        IsAddLinkOpen = false;
        StatusFeedback = string.Empty;

        var bundle = await _wikiService.LoadWikiAsync(gameId, cancellationToken);
        ApplyBundle(bundle);
    }

    public void ApplyBundle(GameWikiBundle bundle)
    {
        GameId = bundle.GameId;
        MarkdownNotes = bundle.MarkdownNotes;

        Checklist.Clear();
        foreach (var item in bundle.Checklist)
        {
            Checklist.Add(new WikiChecklistItemViewModel
            {
                Id = item.Id,
                GameId = item.GameId,
                Text = item.Text,
                IsCompleted = item.IsCompleted,
                SortOrder = item.SortOrder
            });
        }

        Links.Clear();
        foreach (var link in bundle.Links)
        {
            Links.Add(new WikiLinkItemViewModel
            {
                Id = link.Id,
                GameId = link.GameId,
                Label = link.Label,
                Url = link.Url,
                Category = link.Category
            });
        }

        Images.Clear();
        foreach (var img in bundle.Images)
        {
            Images.Add(new WikiImageItemViewModel
            {
                Id = img.Id,
                GameId = img.GameId,
                Label = img.Label,
                FilePath = img.FilePath
            });
        }

        NotifyCounts();
    }

    public void Clear()
    {
        GameId = string.Empty;
        GameTitle = string.Empty;
        MarkdownNotes = string.Empty;
        IsEditingNotes = false;
        IsAddLinkOpen = false;
        NewChecklistText = string.Empty;
        NewLinkLabel = string.Empty;
        NewLinkUrl = string.Empty;
        StatusFeedback = string.Empty;
        Checklist.Clear();
        Links.Clear();
        Images.Clear();
        NotifyCounts();
    }

    [RelayCommand]
    public void SelectTab(string? tabName)
    {
        ActiveTab = tabName switch
        {
            "Notes" => WikiSubTab.Notes,
            "Links" => WikiSubTab.Links,
            "Images" => WikiSubTab.Images,
            _ => WikiSubTab.Checklist
        };
    }

    [RelayCommand]
    public async Task AddChecklistItemAsync()
    {
        if (string.IsNullOrWhiteSpace(GameId) || string.IsNullOrWhiteSpace(NewChecklistText)) return;
        try
        {
            var created = await _wikiService.AddChecklistItemAsync(GameId, NewChecklistText);
            Checklist.Add(new WikiChecklistItemViewModel
            {
                Id = created.Id,
                GameId = created.GameId,
                Text = created.Text,
                IsCompleted = created.IsCompleted,
                SortOrder = created.SortOrder
            });
            NewChecklistText = string.Empty;
            StatusFeedback = string.Empty;
            NotifyCounts();
            WikiMutated?.Invoke(this, GameId);
        }
        catch (Exception ex)
        {
            StatusFeedback = ex.Message;
        }
    }

    [RelayCommand]
    public async Task ToggleChecklistItemAsync(WikiChecklistItemViewModel? item)
    {
        if (item is null) return;
        item.IsCompleted = !item.IsCompleted;
        await _wikiService.ToggleChecklistItemAsync(item.Id, item.IsCompleted);
        NotifyCounts();
        WikiMutated?.Invoke(this, item.GameId);
    }

    [RelayCommand]
    public async Task MoveChecklistUpAsync(WikiChecklistItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(GameId)) return;
        int idx = Checklist.IndexOf(item);
        if (idx <= 0) return;
        Checklist.Move(idx, idx - 1);
        await _wikiService.MoveChecklistItemAsync(GameId, item.Id, -1);
        WikiMutated?.Invoke(this, GameId);
    }

    [RelayCommand]
    public async Task MoveChecklistDownAsync(WikiChecklistItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(GameId)) return;
        int idx = Checklist.IndexOf(item);
        if (idx < 0 || idx >= Checklist.Count - 1) return;
        Checklist.Move(idx, idx + 1);
        await _wikiService.MoveChecklistItemAsync(GameId, item.Id, +1);
        WikiMutated?.Invoke(this, GameId);
    }

    [RelayCommand]
    public async Task DeleteChecklistItemAsync(WikiChecklistItemViewModel? item)
    {
        if (item is null) return;
        await _wikiService.DeleteChecklistItemAsync(item.Id);
        Checklist.Remove(item);
        NotifyCounts();
        WikiMutated?.Invoke(this, item.GameId);
    }

    [RelayCommand]
    public void ToggleEditNotes()
    {
        if (IsEditingNotes)
        {
            _ = SaveNotesAsync();
        }
        else
        {
            IsEditingNotes = true;
        }
    }

    [RelayCommand]
    public async Task SaveNotesAsync()
    {
        if (string.IsNullOrWhiteSpace(GameId)) return;
        await _wikiService.SaveNotesAsync(GameId, MarkdownNotes);
        IsEditingNotes = false;
        StatusFeedback = "Cheat sheet saved";
        WikiMutated?.Invoke(this, GameId);
    }

    [RelayCommand]
    public void ToggleAddLinkForm()
    {
        IsAddLinkOpen = !IsAddLinkOpen;
        StatusFeedback = string.Empty;
    }

    [RelayCommand]
    public async Task AddLinkAsync()
    {
        if (string.IsNullOrWhiteSpace(GameId)) return;
        if (!_wikiService.TryValidateWebUrl(NewLinkUrl, out _, out var err))
        {
            StatusFeedback = err ?? "Invalid URL.";
            return;
        }

        var created = await _wikiService.AddLinkAsync(GameId, NewLinkLabel, NewLinkUrl, NewLinkCategory);
        Links.Add(new WikiLinkItemViewModel
        {
            Id = created.Id,
            GameId = created.GameId,
            Label = created.Label,
            Url = created.Url,
            Category = created.Category
        });

        NewLinkLabel = string.Empty;
        NewLinkUrl = string.Empty;
        IsAddLinkOpen = false;
        StatusFeedback = string.Empty;
        NotifyCounts();
        WikiMutated?.Invoke(this, GameId);
    }

    [RelayCommand]
    public void OpenLink(WikiLinkItemViewModel? link)
    {
        if (link is null) return;
        if (!_wikiService.TryValidateWebUrl(link.Url, out var safeUrl, out _)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = safeUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    [RelayCommand]
    public async Task DeleteLinkAsync(WikiLinkItemViewModel? link)
    {
        if (link is null) return;
        await _wikiService.DeleteLinkAsync(link.Id);
        Links.Remove(link);
        NotifyCounts();
        WikiMutated?.Invoke(this, link.GameId);
    }

    [RelayCommand]
    public async Task AddImageFromPickerAsync()
    {
        if (string.IsNullOrWhiteSpace(GameId) || _dialogService is null) return;
        var path = _dialogService.PickImageFile("Add reference map or controls image");
        if (string.IsNullOrWhiteSpace(path)) return;
        await ImportImageFileAsync(path);
    }

    public async Task ImportImageFileAsync(string sourcePath, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(GameId)) return;
        try
        {
            var created = await _wikiService.ImportImageFromFileAsync(GameId, sourcePath, label);
            Images.Add(new WikiImageItemViewModel
            {
                Id = created.Id,
                GameId = created.GameId,
                Label = created.Label,
                FilePath = created.FilePath
            });
            StatusFeedback = string.Empty;
            NotifyCounts();
            WikiMutated?.Invoke(this, GameId);
        }
        catch (Exception ex)
        {
            StatusFeedback = ex.Message;
        }
    }

    public async Task ImportPastedPngBytesAsync(byte[] pngBytes, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(GameId) || pngBytes.Length == 0) return;
        try
        {
            var created = await _wikiService.ImportImageFromPngBytesAsync(GameId, pngBytes, label);
            Images.Add(new WikiImageItemViewModel
            {
                Id = created.Id,
                GameId = created.GameId,
                Label = created.Label,
                FilePath = created.FilePath
            });
            StatusFeedback = "Pasted image added to Wiki";
            NotifyCounts();
            WikiMutated?.Invoke(this, GameId);
        }
        catch (Exception ex)
        {
            StatusFeedback = ex.Message;
        }
    }

    [RelayCommand]
    public void ZoomImage(WikiImageItemViewModel? image)
    {
        if (image is { Exists: true })
        {
            ImageZoomRequested?.Invoke(this, image.FilePath);
        }
    }

    [RelayCommand]
    public async Task DeleteImageAsync(WikiImageItemViewModel? image)
    {
        if (image is null) return;
        await _wikiService.DeleteImageAsync(image.Id);
        Images.Remove(image);
        NotifyCounts();
        WikiMutated?.Invoke(this, image.GameId);
    }

    partial void OnActiveTabChanged(WikiSubTab value)
    {
        OnPropertyChanged(nameof(IsChecklistTab));
        OnPropertyChanged(nameof(IsNotesTab));
        OnPropertyChanged(nameof(IsLinksTab));
        OnPropertyChanged(nameof(IsImagesTab));
    }

    partial void OnNewChecklistTextChanged(string value) => OnPropertyChanged(nameof(CanAddChecklist));
    partial void OnStatusFeedbackChanged(string value) => OnPropertyChanged(nameof(HasStatusFeedback));

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(HasChecklist));
        OnPropertyChanged(nameof(HasLinks));
        OnPropertyChanged(nameof(HasImages));
        OnPropertyChanged(nameof(ChecklistProgressBadge));
    }
}

/// <summary>
/// ViewModel for the strictly lazy Second-Monitor Companion Pop-Out Window (CompanionPopoutWindow).
/// </summary>
public sealed partial class CompanionPopoutViewModel : ObservableObject
{
    public GameWikiPanelViewModel Wiki { get; }

    [ObservableProperty] private string _gameId = string.Empty;
    [ObservableProperty] private string _gameTitle = "GameShelf Companion";
    [ObservableProperty] private string? _coverImagePath;
    [ObservableProperty] private string? _latestNoteText;
    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private bool _isPinnedOpen;
    [ObservableProperty] private bool _isAlwaysOnTop;
    [ObservableProperty] private string? _lightboxImagePath;

    public bool HasGame => !string.IsNullOrWhiteSpace(GameId);
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImagePath) && File.Exists(CoverImagePath);
    public bool HasLatestNote => !string.IsNullOrWhiteSpace(LatestNoteText);
    public bool IsLightboxOpen => !string.IsNullOrWhiteSpace(LightboxImagePath);

    public CompanionPopoutViewModel(IGameWikiService wikiService, IDialogService? dialogService = null)
    {
        Wiki = new GameWikiPanelViewModel(wikiService, dialogService);
        Wiki.ImageZoomRequested += (_, path) => LightboxImagePath = path;
    }

    public async Task BindGameAsync(GameCardViewModel? card, CancellationToken cancellationToken = default)
    {
        if (card is null)
        {
            GameId = string.Empty;
            GameTitle = "Select a game in GameShelf";
            CoverImagePath = null;
            LatestNoteText = null;
            IsGameRunning = false;
            Wiki.Clear();
            NotifyHeader();
            return;
        }

        GameId = card.Id;
        GameTitle = card.Title;
        CoverImagePath = card.CoverImagePath;
        LatestNoteText = card.LatestNoteText;
        IsGameRunning = card.IsRunning;
        NotifyHeader();

        await Wiki.LoadForGameAsync(card.Id, card.Title, cancellationToken);
    }

    [RelayCommand]
    private void CloseLightbox() => LightboxImagePath = null;

    partial void OnLightboxImagePathChanged(string? value) => OnPropertyChanged(nameof(IsLightboxOpen));

    public void Clear()
    {
        LightboxImagePath = null;
        GameId = string.Empty;
        CoverImagePath = null;
        LatestNoteText = null;
        Wiki.Clear();
        NotifyHeader();
    }

    private void NotifyHeader()
    {
        OnPropertyChanged(nameof(HasGame));
        OnPropertyChanged(nameof(HasCover));
        OnPropertyChanged(nameof(HasLatestNote));
    }
}
