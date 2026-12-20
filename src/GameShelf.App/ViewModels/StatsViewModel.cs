using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed record PlaytimeBarItemViewModel(
    string Label,
    string TooltipText,
    string DurationText,
    double BarHeight,
    bool IsToday,
    bool HasValue,
    bool ShowAxisLabel);

public sealed record MostPlayedRowViewModel(
    int Rank,
    string GameId,
    string Title,
    string PlatformLabel,
    string? CoverImagePath,
    bool HasCover,
    string Monogram,
    string DurationText,
    double RelativeFraction);

public sealed record BreakdownSliceViewModel(
    string Label,
    string DurationText,
    string PercentText,
    double Fraction,
    Brush ColorBrush);

public sealed record RecentSessionRowViewModel(
    string SessionId,
    string GameId,
    string GameTitle,
    string? CoverImagePath,
    bool HasCover,
    string Monogram,
    string DateTimeText,
    string DurationText,
    string LaunchSourceLabel,
    bool IsQuickLaunch);

public sealed record DriveFootprintItemViewModel(
    string DriveRoot,
    string HeaderText,
    string FreeSpaceText,
    string GameShelfFootprintText,
    double UsedFraction,
    double GameShelfFraction);

public sealed record StorageGameRowViewModel(
    string GameId,
    string Title,
    string DriveRoot,
    string InstallDirectory,
    string? CoverImagePath,
    bool HasCover,
    string Monogram,
    string SizeText,
    string StatusAndAgeText,
    bool IsSpaceSaverCandidate,
    string? SpaceSaverReason);

public sealed partial class StatsViewModel : ObservableObject, IMemoryHibernationParticipant
{
    private const double MaxBarPixelHeight = 136.0;

    private readonly IGameRepository _repository;
    private readonly PlaytimeStatsService _statsService;
    private readonly ISettingsService? _settingsService;
    private readonly PlayBudgetService _playBudgetService;
    private readonly IStorageRadarService _storageRadarService;
    private readonly WrappedCardService _wrappedCardService;
    private readonly IDialogService? _dialogService;
    private CancellationTokenSource? _storageScanCts;
    private IReadOnlyList<Game> _lastLoadedGames = Array.Empty<Game>();
    private IReadOnlyList<PlaySession> _lastLoadedSessions = Array.Empty<PlaySession>();
    private WrappedSummaryData? _lastWrappedSummary;

    public ObservableCollection<PlaytimeBarItemViewModel> PlaytimeByDay { get; } = new();
    public ObservableCollection<MostPlayedRowViewModel> MostPlayed { get; } = new();
    public ObservableCollection<BreakdownSliceViewModel> TimeBySource { get; } = new();
    public ObservableCollection<BreakdownSliceViewModel> TimeByCollection { get; } = new();
    public ObservableCollection<RecentSessionRowViewModel> RecentSessions { get; } = new();
    public ObservableCollection<DriveFootprintItemViewModel> StorageDrives { get; } = new();
    public ObservableCollection<StorageGameRowViewModel> StorageGames { get; } = new();
    public ObservableCollection<WrappedTopGameEntry> WrappedTopGames { get; } = new();

    [ObservableProperty] private StatsTab _selectedTab = StatsTab.Playtime;
    [ObservableProperty] private StatsRange _selectedRange = StatsRange.ThisWeek;
    [ObservableProperty] private WrappedPeriod _selectedWrappedPeriod = WrappedPeriod.ThisMonth;
    [ObservableProperty] private bool _wrappedIsPortrait;
    [ObservableProperty] private string _wrappedTitleText = "Monthly Wrapped";
    [ObservableProperty] private string _wrappedDateSubtitleText = string.Empty;
    [ObservableProperty] private string _wrappedHoursText = "0 hrs";
    [ObservableProperty] private string _wrappedSessionsText = "0";
    [ObservableProperty] private string _wrappedStreakText = "0 days";
    [ObservableProperty] private string _wrappedBeatenText = "0";
    [ObservableProperty] private string? _wrappedStatusMessage;
    [ObservableProperty] private bool _hasWrappedTopGames;
    public bool WrappedIsWidescreen => !WrappedIsPortrait;
    public bool HasWrappedStatusMessage => !string.IsNullOrWhiteSpace(WrappedStatusMessage);
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasAnyData;
    [ObservableProperty] private bool _hasRangeData;
    [ObservableProperty] private bool _hasCollectionBreakdown;
    [ObservableProperty] private bool _hasSourceBreakdown;
    [ObservableProperty] private bool _showTimeBySource;
    [ObservableProperty] private bool _hasRecentSessions;

