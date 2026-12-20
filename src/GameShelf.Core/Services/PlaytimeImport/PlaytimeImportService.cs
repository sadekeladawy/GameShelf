using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services.PlaytimeImport;

/// <summary>
/// Orchestrates read-only playtime imports from Steam, GOG Galaxy, Playnite, and Windows UserAssist history.
/// Enforces all v1.6.5 invariants:
/// - No double counting (live sources Steam &amp; GOG compute imported_playtime_seconds = max(0, sourceTotal - trackedSinceFirstSync))
/// - Never lower a game's total playtime automatically (logs when keeping higher value)
/// - Never overwrite manual values (playtime_locked = true) unless user explicitly chooses ReplaceManualValues
/// - Each importer runs independently inside try/catch and logs cleanly
/// </summary>
public sealed class PlaytimeImportService
{
    private readonly IGameRepository _repository;
    private readonly SteamPlaytimeImporter _steamImporter;
    private readonly GogGalaxyPlaytimeImporter _gogImporter;
    private readonly PlaynitePlaytimeImporter _playniteImporter;
    private readonly WindowsUserAssistImporter _windowsImporter;
    private readonly IDiscoveryLogger? _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public DateTime? LastBackgroundRefreshUtc { get; private set; }
    public int LastBackgroundRefreshUpdatedCount { get; private set; }

    public event EventHandler<PlaytimeImportApplyResult>? BackgroundRefreshCompleted;

    public PlaytimeImportService(
        IGameRepository repository,
        SteamPlaytimeImporter? steamImporter = null,
        GogGalaxyPlaytimeImporter? gogImporter = null,
        PlaynitePlaytimeImporter? playniteImporter = null,
        WindowsUserAssistImporter? windowsImporter = null,
        IDiscoveryLogger? logger = null)
    {
        _repository = repository;
        _logger = logger;
        _steamImporter = steamImporter ?? new SteamPlaytimeImporter(logger: logger);
        _gogImporter = gogImporter ?? new GogGalaxyPlaytimeImporter(logger: logger);
        _playniteImporter = playniteImporter ?? new PlaynitePlaytimeImporter(logger: logger);
        _windowsImporter = windowsImporter ?? new WindowsUserAssistImporter(logger: logger);
    }

    public static bool IsLiveSource(PlaytimeImportSourceKind source) =>
        source is PlaytimeImportSourceKind.Steam or PlaytimeImportSourceKind.GogGalaxy;

