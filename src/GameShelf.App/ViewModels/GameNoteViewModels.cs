using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed partial class GameNoteItemViewModel : ObservableObject
{
    public GameNote Model { get; private set; }
    public string Id => Model.Id;
    public string GameId => Model.GameId;

    [ObservableProperty] private string _noteText = string.Empty;
    [ObservableProperty] private string? _screenshotPath;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editText = string.Empty;

    public bool HasScreenshot => !string.IsNullOrWhiteSpace(ScreenshotPath) && File.Exists(ScreenshotPath);
    public string? SaveSnapshotId => Model.SaveSnapshotId;
    public bool HasLinkedSaveSnapshot => !string.IsNullOrWhiteSpace(Model.SaveSnapshotId);
    public DateTime CreatedAtUtc => Model.CreatedAtUtc;
    public string DateLabel => Model.CreatedAtUtc.ToLocalTime().ToString("MMM d, yyyy · h:mm tt", CultureInfo.CurrentCulture);
    public string RelativeAgeLabel => GameCardViewModel.FormatRelativeNoteDate(Model.CreatedAtUtc);
    public bool HasSessionDuration => Model.SessionDurationSeconds is > 0;
    public string SessionDurationLabel => Model.SessionDurationSeconds is > 0
        ? PlaytimeStatsService.FormatCompactDuration(Model.SessionDurationSeconds.Value)
        : string.Empty;

    public GameNoteItemViewModel(GameNote model)
    {
        Model = model;
        _noteText = model.NoteText;
        _screenshotPath = model.ScreenshotPath;
        _editText = model.NoteText;
    }

    public void UpdateFrom(GameNote updated)
    {
        Model = updated;
        NoteText = updated.NoteText;
        ScreenshotPath = updated.ScreenshotPath;
        EditText = updated.NoteText;
        IsEditing = false;
        OnPropertyChanged(nameof(HasScreenshot));
        OnPropertyChanged(nameof(SaveSnapshotId));
        OnPropertyChanged(nameof(HasLinkedSaveSnapshot));
        OnPropertyChanged(nameof(DateLabel));
        OnPropertyChanged(nameof(RelativeAgeLabel));
        OnPropertyChanged(nameof(HasSessionDuration));
        OnPropertyChanged(nameof(SessionDurationLabel));
    }
}

public sealed record SuggestedScreenshotItemViewModel(
    string SourceFilePath,
    string FileName,
    string SourceFolderLabel,
    string TimeLabel);

public sealed partial class ResumeNotePromptViewModel : ObservableObject
{
    [ObservableProperty] private PendingResumeNotePrompt? _currentPrompt;
    [ObservableProperty] private string _noteText = string.Empty;
    [ObservableProperty] private string? _attachedFilePath;
    [ObservableProperty] private byte[]? _attachedPastedBytes;
    [ObservableProperty] private BitmapSource? _attachedPreviewBitmap;
    [ObservableProperty] private int _queuedRemainingCount;

    public ObservableCollection<SuggestedScreenshotItemViewModel> SuggestedScreenshots { get; } = new();

    public bool IsVisible => CurrentPrompt is not null;
    public string PromptHeadline => CurrentPrompt is not null
        ? $"Where did you stop in {CurrentPrompt.GameTitle}?"
        : string.Empty;
    public string SessionSummaryText => CurrentPrompt is not null
        ? $"Session: {PlaytimeStatsService.FormatCompactDuration(CurrentPrompt.SessionDurationSeconds)}"
        : string.Empty;
    public string CharCountText => $"{NoteText.Length}/{GameNote.MaxNoteLength}";
    public bool CanSave => !string.IsNullOrWhiteSpace(NoteText) || HasAttachedScreenshot;
    public bool HasAttachedScreenshot =>
        (!string.IsNullOrWhiteSpace(AttachedFilePath) && File.Exists(AttachedFilePath)) ||
        AttachedPastedBytes is { Length: > 0 };
    public bool HasSuggestedScreenshots => SuggestedScreenshots.Count > 0;
    public bool HasMoreQueued => QueuedRemainingCount > 0;
    public string QueueBadgeText => QueuedRemainingCount > 0 ? $"+{QueuedRemainingCount} more" : string.Empty;

    public event EventHandler? UserActivityDetected;

    public void ShowPrompt(
        PendingResumeNotePrompt prompt,
        IReadOnlyList<SuggestedScreenshot> suggestions,
        int remainingQueueCount)
    {
        CurrentPrompt = prompt;
        NoteText = string.Empty;
        AttachedFilePath = null;
        AttachedPastedBytes = null;
        AttachedPreviewBitmap = null;
        QueuedRemainingCount = remainingQueueCount;

        SuggestedScreenshots.Clear();
        foreach (var s in suggestions)
        {
            SuggestedScreenshots.Add(new SuggestedScreenshotItemViewModel(
                s.SourceFilePath,
                s.FileName,
                s.SourceFolderLabel,
                s.CreatedAtUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)));
        }

        NotifyAll();
    }

    public void Clear()
    {
        CurrentPrompt = null;
        NoteText = string.Empty;
        AttachedFilePath = null;
        AttachedPastedBytes = null;
        AttachedPreviewBitmap = null;
        QueuedRemainingCount = 0;
        SuggestedScreenshots.Clear();
        NotifyAll();
    }

    public void AttachFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        AttachedPastedBytes = null;
        AttachedPreviewBitmap = null;
        AttachedFilePath = filePath;
        NotifyActivity();
        NotifyAll();
    }

    public void AttachPastedImage(byte[] pngBytes, BitmapSource preview)
    {
        if (pngBytes is null || pngBytes.Length == 0) return;
        AttachedFilePath = null;
        AttachedPastedBytes = pngBytes;
        AttachedPreviewBitmap = preview;
        NotifyActivity();
        NotifyAll();
    }

    public void ClearAttachment()
    {
        AttachedFilePath = null;
        AttachedPastedBytes = null;
        AttachedPreviewBitmap = null;
        NotifyActivity();
        NotifyAll();
    }

    public void NotifyActivity() => UserActivityDetected?.Invoke(this, EventArgs.Empty);

    partial void OnNoteTextChanged(string value)
    {
        if (value.Length > GameNote.MaxNoteLength)
        {
            NoteText = value[..GameNote.MaxNoteLength];
            return;
        }
        OnPropertyChanged(nameof(CharCountText));
        OnPropertyChanged(nameof(CanSave));
        NotifyActivity();
    }

    partial void OnQueuedRemainingCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasMoreQueued));
        OnPropertyChanged(nameof(QueueBadgeText));
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(PromptHeadline));
        OnPropertyChanged(nameof(SessionSummaryText));
        OnPropertyChanged(nameof(CharCountText));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(HasAttachedScreenshot));
        OnPropertyChanged(nameof(HasSuggestedScreenshots));
        OnPropertyChanged(nameof(HasMoreQueued));
        OnPropertyChanged(nameof(QueueBadgeText));
    }
}