    // v2.0.0 Storage Radar state (strictly on-demand, cleared on Deep Tray Hibernation)
    [ObservableProperty] private bool _isScanningStorage;
    [ObservableProperty] private string _storageScanStatusText = "Click 'Scan drive sizes' to measure installed games on demand.";
    [ObservableProperty] private double _storageScanProgressPercent;
    [ObservableProperty] private string _storageSummaryText = "0 GB measured";
    [ObservableProperty] private bool _hasStorageInsight;
    [ObservableProperty] private string _storageInsightHeadline = string.Empty;
    [ObservableProperty] private string _storageInsightDetail = string.Empty;
    [ObservableProperty] private bool _hasStorageDrives;
    [ObservableProperty] private bool _hasStorageGames;

    public bool IsPlaytimeTab => SelectedTab == StatsTab.Playtime;
    public bool IsStorageTab => SelectedTab == StatsTab.Storage;
    public string ParticipantName => "StatsViewModel";

    // v1.6.0 Play Budget progress card (completely hidden when budget is disabled)
    [ObservableProperty] private bool _showBudgetCard;
    [ObservableProperty] private string _budgetSummaryText = string.Empty;
    [ObservableProperty] private string _budgetRemainingText = string.Empty;
    [ObservableProperty] private double _budgetProgressFraction;
    [ObservableProperty] private string _budgetPercentText = "0%";
    [ObservableProperty] private bool _hasDailyBudget;
    [ObservableProperty] private string _dailyBudgetSummaryText = string.Empty;
    [ObservableProperty] private double _dailyBudgetFraction;

    [ObservableProperty] private string _totalTimeText = "0 min";
    [ObservableProperty] private string _importedPlaytimeNote = string.Empty;
    [ObservableProperty] private bool _hasImportedPlaytimeNote;
    [ObservableProperty] private string _gamesPlayedText = "0";
    [ObservableProperty] private string _sessionsCountText = "0";
    [ObservableProperty] private string _longestSessionText = "0 min";
    [ObservableProperty] private string _averageSessionText = "0 min";
    [ObservableProperty] private string _currentStreakText = "0 days";

    [ObservableProperty] private string _chartTitle = "Playtime by day";
    [ObservableProperty] private string _maxScaleLabel = "1h";
    [ObservableProperty] private string _midScaleLabel = "30m";

    public event EventHandler? ChartDataRefreshed;
    public event EventHandler<string>? OpenGameRequested;
    public event EventHandler<string>? OpenFolderRequested;
    public event EventHandler<string>? ArchiveGameRequested;

    public StatsViewModel(
        IGameRepository repository,
        PlaytimeStatsService statsService,
        ISettingsService? settingsService = null,
        PlayBudgetService? playBudgetService = null,
        IStorageRadarService? storageRadarService = null,
        WrappedCardService? wrappedCardService = null,
        IDialogService? dialogService = null)
    {
        _repository = repository;
        _statsService = statsService;
        _settingsService = settingsService;
        _playBudgetService = playBudgetService ?? new PlayBudgetService();
        _storageRadarService = storageRadarService ?? new StorageRadarService(repository);
        _wrappedCardService = wrappedCardService ?? new WrappedCardService();
        _dialogService = dialogService;
        _showTimeBySource = _settingsService?.Current.ShowGameSourceLabels ?? false;
    }