    public async Task<IReadOnlyList<PlaytimeSourceProbeResult>> ProbeAllSourcesAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var games = await _repository.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
        return await ProbeSourcesForGamesAsync(games, settings, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlaytimeImportPreview> BuildPreviewAsync(
        AppSettings settings,
        PlaytimeConflictStrategy strategy = PlaytimeConflictStrategy.KeepHigher,
        bool replaceManualValues = false,
        IReadOnlySet<PlaytimeImportSourceKind>? sourceFilter = null,
        CancellationToken cancellationToken = default)
    {
        var games = await _repository.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await _repository.GetPlaySessionsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        var enabledSources = sourceFilter ?? GetEnabledSources(settings);
        var allProbes = await ProbeSourcesForGamesAsync(games, settings, null, cancellationToken).ConfigureAwait(false);

        var warnings = allProbes
            .Where(p => enabledSources.Contains(p.SourceKind) && !string.IsNullOrWhiteSpace(p.ErrorMessage))
            .Select(p => $"{p.DisplayName}: {p.ErrorMessage}")
            .ToList();

        // Pick best source match per game among enabled sources
        // Priority: Steam (0) > GOG Galaxy (1) > Playnite (2) > Windows history (3)
        var gamesById = games.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);
        var bestMatchByGame = new Dictionary<string, PlaytimeImportMatch>(StringComparer.OrdinalIgnoreCase);

        foreach (var probe in allProbes.OrderBy(static p => GetSourcePriority(p.SourceKind)))
        {
            if (!enabledSources.Contains(probe.SourceKind)) continue;
            foreach (var match in probe.Matches)
            {
                if (match.SourcePlaytimeSeconds <= 0) continue;
                if (!gamesById.ContainsKey(match.GameId)) continue;

                if (!bestMatchByGame.TryGetValue(match.GameId, out var existing))
                {
                    bestMatchByGame[match.GameId] = match;
                }
                else if (!existing.IsEstimate && match.IsEstimate)
                {
                    // Never let an Estimate override an exact platform source
                    continue;
                }
                else if (existing.IsEstimate && !match.IsEstimate)
                {
                    bestMatchByGame[match.GameId] = match;
                }
                else if (GetSourcePriority(match.SourceKind) == GetSourcePriority(existing.SourceKind) &&
                         match.SourcePlaytimeSeconds > existing.SourcePlaytimeSeconds)
                {
                    bestMatchByGame[match.GameId] = match;
                }
            }
        }

        // Precompute real (non-legacy) tracked sessions per game
        var sessionsByGame = sessions
            .Where(static s => !s.IsOpen && !s.IsLegacy && s.DurationSeconds > 0)
            .GroupBy(static s => s.GameId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var items = new List<PlaytimeImportPreviewItem>();

        foreach (var (gameId, match) in bestMatchByGame)
        {
            var game = gamesById[gameId];
            sessionsByGame.TryGetValue(gameId, out var gameSessions);
            gameSessions ??= [];

            var calc = CalculateResultingPlaytime(game, gameSessions, match, strategy, replaceManualValues);

            items.Add(new PlaytimeImportPreviewItem
            {
                GameId = game.Id,
                GameTitle = game.Title,
                CoverImagePath = game.CoverImagePath,
                SourceKind = match.SourceKind,
                SourceLabel = match.SourceLabel,
                IsEstimate = match.IsEstimate,
                IsManualLocked = game.PlaytimeLocked,
                CurrentTotalSeconds = game.TotalPlaytimeSeconds,
                TrackedSessionSeconds = calc.AllRealTrackedSeconds,
                FoundPlaytimeSeconds = match.SourcePlaytimeSeconds,
                ResultingTotalSeconds = calc.ResultingTotalSeconds,
                ResultingImportedSeconds = calc.ResultingImportedSeconds,
                SourceLastPlayedUtc = match.SourceLastPlayedUtc,
                WillChange = calc.WillChange,
                IsSelected = true,
                NoteText = calc.NoteText
            });
        }

        var ordered = items
            .OrderByDescending(static i => i.FoundPlaytimeSeconds)
            .ThenBy(static i => i.GameTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new PlaytimeImportPreview
        {
            Sources = allProbes,
            Items = ordered,
            Strategy = strategy,
            ReplaceManualValues = replaceManualValues,
            Warnings = warnings
        };
    }

    public async Task<PlaytimeImportApplyResult> ApplyPreviewAsync(
        PlaytimeImportPreview preview,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);

        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var games = await _repository.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
            var gamesById = games.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);
            var sessions = await _repository.GetPlaySessionsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var sessionsByGame = sessions
                .Where(static s => !s.IsOpen && !s.IsLegacy && s.DurationSeconds > 0)
                .GroupBy(static s => s.GameId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            int updated = 0;
            int skippedLocked = 0;
            int skippedLower = 0;
            int unchanged = 0;
            long appliedSeconds = 0;
            var nowUtc = DateTime.UtcNow;

            foreach (var item in preview.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!item.IsSelected) continue;
                if (!gamesById.TryGetValue(item.GameId, out var game)) continue;

                sessionsByGame.TryGetValue(game.Id, out var gameSessions);
                gameSessions ??= [];

                var match = new PlaytimeImportMatch(
                    item.GameId,
                    item.SourceKind,
                    item.SourceLabel,
                    item.FoundPlaytimeSeconds,
                    item.SourceLastPlayedUtc,
                    item.IsEstimate);

                var calc = CalculateResultingPlaytime(game, gameSessions, match, preview.Strategy, preview.ReplaceManualValues);

                if (calc.SkippedBecauseLocked)
                {
                    skippedLocked++;
                    _logger?.LogInfo("PlaytimeImport", $"Skipped '{game.Title}' because playtime_locked=true.");
                    continue;
                }

                if (calc.SkippedBecauseLower)
                {
                    skippedLower++;
                    _logger?.LogInfo("PlaytimeImport", $"Kept higher stored playtime for '{game.Title}' (stored={game.TotalPlaytimeSeconds}s > {match.SourceLabel}={match.SourcePlaytimeSeconds}s).");
                    continue;
                }

                if (!calc.WillChange)
                {
                    unchanged++;
                    continue;
                }

                DateTime? syncAnchor = null;
                if (IsLiveSource(match.SourceKind))
                {
                    // Anchor at earliest existing real session (if user played before first sync) or now
                    syncAnchor = game.ImportedSyncAnchorUtc
                        ?? (gameSessions.Count > 0 ? gameSessions.Min(static s => s.StartedAtUtc) : nowUtc);
                }

                await _repository.ApplyImportedPlaytimeAsync(
                    gameId: game.Id,
                    importedPlaytimeSeconds: calc.ResultingImportedSeconds,
                    resultingTotalPlaytimeSeconds: calc.ResultingTotalSeconds,
                    importedSource: match.SourceLabel,
                    importedAtUtc: nowUtc,
                    importedLastPlayedUtc: match.SourceLastPlayedUtc,
                    syncAnchorUtc: syncAnchor,
                    unlockManualOverride: preview.ReplaceManualValues && game.PlaytimeLocked,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                updated++;
                appliedSeconds += calc.ResultingImportedSeconds;
                _logger?.LogInfo(
                    "PlaytimeImport",
                    $"Updated '{game.Title}' from {match.SourceLabel}: imported={calc.ResultingImportedSeconds}s, tracked={calc.AllRealTrackedSeconds}s, total={calc.ResultingTotalSeconds}s.");
            }

            return new PlaytimeImportApplyResult
            {
                UpdatedGamesCount = updated,
                SkippedLockedCount = skippedLocked,
                SkippedLowerCount = skippedLower,
                UnchangedCount = unchanged,
                TotalImportedSecondsApplied = appliedSeconds,
                Warnings = preview.Warnings,
                CompletedAtUtc = nowUtc
            };
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Silent, incremental background refresh for enabled live sources (Steam &amp; GOG Galaxy).
    /// Always uses KeepHigher and ReplaceManualValues=false so stored playtime never drops and manual overrides stay locked.
    /// </summary>
    public async Task<PlaytimeImportApplyResult> RefreshLiveSourcesAsync(
        AppSettings settings,
        string? onlyGameId = null,
        CancellationToken cancellationToken = default)
    {
        var liveSources = new HashSet<PlaytimeImportSourceKind>();
        if (settings.ImportSteamEnabled) liveSources.Add(PlaytimeImportSourceKind.Steam);
        if (settings.ImportGogGalaxyEnabled) liveSources.Add(PlaytimeImportSourceKind.GogGalaxy);

        if (liveSources.Count == 0)
        {
            return new PlaytimeImportApplyResult { CompletedAtUtc = DateTime.UtcNow };
        }

        try
        {
            var preview = await BuildPreviewAsync(
                settings,
                strategy: PlaytimeConflictStrategy.KeepHigher,
                replaceManualValues: false,
                sourceFilter: liveSources,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(onlyGameId))
            {
                foreach (var item in preview.Items)
                {
                    if (!string.Equals(item.GameId, onlyGameId, StringComparison.OrdinalIgnoreCase))
                    {
                        item.IsSelected = false;
                    }
                }
            }

            var result = await ApplyPreviewAsync(preview, cancellationToken).ConfigureAwait(false);
            LastBackgroundRefreshUtc = result.CompletedAtUtc;
            LastBackgroundRefreshUpdatedCount = result.UpdatedGamesCount;
            BackgroundRefreshCompleted?.Invoke(this, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError("PlaytimeImport", "Background live refresh failed", ex);
            return new PlaytimeImportApplyResult
            {
                Warnings = [ex.Message],
                CompletedAtUtc = DateTime.UtcNow
            };
        }
    }

    /// <summary>
    /// Unlocks a manually-set playtime override, restores tracked-session baseline,
    /// and immediately re-syncs from enabled live sources (Steam / GOG Galaxy) if applicable.
    /// </summary>
    public async Task ResetManualPlaytimeAndRefreshAsync(
        string gameId,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        await _repository.ResetPlaytimeLockAsync(gameId, cancellationToken).ConfigureAwait(false);
        await RefreshLiveSourcesAsync(settings, onlyGameId: gameId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<PlaytimeSourceProbeResult>> ProbeSourcesForGamesAsync(
        IReadOnlyList<Game> games,
        AppSettings settings,
        IReadOnlySet<PlaytimeImportSourceKind>? onlySources,
        CancellationToken ct)
    {
        var tasks = new List<Task<PlaytimeSourceProbeResult>>();

        if (onlySources is null || onlySources.Contains(PlaytimeImportSourceKind.Steam))
        {
            tasks.Add(RunSafeAsync(() => _steamImporter.ProbeAsync(games, settings, ct), PlaytimeImportSourceKind.Steam, "Steam"));
        }

        if (onlySources is null || onlySources.Contains(PlaytimeImportSourceKind.GogGalaxy))
        {
            tasks.Add(RunSafeAsync(() => _gogImporter.ProbeAsync(games, ct), PlaytimeImportSourceKind.GogGalaxy, "GOG Galaxy"));
        }

        if (onlySources is null || onlySources.Contains(PlaytimeImportSourceKind.Playnite))
        {
            tasks.Add(RunSafeAsync(() => _playniteImporter.ProbeAsync(games, settings, ct), PlaytimeImportSourceKind.Playnite, "Playnite"));
        }

        if (onlySources is null || onlySources.Contains(PlaytimeImportSourceKind.WindowsHistory))
        {
            tasks.Add(RunSafeAsync(() => _windowsImporter.ProbeAsync(games, ct), PlaytimeImportSourceKind.WindowsHistory, "Windows history"));
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<PlaytimeSourceProbeResult> RunSafeAsync(
        Func<Task<PlaytimeSourceProbeResult>> action,
        PlaytimeImportSourceKind kind,
        string displayName)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError($"PlaytimeImport.{displayName}", "Importer threw unexpected exception", ex);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = kind,
                DisplayName = displayName,
                IsFound = false,
                StatusText = "Error",
                ErrorMessage = ex.Message,
                IsEstimate = kind == PlaytimeImportSourceKind.WindowsHistory
            };
        }
    }

    private static HashSet<PlaytimeImportSourceKind> GetEnabledSources(AppSettings settings)
    {
        var set = new HashSet<PlaytimeImportSourceKind>();
        if (settings.ImportSteamEnabled) set.Add(PlaytimeImportSourceKind.Steam);
        if (settings.ImportGogGalaxyEnabled) set.Add(PlaytimeImportSourceKind.GogGalaxy);
        if (settings.ImportPlayniteEnabled) set.Add(PlaytimeImportSourceKind.Playnite);
        if (settings.ImportWindowsHistoryEnabled) set.Add(PlaytimeImportSourceKind.WindowsHistory);
        return set;
    }

    private static int GetSourcePriority(PlaytimeImportSourceKind kind) => kind switch
    {
        PlaytimeImportSourceKind.Steam => 0,
        PlaytimeImportSourceKind.GogGalaxy => 1,
        PlaytimeImportSourceKind.Playnite => 2,
        PlaytimeImportSourceKind.WindowsHistory => 3,
        _ => 10
    };

    /// <summary>
    /// Pure, deterministic calculation of resulting imported baseline and total playtime
    /// enforcing no double-counting, never-auto-decrease, and playtime_locked rules.
    /// </summary>
    internal static PlaytimeCalculationResult CalculateResultingPlaytime(
        Game game,
        IReadOnlyList<PlaySession> realTrackedSessions,
        PlaytimeImportMatch match,
        PlaytimeConflictStrategy strategy,
        bool replaceManualValues)
    {
        long allRealTracked = realTrackedSessions.Sum(static s => Math.Max(0, s.DurationSeconds));
        long currentTotal = Math.Max(game.TotalPlaytimeSeconds, game.ImportedPlaytimeSeconds + allRealTracked);

        // 1. Respect playtime_locked unless user explicitly opted to ReplaceManualValues
        bool shouldSkipLocked = game.PlaytimeLocked &&
            (!replaceManualValues || strategy == PlaytimeConflictStrategy.SkipManual);
        if (shouldSkipLocked)
        {
            return new PlaytimeCalculationResult(
                AllRealTrackedSeconds: allRealTracked,
                ResultingImportedSeconds: game.ImportedPlaytimeSeconds,
                ResultingTotalSeconds: game.TotalPlaytimeSeconds,
                WillChange: false,
                SkippedBecauseLocked: true,
                SkippedBecauseLower: false,
                NoteText: "Manual override locked");
        }

        // 2. Compute candidate imported baseline and candidate total without double counting:
        //    - Live sources (Steam, GOG Galaxy): sourceTotal is the truth ->
        //        imported_playtime_seconds = max(0, sourceTotal - trackedSinceFirstSync)
        //        (on first sync, subtract existing real tracked sessions so Steam games already played in GameShelf aren't double-counted).
        //    - One-time / non-live sources (Playnite, Windows history):
        //        Total shown = imported baseline + GameShelf-tracked sessions,
        //        so imported_playtime_seconds = sourceTotal and total = imported + allRealTracked.
        long candidateImported;
        long candidateTotal;
        if (IsLiveSource(match.SourceKind))
        {
            long trackedToSubtract;
            if (game.ImportedSyncAnchorUtc.HasValue)
            {
                var anchor = game.ImportedSyncAnchorUtc.Value.ToUniversalTime();
                trackedToSubtract = realTrackedSessions
                    .Where(s => s.StartedAtUtc.ToUniversalTime() >= anchor)
                    .Sum(static s => Math.Max(0, s.DurationSeconds));
            }
            else
            {
                trackedToSubtract = allRealTracked;
            }

            candidateImported = Math.Max(0, match.SourcePlaytimeSeconds - trackedToSubtract);
            candidateTotal = candidateImported + allRealTracked;
        }
        else
        {
            candidateImported = Math.Max(0, match.SourcePlaytimeSeconds);
            candidateTotal = candidateImported + allRealTracked;
        }

        // 3. Apply conflict strategy
        if (strategy != PlaytimeConflictStrategy.UseSourceValue)
        {
            // KeepHigher & SkipManual: NEVER lower a game's total playtime automatically!
            if (candidateTotal < currentTotal)
            {
                return new PlaytimeCalculationResult(
                    AllRealTrackedSeconds: allRealTracked,
                    ResultingImportedSeconds: game.ImportedPlaytimeSeconds,
                    ResultingTotalSeconds: currentTotal,
                    WillChange: false,
                    SkippedBecauseLocked: false,
                    SkippedBecauseLower: true,
                    NoteText: "Kept higher current value");
            }
        }
        else
        {
            // User explicitly chose "Use the source value" in Preview
            if (match.SourcePlaytimeSeconds < allRealTracked)
            {
                candidateImported = 0;
                candidateTotal = match.SourcePlaytimeSeconds;
            }
        }

        bool lastPlayedImproves = match.SourceLastPlayedUtc.HasValue &&
            (!game.LastPlayedUtc.HasValue || match.SourceLastPlayedUtc.Value > game.LastPlayedUtc.Value);

        bool willChange = candidateImported != game.ImportedPlaytimeSeconds ||
                          candidateTotal != game.TotalPlaytimeSeconds ||
                          !string.Equals(game.ImportedSource, match.SourceLabel, StringComparison.OrdinalIgnoreCase) ||
                          (replaceManualValues && game.PlaytimeLocked) ||
                          lastPlayedImproves;

        string? note = match.IsEstimate ? "Based on Windows activity history" : null;
        if (replaceManualValues && game.PlaytimeLocked)
        {
            note = "Replaces manual value";
        }
        else if (!willChange)
        {
            note = "Already up to date";
        }

        return new PlaytimeCalculationResult(
            AllRealTrackedSeconds: allRealTracked,
            ResultingImportedSeconds: candidateImported,
            ResultingTotalSeconds: candidateTotal,
            WillChange: willChange,
            SkippedBecauseLocked: false,
            SkippedBecauseLower: false,
            NoteText: note);
    }

    internal readonly record struct PlaytimeCalculationResult(
        long AllRealTrackedSeconds,
        long ResultingImportedSeconds,
        long ResultingTotalSeconds,
        bool WillChange,
        bool SkippedBecauseLocked,
        bool SkippedBecauseLower,
        string? NoteText);
}
