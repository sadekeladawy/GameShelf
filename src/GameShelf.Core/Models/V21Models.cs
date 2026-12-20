namespace GameShelf.Core.Models;

// ==================== WORKSTREAM 2: PERSONAL GAME WIKI & WELCOME BACK ====================

public sealed class GameWikiEntry
{
    public string GameId { get; set; } = string.Empty;
    public string MarkdownNotes { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class GameWikiChecklistItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public bool IsCompleted { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class GameWikiLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Category { get; set; } = "Wiki";
    public int SortOrder { get; set; }
}

public sealed class GameWikiImage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GameId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class GameWikiBundle
{
    public string GameId { get; set; } = string.Empty;
    public string MarkdownNotes { get; set; } = string.Empty;
    public DateTime? NotesUpdatedAtUtc { get; set; }
    public List<GameWikiChecklistItem> Checklist { get; set; } = new();
    public List<GameWikiLink> Links { get; set; } = new();
    public List<GameWikiImage> Images { get; set; } = new();

    public int TotalChecklistCount => Checklist.Count;
    public int CompletedChecklistCount => Checklist.Count(i => i.IsCompleted);
    public int UncheckedChecklistCount => Checklist.Count(i => !i.IsCompleted);
    public bool HasMarkdownNotes => !string.IsNullOrWhiteSpace(MarkdownNotes);
    public bool HasAnyContent =>
        HasMarkdownNotes ||
        Checklist.Count > 0 ||
        Links.Count > 0 ||
        Images.Count > 0;
}

public sealed record WelcomeBackSummary(
    string GameId,
    int DaysSinceLastPlayed,
    string Headline,
    string? LatestNoteText,
    IReadOnlyList<GameWikiChecklistItem> TopUncheckedItems,
    bool HasWikiNotes,
    int TotalUncheckedCount);

// ==================== WORKSTREAM 3: SESSION HEALTH PULSE ====================

public sealed record SystemMemorySample(
    int MemoryLoadPercent,
    long TotalPhysicalBytes,
    long AvailablePhysicalBytes);

public sealed class SessionHealthSummary
{
    public string GameId { get; set; } = string.Empty;
    public string? SessionId { get; set; }
    public int SampleCount { get; set; }
    public long PeakGameRamBytes { get; set; }
    public long AvgGameRamBytes { get; set; }
    public int PeakSystemRamPercent { get; set; }
    public int LastSystemRamPercent { get; set; }
    public long LastGameRamBytes { get; set; }
    public int HighMemoryPressureSeconds { get; set; }
    public bool HadMemoryPressure { get; set; }
    public DateTime? LastSampledUtc { get; set; }

    public bool HasSamples => SampleCount > 0;
}

public sealed record GameRamFootprintStats(
    int SampledSessionCount,
    long AvgGameRamBytes,
    long PeakGameRamBytes,
    int? PeakSystemRamPercent)
{
    public bool HasData => SampledSessionCount > 0 && (AvgGameRamBytes > 0 || PeakGameRamBytes > 0);

    public string SummaryText
    {
        get
        {
            if (!HasData) return string.Empty;
            double avgGb = AvgGameRamBytes / (1024d * 1024d * 1024d);
            double peakGb = PeakGameRamBytes / (1024d * 1024d * 1024d);
            return peakGb > 0.05
                ? $"Avg RAM ~{avgGb:0.0} GB · Peak {peakGb:0.0} GB"
                : $"Avg RAM ~{avgGb:0.0} GB";
        }
    }
}

// ==================== WORKSTREAM 4: LAN PHONE COMPANION ====================

public sealed record PhoneCompanionStatus(
    bool IsRunning,
    bool IsPausedInTray,
    string? LocalUrl,
    string? LanIp,
    int Port,
    string PairingPin,
    string? PairingUrl,
    int ConnectedDeviceCount,
    string? LastError);

public sealed record PhoneCompanionRunningContext(
    string GameId,
    string Title,
    DateTime StartedUtc,
    long ElapsedSeconds,
    SessionHealthSummary? LiveHealth,
    string? LatestNoteText,
    GameWikiBundle Wiki);

public sealed class PhoneCompanionHostBridge
{
    public Func<Task<PhoneCompanionRunningContext?>>? GetRunningContextAsync { get; set; }
    public Func<string, Task<bool>>? LaunchGameAsync { get; set; }
    public Func<Task<bool>>? EnterCouchModeAsync { get; set; }
    public Func<string, Task<(bool Success, string Message)>>? TriggerSaveSnapshotAsync { get; set; }
    public Action<string>? OnWikiChanged { get; set; }
    public Action<string>? OnNoteAdded { get; set; }
}
