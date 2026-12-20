using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Converters;
using GameShelf.App.Services;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using GameShelf.Core.Services.PlaytimeImport;
using GameShelf.Core.Utilities;

namespace GameShelf.App.ViewModels;

public sealed partial class MainViewModel
{
    // ==================== v1.6.5 PLAYTIME IMPORT & MANUAL OVERRIDE ====================

    private async Task RunStartupPlaytimeImportProbeAndRefreshAsync()
    {
        try
        {
            var settings = _settingsService.Current;
            var probes = await _playtimeImportService.ProbeAllSourcesAsync(settings);
            await DispatchAsync(() => Settings.ApplyPlaytimeSourceProbes(probes));

            // One-time friendly prompt after updating to v1.6.5 if at least one source found matching playtime
            if (!settings.HasSeenPlaytimeImportPrompt)
            {
                bool hasMatch = probes.Any(static p => p.IsFound && p.MatchedGameCount > 0);
                if (hasMatch)
                {
                    await DispatchAsync(() => ShowPlaytimeImportPrompt = true);
                }
            }
            else if (settings.ImportSteamEnabled || settings.ImportGogGalaxyEnabled)
            {
                // Incremental silent background refresh on app start (subtle "Updated" text only in Settings, never a popup)
                var refreshResult = await _playtimeImportService.RefreshLiveSourcesAsync(settings);
                await HandleLiveRefreshResultAsync(refreshResult);
            }
        }
        catch (Exception ex)
        {
            _discoveryLogger.LogError("PlaytimeImport", "Startup playtime probe/refresh failed", ex);
        }
    }

    private async Task HandleLiveRefreshResultAsync(PlaytimeImportApplyResult result)
    {
        if (result.UpdatedGamesCount > 0)
        {
            await DispatchAsync(async () =>
            {
                await RefreshGamesPlaytimeInPlaceAsync();
                Settings.MarkPlaytimeImportUpdated($"Updated · {DateTime.Now:t}");
            });
        }
        else if (result.Warnings.Count == 0)
        {
            await DispatchAsync(() => Settings.MarkPlaytimeImportUpdated($"Updated · {DateTime.Now:t}"));
        }
    }

