using System.Diagnostics;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Discovery;

public sealed class GameDiscoveryOrchestrator : IGameDiscoveryOrchestrator
{
    private readonly IReadOnlyList<IDiscoveryProvider> _providers;
    private readonly IGameRepository _repository;
    private readonly IDiscoveryLogger? _logger;

    public DiscoveryReport? LastReport { get; private set; }

    public GameDiscoveryOrchestrator(
        IEnumerable<IDiscoveryProvider> providers,
        IGameRepository repository,
        IDiscoveryLogger? logger = null)
    {
        _providers = providers
            .OrderBy(static p => p.Priority)
            .ToList();
        _repository = repository;
        _logger = logger;
    }

    public IReadOnlyList<WatchTarget> CollectWatchTargets(AppSettings settings)
    {
        var targets = new List<WatchTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var provider in _providers)
        {
            try
            {
                foreach (var target in provider.GetWatchTargets(settings))
                {
                    var key = $"{PathNormalizer.NormalizeKey(target.DirectoryPath)}|{target.Filter}|{target.ProviderName}";
                    if (Directory.Exists(target.DirectoryPath) && seen.Add(key))
                    {
                        targets.Add(target);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(provider.Name, "Error collecting watch targets", ex);
            }
        }

        return targets;
    }

    public Task<ScanResult> ScanAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool isIncremental = false)
    {
        return RunProvidersAsync(_providers, settings, progress, cancellationToken, isIncremental, checkDisappearedGames: true);
    }

