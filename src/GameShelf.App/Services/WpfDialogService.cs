using System.Diagnostics;
using System.IO;
using System.Windows;
using GameShelf.App.ViewModels;
using GameShelf.App.Views;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using Microsoft.Win32;

namespace GameShelf.App.Services;

public sealed class WpfDialogService : IDialogService
{
    private readonly ISettingsService _settingsService;

    public WpfDialogService(ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    private bool IsDark => true;
    private static Window? OwnerWindow => Application.Current?.MainWindow;

    public Game? ShowEditGameDialog(Game game)
    {
        var vm = new GameEditorViewModel(this, game);
        var dialog = new AddEditGameDialog(vm, IsDark) { Owner = OwnerWindow };
        return dialog.ShowDialog() == true ? vm.ResultGame : null;
    }

    public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames)
    {
        var vm = new ScanReviewViewModel(pendingGames, this, _settingsService.Current.ShowGameSourceLabels);
        var dialog = new ScanReviewDialog(vm, IsDark) { Owner = OwnerWindow };
        return dialog.ShowDialog() == true ? vm.ApprovedGames : null;
    }

    public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath)
    {
        var dialog = new DiscoveryReportDialog(report, logFilePath, this, IsDark)
        {
            Owner = OwnerWindow
        };
        dialog.ShowDialog();
    }

    public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmButtonText, isDanger, alertOnly: false, isDarkTheme: IsDark)
        {
            Owner = OwnerWindow
        };
        return dialog.ShowDialog() == true;
    }

    public void ShowAlertDialog(string title, string message)
    {
        var dialog = new ConfirmDialog(title, message, "OK", isDanger: false, alertOnly: true, isDarkTheme: IsDark)
        {
            Owner = OwnerWindow
        };
        dialog.ShowDialog();
    }

    public string? PickImageFile(string title = "Select Cover Image")
    {
        var ofd = new OpenFileDialog
        {
            Title = title,
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        return ofd.ShowDialog(OwnerWindow) == true ? ofd.FileName : null;
    }

    public string? PickExecutableFile(string? initialDirectory = null)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Select Game Executable",
            Filter = "Executables (*.exe;*.bat;*.cmd;*.lnk)|*.exe;*.bat;*.cmd;*.lnk|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            ofd.InitialDirectory = initialDirectory;
        }

        return ofd.ShowDialog(OwnerWindow) == true ? ofd.FileName : null;
    }

    public string? PickGameExecutableOrShortcut(string? initialDirectory = null)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Add Game — Select Executable or Shortcut",
            Filter = "Game Executables & Shortcuts (*.exe;*.lnk)|*.exe;*.lnk",
            CheckFileExists = true,
            DereferenceLinks = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            ofd.InitialDirectory = initialDirectory;
        }

        return ofd.ShowDialog(OwnerWindow) == true ? ofd.FileName : null;
    }

    public string? PickFolder(string title = "Select Folder")
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };

        return dialog.ShowDialog(OwnerWindow) == true ? dialog.FolderName : null;
    }

    public string? PickSaveLogPath(string defaultFileName = "discovery.log")
    {
        var sfd = new SaveFileDialog
        {
            Title = "Export Discovery Log",
            FileName = defaultFileName,
            Filter = "Log Files (*.log;*.txt)|*.log;*.txt|All Files (*.*)|*.*"
        };

        return sfd.ShowDialog(OwnerWindow) == true ? sfd.FileName : null;
    }

    public string? PickSaveCsvPath(string defaultFileName = "GameShelf_playtime.csv")
    {
        var sfd = new SaveFileDialog
        {
            Title = "Export Playtime Stats to CSV",
            FileName = defaultFileName,
            Filter = "CSV Files (*.csv)|*.csv|All Files (*.*)|*.*"
        };

        return sfd.ShowDialog(OwnerWindow) == true ? sfd.FileName : null;
    }

    public string? PickSaveMarkdownPath(string defaultFileName = "GameShelf_journal.md")
    {
        var sfd = new SaveFileDialog
        {
            Title = "Export Journal to Markdown",
            FileName = defaultFileName,
            Filter = "Markdown Files (*.md)|*.md|All Files (*.*)|*.*"
        };

        return sfd.ShowDialog(OwnerWindow) == true ? sfd.FileName : null;
    }

    public string? PickSavePngPath(string defaultFileName = "GameShelf_Wrapped.png")
    {
        var sfd = new SaveFileDialog
        {
            Title = "Save GameShelf Wrapped Image",
            FileName = defaultFileName,
            Filter = "PNG Image (*.png)|*.png|All Files (*.*)|*.*"
        };

        return sfd.ShowDialog(OwnerWindow) == true ? sfd.FileName : null;
    }

    public string? PickModArchive()
    {
        var ofd = new OpenFileDialog
        {
            Title = "Add a mod",
            Filter = "Mod archives (*.zip)|*.zip",
            CheckFileExists = true
        };

        return ofd.ShowDialog(OwnerWindow) == true ? ofd.FileName : null;
    }

    public string? PickAudioFile(string title = "Select Theme Audio")
    {
        var ofd = new OpenFileDialog
        {
            Title = title,
            Filter = "Audio Files (*.mp3;*.wav;*.m4a;*.wma;*.ogg)|*.mp3;*.wav;*.m4a;*.wma;*.ogg|All Files (*.*)|*.*",
            CheckFileExists = true
        };

        return ofd.ShowDialog(OwnerWindow) == true ? ofd.FileName : null;
    }

    public GameCollection? ShowCollectionEditorDialog(
        GameCollection? existing,
        Func<string, bool> isDuplicateName,
        bool canPinToHome)
    {
        var dialog = new CollectionEditorDialog(existing, isDuplicateName, canPinToHome)
        {
            Owner = OwnerWindow
        };
        return dialog.ShowDialog() == true ? dialog.ResultCollection : null;
    }

    public IReadOnlyList<string>? ShowCollectionGamePickerDialog(
        string collectionName,
        IReadOnlyList<Game> allGames,
        IReadOnlySet<string> alreadyInCollection)
    {
        var dialog = new CollectionGamePickerDialog(collectionName, allGames, alreadyInCollection, _settingsService.Current.ShowGameSourceLabels)
        {
            Owner = OwnerWindow
        };
        return dialog.ShowDialog() == true ? dialog.SelectedGameIds : null;
    }

    public SetPlaytimeDialogResult? ShowSetPlaytimeDialog(Game game)
    {
        var dialog = new SetPlaytimeDialog(game, IsDark)
        {
            Owner = OwnerWindow
        };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public SteamWebApiDialogResult? ShowSteamWebApiDialog(string? currentKey, string? currentSteamId)
    {
        var dialog = new SteamWebApiDialog(currentKey, currentSteamId, IsDark)
        {
            Owner = OwnerWindow
        };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    public PlaytimeImportPreview? ShowPlaytimeImportPreviewDialog(
        PlaytimeImportPreview initialPreview,
        Func<PlaytimeConflictStrategy, bool, Task<PlaytimeImportPreview>> rebuildPreviewAsync)
    {
        var dialog = new PlaytimeImportPreviewDialog(initialPreview, rebuildPreviewAsync, IsDark)
        {
            Owner = OwnerWindow
        };
        return dialog.ShowDialog() == true ? dialog.ConfirmedPreview : null;
    }

    public void OpenFolderInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public void OpenFileWithDefaultApp(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
