using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.App.Converters;
using GameShelf.Core.Models;

namespace GameShelf.App.ViewModels;

public sealed partial class GameCardViewModel : ObservableObject
{
    public Game Model { get; private set; }

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private GamePlatform _platform;
    [ObservableProperty] private string _platformLabel = string.Empty;
    [ObservableProperty] private string? _platformGameId;
    [ObservableProperty] private string _installDirectory = string.Empty;
    [ObservableProperty] private string _executablePath = string.Empty;
    [ObservableProperty] private LaunchMethod _launchMethod;
    [ObservableProperty] private string? _launchUri;
    [ObservableProperty] private string? _launchArguments;
    [ObservableProperty] private string? _coverImagePath;
    [ObservableProperty] private CoverKind _coverKind;
    [ObservableProperty] private int _coverRevision;
    [ObservableProperty] private bool _isCustomCover;
    [ObservableProperty] private string? _backgroundImagePath;
    [ObservableProperty] private string? _iconImagePath;
    [ObservableProperty] private int? _releaseYear;
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _needsAttention;
    [ObservableProperty] private string? _attentionReason;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private DateTime? _lastPlayedUtc;
    [ObservableProperty] private long _totalPlaytimeSeconds;
    [ObservableProperty] private long _importedPlaytimeSeconds;
    [ObservableProperty] private string? _importedSource;
    [ObservableProperty] private bool _playtimeLocked;
    [ObservableProperty] private DateTime _addedUtc;
    [ObservableProperty] private ExecutableCandidateOption? _selectedCandidateExecutable;
    [ObservableProperty] private bool _isMultiSelected;

    // v1.5.0 Ambient Mode & Resume Notes
    [ObservableProperty] private string? _ambientColorHex;
    [ObservableProperty] private bool _suppressResumeNotePrompt;
    [ObservableProperty] private string? _latestNoteText;
    [ObservableProperty] private DateTime? _latestNoteCreatedUtc;
    [ObservableProperty] private string? _latestNoteScreenshotPath;

    // v1.6.0 / v1.6.4 I have time & Crash Doctor per-game overrides
    [ObservableProperty] private int? _manualTypicalSessionMinutes;
    [ObservableProperty] private int? _manualTypicalSessionMaxMinutes;
    [ObservableProperty] private bool _runAsAdministrator;
    [ObservableProperty] private bool _suppressCrashDoctor;
    [ObservableProperty] private HideOnLaunchOverride _hideOnLaunchOverride;

    // v2.0.0 Backlog Compass, Storage Radar, Save Vault, Living Shelf & Launch Rituals
    [ObservableProperty] private CompletionStatus _completionStatus = CompletionStatus.Unset;
    [ObservableProperty] private int? _playQueueOrder;
    [ObservableProperty] private bool _isArchived;
    [ObservableProperty] private string? _saveFolderPath;
    [ObservableProperty] private long? _installedSizeBytes;
    [ObservableProperty] private string? _themeAudioPath;
    [ObservableProperty] private string? _manualMoodTagsJson;
    [ObservableProperty] private string? _launchRitualJson;
    [ObservableProperty] private string _storyProgressText = string.Empty;
    [ObservableProperty] private double _storyProgressFraction;
    [ObservableProperty] private bool _hasStoryProgress;

    // v2.1.0 Couch Mode metadata, Welcome Back summary, and Session Health RAM footprint
    [ObservableProperty] private string _topGenresText = string.Empty;
    [ObservableProperty] private WelcomeBackSummary? _welcomeBackSummary;
    [ObservableProperty] private string _ramFootprintText = string.Empty;

