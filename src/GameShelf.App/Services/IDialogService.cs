using GameShelf.Core.Models;

namespace GameShelf.App.Services;

public interface IDialogService
{
    Game? ShowEditGameDialog(Game game);
    IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames);
    void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath);
    bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false);
    void ShowAlertDialog(string title, string message);
    string? PickImageFile(string title = "Select Cover Image");
    string? PickExecutableFile(string? initialDirectory = null);
    string? PickGameExecutableOrShortcut(string? initialDirectory = null);
    string? PickFolder(string title = "Select Folder");
    string? PickSaveLogPath(string defaultFileName = "discovery.log");
    string? PickSaveCsvPath(string defaultFileName = "GameShelf_playtime.csv");
    string? PickSaveMarkdownPath(string defaultFileName = "GameShelf_journal.md");
    string? PickSavePngPath(string defaultFileName = "GameShelf_Wrapped.png") => null;
    string? PickModArchive() => null;
    string? PickAudioFile(string title = "Select Theme Audio") => null;
    GameCollection? ShowCollectionEditorDialog(GameCollection? existing, Func<string, bool> isDuplicateName, bool canPinToHome);
    IReadOnlyList<string>? ShowCollectionGamePickerDialog(string collectionName, IReadOnlyList<Game> allGames, IReadOnlySet<string> alreadyInCollection);
    Views.SetPlaytimeDialogResult? ShowSetPlaytimeDialog(Game game) => null;
    Views.SteamWebApiDialogResult? ShowSteamWebApiDialog(string? currentKey, string? currentSteamId) => null;
    PlaytimeImportPreview? ShowPlaytimeImportPreviewDialog(
        PlaytimeImportPreview initialPreview,
        Func<PlaytimeConflictStrategy, bool, Task<PlaytimeImportPreview>> rebuildPreviewAsync) => null;
    void OpenFolderInExplorer(string path);
    void OpenFileWithDefaultApp(string filePath);
}
