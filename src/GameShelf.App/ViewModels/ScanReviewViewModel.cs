using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.Core.Models;

namespace GameShelf.App.ViewModels;

public sealed class ExecutableCandidateOption
{
    public required string FullPath { get; init; }
    public required string DisplayLabel { get; init; }
    public override string ToString() => DisplayLabel;
}

public sealed partial class ReviewGameItemViewModel : ObservableObject
{
    private readonly IDialogService _dialogService;
    public DiscoveredGame Discovered { get; }

    [ObservableProperty] private bool _isSelected = true;
    [ObservableProperty] private string _title;
    [ObservableProperty] private ExecutableCandidateOption? _selectedCandidate;

    public string PlatformLabel => GameFormatting.FormatPlatform(Discovered.Platform);
    public bool ShowSourceLabel { get; }
    public string InstallDirectory => Discovered.InstallDirectory;
    public string ReviewReason => Discovered.ReviewReason ?? "Please verify the main game executable.";
    public ObservableCollection<ExecutableCandidateOption> Candidates { get; } = new();

    public ReviewGameItemViewModel(DiscoveredGame discovered, IDialogService dialogService, bool showSourceLabel = false)
    {
        Discovered = discovered;
        _dialogService = dialogService;
        ShowSourceLabel = showSourceLabel;
        _title = discovered.Title;

        foreach (var c in discovered.Candidates)
        {
            var sizeText = GameFormatting.FormatBytes(c.FileSizeBytes);
            var tag = c.IsLikelyLauncherOrUtility ? " [Utility/Launcher]" : string.Empty;
            var label = $"{c.RelativePath}  ({sizeText}, score {c.Score}){tag}";
            Candidates.Add(new ExecutableCandidateOption
            {
                FullPath = c.FullPath,
                DisplayLabel = label
            });
        }

        SelectedCandidate = Candidates.FirstOrDefault(c =>
            string.Equals(c.FullPath, discovered.PrimaryExecutablePath, StringComparison.OrdinalIgnoreCase))
            ?? Candidates.FirstOrDefault();
    }

    [RelayCommand]
    private void BrowseCustomExecutable()
    {
        var picked = _dialogService.PickExecutableFile(InstallDirectory);
        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        var existing = Candidates.FirstOrDefault(c => string.Equals(c.FullPath, picked, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectedCandidate = existing;
            return;
        }

        var rel = Path.GetRelativePath(InstallDirectory, picked);
        var option = new ExecutableCandidateOption
        {
            FullPath = picked,
            DisplayLabel = $"{rel}  (Selected manually)"
        };
        Candidates.Insert(0, option);
        SelectedCandidate = option;
        IsSelected = true;
    }

    public DiscoveredGame BuildApprovedDiscovery()
    {
        return new DiscoveredGame
        {
            Title = string.IsNullOrWhiteSpace(Title) ? Discovered.Title : Title.Trim(),
            Platform = Discovered.Platform,
            PlatformGameId = Discovered.PlatformGameId,
            InstallDirectory = Discovered.InstallDirectory,
            PrimaryExecutablePath = SelectedCandidate?.FullPath ?? Discovered.PrimaryExecutablePath,
            LaunchUri = Discovered.LaunchUri,
            LaunchArguments = Discovered.LaunchArguments,
            RecommendedLaunchMethod = Discovered.RecommendedLaunchMethod,
            IsInstalled = Discovered.IsInstalled,
            Candidates = Discovered.Candidates,
            Confidence = DetectionConfidence.High
        };
    }
}

public sealed partial class ScanReviewViewModel : ObservableObject
{
    public ObservableCollection<ReviewGameItemViewModel> Items { get; } = new();
    public IReadOnlyList<DiscoveredGame> ApprovedGames { get; private set; } = Array.Empty<DiscoveredGame>();
    public event EventHandler<bool>? RequestClose;

    public int SelectedCount => Items.Count(static i => i.IsSelected);

    public ScanReviewViewModel(IReadOnlyList<DiscoveredGame> pendingGames, IDialogService dialogService, bool showSourceLabels = false)
    {
        foreach (var game in pendingGames)
        {
            var item = new ReviewGameItemViewModel(game, dialogService, showSourceLabels);
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ReviewGameItemViewModel.IsSelected))
                {
                    OnPropertyChanged(nameof(SelectedCount));
                }
            };
            Items.Add(item);
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items) item.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var item in Items) item.IsSelected = false;
    }

    [RelayCommand]
    private void ImportSelected()
    {
        ApprovedGames = Items
            .Where(static i => i.IsSelected && !string.IsNullOrWhiteSpace(i.SelectedCandidate?.FullPath ?? i.Discovered.LaunchUri))
            .Select(static i => i.BuildApprovedDiscovery())
            .ToList();

        RequestClose?.Invoke(this, true);
    }

    [RelayCommand]
    private void Skip()
    {
        ApprovedGames = Array.Empty<DiscoveredGame>();
        RequestClose?.Invoke(this, false);
    }
}
