namespace GameShelf.Core.Models;

public sealed class ExecutableCandidate
{
    public string FullPath { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string? ProductName { get; set; }
    public string? FileDescription { get; set; }
    public string? CompanyName { get; set; }
    public int Score { get; set; }
    public List<string> Reasons { get; set; } = new();
    public bool IsLikelyLauncherOrUtility { get; set; }
}

public sealed class DiscoveredGame
{
    public string Title { get; set; } = string.Empty;
    public GamePlatform Platform { get; set; } = GamePlatform.Custom;
    public string? PlatformGameId { get; set; }
    public string SourceName { get; set; } = "Folder scan";
    public string DetectorName { get; set; } = string.Empty;
    public int SourcePriority { get; set; } = 100;
    public string InstallDirectory { get; set; } = string.Empty;
    public string? PrimaryExecutablePath { get; set; }
    public string? LaunchUri { get; set; }
    public string? LaunchArguments { get; set; }
    public LaunchMethod RecommendedLaunchMethod { get; set; } = LaunchMethod.Auto;
    public bool IsInstalled { get; set; } = true;
    public List<ExecutableCandidate> Candidates { get; set; } = new();
    public DetectionConfidence Confidence { get; set; } = DetectionConfidence.High;
    public string? ReviewReason { get; set; }
    public bool AlreadyInLibrary { get; set; }
    public string? ExistingGameId { get; set; }
}

public sealed class DetectorRunSummary
{
    public string DetectorName { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public bool Succeeded { get; set; } = true;
    public int FoundCount { get; set; }
    public double ElapsedMs { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class DiscoveryReportItem
{
    public string Title { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Detector { get; set; } = string.Empty;
    public string InstallDirectory { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public bool NeedsAttention { get; set; }
}

public sealed class DiscoverySkippedItem
{
    public string Detector { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class DiscoveryReport
{
    public DateTime CompletedUtc { get; set; } = DateTime.UtcNow;
    public bool IsIncremental { get; set; }
    public TimeSpan Elapsed { get; set; }
    public List<DetectorRunSummary> Detectors { get; set; } = new();
    public List<DiscoveryReportItem> Items { get; set; } = new();
    public List<DiscoverySkippedItem> Skipped { get; set; } = new();
    public string LogFilePath { get; set; } = string.Empty;
}