    public bool HasWelcomeBack => WelcomeBackSummary is not null;
    public bool HasRamFootprint => !string.IsNullOrWhiteSpace(RamFootprintText);
    public string WelcomeBackHeadline => WelcomeBackSummary?.Headline ?? string.Empty;
    public string CouchMetadataLine
    {
        get
        {
            var parts = new List<string>(4);
            if (ReleaseYear.HasValue && ReleaseYear.Value > 1970)
                parts.Add(ReleaseYear.Value.ToString());
            if (!string.IsNullOrWhiteSpace(TopGenresText))
                parts.Add(TopGenresText);
            if (!string.IsNullOrWhiteSpace(PlaytimeText))
                parts.Add(PlaytimeText);
            if (!string.IsNullOrWhiteSpace(LastPlayedText))
                parts.Add(LastPlayedText);
            return string.Join("  ·  ", parts);
        }
    }

    public string CompletionStatusLabel => GameShelf.Core.Services.BacklogCompassService.FormatStatusLabel(CompletionStatus);
    public bool HasCompletionBadge => CompletionStatus != CompletionStatus.Unset;
    public bool IsInPlayQueue => PlayQueueOrder.HasValue || CompletionStatus == CompletionStatus.UpNext;
    public string PlayQueueButtonLabel => PlayQueueOrder.HasValue ? $"In Up Next (#{PlayQueueOrder.Value})" : "Add to Up Next";
    public string ArchiveButtonLabel => IsArchived ? "Unarchive" : "Archive";
    public bool ShowHeroStoryProgress => (ManualProgress.HasValue || CompletionStatus == CompletionStatus.PlayingNow) && HasStoryProgress;
    public string InstalledSizeText => InstalledSizeBytes.HasValue && InstalledSizeBytes.Value > 0
        ? GameShelf.Core.Services.StorageRadarService.FormatGigabytes(InstalledSizeBytes.Value)
        : string.Empty;
    public bool HasInstalledSize => InstalledSizeBytes is > 0;
    public bool HasThemeAudio => !string.IsNullOrWhiteSpace(ThemeAudioPath);
    public bool HasSaveFolder => !string.IsNullOrWhiteSpace(SaveFolderPath);

    public bool HasMoodChill => HasManualMood(GameMood.Chill);
    public bool HasMoodStory => HasManualMood(GameMood.Story);
    public bool HasMoodAction => HasManualMood(GameMood.Action);
    public bool HasMoodPodcast => HasManualMood(GameMood.PodcastFriendly);
    public bool HasMoodCoop => HasManualMood(GameMood.CoopMulti);

    private bool HasManualMood(GameMood mood) =>
        GameShelf.Core.Services.FitMyTimeService.ParseManualMoodTags(ManualMoodTagsJson).Contains(mood);

    public ObservableCollection<ExecutableCandidateOption> CandidateExecutables { get; } = new();
    public ObservableCollection<GameCollectionTagViewModel> AssignedCollections { get; } = new();
    public bool HasAssignedCollections => AssignedCollections.Count > 0;

    public bool HasLatestNote => !string.IsNullOrWhiteSpace(LatestNoteText);
    public bool HasLatestNoteScreenshot => !string.IsNullOrWhiteSpace(LatestNoteScreenshotPath) && File.Exists(LatestNoteScreenshotPath);
    public string LatestNoteHeroQuote => HasLatestNote ? $"Last time: \"{LatestNoteText}\"" : string.Empty;
    public string LatestNoteRelativeAge => LatestNoteCreatedUtc.HasValue ? FormatRelativeNoteDate(LatestNoteCreatedUtc.Value) : string.Empty;
    public string LatestNoteTooltip => HasLatestNote
        ? (string.IsNullOrWhiteSpace(LatestNoteRelativeAge) ? LatestNoteText! : $"Last time ({LatestNoteRelativeAge}): {LatestNoteText}")
        : string.Empty;
    public string SuppressNoteMenuLabel => SuppressResumeNotePrompt ? "Ask where I stopped again" : "Don't ask where I stopped";