    partial void OnWrappedIsPortraitChanged(bool value) => OnPropertyChanged(nameof(WrappedIsWidescreen));
    partial void OnWrappedStatusMessageChanged(string? value) => OnPropertyChanged(nameof(HasWrappedStatusMessage));

    [RelayCommand]
    private async Task SelectWrappedPeriodAsync(WrappedPeriod period)
    {
        SelectedWrappedPeriod = period;
        WrappedStatusMessage = null;
        await RefreshWrappedPreviewAsync();
    }

    [RelayCommand]
    private void SelectWrappedAspect(object? aspectArg)
    {
        bool portrait = aspectArg is bool b
            ? b
            : string.Equals(aspectArg?.ToString(), "Portrait", StringComparison.OrdinalIgnoreCase);
        WrappedIsPortrait = portrait;
        WrappedStatusMessage = null;
    }

    public async Task RefreshWrappedPreviewAsync()
    {
        try
        {
            var games = _lastLoadedGames.Count > 0 ? _lastLoadedGames : await _repository.GetAllGamesAsync();
            var sessions = _lastLoadedSessions.Count > 0 ? _lastLoadedSessions : await _repository.GetPlaySessionsAsync();
            var favShots = await _repository.GetAllFavoriteScreenshotsAsync();

            var summary = _wrappedCardService.BuildSummary(SelectedWrappedPeriod, games, sessions, favShots, DateTime.Now);
            _lastWrappedSummary = summary;
            WrappedTitleText = summary.PeriodTitle;
            WrappedDateSubtitleText = summary.DateRangeSubtitle;
            WrappedHoursText = summary.TotalHoursText;
            WrappedSessionsText = summary.SessionCount.ToString(CultureInfo.CurrentCulture);
            WrappedStreakText = summary.LongestStreakDays == 1 ? "1 day" : $"{summary.LongestStreakDays} days";
            WrappedBeatenText = summary.GamesBeatenCount.ToString(CultureInfo.CurrentCulture);

            WrappedTopGames.Clear();
            foreach (var top in summary.TopGames) WrappedTopGames.Add(top);
            HasWrappedTopGames = WrappedTopGames.Count > 0;
        }
        catch { }
    }

