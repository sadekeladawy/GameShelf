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
    [RelayCommand]
    private Task PlayGameAsync(GameCardViewModel? target) =>
        PlayGameWithSourceAsync(target, LaunchSource.MainWindow, "Library card");

    [RelayCommand]
    private Task PlayHeroGameAsync(GameCardViewModel? target) =>
        PlayGameWithSourceAsync(target ?? HeroGame, LaunchSource.MainWindow, "Hero card");

    [RelayCommand]
    private Task PlayDetailsGameAsync(GameCardViewModel? target) =>
        PlayGameWithSourceAsync(target ?? SelectedGame, LaunchSource.MainWindow, "Details panel");

    public static (bool ShouldHide, string Reason) EvaluateHideToTrayDecision(Game game, AppSettings settings)
    {
        return game.HideOnLaunchOverride switch
        {
            HideOnLaunchOverride.Never => (false, "per-game override: Never"),
            HideOnLaunchOverride.Always => (true, "per-game override: Always"),
            _ => settings.HideToTrayOnGameLaunch
                ? (true, "global setting ON")
                : (false, "global setting OFF")
        };
    }

    public async Task<LaunchResult> PlayGameWithSourceAsync(
        GameCardViewModel? target,
        LaunchSource launchSource,
        string? triggerPath = null)
    {
        var card = target ?? SelectedGame;
        if (card is null) return LaunchResult.Fail("No game selected.");

        string pathLabel = !string.IsNullOrWhiteSpace(triggerPath)
            ? triggerPath
            : launchSource switch
            {
                LaunchSource.QuickLaunch => "Quick launch",
                LaunchSource.TrayMenu => "Tray menu",
                _ => "Main window"
            };

        if (GameLauncherService.ResolveLaunchMethod(card.Model, _settingsService.Current) == LaunchMethod.PlatformUri &&
            (!Uri.TryCreate(card.Model.LaunchUri, UriKind.Absolute, out var link) || link.IsFile))
        {
            ShowToast("Invalid store link. Choose a different launch option.");
            return LaunchResult.Fail("Invalid store link.");
        }
        if (!_starting.Add(card.Id)) return LaunchResult.Fail("Launch in progress.", alreadyRunning: true);
        try
        {
            if (BusyGame(card.Id))
            {
                ShowToast("Already starting or playing " + card.Title);
                return LaunchResult.Fail("Already starting or running.", alreadyRunning: true);
            }
            var method = GameLauncherService.ResolveLaunchMethod(card.Model, _settingsService.Current);
            bool missingInstall = method == LaunchMethod.PlatformUri &&
                !string.IsNullOrWhiteSpace(card.InstallDirectory) && !Directory.Exists(card.InstallDirectory);
            if ((method == LaunchMethod.DirectExecutable || missingInstall) && !File.Exists(card.Model.ExecutablePath))
            {
                var failure = LaunchResult.Fail($"Executable not found for {card.Title}", missingExecutable: true);
                RecordLaunchDebugLog(card.Title, pathLabel, false, false, "launch failed: missing executable");
                if (_dialogService.ShowConfirmDialog("Executable not found", "Choose a new executable for " + card.Title + "?", "Locate executable", false))
                    await LocateExecutableAsync(card);
                return failure;
            }
            if (IsSaveVaultBusy) return LaunchResult.Fail("Wait for Save Vault to finish.");
            if (IsModsBusy)
            {
                ShowToast("Wait for the mod change to finish, then play");
                return LaunchResult.Fail("Wait for the mod change to finish.");
            }
            return await LaunchPreparedAsync(card, launchSource, pathLabel);
        }
        finally { _starting.Remove(card.Id); }
    }

    [RelayCommand]
    private void OpenStoreLibrary(GameCardViewModel? card)
    {
        var uri = card?.Platform switch
        {
            GamePlatform.Steam => "steam://open/library",
            GamePlatform.Epic => "com.epicgames.launcher://library",
            _ => null
        };
        if (uri is null) return;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { ShowToast("Could not open the launcher. " + ex.Message, 9000); }
    }

    private readonly HashSet<string> _starting = new(StringComparer.OrdinalIgnoreCase);
    public bool HasPendingLaunch => _starting.Count > 0 || _allGames.Any(g => _launcherService.IsLaunchPending(g.Id));
    private bool BusyGame(string id) => _launcherService.IsGameRunning(id) || _launcherService.IsLaunchPending(id)
        || _externalGameTracker.IsGameTrackedExternally(id);
    private readonly HashSet<string> _waitingToHide = new();
    private readonly Dictionary<string, string> _closedBySweep = new();
    private async Task<LaunchResult> LaunchPreparedAsync(GameCardViewModel card, LaunchSource launchSource, string pathLabel)
    {
        card.LaunchFeedback = "";
        // Immediately stop any theme audio before launching a game
        _themeAudioService.StopAndClose();

        // Quick Launch overlay must always close BEFORE launch without bringing MainWindow forward.
        if (launchSource == LaunchSource.QuickLaunch)
        {
            _windowTrayService?.CloseQuickLaunchOverlayWithoutActivatingMain();
        }

        // v2.0.0 Optional Pre-Launch Save Vault Snapshot & Game Day Ritual
        if (_settingsService.Current.SaveVaultSnapshotPreLaunch && !string.IsNullOrWhiteSpace(card.SaveFolderPath))
        {
            var snap = await _saveVaultService.CreateSnapshotAsync(card.Model, _settingsService.Current, label: "Pre-launch snapshot");
            if (!snap.Created && !snap.SkippedUnchanged && !_dialogService.ShowConfirmDialog("Backup failed",
                snap.Message + "\nPlay without this backup?", "Play anyway", true))
                return LaunchResult.Fail("Cancelled after backup failure.", wasUserCancelled: true);
        }

        PreLaunchRitualResult ritualResult = new(false, null, false);
        try
        {
            ritualResult = await _ritualService.ExecutePreLaunchRitualAsync(card.Model, _settingsService.Current);
        }
        catch (Exception ex)
        {
            _discoveryLogger.LogError("Launch", "Preparing the game", ex);
            try { await _ritualService.ExecutePostExitRitualAsync(card.Id); }
            catch (Exception rollback) { _discoveryLogger.LogError("Launch", "Recovering settings", rollback); }
            ShowToast("Could not prepare the game. Check launch settings.", 8000);
            return LaunchResult.Fail(ex.Message);
        }
        bool ritualApplied = ritualResult.RitualApplied;
        if (ritualResult.SweepResult is { ClosedAppCount: > 0 } closed)
            _closedBySweep[card.Id] = string.Join(", ", closed.ClosedAppNames);

        LaunchResult result;
        try
        {
            result = await _launcherService.LaunchAsync(card.Model, _settingsService.Current, launchSource);
        }
        catch (Exception ex)
        {
            result = LaunchResult.Fail($"Unexpected launch error: {ex.Message}", win32ErrorCode: ex.HResult);
        }

        if (!result.Success)
        {
            if (_closedBySweep.Remove(card.Id, out var closedApps))
                ShowToast("Game did not start. Focus Sweep closed " + closedApps, 10000);
            if (ritualApplied)
            {
                try { await _ritualService.ExecutePostExitRitualAsync(card.Id); }
                catch (Exception ex)
                {
                    _discoveryLogger.LogError("Ritual", "Restoring settings after failed launch", ex);
                    ShowToast("Could not restore session settings. Check the log.", 10000);
                }
            }
            string failReason = result.MissingExecutable
                ? "launch failed: missing executable"
                : result.AlreadyRunning
                    ? "launch skipped: already running"
                    : result.WasUserCancelled
                        ? "launch cancelled by user"
                        : $"launch failed: {SanitizeLogReason(result.ErrorMessage)}";

            RecordLaunchDebugLog(card.Title, pathLabel, succeeded: false, hideExecuted: false, hideReason: failReason);

            // Crash Doctor: diagnose launch failures (missing file, elevation required, Win32 error) read-only
            if (!result.AlreadyRunning && !result.WasUserCancelled &&
                _settingsService.Current.EnableCrashDoctor && !card.SuppressCrashDoctor)
            {
                var diagnosed = await _crashDoctorService.DiagnoseLaunchFailureAsync(card.Model, result, _settingsService.Current);
                if (diagnosed.HasValue)
                {
                    CrashDoctorCard.Show(card.Model, diagnosed.Value.Report, diagnosed.Value.Details);
                    if (SelectedGame?.Id == card.Id)
                    {
                        await RefreshSelectedGameCrashReportsAsync(card);
                    }
                    return result;
                }
            }

            if (result.MissingExecutable)
            {
                bool locate = _dialogService.ShowConfirmDialog(
                    "Executable Not Found",
                    $"{result.ErrorMessage}\n\nWould you like to locate the game executable now?",
                    "Locate Executable",
                    isDanger: false);

                if (locate) await LocateExecutableAsync(card);
            }
            else if (!result.WasUserCancelled)
            {
                _dialogService.ShowAlertDialog("Unable to Launch Game", result.ErrorMessage ?? "Unknown launch error.");
            }

            return result;
        }

        // A store handoff waits for a confirmed game process before hiding.
        var (shouldHide, reason) = EvaluateHideToTrayDecision(card.Model, _settingsService.Current);
        bool hideExecuted = false;
        string hideReason = reason;

        if (result.LaunchedViaUri && _launcherService.IsLaunchPending(card.Id))
        {
            if (shouldHide) _waitingToHide.Add(card.Id);
            else RecordLaunchDebugLog(card.Title, pathLabel, true, false, reason);
            card.IsStarting = true;
            ShowToast($"Waiting for {card.PlatformLabel} to start {card.Title}…", 10000);
            if (shouldHide) RecordLaunchDebugLog(card.Title, pathLabel, true, false, "waiting for game process");
            return result;
        }
        _closedBySweep.Remove(card.Id);
        if (shouldHide)
        {
            if (_windowTrayService is not null)
            {
                hideExecuted = await _windowTrayService.HideForGameAsync(animate: _settingsService.Current.EnableAnimations);
                if (!hideExecuted)
                {
                    hideReason = "window unavailable or restored during fade";
                }
            }
            else
            {
                hideReason = "window tray service not attached";
            }
        }

        RecordLaunchDebugLog(card.Title, pathLabel, succeeded: true, hideExecuted: hideExecuted, hideReason: hideReason);

        // v2.2.0 Quiet non-intrusive Focus Sweep launch feedback (respecting Quiet Mode)
        if (ritualResult.SweepResult is { ClosedAppCount: > 0 } sweep &&
            !ritualResult.QuietModeActive &&
            !_ritualService.IsQuietModeActive)
        {
            ShowToast($"Focus Sweep: Closed {sweep.ClosedAppCount} {(sweep.ClosedAppCount == 1 ? "app" : "apps")} · Freed ~{GameFormatting.FormatBytes(sweep.EstimatedRamFreedBytes)} RAM");
        }

        var updated = await _repository.GetByIdAsync(card.Id);
        if (updated is not null)
        {
            card.UpdateFrom(updated);
            UpdateCountersAndHomeSections();
            RebuildQuickLaunchIndex();
        }

        return result;
    }

    private void RecordLaunchDebugLog(string gameTitle, string pathLabel, bool succeeded, bool hideExecuted, string hideReason)
    {
        string resultToken = succeeded ? "success" : "fail";
        string hideToken = hideExecuted ? "executed" : "skipped";
        string line = $"Launch requested: {gameTitle} via {pathLabel} | result: {resultToken} | hide-to-tray: {hideToken} ({hideReason})";

        _recentLaunchLogs.Add(line);
        if (_recentLaunchLogs.Count > 200)
        {
            _recentLaunchLogs.RemoveAt(0);
        }

        _discoveryLogger.LogInfo("Launch", line);
        Debug.WriteLine(line);
        Trace.WriteLine(line);
    }

    private static string SanitizeLogReason(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "unknown error";
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > 120 ? single[..120] + "…" : single;
    }

    public async Task SetGameHideOnLaunchOverrideAsync(GameCardViewModel? card, HideOnLaunchOverride mode)
    {
        if (card is null) return;
        await _repository.SetGameHideOnLaunchOverrideAsync(card.Id, mode);
        card.Model.HideOnLaunchOverride = mode;
        card.HideOnLaunchOverride = mode;

        if (SelectedGame?.Id == card.Id)
        {
            SyncSelectedGameHideOverrideOption(card);
        }
    }

    private void SyncSelectedGameHideOverrideOption(GameCardViewModel? card)
    {
        _isSyncingHideOverrideOption = true;
        try
        {
            var mode = card?.HideOnLaunchOverride ?? HideOnLaunchOverride.Default;
            SelectedGameHideOnLaunchOption = HideOnLaunchOverrideOptions.FirstOrDefault(o => o.Value == mode)
                ?? HideOnLaunchOverrideOptions[0];
        }
        finally
        {
            _isSyncingHideOverrideOption = false;
        }
    }

    partial void OnSelectedGameHideOnLaunchOptionChanged(NamedOption<HideOnLaunchOverride>? value)
    {
        if (_isSyncingHideOverrideOption || value is null || SelectedGame is null) return;
        if (SelectedGame.HideOnLaunchOverride == value.Value) return;
        _ = SetGameHideOnLaunchOverrideAsync(SelectedGame, value.Value);
    }
}
