namespace GameShelf.Core.Models;

public sealed class ScanProgress
{
    public string Stage { get; init; } = string.Empty;
    public string CurrentItem { get; init; } = string.Empty;
    public int ProcessedCount { get; init; }
    public int TotalCount { get; init; }
    public int FoundCount { get; init; }
    public bool IsIndeterminate => TotalCount <= 0;
    public double PercentComplete => TotalCount <= 0 ? 0 : Math.Clamp((double)ProcessedCount / TotalCount * 100.0, 0, 100);
}

public sealed class ScanResult
{
    public List<Game> AddedGames { get; } = new();
    public List<Game> UpdatedGames { get; } = new();
    public List<Game> MarkedNotInstalledGames { get; } = new();
    public List<Game> NeedsAttentionGames { get; } = new();
    public List<DiscoveredGame> PendingReviewGames { get; } = new();
    public List<string> Warnings { get; } = new();
    public int SkippedExistingCount { get; set; }
    public int TotalDiscoveredCount { get; set; }
    public bool WasCancelled { get; set; }
    public bool IsIncremental { get; set; }
    public TimeSpan Elapsed { get; set; }
    public DiscoveryReport? Report { get; set; }
}

public sealed class LaunchResult
{
    public bool Success { get; init; }
    public bool AlreadyRunning { get; init; }
    public bool MissingExecutable { get; init; }
    public bool LaunchedViaUri { get; init; }
    public bool WasUserCancelled { get; init; }
    public bool ElevationRequired { get; init; }
    public int? Win32ErrorCode { get; init; }
    public int? ProcessId { get; init; }
    public string? ErrorMessage { get; init; }

    public static LaunchResult Ok(int? pid, bool viaUri) => new()
    {
        Success = true,
        ProcessId = pid,
        LaunchedViaUri = viaUri
    };

    public static LaunchResult Fail(
        string message,
        bool missingExecutable = false,
        bool alreadyRunning = false,
        int? win32ErrorCode = null,
        bool wasUserCancelled = false,
        bool elevationRequired = false) => new()
    {
        Success = false,
        ErrorMessage = message,
        MissingExecutable = missingExecutable,
        AlreadyRunning = alreadyRunning,
        Win32ErrorCode = win32ErrorCode,
        WasUserCancelled = wasUserCancelled,
        ElevationRequired = elevationRequired
    };
}

public sealed class ArtworkResult
{
    public string? CoverImagePath { get; set; }
    public CoverKind CoverKind { get; set; } = CoverKind.None;
    public string? BackgroundImagePath { get; set; }
    public string? IconImagePath { get; set; }
    public int IconPixelWidth { get; set; }
    public int IconPixelHeight { get; set; }
    public string? GeneratedCoverSignature { get; set; }
    public DateTime? ArtworkLastFailedUtc { get; set; }
    public int? ReleaseYear { get; set; }
    public string? AmbientColorHex { get; set; }
    public string? Source { get; set; }
    public bool CoverChanged { get; set; }
    public bool AnyUpdated =>
        CoverChanged ||
        !string.IsNullOrWhiteSpace(CoverImagePath) ||
        !string.IsNullOrWhiteSpace(BackgroundImagePath) ||
        !string.IsNullOrWhiteSpace(IconImagePath) ||
        ReleaseYear.HasValue;
}

public sealed record ExtractedIconInfo(
    string FilePath,
    int PixelWidth,
    int PixelHeight,
    bool HasTransparency,
    string Source);

public sealed record IconExtractionRequest(
    string GameId,
    string Title,
    string? ExecutablePath,
    string? InstallDirectory,
    GamePlatform Platform = GamePlatform.Custom);

public sealed record GeneratedCoverRequest(
    string GameId,
    string Title,
    string SourceLabel,
    string? IconImagePath,
    int IconPixelWidth,
    int IconPixelHeight,
    bool IconHasTransparency,
    AccentColorPreset AccentPreset,
    string OutputPngPath);

public sealed record ImageDimensionInfo(int Width, int Height, bool HasTransparency = false)
{
    public double AspectRatio => Height > 0 ? (double)Width / Height : 0.0;

    /// <summary>
    /// Rule 1: Only real posters/covers (roughly 2:3 vertical, at least 300 px wide)
    /// may fill the full card. Square or small (&lt;300 px / &lt;=256 px) images are icons.
    /// </summary>
    public bool IsRealCover =>
        Width >= 300 &&
        Height >= 300 &&
        AspectRatio >= 0.45 &&
        AspectRatio <= 0.88;

    public bool IsIconClass =>
        Width > 0 &&
        Height > 0 &&
        (Width < 300 || (Width <= 256 && Height <= 256) || (AspectRatio > 0.88 && AspectRatio < 1.15));
}

public sealed class LibraryFilter
{
    public NavigationSection Section { get; set; } = NavigationSection.AllGames;
    public string? SearchQuery { get; set; }
    public GamePlatform? Platform { get; set; }
    public GameSortOption SortBy { get; set; } = GameSortOption.TitleAscending;
}
