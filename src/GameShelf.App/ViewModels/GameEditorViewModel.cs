using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Services;
using GameShelf.Core.Discovery;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.App.ViewModels;

public sealed partial class GameEditorViewModel : ObservableObject
{
    private readonly IDialogService _dialogService;
    private readonly Game? _original;

    public bool IsEditMode => _original is not null;
    public string DialogTitle => IsEditMode ? "Edit Game Details" : "Add Game to Library";
    public string SaveButtonText => IsEditMode ? "Save Changes" : "Add Game";

    public IReadOnlyList<GamePlatform> AvailablePlatforms { get; } = Enum.GetValues<GamePlatform>();
    public IReadOnlyList<LaunchMethod> AvailableLaunchMethods { get; } = Enum.GetValues<LaunchMethod>();

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private GamePlatform _platform = GamePlatform.Manual;
    [ObservableProperty] private string _executablePath = string.Empty;
    [ObservableProperty] private string _installDirectory = string.Empty;
    [ObservableProperty] private string _workingDirectory = string.Empty;
    [ObservableProperty] private LaunchMethod _launchMethod = LaunchMethod.Auto;
    [ObservableProperty] private string _launchUri = string.Empty;
    [ObservableProperty] private string _launchArguments = string.Empty;
    [ObservableProperty] private string _coverImagePath = string.Empty;
    [ObservableProperty] private string _releaseYearText = string.Empty;
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isInstalled = true;
    [ObservableProperty] private string? _validationError;

    public Game? ResultGame { get; private set; }
    public event EventHandler<bool>? RequestClose;

    public GameEditorViewModel(IDialogService dialogService, Game? existingGame = null)
    {
        _dialogService = dialogService;
        _original = existingGame?.Clone();

        if (_original is not null)
        {
            _title = _original.Title;
            _platform = _original.Platform;
            _executablePath = _original.ExecutablePath;
            _installDirectory = _original.InstallDirectory;
            _workingDirectory = _original.WorkingDirectory ?? string.Empty;
            _launchMethod = _original.LaunchMethod;
            _launchUri = _original.LaunchUri ?? string.Empty;
            _launchArguments = _original.LaunchArguments ?? string.Empty;
            _coverImagePath = _original.CoverImagePath ?? string.Empty;
            _releaseYearText = _original.ReleaseYear?.ToString() ?? string.Empty;
            _isFavorite = _original.IsFavorite;
            _isInstalled = _original.IsInstalled;
        }
    }

    [RelayCommand]
    private void BrowseExecutable()
    {
        var initialDir = !string.IsNullOrWhiteSpace(InstallDirectory) && Directory.Exists(InstallDirectory)
            ? InstallDirectory
            : Path.GetDirectoryName(ExecutablePath);

        var file = _dialogService.PickExecutableFile(initialDir);
        if (string.IsNullOrWhiteSpace(file)) return;

        ExecutablePath = file;

        if (string.IsNullOrWhiteSpace(InstallDirectory))
        {
            InstallDirectory = Path.GetDirectoryName(file) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(Title))
        {
            var folderName = Path.GetFileName(Path.GetDirectoryName(file) ?? string.Empty);
            var exeName = Path.GetFileNameWithoutExtension(file);
            var suggested = !string.IsNullOrWhiteSpace(folderName) &&
                            !folderName.Equals("Win64", StringComparison.OrdinalIgnoreCase) &&
                            !folderName.Equals("bin", StringComparison.OrdinalIgnoreCase)
                ? folderName
                : exeName;
            Title = GenericFolderDiscoveryProvider.CleanGameTitle(suggested);
        }

        ValidationError = null;
    }

    [RelayCommand]
    private void BrowseInstallDirectory()
    {
        var folder = _dialogService.PickFolder("Select Game Installation Directory");
        if (!string.IsNullOrWhiteSpace(folder)) InstallDirectory = folder;
    }

    [RelayCommand]
    private void BrowseCoverImage()
    {
        var file = _dialogService.PickImageFile("Select Game Cover Image");
        if (!string.IsNullOrWhiteSpace(file)) CoverImagePath = file;
    }

    [RelayCommand]
    private void Save()
    {
        ValidationError = null;

        if (string.IsNullOrWhiteSpace(Title))
        {
            ValidationError = "Please enter a game title.";
            return;
        }

        if (string.IsNullOrWhiteSpace(ExecutablePath) && string.IsNullOrWhiteSpace(LaunchUri))
        {
            ValidationError = "Please specify an executable file or a platform launch URI.";
            return;
        }

        int? releaseYear = null;
        if (!string.IsNullOrWhiteSpace(ReleaseYearText))
        {
            if (int.TryParse(ReleaseYearText.Trim(), out int yr) && yr >= 1970 && yr <= 2100)
            {
                releaseYear = yr;
            }
            else
            {
                ValidationError = "Release year must be a valid 4-digit year (e.g. 2024).";
                return;
            }
        }

        var normalizedExe = PathNormalizer.NormalizePath(ExecutablePath);
        var normalizedDir = !string.IsNullOrWhiteSpace(InstallDirectory)
            ? PathNormalizer.NormalizePath(InstallDirectory)
            : (!string.IsNullOrWhiteSpace(normalizedExe) ? Path.GetDirectoryName(normalizedExe) ?? string.Empty : string.Empty);

        var game = _original ?? new Game { DiscoverySource = "Manual", Platform = GamePlatform.Manual };
        if (_original is not null)
        {
            if (!string.Equals(_original.Title, Title.Trim(), StringComparison.Ordinal))
            {
                game.UserCustomizedTitle = true;
            }

            if (!PathNormalizer.PathsEqual(_original.ExecutablePath, normalizedExe))
            {
                game.UserCustomizedExecutable = true;
                game.NeedsAttention = false;
                game.AttentionReason = null;
            }

            if (!string.Equals(_original.CoverImagePath, CoverImagePath?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                game.UserCustomizedCover = true;
            }
        }

        game.Title = Title.Trim();
        game.Platform = Platform;
        game.ExecutablePath = normalizedExe;
        game.InstallDirectory = normalizedDir;
        game.WorkingDirectory = string.IsNullOrWhiteSpace(WorkingDirectory) ? null : PathNormalizer.NormalizePath(WorkingDirectory);
        game.LaunchMethod = LaunchMethod;
        game.LaunchUri = string.IsNullOrWhiteSpace(LaunchUri) ? null : LaunchUri.Trim();
        game.LaunchArguments = string.IsNullOrWhiteSpace(LaunchArguments) ? null : LaunchArguments.Trim();
        game.CoverImagePath = string.IsNullOrWhiteSpace(CoverImagePath) ? null : CoverImagePath.Trim();
        game.ReleaseYear = releaseYear;
        game.IsFavorite = IsFavorite;
        game.IsInstalled = IsInstalled;

        ResultGame = game;
        RequestClose?.Invoke(this, true);
    }

    [RelayCommand]
    private void Cancel()
    {
        RequestClose?.Invoke(this, false);
    }
}
