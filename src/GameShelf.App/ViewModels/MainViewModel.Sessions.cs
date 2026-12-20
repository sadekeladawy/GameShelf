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
    private void OnGameStarted(object? sender, string gameId)
    {
        _ = DispatchAsync(() =>
        {
            _themeAudioService.StopAndClose();
            if (_gamesById.TryGetValue(gameId, out var vm))
            {
                vm.IsStarting = false;
                _closedBySweep.Remove(gameId);
                if (_waitingToHide.Remove(gameId) && _windowTrayService != null)
                    _ = _windowTrayService.HideForGameAsync(_settingsService.Current.EnableAnimations);
                vm.IsRunning = true;
                _runningGameStartedUtc[gameId] = DateTime.UtcNow;
                if (_settingsService.Current.EnableSessionHealthPulse)
                {
                    _sessionHealthMonitor.StartMonitoring(vm.Model, sessionId: null);
                }
                _ = _discordRpcService.SetPlayingAsync(vm.Model, _settingsService.Current, DateTime.UtcNow);
                ActiveGameChangedForCompanion?.Invoke(this, vm);
            }
            RunningStateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnGameEnded(object? sender, GameSessionEndedEventArgs e)
    {
        _ = DispatchAsync(async () =>
        {
            try { await _ritualService.ExecutePostExitRitualAsync(e.GameId); }
            catch (Exception ex)
            {
                _discoveryLogger.LogError("Ritual", "Restoring settings after game exit", ex);
                ShowToast("GameShelf could not restore all session settings. Check the log.", 10000);
            }
            if (e.LaunchTimedOut)
            {
                _waitingToHide.Remove(e.GameId);
                _windowTrayService?.RestoreFromTray();
                if (_gamesById.TryGetValue(e.GameId, out var failed))
                {
                    failed.IsStarting = false;
                    SelectedGame = failed;
                    DetailsTab = 3;
                    var message = "No game process was detected. Check the launcher, retry Play or choose an executable under Launch.";
                    if (_closedBySweep.Remove(e.GameId, out var apps)) message += " Closed by Focus Sweep: " + apps;
                    failed.LaunchFeedback = message;
                    ShowToast(message, 14000);
                }
                return;
            }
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
                catch (Exception ex) { _discoveryLogger.LogError("Session", "Recording session health", ex); }
            }

            if (_gamesById.TryGetValue(e.GameId, out var vm))
            {
                vm.IsRunning = false;
                if (!IsAnyGameRunning)
                {
                    _ = _discordRpcService.ClearAndDisconnectAsync();
                }
                RunningStateChanged?.Invoke(this, EventArgs.Empty);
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

                    if (_settingsService.Current.EnableAutoSaveSnapshots && !string.IsNullOrWhiteSpace(latest.SaveFolderPath))
                    {
                        try
                        {
                            var snapRes = await _saveVaultService.CreateSnapshotAsync(latest, _settingsService.Current, sessionId: e.SessionId);
                            if (!snapRes.Created && !snapRes.SkippedUnchanged)
                            {
                                vm.BackupLabel = snapRes.Message ?? "Backup failed";
                                _discoveryLogger.LogInfo("SaveVault", vm.BackupLabel);
                                ShowToast(vm.BackupLabel, 10000);
                            }
                            if (snapRes.Snapshot is not null && !string.IsNullOrWhiteSpace(e.SessionId))
                            {
                                _sessionSaveSnapshotMap[e.SessionId] = snapRes.Snapshot.Id;
                            }
                            if (SelectedGame?.Id == e.GameId)
                            {
                                await RefreshSelectedGameSaveVaultAsync(vm);
                            }
                        }
                        catch (Exception ex)
                        {
                            _discoveryLogger.LogError("SaveVault", "Automatic backup failed", ex);
                            vm.BackupLabel = "Automatic backup failed";
                            ShowToast(vm.BackupLabel + " for " + vm.Title, 10000);
                        }
                    }

                    // v1.6.0 / v2.1.0 Crash Doctor read-only post-exit check with Session Health Pulse context
                    var diagnosed = await _crashDoctorService.DiagnoseSessionExitAsync(latest, e, _settingsService.Current, sessionHealth: healthSummary);
                    if (diagnosed.HasValue)
                    {
                        CrashDoctorCard.Show(latest, diagnosed.Value.Report, diagnosed.Value.Details);
                        if (SelectedGame?.Id == e.GameId)
                        {
                            await RefreshSelectedGameCrashReportsAsync(vm);
                        }
                    }
                    else
                    {
                        await HandleSessionEndedForResumeNoteAsync(e);
                    }

                    // v1.6.5 Re-read Steam / GOG playtime 60s after closing a launched game
                    SchedulePostExitLiveSourceRefresh(latest);
                }
            }
        });
    }
}