    public string Id => Model.Id;
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverImagePath) && File.Exists(CoverImagePath);
    public bool HasRealCover => HasCover && CoverKind == CoverKind.RealCover;
    public bool HasGeneratedCover => HasCover && CoverKind == CoverKind.GeneratedCover;
    public bool HasBackground => !string.IsNullOrWhiteSpace(BackgroundImagePath) && File.Exists(BackgroundImagePath);
    public string? HeroBackdropPath => HasBackground ? BackgroundImagePath : (HasCover ? CoverImagePath : null);
    public bool HasHeroBackdrop => !string.IsNullOrWhiteSpace(HeroBackdropPath);
    public string? DetailsHeroBackdropPath => HasBackground ? BackgroundImagePath : null;
    public bool HasDetailsHeroBackdrop => !string.IsNullOrWhiteSpace(DetailsHeroBackdropPath);
    // Rule 1: Never show a tiny raw EXE icon floating in an empty card once cover art or generated cover exists
    public bool HasIcon => false;
    public bool ShowMonogramFallback => !HasCover;
    public string Monogram => GameFormatting.MakeMonogram(Title);
    public string LastPlayedText => GameFormatting.FormatLastPlayed(LastPlayedUtc);
    public string PlaytimeText => GameFormatting.FormatPlaytime(TotalPlaytimeSeconds);
    public bool HasPlayHistory => LastPlayedUtc.HasValue;
    public string FavoriteMenuLabel => IsFavorite ? "Remove from favorites" : "Add to favorites";
    public string ReleaseYearText => ReleaseYear.HasValue ? ReleaseYear.Value.ToString() : string.Empty;
    public bool HasReleaseYear => ReleaseYear.HasValue;
    public bool HasPlatformUri => !string.IsNullOrWhiteSpace(LaunchUri);
    public bool HasLaunchArguments => !string.IsNullOrWhiteSpace(LaunchArguments);
    public bool IsNotInstalled => !IsInstalled;
    public bool IsExecutableMissing => !GameFormatting.CheckExecutableExists(Model);
    public bool HasCandidateExecutables => CandidateExecutables.Count > 1;
    public bool ShowExecutableSwitcher => NeedsAttention || HasCandidateExecutables;

    [ObservableProperty] private bool _showSourceLabel;

    public bool HasVisibleDetailPills => ShowSourceLabel || HasReleaseYear || IsNotInstalled || IsRunning;
    public string PlaytimeSourceCaption => !string.IsNullOrWhiteSpace(ImportedSource) ? ImportedSource! : string.Empty;
    public bool ShowPlaytimeSourceCaption => ShowSourceLabel && !string.IsNullOrWhiteSpace(ImportedSource) && TotalPlaytimeSeconds > 0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlayButtonText))] private bool _isStarting;
    [ObservableProperty,NotifyPropertyChangedFor(nameof(CanOpenStore))] private string _launchFeedback="";
    public bool CanOpenStore => LaunchFeedback.Length>0 && Platform is GamePlatform.Steam or GamePlatform.Epic;
    [ObservableProperty] private string _backupLabel="Open Save Vault";
    [ObservableProperty] private string _updateLabel="";
    public string PlayButtonText => IsStarting ? "Starting…" : IsRunning ? "Running" : "Play";

    public string LaunchMethodDisplay => LaunchMethod switch
    {
        LaunchMethod.DirectExecutable => ShowSourceLabel ? "Direct Executable" : "Direct executable",
        LaunchMethod.PlatformUri => ShowSourceLabel ? $"Via {PlatformLabel}" : "Via launcher",
        _ => HasPlatformUri && Platform is GamePlatform.Steam or GamePlatform.Epic or GamePlatform.Gog or GamePlatform.Ea or GamePlatform.Ubisoft or GamePlatform.Xbox or GamePlatform.BattleNet or GamePlatform.Rockstar
            ? (ShowSourceLabel ? $"Auto ({PlatformLabel})" : "Auto (launcher)")
            : (ShowSourceLabel ? "Auto (Direct)" : "Auto (direct)")
    };

    partial void OnShowSourceLabelChanged(bool value)
    {
        OnPropertyChanged(nameof(LaunchMethodDisplay));
        OnPropertyChanged(nameof(HasVisibleDetailPills));
        OnPropertyChanged(nameof(ShowPlaytimeSourceCaption));
    }

    public GameCardViewModel(Game model, bool isRunning = false)
    {
        Model = model;
        _isRunning = isRunning;
        UpdateFrom(model);
    }

    public void UpdateFrom(Game model)
    {
        Model = model;
        Title = model.Title;
        Platform = model.Platform;
        PlatformLabel = model.EffectiveSource;
        PlatformGameId = model.PlatformGameId;
        InstallDirectory = model.InstallDirectory;
        ExecutablePath = model.ExecutablePath;
        LaunchMethod = model.LaunchMethod;
        LaunchUri = model.LaunchUri;
        LaunchArguments = model.LaunchArguments;
        CoverImagePath = model.CoverImagePath;
        CoverKind = model.CoverKind;
        IsCustomCover = model.UserCustomizedCover || model.CoverKind == CoverKind.CustomCover;
        BackgroundImagePath = model.BackgroundImagePath;
        IconImagePath = model.IconImagePath;
        ReleaseYear = model.ReleaseYear;
        IsFavorite = model.IsFavorite;
        IsInstalled = model.IsInstalled;
        NeedsAttention = model.NeedsAttention;
        AttentionReason = model.AttentionReason;
        LastPlayedUtc = model.LastPlayedUtc;
        TotalPlaytimeSeconds = model.TotalPlaytimeSeconds;
        ImportedPlaytimeSeconds = model.ImportedPlaytimeSeconds;
        ImportedSource = model.ImportedSource;
        PlaytimeLocked = model.PlaytimeLocked;
        AmbientColorHex = model.AmbientColorHex;
        SuppressResumeNotePrompt = model.SuppressResumeNotePrompt;
        ManualTypicalSessionMinutes = model.ManualTypicalSessionMinutes;
        ManualTypicalSessionMaxMinutes = model.ManualTypicalSessionMaxMinutes;
        RunAsAdministrator = model.RunAsAdministrator;
        SuppressCrashDoctor = model.SuppressCrashDoctor;
        HideOnLaunchOverride = model.HideOnLaunchOverride;
        CompletionStatus = model.CompletionStatus;
        PlayQueueOrder = model.PlayQueueOrder;
        IsArchived = model.IsArchived;
        SaveFolderPath = model.SaveFolderPath;
        InstalledSizeBytes = model.InstalledSizeBytes;
        ThemeAudioPath = model.ThemeAudioPath;
        ManualMoodTagsJson = model.ManualMoodTagsJson;
        LaunchRitualJson = model.LaunchRitualJson;
        AddedUtc = model.AddedUtc;

        ReloadCandidateExecutables(model.CandidateExecutablesJson);
        NotifyComputedProperties();
    }

    private void ReloadCandidateExecutables(string? json)
    {
        CandidateExecutables.Clear();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<ExecutableCandidate>>(json);
                if (list is not null)
                {
                    foreach (var c in list)
                    {
                        var label = $"{c.RelativePath} ({GameFormatting.FormatBytes(c.FileSizeBytes)})";
                        CandidateExecutables.Add(new ExecutableCandidateOption
                        {
                            FullPath = c.FullPath,
                            DisplayLabel = label
                        });
                    }
                }
            }
            catch { }
        }

        SelectedCandidateExecutable = CandidateExecutables.FirstOrDefault(c =>
            string.Equals(c.FullPath, ExecutablePath, StringComparison.OrdinalIgnoreCase))
            ?? CandidateExecutables.FirstOrDefault();
    }

    public void UpdateArtwork(
        string? coverPath,
        string? bgPath,
        string? iconPath,
        int? releaseYear,
        CoverKind? coverKind = null,
        int? iconW = null,
        int? iconH = null,
        string? generatedSig = null,
        DateTime? lastFailedUtc = null,
        bool forceReloadCover = false,
        string? ambientColorHex = null)
    {
        if (!string.IsNullOrWhiteSpace(coverPath))
        {
            bool samePath = string.Equals(CoverImagePath, coverPath, StringComparison.OrdinalIgnoreCase);
            Model.CoverImagePath = coverPath;
            CoverImagePath = coverPath;
            if (samePath || forceReloadCover)
            {
                CoverRevision++;
            }
        }

        if (coverKind.HasValue)
        {
            Model.CoverKind = coverKind.Value;
            CoverKind = coverKind.Value;
            IsCustomCover = Model.UserCustomizedCover || coverKind.Value == CoverKind.CustomCover;
        }

        if (!string.IsNullOrWhiteSpace(bgPath))
        {
            Model.BackgroundImagePath = bgPath;
            BackgroundImagePath = bgPath;
        }

        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            Model.IconImagePath = iconPath;
            IconImagePath = iconPath;
        }

        if (iconW.HasValue) Model.IconPixelWidth = iconW.Value;
        if (iconH.HasValue) Model.IconPixelHeight = iconH.Value;
        if (generatedSig is not null) Model.GeneratedCoverSignature = generatedSig;
        if (lastFailedUtc.HasValue || forceReloadCover) Model.ArtworkLastFailedUtc = lastFailedUtc;

        if (releaseYear.HasValue)
        {
            Model.ReleaseYear = releaseYear;
            ReleaseYear = releaseYear;
        }

        if (ambientColorHex is not null || forceReloadCover)
        {
            Model.AmbientColorHex = ambientColorHex;
            AmbientColorHex = ambientColorHex;
        }

        NotifyComputedProperties();
    }

    public int? ManualProgress {get;set;}
    public void UpdateStoryProgress(GameMeta? meta)
    {
        TopGenresText = meta is not null && meta.Genres.Count > 0
            ? string.Join(", ", meta.Genres.Where(static g => !string.IsNullOrWhiteSpace(g)).Take(2))
            : string.Empty;
        OnPropertyChanged(nameof(CouchMetadataLine));

        var progress = GameShelf.Core.Services.BacklogCompassService.ComputeStoryProgress(Model, meta);
        if(ManualProgress is int pct)
        {
            HasStoryProgress=true;
            StoryProgressFraction=pct/100d;
            StoryProgressText=$"{pct}% complete · Your progress";
        }
        else if (progress is null)
        {
            HasStoryProgress = false;
            StoryProgressFraction = 0;
            StoryProgressText = string.Empty;
        }
        else
        {
            HasStoryProgress = true;
            StoryProgressFraction = progress.Fraction;
            StoryProgressText = progress.SummaryText;
        }
        OnPropertyChanged(nameof(ShowHeroStoryProgress));
    }

    public void UpdateWelcomeBack(WelcomeBackSummary? summary)
    {
        WelcomeBackSummary = summary;
        OnPropertyChanged(nameof(HasWelcomeBack));
        OnPropertyChanged(nameof(WelcomeBackHeadline));
    }

    public void UpdateRamFootprint(GameRamFootprintStats? stats)
    {
        RamFootprintText = stats is { HasData: true } ? stats.SummaryText : string.Empty;
        OnPropertyChanged(nameof(HasRamFootprint));
    }

    partial void OnCompletionStatusChanged(CompletionStatus value)
    {
        OnPropertyChanged(nameof(CompletionStatusLabel));
        OnPropertyChanged(nameof(HasCompletionBadge));
        OnPropertyChanged(nameof(IsInPlayQueue));
        OnPropertyChanged(nameof(PlayQueueButtonLabel));
        OnPropertyChanged(nameof(ShowHeroStoryProgress));
    }

    partial void OnPlayQueueOrderChanged(int? value)
    {
        OnPropertyChanged(nameof(IsInPlayQueue));
        OnPropertyChanged(nameof(PlayQueueButtonLabel));
    }

    partial void OnIsArchivedChanged(bool value) => OnPropertyChanged(nameof(ArchiveButtonLabel));
    partial void OnInstalledSizeBytesChanged(long? value)
    {
        OnPropertyChanged(nameof(InstalledSizeText));
        OnPropertyChanged(nameof(HasInstalledSize));
    }
    partial void OnThemeAudioPathChanged(string? value) => OnPropertyChanged(nameof(HasThemeAudio));
    partial void OnSaveFolderPathChanged(string? value) => OnPropertyChanged(nameof(HasSaveFolder));
    partial void OnManualMoodTagsJsonChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMoodChill));
        OnPropertyChanged(nameof(HasMoodStory));
        OnPropertyChanged(nameof(HasMoodAction));
        OnPropertyChanged(nameof(HasMoodPodcast));
        OnPropertyChanged(nameof(HasMoodCoop));
    }

    public void UpdateLatestNote(GameNote? note)
    {
        LatestNoteText = note?.NoteText;
        LatestNoteCreatedUtc = note?.CreatedAtUtc;
        LatestNoteScreenshotPath = note?.ScreenshotPath;
        OnPropertyChanged(nameof(HasLatestNote));
        OnPropertyChanged(nameof(HasLatestNoteScreenshot));
        OnPropertyChanged(nameof(LatestNoteHeroQuote));
        OnPropertyChanged(nameof(LatestNoteRelativeAge));
        OnPropertyChanged(nameof(LatestNoteTooltip));
    }

    public static string FormatRelativeNoteDate(DateTime utc)
    {
        var localDate = utc.ToLocalTime().Date;
        var today = DateTime.Now.Date;
        int days = (today - localDate).Days;
        if (days <= 0) return "today";
        if (days == 1) return "yesterday";
        if (days < 7) return $"{days} days ago";
        if (days < 30)
        {
            int weeks = Math.Max(1, days / 7);
            return weeks == 1 ? "1 week ago" : $"{weeks} weeks ago";
        }
        return localDate.ToString("MMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture);
    }

    partial void OnSuppressResumeNotePromptChanged(bool value) => OnPropertyChanged(nameof(SuppressNoteMenuLabel));

    public void UpdateAssignedCollections(IEnumerable<GameCollectionTagViewModel> tags)
    {
        AssignedCollections.Clear();
        foreach (var tag in tags) AssignedCollections.Add(tag);
        OnPropertyChanged(nameof(HasAssignedCollections));
    }

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(PlayButtonText));
    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteMenuLabel));
    partial void OnLaunchMethodChanged(LaunchMethod value) => OnPropertyChanged(nameof(LaunchMethodDisplay));

    public void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(HasCover));
        OnPropertyChanged(nameof(HasRealCover));
        OnPropertyChanged(nameof(HasGeneratedCover));
        OnPropertyChanged(nameof(HasBackground));
        OnPropertyChanged(nameof(HeroBackdropPath));
        OnPropertyChanged(nameof(HasHeroBackdrop));
        OnPropertyChanged(nameof(DetailsHeroBackdropPath));
        OnPropertyChanged(nameof(HasDetailsHeroBackdrop));
        OnPropertyChanged(nameof(HasIcon));
        OnPropertyChanged(nameof(ShowMonogramFallback));
        OnPropertyChanged(nameof(Monogram));
        OnPropertyChanged(nameof(LastPlayedText));
        OnPropertyChanged(nameof(PlaytimeText));
        OnPropertyChanged(nameof(PlaytimeSourceCaption));
        OnPropertyChanged(nameof(ShowPlaytimeSourceCaption));
        OnPropertyChanged(nameof(HasPlayHistory));
        OnPropertyChanged(nameof(FavoriteMenuLabel));
        OnPropertyChanged(nameof(ReleaseYearText));
        OnPropertyChanged(nameof(HasReleaseYear));
        OnPropertyChanged(nameof(HasPlatformUri));
        OnPropertyChanged(nameof(HasLaunchArguments));
        OnPropertyChanged(nameof(IsNotInstalled));
        OnPropertyChanged(nameof(IsExecutableMissing));
        OnPropertyChanged(nameof(HasCandidateExecutables));
        OnPropertyChanged(nameof(ShowExecutableSwitcher));
        OnPropertyChanged(nameof(LaunchMethodDisplay));
        OnPropertyChanged(nameof(PlayButtonText));
        OnPropertyChanged(nameof(CouchMetadataLine));
    }
}
