namespace GameShelf.Core.Models;

public sealed class GameNote
{
    public const int MaxNoteLength = 140;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public string? SessionId { get; set; }
    public string NoteText { get; set; } = string.Empty;
    public string? ScreenshotPath { get; set; }
    public string? SaveSnapshotId { get; set; }
    public long? SessionDurationSeconds { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public GameNote Clone() => new()
    {
        Id = Id,
        GameId = GameId,
        SessionId = SessionId,
        NoteText = NoteText,
        ScreenshotPath = ScreenshotPath,
        SaveSnapshotId = SaveSnapshotId,
        SessionDurationSeconds = SessionDurationSeconds,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc
    };
}

public sealed record SuggestedScreenshot(
    string SourceFilePath,
    string FileName,
    DateTime CreatedAtUtc,
    string SourceFolderLabel);

public sealed record PendingResumeNotePrompt(
    string GameId,
    string GameTitle,
    string? CoverImagePath,
    GamePlatform Platform,
    string? PlatformGameId,
    string? SessionId,
    DateTime SessionStartedUtc,
    DateTime SessionEndedUtc,
    long SessionDurationSeconds);
