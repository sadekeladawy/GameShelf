using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.App.Converters;
using GameShelf.Core.Models;

namespace GameShelf.App.ViewModels;

public sealed partial class SaveSnapshotItemViewModel : ObservableObject
{
    public SaveSnapshot Model { get; private set; }
    public string Id => Model.Id;
    public string GameId => Model.GameId;
    public string ZipPath => Model.ZipPath;
    public bool IsPreRestoreBackup => Model.IsPreRestoreBackup;

    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private string _label = string.Empty;

    public string TitleText => !string.IsNullOrWhiteSpace(Label)
        ? Label
        : (IsPreRestoreBackup ? "Pre-restore safety backup" : "Auto snapshot");

    public string SubtitleText =>
        $"{Model.CreatedAtUtc.ToLocalTime().ToString("MMM d, yyyy · h:mm tt", CultureInfo.CurrentCulture)} · {Model.FileCount} {(Model.FileCount == 1 ? "file" : "files")} · {GameFormatting.FormatBytes(Model.SizeBytes)}";

    public string PinButtonLabel => IsPinned ? "Unpin" : "Pin";

    public SaveSnapshotItemViewModel(SaveSnapshot model)
    {
        Model = model;
        _isPinned = model.IsPinned;
        _label = model.Label ?? string.Empty;
    }

    partial void OnIsPinnedChanged(bool value)
    {
        Model.IsPinned = value;
        OnPropertyChanged(nameof(PinButtonLabel));
    }

    partial void OnLabelChanged(string value)
    {
        Model.Label = value;
        OnPropertyChanged(nameof(TitleText));
    }
}

public sealed partial class CompanionAppItemViewModel : ObservableObject
{
    public CompanionAppConfig Model { get; }
    public string ExecutablePath => Model.ExecutablePath;
    public string FileName => Path.GetFileName(Model.ExecutablePath);
    public string? Arguments => Model.Arguments;
    public int LaunchDelayMs => Model.LaunchDelayMs;

    [ObservableProperty] private bool _closeOnGameExit;

    public string SummaryText => CloseOnGameExit ? "Auto-close on exit" : "Leave running";

    public CompanionAppItemViewModel(CompanionAppConfig model)
    {
        Model = model;
        _closeOnGameExit = model.CloseOnGameExit;
    }

    partial void OnCloseOnGameExitChanged(bool value)
    {
        Model.CloseOnGameExit = value;
        OnPropertyChanged(nameof(SummaryText));
    }
}

public sealed partial class GalleryScreenshotItemViewModel : ObservableObject
{
    public GameScreenshotEntry Model { get; }
    public string Id => Model.Id;
    public string GameId => Model.GameId;
    public string FilePath => Model.FilePath;
    public string SourceLabel => Model.SourceLabel;
    public string DateLabel => Model.CapturedAtUtc.ToLocalTime().ToString("MMM d · h:mm tt", CultureInfo.CurrentCulture);

    [ObservableProperty] private bool _isFavorite;

    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";

    public GalleryScreenshotItemViewModel(GameScreenshotEntry model)
    {
        Model = model;
        _isFavorite = model.IsFavorite;
    }

    partial void OnIsFavoriteChanged(bool value)
    {
        Model.IsFavorite = value;
        OnPropertyChanged(nameof(FavoriteGlyph));
    }
}