    private void SchedulePostExitLiveSourceRefresh(Game closedGame)
    {
        var settings = _settingsService.Current;
        bool shouldSyncSteam = closedGame.Platform == GamePlatform.Steam && settings.ImportSteamEnabled;
        bool shouldSyncGog = closedGame.Platform == GamePlatform.Gog && settings.ImportGogGalaxyEnabled;
        if (!shouldSyncSteam && !shouldSyncGog) return;

        SafeCancelAndDispose(ref _postExitSyncCts);
        var cts = new CancellationTokenSource();
        _postExitSyncCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                // Steam syncs playtime to localconfig.vdf shortly after exit; re-read after 60 seconds
                await Task.Delay(TimeSpan.FromSeconds(60), cts.Token).ConfigureAwait(false);
                var result = await _playtimeImportService.RefreshLiveSourcesAsync(
                    _settingsService.Current,
                    onlyGameId: closedGame.Id,
                    cancellationToken: cts.Token).ConfigureAwait(false);
                await HandleLiveRefreshResultAsync(result).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _discoveryLogger.LogError("PlaytimeImport", "Delayed post-exit playtime sync failed", ex);
            }
        });
    }

    public async Task RefreshPlaytimeSourcesAsync()
    {
        await DispatchAsync(() => Settings.IsPlaytimeImportBusy = true);
        try
        {
            var probes = await _playtimeImportService.ProbeAllSourcesAsync(_settingsService.Current);
            await DispatchAsync(() => Settings.ApplyPlaytimeSourceProbes(probes));
        }
        finally
        {
            await DispatchAsync(() => Settings.IsPlaytimeImportBusy = false);
        }
    }

    [RelayCommand]
    public async Task PreviewPlaytimeImportAsync()
    {
        if (Settings.IsPlaytimeImportBusy) return;
        await DispatchAsync(() => Settings.IsPlaytimeImportBusy = true);
        try
        {
            var initialPreview = await _playtimeImportService.BuildPreviewAsync(
                _settingsService.Current,
                strategy: PlaytimeConflictStrategy.KeepHigher,
                replaceManualValues: false);

            await DispatchAsync(() => Settings.ApplyPlaytimeSourceProbes(initialPreview.Sources));

            PlaytimeImportPreview? confirmed = null;
            await DispatchAsync(() =>
            {
                confirmed = _dialogService.ShowPlaytimeImportPreviewDialog(
                    initialPreview,
                    (strategy, replaceManual) => _playtimeImportService.BuildPreviewAsync(
                        _settingsService.Current,
                        strategy,
                        replaceManual));
            });

            if (confirmed is null) return;

            var applyResult = await _playtimeImportService.ApplyPreviewAsync(confirmed);
            await MarkPlaytimeImportPromptSeenAsync();
            await DispatchAsync(async () =>
            {
                await RefreshGamesPlaytimeInPlaceAsync();
                Settings.MarkPlaytimeImportUpdated($"Updated · {DateTime.Now:t}");
                ShowToast(applyResult.UpdatedGamesCount > 0
                    ? $"Imported playtime for {applyResult.UpdatedGamesCount} {(applyResult.UpdatedGamesCount == 1 ? "game" : "games")}"
                    : "Playtime is already up to date");
            });
        }
        finally
        {
            await DispatchAsync(() => Settings.IsPlaytimeImportBusy = false);
        }
    }

    [RelayCommand]
    public async Task ImportPlaytimeNowAsync()
    {
        if (Settings.IsPlaytimeImportBusy) return;
        await DispatchAsync(() => Settings.IsPlaytimeImportBusy = true);
        try
        {
            var preview = await _playtimeImportService.BuildPreviewAsync(
                _settingsService.Current,
                strategy: PlaytimeConflictStrategy.KeepHigher,
                replaceManualValues: false);

            await DispatchAsync(() => Settings.ApplyPlaytimeSourceProbes(preview.Sources));

            var applyResult = await _playtimeImportService.ApplyPreviewAsync(preview);
            await MarkPlaytimeImportPromptSeenAsync();
            await DispatchAsync(async () =>
            {
                await RefreshGamesPlaytimeInPlaceAsync();
                Settings.MarkPlaytimeImportUpdated($"Updated · {DateTime.Now:t}");
                ShowToast(applyResult.UpdatedGamesCount > 0
                    ? $"Imported playtime for {applyResult.UpdatedGamesCount} {(applyResult.UpdatedGamesCount == 1 ? "game" : "games")}"
                    : (preview.Warnings.Count > 0 ? preview.Warnings[0] : "Playtime is already up to date"));
            });
        }
        finally
        {
            await DispatchAsync(() => Settings.IsPlaytimeImportBusy = false);
        }
    }

    [RelayCommand]
    private async Task ReviewPlaytimeImportPromptAsync()
    {
        await MarkPlaytimeImportPromptSeenAsync();
        await PreviewPlaytimeImportAsync();
    }

    [RelayCommand]
    private async Task DismissPlaytimeImportPromptAsync()
    {
        await MarkPlaytimeImportPromptSeenAsync();
    }

    private async Task MarkPlaytimeImportPromptSeenAsync()
    {
        await DispatchAsync(() => ShowPlaytimeImportPrompt = false);
        if (!_settingsService.Current.HasSeenPlaytimeImportPrompt)
        {
            _settingsService.Current.HasSeenPlaytimeImportPrompt = true;
            await _settingsService.SaveAsync(_settingsService.Current);
        }
    }

    [RelayCommand]
    private async Task SetGamePlaytimeAsync(GameCardViewModel? card)
    {
        var target = card ?? SelectedGame;
        if (target is null) return;

        var dialogResult = _dialogService.ShowSetPlaytimeDialog(target.Model);
        if (dialogResult is null) return;

        if (dialogResult.IsResetToAutomatic)
        {
            await _playtimeImportService.ResetManualPlaytimeAndRefreshAsync(target.Id, _settingsService.Current);
            await RefreshGamesPlaytimeInPlaceAsync();
            ShowToast($"Reset playtime for {target.Title} to automatic");
        }
        else
        {
            await _repository.SetManualPlaytimeAsync(
                target.Id,
                dialogResult.TotalSeconds,
                dialogResult.LastPlayedUtc,
                dialogResult.UpdateLastPlayed);
            await RefreshGamesPlaytimeInPlaceAsync();
            ShowToast($"Updated playtime for {target.Title}");
        }
    }

    private async Task RefreshGamesPlaytimeInPlaceAsync()
    {
        var latestGames = await _repository.GetAllGamesAsync();
        foreach (var latest in latestGames)
        {
            if (_gamesById.TryGetValue(latest.Id, out var vm))
            {
                vm.UpdateFrom(latest);
            }
        }

        await ReloadCachedSessionsInternalAsync();
        UpdateCountersAndHomeSections();
        RefreshPlayBudgetProgress();
        RebuildCollectionChips();
        RebuildPinnedHomeCollections();
        RebuildQuickLaunchIndex();
        if (SelectedSortOption.Value is GameSortOption.RecentlyPlayed or GameSortOption.MostPlayed)
        {
            ApplyFilterAndSort();
        }
        if (SelectedGame is not null && _gamesById.TryGetValue(SelectedGame.Id, out var sel))
        {
            await RefreshSelectedGamePlaytimeAsync(sel);
        }
        if (IsStatsView)
        {
            await Stats.RefreshAsync();
        }
    }

    private void OnExternalGameStarted(object? sender, string gameId)
    {
        _ = DispatchAsync(() =>
        {
            _themeAudioService.StopAndClose();
            if (_gamesById.TryGetValue(gameId, out var vm))
            {
                vm.IsRunning = true;
                _runningGameStartedUtc[gameId] = DateTime.UtcNow;
                if (_settingsService.Current.EnableSessionHealthPulse)
                {
                    _sessionHealthMonitor.StartMonitoring(vm.Model, sessionId: null);
                }
                _ = _discordRpcService.SetPlayingAsync(vm.Model, _settingsService.Current, DateTime.UtcNow);
                ActiveGameChangedForCompanion?.Invoke(this, vm);
            }
        });
    }

    private void OnExternalGameEnded(object? sender, GameSessionEndedEventArgs e)
    {
        _ = DispatchAsync(async () =>
        {
            _runningGameStartedUtc.Remove(e.GameId);
            var healthSummary = _sessionHealthMonitor.StopMonitoring(e.GameId);
            if (healthSummary is { HasSamples: true } && e.WasRecorded && !string.IsNullOrWhiteSpace(e.SessionId))
            {
                try
                {
                    await _repository.UpdatePlaySessionHealthAsync(
                        e.SessionId,
                        healthSummary.PeakGameRamBytes,
                        healthSummary.AvgGameRamBytes,
                        healthSummary.PeakSystemRamPercent,
                        healthSummary.HadMemoryPressure);
                }
                catch { }
            }

            if (_gamesById.TryGetValue(e.GameId, out var vm))
            {
                vm.IsRunning = false;
                if (_launcherService.GetRunningGameIds().Count == 0 && _externalGameTracker.GetExternallyTrackedGameIds().Count == 0)
                {
                    _ = _discordRpcService.ClearAndDisconnectAsync();
                }
                var latest = await _repository.GetByIdAsync(e.GameId);
                if (latest is not null)
                {
                    vm.UpdateFrom(latest);
                    await ReloadCachedSessionsInternalAsync();
                    UpdateCountersAndHomeSections();
                    RefreshPlayBudgetProgress();
                    RebuildCollectionChips();
                    RebuildPinnedHomeCollections();
                    RebuildQuickLaunchIndex();
                    if (SelectedSortOption.Value is GameSortOption.RecentlyPlayed or GameSortOption.MostPlayed)
                    {
                        ApplyFilterAndSort();
                    }
                    if (SelectedGame?.Id == e.GameId)
                    {
                        await RefreshSelectedGamePlaytimeAsync(vm);
                    }
                    if (IsStatsView)
                    {
                        await Stats.RefreshAsync();
                    }

                    // Do NOT show "Where did you stop?" for external sessions unless user enabled it in Settings > Advanced
                    if (_settingsService.Current.PromptResumeNoteForExternalSessions)
                    {
                        await HandleSessionEndedForResumeNoteAsync(e);
                    }

                    SchedulePostExitLiveSourceRefresh(latest);
                }
            }
        });
    }

    private async Task ExportPlaytimeCsvAsync()
    {
        var dest = _dialogService.PickSaveCsvPath($"GameShelf_playtime_{DateTime.Now:yyyyMMdd}.csv");
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            var games = await _repository.GetAllGamesAsync();
            var sessions = await _repository.GetPlaySessionsAsync();
            var notes = await _repository.GetAllNotesAsync();
            await _playtimeStatsService.ExportToCsvAsync(dest, games, sessions, notes: notes);
            Settings.MaintenanceMessage = $"Exported playtime stats and notes to {dest}";
            ShowToast("Playtime stats & notes exported to CSV");
        }
        catch (Exception ex)
        {
            Settings.MaintenanceMessage = $"Export failed: {ex.Message}";
        }
    }

    public async Task ExportJournalMarkdownAsync()
    {
        var dest = _dialogService.PickSaveMarkdownPath($"GameShelf_journal_{DateTime.Now:yyyyMMdd}.md");
        if (string.IsNullOrWhiteSpace(dest)) return;

        try
        {
            var games = await _repository.GetAllGamesAsync();
            var notes = await _repository.GetAllNotesAsync();
            int count = await _notesService.ExportJournalToMarkdownAsync(dest, games, notes);
            Settings.MaintenanceMessage = $"Exported {count} {(count == 1 ? "note" : "notes")} to {dest}";
            ShowToast($"Exported {count} journal {(count == 1 ? "note" : "notes")} to Markdown");
        }
        catch (Exception ex)
        {
            Settings.MaintenanceMessage = $"Journal export failed: {ex.Message}";
        }
    }
}