    [RelayCommand]
    private async Task SaveWrappedPngAsync()
    {
        if (_lastWrappedSummary is null) await RefreshWrappedPreviewAsync();
        if (_lastWrappedSummary is null) return;

        string safeName = $"GameShelf_{SelectedWrappedPeriod}_{DateTime.Now:yyyyMMdd}.png";
        string? dest = _dialogService?.PickSavePngPath(safeName);
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            WrappedCardRenderer.RenderToPngFile(_lastWrappedSummary, WrappedIsPortrait, dest);
            WrappedStatusMessage = $"Saved recap image to {Path.GetFileName(dest)}";
        }
        catch (Exception ex)
        {
            WrappedStatusMessage = $"Could not export PNG: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CopyWrappedToClipboardAsync()
    {
        if (_lastWrappedSummary is null) await RefreshWrappedPreviewAsync();
        if (_lastWrappedSummary is null) return;

        try
        {
            WrappedCardRenderer.RenderToClipboard(_lastWrappedSummary, WrappedIsPortrait);
            WrappedStatusMessage = "Copied recap image to clipboard";
        }
        catch (Exception ex)
        {
            WrappedStatusMessage = $"Clipboard copy failed: {ex.Message}";
        }
    }

    partial void OnSelectedTabChanged(StatsTab value)
    {
        OnPropertyChanged(nameof(IsPlaytimeTab));
        OnPropertyChanged(nameof(IsStorageTab));
        if (value == StatsTab.Storage && StorageGames.Count == 0 && !IsScanningStorage)
        {
            _ = RefreshCachedStorageAsync();
        }
    }

    [RelayCommand]
    private void SelectStatsTab(StatsTab tab) => SelectedTab = tab;

    [RelayCommand]
    private async Task RefreshCachedStorageAsync()
    {
        try
        {
            var games = await _repository.GetAllGamesAsync();
            _lastLoadedGames = games;
            var report = await _storageRadarService.BuildCachedReportAsync(games);
            ApplyStorageReport(report);
        }
        catch { }
    }

    [RelayCommand]
    private async Task ScanStorageSizesAsync()
    {
        if (IsScanningStorage) return;

        _storageScanCts?.Cancel();
        _storageScanCts?.Dispose();
        _storageScanCts = new CancellationTokenSource();
        var ct = _storageScanCts.Token;

        IsScanningStorage = true;
        StorageScanProgressPercent = 0;
        StorageScanStatusText = "Measuring installed game folders…";
        try
        {
            var games = await _repository.GetAllGamesAsync(ct);
            _lastLoadedGames = games;

            var progress = new Progress<(int Completed, int Total, string CurrentGameTitle)>(p =>
            {
                StorageScanProgressPercent = p.Total > 0 ? Math.Clamp(100.0 * p.Completed / p.Total, 0, 100) : 100;
                StorageScanStatusText = p.Total > 0
                    ? $"Scanning {p.Completed}/{p.Total}: {p.CurrentGameTitle}"
                    : "No installed games to scan.";
            });

            var report = await _storageRadarService.ScanInstalledGamesAsync(games, progress, ct);
            ApplyStorageReport(report);
        }
        catch (OperationCanceledException)
        {
            StorageScanStatusText = "Storage scan cancelled.";
        }
        catch (Exception ex)
        {
            StorageScanStatusText = $"Storage scan failed: {ex.Message}";
        }
        finally
        {
            IsScanningStorage = false;
        }
    }

    [RelayCommand]
    private void CancelStorageScan()
    {
        try { _storageScanCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private void OpenStorageFolder(string? gameId)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            OpenFolderRequested?.Invoke(this, gameId);
        }
    }

    [RelayCommand]
    private void UninstallStorageGame(string? gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return;
        var game = _lastLoadedGames.FirstOrDefault(g => string.Equals(g.Id, gameId, StringComparison.OrdinalIgnoreCase));
        if (game is not null)
        {
            _ = _storageRadarService.LaunchOfficialUninstaller(game);
        }
    }

    [RelayCommand]
    private async Task ArchiveStorageGameAsync(string? gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return;
        await _repository.SetGameArchivedAsync(gameId, true);
        ArchiveGameRequested?.Invoke(this, gameId);
        await RefreshCachedStorageAsync();
    }

    private void ApplyStorageReport(StorageRadarReport report)
    {
        StorageDrives.Clear();
        foreach (var d in report.Drives)
        {
            string header = $"{d.DriveRoot.TrimEnd('\\')} ({d.VolumeLabel}) · {d.InstalledGameCount} {(d.InstalledGameCount == 1 ? "game" : "games")}";
            string freeText = $"{StorageRadarService.FormatGigabytes(d.FreeBytes)} free of {StorageRadarService.FormatGigabytes(d.TotalBytes)}";
            string libText = d.GameShelfBytes > 0
                ? $"Games: {StorageRadarService.FormatGigabytes(d.GameShelfBytes)}"
                : "Not scanned yet";
            StorageDrives.Add(new DriveFootprintItemViewModel(
                d.DriveRoot,
                header,
                freeText,
                libText,
                Math.Clamp(d.UsedFraction, 0.0, 1.0),
                Math.Clamp(d.GameShelfFraction, 0.0, 1.0)));
        }
        HasStorageDrives = StorageDrives.Count > 0;

        StorageGames.Clear();
        foreach (var g in report.Games)
        {
            string sizeLabel = g.SizeScannedUtc.HasValue ? StorageRadarService.FormatGigabytes(g.SizeBytes) : "Not scanned";
            string statusLabel = g.CompletionStatus != CompletionStatus.Unset
                ? BacklogCompassService.FormatStatusLabel(g.CompletionStatus)
                : (g.LastPlayedUtc.HasValue ? $"Last played {GameFormatting.FormatLastPlayed(g.LastPlayedUtc)}" : "Never played");

            StorageGames.Add(new StorageGameRowViewModel(
                g.GameId,
                g.Title,
                g.DriveRoot,
                g.InstallDirectory,
                g.CoverImagePath,
                !string.IsNullOrWhiteSpace(g.CoverImagePath) && File.Exists(g.CoverImagePath),
                GameFormatting.MakeMonogram(g.Title),
                sizeLabel,
                statusLabel,
                g.IsSpaceSaverCandidate,
                g.SpaceSaverReason));
        }
        HasStorageGames = StorageGames.Count > 0;

        HasStorageInsight = report.PrimaryInsight is not null;
        StorageInsightHeadline = report.PrimaryInsight?.Headline ?? string.Empty;
        StorageInsightDetail = report.PrimaryInsight?.DetailText ?? string.Empty;

        StorageSummaryText = report.ScannedGameCount > 0
            ? $"{StorageRadarService.FormatGigabytes(report.TotalLibraryBytes)} across {report.ScannedGameCount} scanned {(report.ScannedGameCount == 1 ? "game" : "games")}"
            : $"{report.UnscannedGameCount} installed {(report.UnscannedGameCount == 1 ? "game" : "games")} ready to measure";

        StorageScanStatusText = report.UnscannedGameCount > 0
            ? $"{report.UnscannedGameCount} installed {(report.UnscannedGameCount == 1 ? "game has" : "games have")} not been measured yet."
            : "All installed games measured.";
    }

    public void OnEnterTrayHibernation()
    {
        CancelStorageScan();
        StorageDrives.Clear();
        StorageGames.Clear();
        WrappedTopGames.Clear();
        _lastLoadedGames = Array.Empty<Game>();
        _lastLoadedSessions = Array.Empty<PlaySession>();
        _lastWrappedSummary = null;
        HasStorageDrives = false;
        HasStorageGames = false;
        HasWrappedTopGames = false;
    }

    public void OnExitTrayHibernation()
    {
        // Reload lazily only when user actually views the Storage tab
    }

    public void UpdateShowSourceLabels(bool show)
    {
        ShowTimeBySource = show;
    }

    [RelayCommand]
    private async Task SelectRangeAsync(StatsRange range)
    {
        if (SelectedRange == range && HasAnyData) return;
        SelectedRange = range;
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenGame(string? gameId)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            OpenGameRequested?.Invoke(this, gameId);
        }
    }

    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var gamesTask = _repository.GetAllGamesAsync();
            var collectionsTask = _repository.GetAllCollectionsAsync();
            var membershipsTask = _repository.GetAllCollectionMembershipsAsync();
            var sessionsTask = _repository.GetPlaySessionsAsync();

