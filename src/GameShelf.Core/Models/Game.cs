namespace GameShelf.Core.Models;

public sealed class Game
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public GamePlatform Platform { get; set; } = GamePlatform.Custom;
    public string? PlatformGameId { get; set; }
    public string DiscoverySource { get; set; } = string.Empty;
    public string InstallDirectory { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public LaunchMethod LaunchMethod { get; set; } = LaunchMethod.Auto;
    public string? LaunchUri { get; set; }
    public string? LaunchArguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? CoverImagePath { get; set; }
    public CoverKind CoverKind { get; set; } = CoverKind.None;
    public string? BackgroundImagePath { get; set; }
    public string? IconImagePath { get; set; }
    public int IconPixelWidth { get; set; }
    public int IconPixelHeight { get; set; }
    public string? GeneratedCoverSignature { get; set; }
    public DateTime? ArtworkLastFailedUtc { get; set; }
    public int? ReleaseYear { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsInstalled { get; set; } = true;
    public bool NeedsAttention { get; set; }
    public string? AttentionReason { get; set; }
    public string? CandidateExecutablesJson { get; set; }
    public bool UserCustomizedTitle { get; set; }
    public bool UserCustomizedExecutable { get; set; }
    public bool UserCustomizedCover { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
    public long TotalPlaytimeSeconds { get; set; }
    public long ImportedPlaytimeSeconds { get; set; }
    public string? ImportedSource { get; set; }
    public DateTime? ImportedAtUtc { get; set; }
    public DateTime? ImportedLastPlayedUtc { get; set; }
    public DateTime? ImportedSyncAnchorUtc { get; set; }
    public bool PlaytimeLocked { get; set; }
    public string? AmbientColorHex { get; set; }
    public bool SuppressResumeNotePrompt { get; set; }
    public int? ManualTypicalSessionMinutes { get; set; }
    public int? ManualTypicalSessionMaxMinutes { get; set; }
    public bool RunAsAdministrator { get; set; }
    public bool SuppressCrashDoctor { get; set; }
    public HideOnLaunchOverride HideOnLaunchOverride { get; set; } = HideOnLaunchOverride.Default;

    // v2.0.0 Backlog Compass, Save Vault, Storage Radar, Theme Audio, Moods & Launch Rituals
    public CompletionStatus CompletionStatus { get; set; } = CompletionStatus.Unset;
    public int? PlayQueueOrder { get; set; }
    public bool IsArchived { get; set; }
    public string? SaveFolderPath { get; set; }
    public long? InstalledSizeBytes { get; set; }
    public DateTime? SizeScannedUtc { get; set; }
    public string? ThemeAudioPath { get; set; }
    public string? ManualMoodTagsJson { get; set; }
    public string? LaunchRitualJson { get; set; }

    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public string EffectiveSource => !string.IsNullOrWhiteSpace(DiscoverySource)
        ? DiscoverySource
        : Platform switch
        {
            GamePlatform.Steam => "Steam",
            GamePlatform.Epic => "Epic",
            GamePlatform.Gog => "GOG",
            GamePlatform.Ea => "EA",
            GamePlatform.Ubisoft => "Ubisoft",
            GamePlatform.Xbox => "Xbox",
            GamePlatform.BattleNet => "Battle.net",
            GamePlatform.Rockstar => "Rockstar",
            GamePlatform.Manual => "Manual",
            _ => "Folder scan"
        };

    public string EffectiveWorkingDirectory
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(WorkingDirectory))
            {
                return WorkingDirectory;
            }

            if (!string.IsNullOrWhiteSpace(InstallDirectory))
            {
                return InstallDirectory;
            }

            if (!string.IsNullOrWhiteSpace(ExecutablePath))
            {
                return Path.GetDirectoryName(ExecutablePath) ?? string.Empty;
            }

            return string.Empty;
        }
    }

    public Game Clone() => new()
    {
        Id = Id,
        Title = Title,
        Platform = Platform,
        PlatformGameId = PlatformGameId,
        DiscoverySource = DiscoverySource,
        InstallDirectory = InstallDirectory,
        ExecutablePath = ExecutablePath,
        LaunchMethod = LaunchMethod,
        LaunchUri = LaunchUri,
        LaunchArguments = LaunchArguments,
        WorkingDirectory = WorkingDirectory,
        CoverImagePath = CoverImagePath,
        CoverKind = CoverKind,
        BackgroundImagePath = BackgroundImagePath,
        IconImagePath = IconImagePath,
        IconPixelWidth = IconPixelWidth,
        IconPixelHeight = IconPixelHeight,
        GeneratedCoverSignature = GeneratedCoverSignature,
        ArtworkLastFailedUtc = ArtworkLastFailedUtc,
        ReleaseYear = ReleaseYear,
        IsFavorite = IsFavorite,
        IsInstalled = IsInstalled,
        NeedsAttention = NeedsAttention,
        AttentionReason = AttentionReason,
        CandidateExecutablesJson = CandidateExecutablesJson,
        UserCustomizedTitle = UserCustomizedTitle,
        UserCustomizedExecutable = UserCustomizedExecutable,
        UserCustomizedCover = UserCustomizedCover,
        LastPlayedUtc = LastPlayedUtc,
        TotalPlaytimeSeconds = TotalPlaytimeSeconds,
        ImportedPlaytimeSeconds = ImportedPlaytimeSeconds,
        ImportedSource = ImportedSource,
        ImportedAtUtc = ImportedAtUtc,
        ImportedLastPlayedUtc = ImportedLastPlayedUtc,
        ImportedSyncAnchorUtc = ImportedSyncAnchorUtc,
        PlaytimeLocked = PlaytimeLocked,
        AmbientColorHex = AmbientColorHex,
        SuppressResumeNotePrompt = SuppressResumeNotePrompt,
        ManualTypicalSessionMinutes = ManualTypicalSessionMinutes,
        ManualTypicalSessionMaxMinutes = ManualTypicalSessionMaxMinutes,
        RunAsAdministrator = RunAsAdministrator,
        SuppressCrashDoctor = SuppressCrashDoctor,
        HideOnLaunchOverride = HideOnLaunchOverride,
        CompletionStatus = CompletionStatus,
        PlayQueueOrder = PlayQueueOrder,
        IsArchived = IsArchived,
        SaveFolderPath = SaveFolderPath,
        InstalledSizeBytes = InstalledSizeBytes,
        SizeScannedUtc = SizeScannedUtc,
        ThemeAudioPath = ThemeAudioPath,
        ManualMoodTagsJson = ManualMoodTagsJson,
        LaunchRitualJson = LaunchRitualJson,
        AddedUtc = AddedUtc,
        UpdatedUtc = UpdatedUtc
    };
}
