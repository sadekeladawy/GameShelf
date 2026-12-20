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
    // ==================== v1.6.0 / v1.6.4 "I HAVE TIME", PLAY BUDGET & CRASH DOCTOR ====================

    [RelayCommand]
    private void ToggleHomeHaveTimePreset(object? minutesArg)
    {
        int mins = 40;
        if (minutesArg is int i) mins = i;
        else if (minutesArg is string s && int.TryParse(s, out int p)) mins = p;
        mins = Math.Clamp(mins, 5, 600);

        // Clicking the currently active chip collapses the result strip
        if (FitMyTime.IsHomeStripOpen &&
            !FitMyTime.IsSurpriseHighlightMode &&
            !FitMyTime.IsCustomMode &&
            FitMyTime.SelectedMinutes == mins)
        {
            FitMyTime.CollapseHomeStrip();
            return;
        }

        FitMyTime.IsHomeCustomInputVisible = false;
        FitMyTime.IsCustomMode = false;
        FitMyTime.IsSurpriseHighlightMode = false;
        FitMyTime.SelectedMinutes = mins;
        FitMyTime.LastDurationMinutes = mins;
        RefreshFitMyTimeSuggestions();
        FitMyTime.IsHomeStripOpen = true;
    }

    [RelayCommand]
    private void ToggleHomeHaveTimeCustom()
    {
        if (FitMyTime.IsHomeCustomInputVisible)
        {
            FitMyTime.IsHomeCustomInputVisible = false;
            if (FitMyTime.IsHomeStripOpen && FitMyTime.IsCustomMode)
            {
                FitMyTime.CollapseHomeStrip();
            }
            return;
        }

        FitMyTime.IsHomeCustomInputVisible = true;
        FitMyTime.CustomMinutesText = string.Empty;
    }

    [RelayCommand]
    private void ApplyHomeHaveTimeCustom()
    {
        if (FitMyTimeService.TryParseSingleOverrideMinutes(FitMyTime.CustomMinutesText, out int parsed))
        {
            FitMyTime.IsCustomMode = true;
            FitMyTime.IsSurpriseHighlightMode = false;
            FitMyTime.SelectedMinutes = parsed;
            FitMyTime.LastDurationMinutes = parsed;
            RefreshFitMyTimeSuggestions();
            FitMyTime.IsHomeStripOpen = true;
        }
        else
        {
            ShowToast("Enter a duration such as 25, 25m, 1.5h, or 90 min");
        }
    }

    [RelayCommand]
    private void SurpriseMeHomeHaveTime()
    {
        int duration = FitMyTime.LastDurationMinutes > 0 ? FitMyTime.LastDurationMinutes : 40;
        FitMyTime.IsHomeCustomInputVisible = false;
        FitMyTime.SelectedMinutes = duration;
        RefreshFitMyTimeSuggestions();
        var picked = FitMyTime.PickSurprise();
        if (picked is null)
        {
            ShowToast("No games fit this selection. Try a longer time or another mood.");
            return;
        }
        FitMyTime.IsSurpriseHighlightMode = true;
        FitMyTime.IsHomeStripOpen = true;
        Ambient.SetTargetColorImmediate(picked.Game.AmbientColorHex, isDetailsBoost: false, allowAnimation: true);
    }

    [RelayCommand]
    private void CloseHomeHaveTimeStrip()
    {
        FitMyTime.CollapseHomeStrip();
    }

    [RelayCommand]
    private void OpenFitMyTime(object? presetArg = null)
    {
        if (IsHomeView && ShowFitMyTimeHomeChip && presetArg is null)
        {
            if (FitMyTime.IsHomeStripOpen)
            {
                FitMyTime.CollapseHomeStrip();
            }
            else
            {
                ToggleHomeHaveTimePreset(FitMyTime.LastDurationMinutes > 0 ? FitMyTime.LastDurationMinutes : 40);
            }
            return;
        }

        int mins = FitMyTime.SelectedMinutes > 0 ? FitMyTime.SelectedMinutes : 40;
        if (presetArg is int i && i >= 5) mins = i;
        else if (presetArg is string s && FitMyTimeService.TryParseDurationMinutes(s, out int parsed)) mins = parsed;

        FitMyTime.IsCustomMode = false;
        FitMyTime.SelectedMinutes = mins;
        RefreshFitMyTimeSuggestions();
        FitMyTime.IsOpen = true;
    }

    [RelayCommand]
    private void CloseFitMyTime()
    {
        FitMyTime.IsOpen = false;
    }

    [RelayCommand]
    private void SelectFitMyTimePreset(object? minutesArg)
    {
        int mins = 40;
        if (minutesArg is int i) mins = i;
        else if (minutesArg is string s && int.TryParse(s, out int p)) mins = p;

        FitMyTime.IsCustomMode = false;
        FitMyTime.SelectedMinutes = Math.Clamp(mins, 5, 600);
        RefreshFitMyTimeSuggestions();
    }

    [RelayCommand]
    private void ToggleFitMyTimeCustomMode()
    {
        FitMyTime.IsCustomMode = true;
        FitMyTime.CustomMinutesText = FitMyTime.SelectedMinutes.ToString();
    }

    [RelayCommand]
    private void ApplyCustomFitMinutes()
    {
        if (FitMyTimeService.TryParseSingleOverrideMinutes(FitMyTime.CustomMinutesText, out int parsed))
        {
            FitMyTime.SelectedMinutes = parsed;
            RefreshFitMyTimeSuggestions();
        }
        else
        {
            ShowToast("Enter a time between 5 and 600 minutes (e.g. 25m or 1.5h)");
        }
    }

    [RelayCommand]
    private void SurpriseMeFitMyTime()
    {
        var picked = FitMyTime.PickSurprise();
        if (picked is not null)
        {
            Ambient.SetTargetColorImmediate(picked.Game.AmbientColorHex, isDetailsBoost: false, allowAnimation: true);
        }
    }

    [RelayCommand]
    private void SelectFitMyTimeMood(object? moodArg)
    {
        GameMood mood = GameMood.Any;
        if (moodArg is GameMood m) mood = m;
        else if (moodArg is string s && Enum.TryParse<GameMood>(s, ignoreCase: true, out var parsed)) mood = parsed;

        FitMyTime.SelectedMood = FitMyTime.SelectedMood == mood && mood != GameMood.Any
            ? GameMood.Any
            : mood;
        FitMyTime.IsSurpriseHighlightMode = false;
        RefreshFitMyTimeSuggestions();
    }

    [RelayCommand]
    private void OpenDecisionRoulette()
    {
        int duration = FitMyTime.SelectedMinutes > 0 ? FitMyTime.SelectedMinutes : 40;
        FitMyTime.SelectedMinutes = duration;
        RefreshFitMyTimeSuggestions();

        var shortlisted = FitMyTime.Suggestions.Select(static s => s.Suggestion).Take(6).ToList();
        if (shortlisted.Count == 0)
        {
            ShowToast("Add or install games to spin Decision roulette");
            return;
        }

        FitMyTime.IsOpen = false;
        DecisionRoulette.OpenWithCandidates(shortlisted, duration, FitMyTime.SelectedMood);
    }

    [RelayCommand]
    private void SpinDecisionRouletteAgain()
    {
        DecisionRoulette.RequestSpin();
    }

    [RelayCommand]
    private void CloseDecisionRoulette()
    {
        DecisionRoulette.Close();
    }

    [RelayCommand]
    private async Task PlayDecisionRouletteWinnerAsync()
    {
        var winner = DecisionRoulette.Winner;
        if (winner is null) return;
        DecisionRoulette.Close();
        FitMyTime.IsOpen = false;
        FitMyTime.CollapseHomeStrip();
        await PlayGameByIdAsync(winner.GameId, LaunchSource.MainWindow, "Decision roulette");
    }

    [RelayCommand]
    private async Task ToggleSelectedGameMoodTagAsync(object? moodArg)
    {
        var card = SelectedGame;
        if (card is null) return;

        GameMood mood = GameMood.Any;
        if (moodArg is GameMood m) mood = m;
        else if (moodArg is string s && Enum.TryParse<GameMood>(s, ignoreCase: true, out var parsed)) mood = parsed;
        if (mood == GameMood.Any) return;

        var set = FitMyTimeService.ParseManualMoodTags(card.ManualMoodTagsJson);
        if (!set.Add(mood))
        {
            set.Remove(mood);
        }

        string? json = FitMyTimeService.SerializeManualMoodTags(set);
        await _repository.SetGameManualMoodTagsAsync(card.Id, json);
        card.Model.ManualMoodTagsJson = json;
        card.ManualMoodTagsJson = json;
        if (FitMyTime.IsOpen || FitMyTime.IsHomeStripOpen)
        {
            RefreshFitMyTimeSuggestions();
        }
    }

    [RelayCommand]
    private async Task PlayFitMyTimeGameAsync(FitMyTimeCardViewModel? item)
    {
        if (item is null) return;
        bool isSurprise = FitMyTime.IsHomeSurpriseActive || item.IsSurprisePicked;
        FitMyTime.IsOpen = false;
        FitMyTime.CollapseHomeStrip();
        await PlayGameByIdAsync(item.GameId, LaunchSource.MainWindow, isSurprise ? "Surprise me" : "I have time");
    }

    public void RefreshFitMyTimeSuggestions()
    {
        var memberships = new List<CollectionMembership>();
        foreach (var kv in _collectionToGames)
        {
            foreach (var gid in kv.Value) memberships.Add(new CollectionMembership(kv.Key, gid, DateTime.UtcNow));
        }

        var result = _fitMyTimeService.SuggestGames(
            FitMyTime.SelectedMinutes,
            _allGames.Select(static g => g.Model).ToList(),
            _cachedSessions,
            memberships,
            _latestNotesByGame,
            _settingsService.Current,
            DateTime.UtcNow,
            maxResults: 6,
            gameMetaById: _gameMetaById,
            mood: FitMyTime.SelectedMood,
            localNow: DateTime.Now);

        FitMyTime.ApplyResult(result);
    }

    [RelayCommand]
    private async Task SaveSelectedGameTypicalSessionAsync()
    {
        var card = SelectedGame;
        if (card is null) return;

        int? minVal = null;
        int? maxVal = null;

        var rawMin = (SelectedGameTypicalMinutesText ?? string.Empty).Trim();
        var rawMax = (SelectedGameTypicalMaxMinutesText ?? string.Empty).Trim();

        if (!string.IsNullOrWhiteSpace(rawMin) && string.IsNullOrWhiteSpace(rawMax))
        {
            if (FitMyTimeService.TryParseDurationOrRange(rawMin, out int lo, out int? hi))
            {
                minVal = lo;
                maxVal = hi;
            }
            else
            {
                ShowToast("Enter typical minutes (e.g. 35 or 25-45), or leave empty for auto");
                return;
            }
        }
        else if (!string.IsNullOrWhiteSpace(rawMin) || !string.IsNullOrWhiteSpace(rawMax))
        {
            if (!string.IsNullOrWhiteSpace(rawMin))
            {
                if (FitMyTimeService.TryParseSingleOverrideMinutes(rawMin, out int lo)) minVal = lo;
                else { ShowToast("Enter min minutes between 5 and 600"); return; }
            }
            if (!string.IsNullOrWhiteSpace(rawMax))
            {
                if (FitMyTimeService.TryParseSingleOverrideMinutes(rawMax, out int hi)) maxVal = hi;
                else { ShowToast("Enter max minutes between 5 and 600"); return; }
            }
            if (minVal is null && maxVal is not null)
            {
                minVal = maxVal;
                maxVal = null;
            }
            else if (minVal is not null && maxVal is not null && maxVal < minVal)
            {
                (minVal, maxVal) = (maxVal, minVal);
            }
        }

        await _repository.SetGameTypicalSessionRangeAsync(card.Id, minVal, maxVal);
        card.Model.ManualTypicalSessionMinutes = minVal;
        card.Model.ManualTypicalSessionMaxMinutes = maxVal;
        card.ManualTypicalSessionMinutes = minVal;
        card.ManualTypicalSessionMaxMinutes = maxVal;
        SelectedGameTypicalMinutesText = minVal?.ToString() ?? string.Empty;
        SelectedGameTypicalMaxMinutesText = maxVal?.ToString() ?? string.Empty;
        UpdateGameInfoCoverageSummary();
        RebuildQuickLaunchIndex();
        if (FitMyTime.IsOpen || FitMyTime.IsHomeStripOpen) RefreshFitMyTimeSuggestions();
        ShowToast(minVal.HasValue
            ? (maxVal.HasValue
                ? $"Typical session set to {SessionLengthEstimator.FormatRangeFriendly(minVal.Value, maxVal.Value)}"
                : $"Typical session set to {FitMyTimeService.FormatDurationChip(minVal.Value)}")
            : "Reset typical session length to automatic");
    }

    [RelayCommand]
    private async Task ClearSelectedGameTypicalSessionAsync()
    {
        SelectedGameTypicalMinutesText = string.Empty;
        SelectedGameTypicalMaxMinutesText = string.Empty;
        await SaveSelectedGameTypicalSessionAsync();
    }

    public void RefreshPlayBudgetProgress(DateTime? activeStartedUtc = null, long activeElapsedSec = 0)
    {
        var s = _settingsService.Current;
        if (!s.EnablePlayBudget)
        {
            HomePlayBudgetText = string.Empty;
            HomePlayBudgetFraction = 0;
            OnPropertyChanged(nameof(ShowHomePlayBudgetIndicator));
            Stats.ApplyBudgetProgress(_cachedSessions);
            return;
        }

        var progress = _playBudgetService.ComputeProgress(s, _cachedSessions, DateTime.UtcNow, activeStartedUtc, activeElapsedSec);
        HomePlayBudgetText = progress.ShortHomeText;
        HomePlayBudgetFraction = progress.WeeklyFraction;
        OnPropertyChanged(nameof(ShowHomePlayBudgetIndicator));
        Stats.ApplyBudgetProgress(_cachedSessions);
    }

    private void OnGameSessionHeartbeat(object? sender, GameSessionHeartbeatEventArgs e)
    {
        _ = HandleSessionHeartbeatForPlayBudgetAsync(e);
    }

    public async Task HandleSessionHeartbeatForPlayBudgetAsync(GameSessionHeartbeatEventArgs e, DateTime? nowOverrideUtc = null)
    {
        var s = _settingsService.Current;
        if (!s.EnablePlayBudget) return;
        if (!_gamesById.TryGetValue(e.GameId, out var card)) return;

        var reminder = await _playBudgetService.EvaluateDuringActiveSessionAsync(
            s,
            _repository,
            _cachedSessions,
            card.Model,
            e.StartedUtc,
            e.EffectiveElapsedSeconds,
            nowOverrideUtc ?? e.HeartbeatUtc);

        await DispatchAsync(() =>
        {
            RefreshPlayBudgetProgress(e.StartedUtc, e.EffectiveElapsedSeconds);
            if (reminder is null) return;

            bool isFullscreen = IsFullscreenExclusiveProvider?.Invoke() ?? GlobalHotkeyService.IsFullscreenExclusiveGameActive();
            bool isMainVisible = IsMainWindowVisibleProvider?.Invoke() ?? true;

            if (s.PlayBudgetNotificationStyle == PlayBudgetNotificationStyle.Toast && (isFullscreen || !isMainVisible))
            {
                // Never steal focus from a fullscreen game or hidden window -> corner tray toast
                TrayPlayBudgetReminderRequested?.Invoke(this, reminder);
            }
            else if (s.PlayBudgetNotificationStyle != PlayBudgetNotificationStyle.Silent)
            {
                PlayBudgetReminder.Show(reminder);
            }
        });
    }

    [RelayCommand]
    private void DismissBudgetReminder() => PlayBudgetReminder.Clear();

    [RelayCommand]
    private async Task SnoozeBudgetReminderAsync()
    {
        await _playBudgetService.SnoozeAsync(_settingsService, TimeSpan.FromHours(1));
        PlayBudgetReminder.Clear();
        Settings.RefreshPlayBudgetStatusText();
        ShowToast("Play budget reminders snoozed for 1 hour");
    }

    [RelayCommand]
    private async Task TurnOffBudgetThisWeekAsync()
    {
        await _playBudgetService.TurnOffThisWeekAsync(_settingsService);
        PlayBudgetReminder.Clear();
        Settings.RefreshPlayBudgetStatusText();
        RefreshPlayBudgetProgress();
        ShowToast("Play budget reminders paused for this week");
    }

    public async Task RefreshSelectedGameCrashReportsAsync(GameCardViewModel? card)
    {
        SelectedGameCrashReports.Clear();
        if (card is null)
        {
            OnPropertyChanged(nameof(SelectedGameHasCrashReports));
            return;
        }

        try
        {
            var reports = await _repository.GetCrashReportsForGameAsync(card.Id, limit: 20);
            foreach (var r in reports)
            {
                SelectedGameCrashReports.Add(new CrashIncidentItemViewModel(r));
            }
            OnPropertyChanged(nameof(SelectedGameHasCrashReports));
        }
        catch { }
    }

    [RelayCommand]
    private void ToggleCrashDoctorDetails() => CrashDoctorCard.IsDetailsExpanded = !CrashDoctorCard.IsDetailsExpanded;

    [RelayCommand]
    private void DismissCrashDoctor() => CrashDoctorCard.Clear();

    [RelayCommand]
    private void CopyCrashReport()
    {
        if (CrashDoctorCard.Game is null || CrashDoctorCard.Report is null || CrashDoctorCard.Details is null) return;
        var text = CrashDoctorService.FormatPlainTextReport(CrashDoctorCard.Game, CrashDoctorCard.Report, CrashDoctorCard.Details);
        try
        {
            Clipboard.SetText(text);
            CrashDoctorCard.ActionFeedbackText = "Diagnostic report copied to clipboard.";
            ShowToast("Crash report copied to clipboard");
        }
        catch { }
    }

    [RelayCommand]
    private void CopyIncidentReport(CrashIncidentItemViewModel? item)
    {
        if (item is null || SelectedGame is null) return;
        var text = CrashDoctorService.FormatPlainTextReport(SelectedGame.Model, item.Report, item.Details);
        try
        {
            Clipboard.SetText(text);
            ShowToast("Crash report copied to clipboard");
        }
        catch { }
    }

    [RelayCommand]
    private async Task ExecuteCrashDoctorActionAsync(CrashActionSuggestion? action)
    {
        if (action is null || CrashDoctorCard.Game is null) return;
        var game = CrashDoctorCard.Game;

        switch (action.Kind)
        {
            case CrashActionKind.RunAsAdministrator:
                await _repository.SetGameRunAsAdministratorAsync(game.Id, true);
                if (_gamesById.TryGetValue(game.Id, out var adminCard))
                {
                    adminCard.Model.RunAsAdministrator = true;
                    adminCard.RunAsAdministrator = true;
                }
                CrashDoctorCard.ActionFeedbackText = $"Enabled 'Run as administrator next time' for {game.Title}.";
                ShowToast($"Will run {game.Title} as administrator next time");
                break;

            case CrashActionKind.UnblockFile:
                if (CrashDoctorService.TryUnblockFile(game.ExecutablePath, out var msg))
                {
                    CrashDoctorCard.ActionFeedbackText = msg;
                    ShowToast("Removed Windows download block from executable");
                }
                else
                {
                    CrashDoctorCard.ActionFeedbackText = msg;
                }
                break;

            case CrashActionKind.OpenOfficialLink:
                if (!string.IsNullOrWhiteSpace(action.TargetUrlOrParam) &&
                    action.TargetUrlOrParam.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = action.TargetUrlOrParam, UseShellExecute = true });
                        CrashDoctorCard.ActionFeedbackText = "Opened official download page in your browser.";
                    }
                    catch { }
                }
                break;

            case CrashActionKind.VerifySteamFiles:
                if (!string.IsNullOrWhiteSpace(action.TargetUrlOrParam) &&
                    action.TargetUrlOrParam.StartsWith("steam://validate/", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = action.TargetUrlOrParam, UseShellExecute = true });
                        CrashDoctorCard.ActionFeedbackText = "Opened Steam file verification.";
                    }
                    catch { }
                }
                break;

            case CrashActionKind.OpenInstallFolder:
                OpenInstallFolderById(game.Id);
                break;

            case CrashActionKind.LocateExecutable:
                if (_gamesById.TryGetValue(game.Id, out var locCard))
                {
                    CrashDoctorCard.Clear();
                    await LocateExecutableAsync(locCard);
                }
                break;

            case CrashActionKind.OpenLaunchRitual:
                CrashDoctorCard.Clear();
                OpenGameDetailsById(game.Id);
                DetailsTab = 3;
                ShowToast("Opened Details — enable Launch Ritual to close heavy apps before playing");
                break;

            case CrashActionKind.OpenFocusSweepSettings:
                CrashDoctorCard.Clear();
                Navigate(NavigationSection.Settings);
                Settings.OpenSweep(game);
                break;

            case CrashActionKind.Dismiss:
                CrashDoctorCard.Clear();
                break;
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedGameRunAsAdminAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        bool next = !card.RunAsAdministrator;
        await _repository.SetGameRunAsAdministratorAsync(card.Id, next);
        card.Model.RunAsAdministrator = next;
        card.RunAsAdministrator = next;
        ShowToast(next
            ? $"Will run {card.Title} as administrator next time"
            : $"Run as administrator disabled for {card.Title}");
    }

    [RelayCommand]
    private async Task ToggleSuppressCrashDoctorAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;
        bool next = !card.SuppressCrashDoctor;
        await _repository.SetSuppressCrashDoctorAsync(card.Id, next);
        card.Model.SuppressCrashDoctor = next;
        card.SuppressCrashDoctor = next;
        ShowToast(next
            ? $"Crash Doctor disabled for {card.Title}"
            : $"Crash Doctor re-enabled for {card.Title}");
    }

    [RelayCommand]
    private async Task ClearSelectedGameCrashReportsAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        await _repository.ClearCrashReportsForGameAsync(card.Id);
        await RefreshSelectedGameCrashReportsAsync(card);
        ShowToast($"Cleared troubleshooting history for {card.Title}");
    }

    private async Task ResetPlaytimeHistoryAsync()
    {
        await _repository.ResetPlaytimeHistoryAsync();
        await ReloadLibraryAsync();
        await Stats.RefreshAsync();
        Settings.MaintenanceMessage = "Playtime history has been reset.";
        ShowToast("Playtime history reset");
    }
}