            await Task.WhenAll(gamesTask, collectionsTask, membershipsTask, sessionsTask);

            var games = gamesTask.Result;
            var collections = collectionsTask.Result;
            var memberships = membershipsTask.Result;
            var sessions = sessionsTask.Result;
            _lastLoadedGames = games;
            _lastLoadedSessions = sessions;

            HasAnyData = sessions.Any(static s => !s.IsOpen && s.DurationSeconds > 0) ||
                         games.Any(static g => g.ImportedPlaytimeSeconds > 0 || g.TotalPlaytimeSeconds > 0);

            var snapshot = _statsService.BuildSnapshot(
                games,
                sessions,
                collections,
                memberships,
                SelectedRange,
                DateTime.Now);

            ApplySnapshot(snapshot);
            ApplyBudgetProgress(sessions);
            await RefreshWrappedPreviewAsync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void ApplyBudgetProgress(IReadOnlyList<PlaySession> sessions)
    {
        var s = _settingsService?.Current;
        if (s is null || !s.EnablePlayBudget)
        {
            ShowBudgetCard = false;
            BudgetSummaryText = string.Empty;
            BudgetRemainingText = string.Empty;
            BudgetProgressFraction = 0;
            BudgetPercentText = "0%";
            HasDailyBudget = false;
            DailyBudgetSummaryText = string.Empty;
            DailyBudgetFraction = 0;
            return;
        }

        var progress = _playBudgetService.ComputeProgress(s, sessions, DateTime.UtcNow);
        ShowBudgetCard = progress.IsEnabled;
        BudgetSummaryText = progress.SummaryText;
        BudgetRemainingText = progress.RemainingText;
        BudgetProgressFraction = Math.Clamp(progress.WeeklyFraction, 0.0, 1.0);
        BudgetPercentText = $"{Math.Round((progress.WeeklyPlayedHours / Math.Max(0.01, progress.WeeklyTargetHours)) * 100.0)}%";
        HasDailyBudget = progress.DailyLimitHours is > 0 && progress.DailyPlayedHours.HasValue;
        if (HasDailyBudget)
        {
            DailyBudgetSummaryText = $"Today: {PlayBudgetService.FormatBudgetHours(progress.DailyPlayedHours!.Value)} of {PlayBudgetService.FormatBudgetHours(progress.DailyLimitHours!.Value)}";
            DailyBudgetFraction = Math.Clamp(progress.DailyFraction ?? 0.0, 0.0, 1.0);
        }
        else
        {
            DailyBudgetSummaryText = string.Empty;
            DailyBudgetFraction = 0;
        }
    }