    public Task<ScanResult> ScanProviderAsync(
        string providerName,
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var selected = _providers
            .Where(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(p.SourceName, providerName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (selected.Count == 0)
        {
            return ScanAsync(settings, progress, cancellationToken, isIncremental: true);
        }

        return RunProvidersAsync(selected, settings, progress, cancellationToken, isIncremental: true, checkDisappearedGames: true);
    }

    private async Task<ScanResult> RunProvidersAsync(
        IReadOnlyList<IDiscoveryProvider> providersToRun,
        AppSettings settings,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken,
        bool isIncremental,
        bool checkDisappearedGames)
    {
        var sw = Stopwatch.StartNew();
        var result = new ScanResult { IsIncremental = isIncremental };
        var report = new DiscoveryReport
        {
            IsIncremental = isIncremental,
            LogFilePath = _logger?.LogFilePath ?? string.Empty
        };

        var runLabel = isIncremental
            ? $"Incremental Discovery ({string.Join(", ", providersToRun.Select(static p => p.Name))})"
            : $"Full Discovery ({providersToRun.Count} detectors)";
        _logger?.BeginRun(runLabel);

        try
        {
            progress?.Report(new ScanProgress
            {
                Stage = isIncremental ? "Refreshing Library" : "Discovering Games",
                CurrentItem = $"Running {providersToRun.Count} detector(s) in parallel..."
            });

            // 1. Run all selected detectors IN PARALLEL on background threads with isolated try/catch
            var providerTasks = providersToRun.Select(provider => RunSingleProviderSafeAsync(provider, settings, progress, cancellationToken)).ToArray();
            var providerOutputs = await Task.WhenAll(providerTasks).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            var allRawDiscovered = new List<DiscoveredGame>();
            foreach (var (summary, items) in providerOutputs)
            {
                report.Detectors.Add(summary);
                if (!summary.Succeeded && !string.IsNullOrWhiteSpace(summary.ErrorMessage))
                {
                    result.Warnings.Add($"{summary.DetectorName}: {summary.ErrorMessage}");
                }

                allRawDiscovered.AddRange(items);
            }

            // 2. Deduplicate & merge across detectors (prefer launcher-based source via SourcePriority)
            var mergedDiscovered = DeduplicateAndMerge(allRawDiscovered);
            result.TotalDiscoveredCount = mergedDiscovered.Count;

            progress?.Report(new ScanProgress
            {
                Stage = "Syncing Library",
                CurrentItem = $"Reconciling {mergedDiscovered.Count} detected game(s)...",
                ProcessedCount = 0,
                TotalCount = Math.Max(1, mergedDiscovered.Count),
                FoundCount = mergedDiscovered.Count
            });

            // 3. Reconcile against SQLite database without overwriting user customizations
            var existingGames = (await _repository.GetAllGamesAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var gamesToPersist = new List<Game>();
            var touchedExistingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int idx = 0;
            foreach (var discovered in mergedDiscovered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                idx++;

                var existing = FindBestExistingMatch(existingGames, discovered);
                if (existing is not null)
                {
                    discovered.AlreadyInLibrary = true;
                    discovered.ExistingGameId = existing.Id;
                    touchedExistingIds.Add(existing.Id);

                    bool modified = MergeIntoExistingGame(existing, discovered);
                    if (modified)
                    {
                        gamesToPersist.Add(existing);
                        result.UpdatedGames.Add(existing);
                    }
                    else
                    {
                        result.SkippedExistingCount++;
                    }

                    report.Items.Add(new DiscoveryReportItem
                    {
                        Title = existing.Title,
                        Source = existing.EffectiveSource,
                        Detector = discovered.DetectorName,
                        InstallDirectory = existing.InstallDirectory,
                        ExecutablePath = existing.ExecutablePath,
                        Action = modified ? "Updated" : "Existing",
                        NeedsAttention = existing.NeedsAttention
                    });

                    continue;
                }

                // Confident AND ambiguous games are BOTH added automatically (ambiguous ones go to "Needs attention")
                var newGame = CreateGameFromDiscovered(discovered);
                existingGames.Add(newGame);
                gamesToPersist.Add(newGame);
                result.AddedGames.Add(newGame);

                if (newGame.NeedsAttention)
                {
                    result.NeedsAttentionGames.Add(newGame);
                }

                report.Items.Add(new DiscoveryReportItem
                {
                    Title = newGame.Title,
                    Source = newGame.EffectiveSource,
                    Detector = discovered.DetectorName,
                    InstallDirectory = newGame.InstallDirectory,
                    ExecutablePath = newGame.ExecutablePath,
                    Action = newGame.NeedsAttention ? "Added (Needs attention)" : "Added",
                    NeedsAttention = newGame.NeedsAttention
                });
            }

            // 4. Mark games whose folders/executables disappeared as "Not installed" (NEVER delete playtime/favorites!)
            if (checkDisappearedGames)
            {
                foreach (var existing in existingGames)
                {
                    if (touchedExistingIds.Contains(existing.Id)) continue;
                    if (result.AddedGames.Any(g => g.Id == existing.Id)) continue;

                    bool dirExists = !string.IsNullOrWhiteSpace(existing.InstallDirectory) && Directory.Exists(existing.InstallDirectory);
                    bool exeExists = !string.IsNullOrWhiteSpace(existing.ExecutablePath) && File.Exists(existing.ExecutablePath);
                    bool currentlyPresent = dirExists || exeExists;

                    if (existing.IsInstalled && !currentlyPresent)
                    {
                        existing.IsInstalled = false;
                        gamesToPersist.Add(existing);
                        result.MarkedNotInstalledGames.Add(existing);
                        _logger?.LogInfo("Sync", $"Marked '{existing.Title}' as Not installed (path no longer exists: {existing.InstallDirectory})");
                    }
                    else if (!existing.IsInstalled && currentlyPresent)
                    {
                        existing.IsInstalled = true;
                        gamesToPersist.Add(existing);
                        result.UpdatedGames.Add(existing);
                        _logger?.LogInfo("Sync", $"Restored '{existing.Title}' as Installed");
                    }
                }
            }

            if (gamesToPersist.Count > 0)
            {
                await _repository.UpsertGamesAsync(gamesToPersist, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
            _logger?.LogInfo("Orchestrator", "Discovery cancelled by user.");
        }
        finally
        {
            sw.Stop();
            result.Elapsed = sw.Elapsed;
            report.Elapsed = sw.Elapsed;
            report.CompletedUtc = DateTime.UtcNow;
            if (_logger is not null)
            {
                report.Skipped.AddRange(_logger.GetCurrentRunSkipped());
                _logger.LogInfo(
                    "Orchestrator",
                    $"Finished in {sw.Elapsed.TotalSeconds:0.00}s — Discovered: {result.TotalDiscoveredCount}, Added: {result.AddedGames.Count}, Updated: {result.UpdatedGames.Count}, NeedsAttention: {result.NeedsAttentionGames.Count}, MarkedNotInstalled: {result.MarkedNotInstalledGames.Count}");
            }

            result.Report = report;
            LastReport = report;
        }

        return result;
    }

    private async Task<(DetectorRunSummary Summary, IReadOnlyList<DiscoveredGame> Items)> RunSingleProviderSafeAsync(
        IDiscoveryProvider provider,
        AppSettings settings,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var items = await provider.DiscoverAsync(settings, progress, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            _logger?.LogInfo(provider.Name, $"Completed in {sw.ElapsedMilliseconds}ms — found {items.Count} game(s).");

            return (new DetectorRunSummary
            {
                DetectorName = provider.Name,
                SourceName = provider.SourceName,
                Succeeded = true,
                FoundCount = items.Count,
                ElapsedMs = sw.Elapsed.TotalMilliseconds
            }, items);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger?.LogError(provider.Name, "Detector failed", ex);
            return (new DetectorRunSummary
            {
                DetectorName = provider.Name,
                SourceName = provider.SourceName,
                Succeeded = false,
                FoundCount = 0,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                ErrorMessage = ex.Message
            }, Array.Empty<DiscoveredGame>());
        }
    }

    private List<DiscoveredGame> DeduplicateAndMerge(List<DiscoveredGame> raw)
    {
        // Higher priority (smaller number) wins — launcher sources beat Uninstall & Folder Scan!
        var ordered = raw
            .OrderBy(static g => g.SourcePriority)
            .ThenBy(static g => g.Confidence)
            .ToList();

        var merged = new List<DiscoveredGame>();

        foreach (var item in ordered)
        {
            var itemPlatformKey = !string.IsNullOrWhiteSpace(item.PlatformGameId)
                ? $"{(int)item.Platform}:{item.PlatformGameId.Trim()}"
                : null;
            var itemExeKey = PathNormalizer.NormalizeKey(item.PrimaryExecutablePath);
            var itemDirKey = PathNormalizer.NormalizeKey(item.InstallDirectory);
            var itemTitleKey = PathNormalizer.NormalizeTitleKey(item.Title);

            DiscoveredGame? existingMatch = null;
            foreach (var winner in merged)
            {
                var winPlatformKey = !string.IsNullOrWhiteSpace(winner.PlatformGameId)
                    ? $"{(int)winner.Platform}:{winner.PlatformGameId.Trim()}"
                    : null;
                var winExeKey = PathNormalizer.NormalizeKey(winner.PrimaryExecutablePath);
                var winDirKey = PathNormalizer.NormalizeKey(winner.InstallDirectory);
                var winTitleKey = PathNormalizer.NormalizeTitleKey(winner.Title);

                bool matchByPlatformId = itemPlatformKey is not null &&
                                         string.Equals(itemPlatformKey, winPlatformKey, StringComparison.OrdinalIgnoreCase);
                bool matchByExe = !string.IsNullOrEmpty(itemExeKey) &&
                                  string.Equals(itemExeKey, winExeKey, StringComparison.Ordinal);
                bool matchByDir = !string.IsNullOrEmpty(itemDirKey) &&
                                  string.Equals(itemDirKey, winDirKey, StringComparison.Ordinal);
                bool matchBySubDir = !string.IsNullOrEmpty(itemDirKey) && !string.IsNullOrEmpty(winDirKey) &&
                                     (PathNormalizer.IsSubPathOf(item.InstallDirectory, winner.InstallDirectory) ||
                                      PathNormalizer.IsSubPathOf(winner.InstallDirectory, item.InstallDirectory));
                bool matchByTitle = !string.IsNullOrEmpty(itemTitleKey) &&
                                    string.Equals(itemTitleKey, winTitleKey, StringComparison.Ordinal);

                if (!matchByPlatformId && itemPlatformKey != null && winPlatformKey != null) continue;
                if (matchByPlatformId || matchByExe || matchByDir || (matchByTitle && matchBySubDir && (itemPlatformKey == null || winPlatformKey == null)))
                {
                    existingMatch = winner;
                    break;
                }
            }

            if (existingMatch is null)
            {
                merged.Add(item);
            }
            else
            {
                // Merge useful fields into the higher-priority winner without downgrading source
                if (string.IsNullOrWhiteSpace(existingMatch.PrimaryExecutablePath) &&
                    !string.IsNullOrWhiteSpace(item.PrimaryExecutablePath))
                {
                    existingMatch.PrimaryExecutablePath = item.PrimaryExecutablePath;
                }

                if (existingMatch.Candidates.Count == 0 && item.Candidates.Count > 0)
                {
                    existingMatch.Candidates = item.Candidates;
                }

                if (string.IsNullOrWhiteSpace(existingMatch.LaunchUri) && !string.IsNullOrWhiteSpace(item.LaunchUri))
                {
                    existingMatch.LaunchUri = item.LaunchUri;
                }

                _logger?.LogSkipped(item.DetectorName, item.Title, $"Deduplicated — merged with {existingMatch.SourceName} ({existingMatch.InstallDirectory})");
            }
        }

        return merged;
    }

    private static Game? FindBestExistingMatch(List<Game> existingGames, DiscoveredGame discovered)
    {
        var discExe = PathNormalizer.NormalizeKey(discovered.PrimaryExecutablePath);
        var discDir = PathNormalizer.NormalizeKey(discovered.InstallDirectory);
        var discTitle = PathNormalizer.NormalizeTitleKey(discovered.Title);

        // 1. Platform + PlatformGameId
        if (!string.IsNullOrWhiteSpace(discovered.PlatformGameId))
        {
            var byPid = existingGames.FirstOrDefault(g =>
                g.Platform == discovered.Platform &&
                string.Equals(g.PlatformGameId?.Trim(), discovered.PlatformGameId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byPid is not null) return byPid;
        }

        bool Compatible(Game g) => string.IsNullOrWhiteSpace(discovered.PlatformGameId)
            || string.IsNullOrWhiteSpace(g.PlatformGameId);
        // 2. Normalized ExecutablePath
        if (!string.IsNullOrEmpty(discExe))
        {
            var byExe = existingGames.FirstOrDefault(g =>
                Compatible(g) && string.Equals(PathNormalizer.NormalizeKey(g.ExecutablePath), discExe, StringComparison.Ordinal));
            if (byExe is not null) return byExe;
        }

        // 3. Normalized InstallDirectory
        if (!string.IsNullOrEmpty(discDir))
        {
            var byDir = existingGames.FirstOrDefault(g =>
                Compatible(g) && string.Equals(PathNormalizer.NormalizeKey(g.InstallDirectory), discDir, StringComparison.Ordinal));
            if (byDir is not null) return byDir;
        }

        // 4. Normalized Title + overlapping directory or launcher upgrade
        if (!string.IsNullOrEmpty(discTitle))
        {
            var byTitle = existingGames.FirstOrDefault(g =>
                Compatible(g) && string.Equals(PathNormalizer.NormalizeTitleKey(g.Title), discTitle, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(discDir) && !string.IsNullOrEmpty(g.InstallDirectory) &&
                (PathNormalizer.IsSubPathOf(g.InstallDirectory, discovered.InstallDirectory) ||
                 PathNormalizer.IsSubPathOf(discovered.InstallDirectory, g.InstallDirectory)));
            if (byTitle is not null) return byTitle;
        }

        return null;
    }

    private static bool MergeIntoExistingGame(Game existing, DiscoveredGame discovered)
    {
        bool modified = false;

        if (existing.IsInstalled != discovered.IsInstalled)
        {
            existing.IsInstalled = discovered.IsInstalled;
            modified = true;
        }

        // Never overwrite a user-customized executable
        if (!existing.UserCustomizedExecutable &&
            (string.IsNullOrWhiteSpace(existing.ExecutablePath) || !File.Exists(existing.ExecutablePath)) &&
            !string.IsNullOrWhiteSpace(discovered.PrimaryExecutablePath))
        {
            existing.ExecutablePath = PathNormalizer.NormalizePath(discovered.PrimaryExecutablePath);
            modified = true;
        }

        if ((string.IsNullOrWhiteSpace(existing.InstallDirectory) || (!existing.UserCustomizedExecutable && !Directory.Exists(existing.InstallDirectory) && Directory.Exists(discovered.InstallDirectory))) && !string.IsNullOrWhiteSpace(discovered.InstallDirectory))
        {
            existing.InstallDirectory = PathNormalizer.NormalizePath(discovered.InstallDirectory);
            modified = true;
        }

        if (string.IsNullOrWhiteSpace(existing.LaunchUri) && !string.IsNullOrWhiteSpace(discovered.LaunchUri))
        {
            existing.LaunchUri = discovered.LaunchUri;
            modified = true;
        }

        // Prefer launcher-based source over folder scan / uninstall, but NEVER overwrite Manual
        int existingPriority = GetSourcePriority(existing.EffectiveSource);
        if (!string.Equals(existing.EffectiveSource, "Manual", StringComparison.OrdinalIgnoreCase) &&
            discovered.SourcePriority < existingPriority)
        {
            existing.Platform = discovered.Platform;
            existing.DiscoverySource = discovered.SourceName;
            if (!string.IsNullOrWhiteSpace(discovered.PlatformGameId))
            {
                existing.PlatformGameId = discovered.PlatformGameId;
            }
            modified = true;
        }
        else if (string.IsNullOrWhiteSpace(existing.DiscoverySource))
        {
            existing.DiscoverySource = discovered.SourceName;
            modified = true;
        }

        // Refresh stored candidate EXEs for "Switch Executable" support (without changing user choice)
        if (!existing.UserCustomizedExecutable && discovered.Candidates.Count > 1 && string.IsNullOrWhiteSpace(existing.CandidateExecutablesJson))
        {
            existing.CandidateExecutablesJson = SerializeCandidates(discovered.Candidates);
            modified = true;
        }

        return modified;
    }

    public async Task<IReadOnlyList<Game>> CommitReviewedGamesAsync(
        IEnumerable<DiscoveredGame> approvedGames,
        CancellationToken cancellationToken = default)
    {
        var committed = new List<Game>();

        foreach (var item in approvedGames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var existing = await _repository.FindMatchingGameAsync(
                item.Platform,
                item.PlatformGameId,
                item.PrimaryExecutablePath,
                item.InstallDirectory,
                cancellationToken).ConfigureAwait(false);

            if (existing is not null) continue;

            var game = CreateGameFromDiscovered(item);
            game.NeedsAttention = false;
            game.AttentionReason = null;
            committed.Add(game);
        }

        if (committed.Count > 0)
        {
            await _repository.UpsertGamesAsync(committed, cancellationToken).ConfigureAwait(false);
        }

        return committed;
    }

    private static Game CreateGameFromDiscovered(DiscoveredGame discovered)
    {
        bool needsAttention = discovered.Confidence == DetectionConfidence.NeedsReview;

        return new Game
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = discovered.Title.Trim(),
            Platform = discovered.Platform,
            PlatformGameId = discovered.PlatformGameId,
            DiscoverySource = discovered.SourceName,
            InstallDirectory = PathNormalizer.NormalizePath(discovered.InstallDirectory),
            ExecutablePath = PathNormalizer.NormalizePath(discovered.PrimaryExecutablePath),
            LaunchMethod = discovered.RecommendedLaunchMethod,
            LaunchUri = discovered.LaunchUri,
            LaunchArguments = discovered.LaunchArguments,
            IsInstalled = discovered.IsInstalled,
            NeedsAttention = needsAttention,
            AttentionReason = needsAttention ? discovered.ReviewReason : null,
            CandidateExecutablesJson = discovered.Candidates.Count > 0 ? SerializeCandidates(discovered.Candidates) : null,
            AddedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
    }

    private static string SerializeCandidates(List<ExecutableCandidate> candidates)
    {
        var compact = candidates.Take(10).Select(static c => new ExecutableCandidate
        {
            FullPath = c.FullPath,
            RelativePath = c.RelativePath,
            FileName = c.FileName,
            FileSizeBytes = c.FileSizeBytes,
            ProductName = c.ProductName,
            Score = c.Score,
            IsLikelyLauncherOrUtility = c.IsLikelyLauncherOrUtility
        }).ToList();

        return JsonSerializer.Serialize(compact);
    }

    private static int GetSourcePriority(string source) => source.ToLowerInvariant() switch
    {
        "steam" => 10,
        "epic" or "epic games" => 20,
        "gog" => 30,
        "ea" or "ea app" => 40,
        "ubisoft" => 50,
        "xbox" => 60,
        "battle.net" or "rockstar" => 70,
        "uninstall registry" => 90,
        "folder scan" => 100,
        "manual" => 5,
        _ => 110
    };
}