    private void ApplySnapshot(PlaytimeStatsSnapshot snap)
    {
        HasRangeData = snap.HasAnyData;
        TotalTimeText = snap.TotalSeconds > 0
            ? PlaytimeStatsService.FormatCompactDuration(snap.TotalSeconds)
            : "0 min";
        HasImportedPlaytimeNote = snap.Range == StatsRange.AllTime && snap.ImportedTotalSeconds > 0;
        ImportedPlaytimeNote = HasImportedPlaytimeNote
            ? $"Includes {PlaytimeStatsService.FormatCompactDuration(snap.ImportedTotalSeconds)} before GameShelf"
            : string.Empty;
        GamesPlayedText = snap.GamesPlayedCount.ToString(CultureInfo.CurrentCulture);
        SessionsCountText = snap.SessionCount.ToString(CultureInfo.CurrentCulture);
        LongestSessionText = snap.LongestSessionSeconds > 0
            ? PlaytimeStatsService.FormatCompactDuration(snap.LongestSessionSeconds)
            : "—";
        AverageSessionText = snap.AverageSessionSeconds > 0
            ? PlaytimeStatsService.FormatCompactDuration(snap.AverageSessionSeconds)
            : "—";
        CurrentStreakText = snap.CurrentStreakDays == 1
            ? "1 day"
            : $"{snap.CurrentStreakDays} days";

        ChartTitle = SelectedRange is StatsRange.ThisYear or StatsRange.AllTime
            ? "Playtime by month"
            : "Playtime by day";

        // Daily / monthly bar chart
        PlaytimeByDay.Clear();
        long maxSec = snap.PlaytimeByDay.Count > 0 ? snap.PlaytimeByDay.Max(static b => b.DurationSeconds) : 0;
        long scaleTop = Math.Max(1800, maxSec); // at least 30m scale ceiling
        MaxScaleLabel = PlaytimeStatsService.FormatCompactDuration(scaleTop);
        MidScaleLabel = PlaytimeStatsService.FormatCompactDuration(scaleTop / 2);

        int count = snap.PlaytimeByDay.Count;
        for (int i = 0; i < count; i++)
        {
            var b = snap.PlaytimeByDay[i];
            double h = b.DurationSeconds <= 0
                ? 0.0
                : Math.Max(5.0, (b.DurationSeconds / (double)scaleTop) * MaxBarPixelHeight);

            string durText = b.DurationSeconds > 0
                ? PlaytimeStatsService.FormatCompactDuration(b.DurationSeconds)
                : "No playtime";

            bool showLabel = count <= 14 || b.IsToday || i == 0 || i == count - 1 || i % 5 == 0;

            PlaytimeByDay.Add(new PlaytimeBarItemViewModel(
                b.Label,
                $"{b.TooltipDate}  ·  {durText}",
                durText,
                Math.Round(h, 1),
                b.IsToday,
                b.DurationSeconds > 0,
                showLabel));
        }

        // Most played top 8
        MostPlayed.Clear();
        int rank = 1;
        foreach (var mp in snap.MostPlayed)
        {
            MostPlayed.Add(new MostPlayedRowViewModel(
                rank++,
                mp.GameId,
                mp.Title,
                mp.PlatformLabel,
                mp.CoverImagePath,
                !string.IsNullOrWhiteSpace(mp.CoverImagePath) && File.Exists(mp.CoverImagePath),
                GameFormatting.MakeMonogram(mp.Title),
                PlaytimeStatsService.FormatCompactDuration(mp.DurationSeconds),
                Math.Clamp(mp.RelativeFraction, 0.04, 1.0)));
        }

        // Time by source
        TimeBySource.Clear();
        foreach (var slice in snap.TimeBySource)
        {
            TimeBySource.Add(new BreakdownSliceViewModel(
                slice.Label,
                PlaytimeStatsService.FormatCompactDuration(slice.DurationSeconds),
                $"{Math.Round(slice.Fraction * 100)}%",
                slice.Fraction,
                CollectionColorPalette.FromHex(slice.ColorHex)));
        }
        HasSourceBreakdown = TimeBySource.Count > 0;
        ShowTimeBySource = _settingsService?.Current.ShowGameSourceLabels ?? false;

        // Time by collection
        TimeByCollection.Clear();
        double maxColFrac = snap.TimeByCollection.Count > 0 ? snap.TimeByCollection.Max(static c => c.Fraction) : 1.0;
        if (maxColFrac <= 0) maxColFrac = 1.0;
        foreach (var slice in snap.TimeByCollection)
        {
            TimeByCollection.Add(new BreakdownSliceViewModel(
                slice.Label,
                PlaytimeStatsService.FormatCompactDuration(slice.DurationSeconds),
                $"{Math.Round(slice.Fraction * 100)}%",
                Math.Clamp(slice.Fraction / maxColFrac, 0.05, 1.0),
                CollectionColorPalette.FromHex(slice.ColorHex)));
        }
        HasCollectionBreakdown = TimeByCollection.Count > 0;

        // Recent sessions (last 10)
        RecentSessions.Clear();
        foreach (var rs in snap.RecentSessions)
        {
            bool isQl = string.Equals(rs.LaunchSource, nameof(LaunchSource.QuickLaunch), StringComparison.OrdinalIgnoreCase);
            bool isExt = string.Equals(rs.LaunchSource, "external", StringComparison.OrdinalIgnoreCase);
            RecentSessions.Add(new RecentSessionRowViewModel(
                rs.SessionId,
                rs.GameId,
                rs.GameTitle,
                rs.CoverImagePath,
                !string.IsNullOrWhiteSpace(rs.CoverImagePath) && File.Exists(rs.CoverImagePath),
                GameFormatting.MakeMonogram(rs.GameTitle),
                FormatSessionDateTime(rs.StartedAtUtc),
                PlaytimeStatsService.FormatCompactDuration(rs.DurationSeconds),
                isExt ? "External" : (isQl ? "Quick launch" : "Library"),
                isQl));
        }
        HasRecentSessions = RecentSessions.Count > 0;

        ChartDataRefreshed?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatSessionDateTime(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var today = DateTime.Now.Date;
        var time = local.ToString("t", CultureInfo.CurrentCulture);

        if (local.Date == today) return $"Today, {time}";
        if (local.Date == today.AddDays(-1)) return $"Yesterday, {time}";
        return $"{local.ToString("MMM d", CultureInfo.CurrentCulture)}, {time}";
    }
}
