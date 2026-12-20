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
    // ==================== v2.0.0 SAVE VAULT & GAME DAY RITUAL COMMANDS ====================

    public async Task RefreshSelectedGameSaveVaultAsync(GameCardViewModel? card)
    {
        SelectedGameSnapshots.Clear();
        DetectedSaveFolders.Clear();
        OnPropertyChanged(nameof(HasDetectedSaveFolders));

        if (card is null)
        {
            OnPropertyChanged(nameof(SelectedGameHasSnapshots));
            return;
        }

        try
        {
            var snaps = await _repository.GetSaveSnapshotsForGameAsync(card.Id);
            if (SelectedGame?.Id != card.Id) return;
            var latest = snaps.OrderByDescending(s => s.CreatedAtUtc).FirstOrDefault();
            card.BackupLabel = latest == null ? "No snapshots yet" :
                latest.ContentHash.StartsWith("sha256:") ? $"Verified at backup · {latest.CreatedAtUtc.ToLocalTime():g}" : "Legacy snapshot · unverified";
            foreach (var s in snaps)
            {
                SelectedGameSnapshots.Add(new SaveSnapshotItemViewModel(s));
            }
        }
        catch (Exception ex)
        {
            _discoveryLogger.LogError("SaveVault", "Loading snapshots", ex);
            card.BackupLabel = "Cannot read backups";
        }
        OnPropertyChanged(nameof(SelectedGameHasSnapshots));
    }

    [RelayCommand]
    private async Task BrowseSelectedGameSaveFolderAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        var picked = _dialogService.PickFolder($"Select save-game folder for {card.Title}");
        if (string.IsNullOrWhiteSpace(picked)) return;

        await _repository.SetGameSaveFolderAsync(card.Id, picked);
        card.Model.SaveFolderPath = picked;
        card.SaveFolderPath = picked;
        DetectedSaveFolders.Clear();
        OnPropertyChanged(nameof(HasDetectedSaveFolders));
        ShowToast($"Save folder set for {card.Title}");
    }

    [RelayCommand]
    private async Task AutoDetectSelectedGameSaveFoldersAsync()
    {
        var card = SelectedGame;
        if (card is null) return;

        DetectedSaveFolders.Clear();
        var suggestions = await Task.Run(() => _saveVaultService.DetectSaveFolders(card.Model));
        foreach (var s in suggestions) DetectedSaveFolders.Add(s);
        OnPropertyChanged(nameof(HasDetectedSaveFolders));
        if (suggestions.Count == 0)
        {
            ShowToast("No save folder detected automatically — use Browse…");
        }
    }

    [RelayCommand]
    private async Task ApplyDetectedSaveFolderAsync(SaveFolderSuggestion? suggestion)
    {
        var card = SelectedGame;
        if (card is null || suggestion is null) return;

        await _repository.SetGameSaveFolderAsync(card.Id, suggestion.FolderPath);
        card.Model.SaveFolderPath = suggestion.FolderPath;
        card.SaveFolderPath = suggestion.FolderPath;
        DetectedSaveFolders.Clear();
        OnPropertyChanged(nameof(HasDetectedSaveFolders));
        ShowToast($"Save folder set ({suggestion.SourceLabel})");
    }

    [RelayCommand]
    private async Task CreateSaveSnapshotNowAsync()
    {
        var card = SelectedGame;
        if (card is null || IsSaveVaultBusy) return;
        if (string.IsNullOrWhiteSpace(card.SaveFolderPath))
        {
            ShowToast("Select a save folder first");
            return;
        }

        IsSaveVaultBusy = true;
        try
        {
            string? label = string.IsNullOrWhiteSpace(NewSnapshotLabelText) ? null : NewSnapshotLabelText.Trim();
            bool pin = !string.IsNullOrWhiteSpace(label);
            var res = await _saveVaultService.CreateSnapshotAsync(
                card.Model,
                _settingsService.Current,
                label: label,
                isPinned: pin,
                forceEvenIfUnchanged: true);

            if (res.Created)
            {
                NewSnapshotLabelText = string.Empty;
                await RefreshSelectedGameSaveVaultAsync(card);
                ShowToast(pin ? $"Pinned snapshot \"{label}\" saved" : $"Snapshot saved for {card.Title}");
            }
            else
            {
                card.BackupLabel = res.Message ?? "Snapshot skipped";
                ShowToast(card.BackupLabel);
            }
        }
        finally
        {
            IsSaveVaultBusy = false;
        }
    }

    [RelayCommand]
    private async Task TogglePinSaveSnapshotAsync(SaveSnapshotItemViewModel? item)
    {
        if (item is null) return;
        bool nextPin = !item.IsPinned;
        await _repository.SetSaveSnapshotPinAndLabelAsync(item.Id, nextPin, item.Label);
        item.IsPinned = nextPin;
        ShowToast(nextPin ? "Snapshot pinned (protected from auto-cleanup)" : "Snapshot unpinned");
    }

    [RelayCommand]
    private async Task RestoreSaveSnapshotAsync(SaveSnapshotItemViewModel? item)
    {
        var card = SelectedGame;
        if (card is null || item is null) return;
        await RestoreSnapshotCoreAsync(card, item.Model);
    }

    [RelayCommand]
    private async Task RestoreSnapshotByIdAsync(string? snapshotId)
    {
        var card = SelectedGame;
        if (card is null || string.IsNullOrWhiteSpace(snapshotId)) return;
        var snap = await _repository.GetSaveSnapshotByIdAsync(snapshotId);
        if (snap is null)
        {
            ShowToast("Linked save snapshot is no longer available");
            return;
        }
        await RestoreSnapshotCoreAsync(card, snap);
    }

    private async Task RestoreSnapshotCoreAsync(GameCardViewModel card, SaveSnapshot snapshot)
    {
        if (IsSaveVaultBusy || BusyGame(card.Id) || _starting.Contains(card.Id) || snapshot.GameId != card.Id)
        {
            ShowToast("Close the game and select its own snapshot before restoring.");
            return;
        }
        bool confirmed = _dialogService.ShowConfirmDialog(
            "Restore Save Snapshot",
            (snapshot.ContentHash.StartsWith("sha256:") ? "" : "Legacy snapshot. There is no original file checksum to verify.\n\n") +
            $"Restore \"{snapshot.Label ?? "Auto snapshot"}\" ({snapshot.CreatedAtUtc.ToLocalTime():g}) into:\n{card.SaveFolderPath}\n\nGameShelf will automatically create a pre-restore safety backup of your current saves first.",
            "Restore Save",
            isDanger: true);

        if (!confirmed) return;

        IsSaveVaultBusy = true;
        try
        {
            var res = await _saveVaultService.RestoreSnapshotAsync(card.Model, snapshot, _settingsService.Current);
            await RefreshSelectedGameSaveVaultAsync(card);
            if (res.Success)
            {
                ShowToast($"Restored {res.RestoredFileCount} files. " + (res.SafetyBackupZipPath is { } path ? "Recovery copy: " + path : "The original folder was empty."), 10000);
            }
            else
            {
                _dialogService.ShowAlertDialog("Restore Failed", (res.ErrorMessage ?? "Could not restore snapshot.") + (res.SafetyBackupZipPath is { } backup ? "\nRecovery copy: " + backup : ""));
            }
        }
        finally
        {
            IsSaveVaultBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteSaveSnapshotAsync(SaveSnapshotItemViewModel? item)
    {
        if (item is null) return;
        if (IsSaveVaultBusy || !_dialogService.ShowConfirmDialog("Delete snapshot", "Permanently remove this backup?", "Delete", true)) return;
        await _saveVaultService.DeleteSnapshotAsync(item.Model);
        SelectedGameSnapshots.Remove(item);
        OnPropertyChanged(nameof(SelectedGameHasSnapshots));
    }

    private void EnsureRitualDeviceOptionsLoaded()
    {
        if (AvailablePowerPlanOptions.Count == 0)
        {
            AvailablePowerPlanOptions.Add(new NamedOption<string?>("Keep current power plan", null));
            foreach (var p in _powerPlanProvider.GetPowerPlans())
            {
                AvailablePowerPlanOptions.Add(new NamedOption<string?>(p.Name, p.Guid.ToString()));
            }
        }

        if (AvailableAudioDeviceOptions.Count == 0)
        {
            AvailableAudioDeviceOptions.Add(new NamedOption<string?>("Keep current audio device", null));
            foreach (var d in _audioDeviceProvider.GetPlaybackDevices())
            {
                AvailableAudioDeviceOptions.Add(new NamedOption<string?>(d.Name, d.Id));
            }
        }
    }

    private void LoadSelectedGameRitualUi(GameCardViewModel? card)
    {
        _isSyncingRitualUi = true;
        try
        {
            SelectedGameCompanionApps.Clear();
            SelectedGameSweepExceptions.Clear();
            NewSelectedGameSweepExceptionText = string.Empty;
            if (card is null)
            {
                SelectedGameRitualEnabled = false;
                SelectedGameRitualQuietMode = false;
                SelectedRitualPowerPlan = null;
                SelectedRitualAudioDevice = null;
                SelectedRitualSweepOverride = GameSweepOverrideOptions[0];
                OnPropertyChanged(nameof(SelectedGameHasCompanionApps));
                OnPropertyChanged(nameof(SelectedGameHasSweepExceptions));
                return;
            }

            EnsureRitualDeviceOptionsLoaded();
            var ritual = GameRitualService.ParseRitual(card.LaunchRitualJson) ?? new GameLaunchRitual();
            SelectedGameRitualEnabled = ritual.IsEnabled;
            SelectedGameRitualQuietMode = ritual.EnableFocusQuietMode;
            SelectedRitualPowerPlan = AvailablePowerPlanOptions.FirstOrDefault(o =>
                string.Equals(o.Value, ritual.PowerPlanGuid, StringComparison.OrdinalIgnoreCase)) ?? AvailablePowerPlanOptions[0];
            SelectedRitualAudioDevice = AvailableAudioDeviceOptions.FirstOrDefault(o =>
                string.Equals(o.Value, ritual.AudioOutputDeviceId, StringComparison.OrdinalIgnoreCase)) ?? AvailableAudioDeviceOptions[0];
            SelectedRitualSweepOverride = GameSweepOverrideOptions.FirstOrDefault(o => o.Value == ritual.BackgroundSweepOverride)
                ?? GameSweepOverrideOptions[0];

            foreach (var comp in ritual.CompanionApps)
            {
                SelectedGameCompanionApps.Add(new CompanionAppItemViewModel(comp.Clone()));
            }
            foreach (var ex in ritual.AdditionalSweepExceptions ?? [])
            {
                if (!string.IsNullOrWhiteSpace(ex) &&
                    !SelectedGameSweepExceptions.Any(e => string.Equals(e, ex.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    SelectedGameSweepExceptions.Add(ex.Trim());
                }
            }
            OnPropertyChanged(nameof(SelectedGameHasCompanionApps));
            OnPropertyChanged(nameof(SelectedGameHasSweepExceptions));
        }
        finally
        {
            _isSyncingRitualUi = false;
        }
    }

    partial void OnSelectedGameRitualEnabledChanged(bool value) { if (!_isSyncingRitualUi) _ = SaveSelectedGameRitualAsync(); }
    partial void OnSelectedGameRitualQuietModeChanged(bool value) { if (!_isSyncingRitualUi) _ = SaveSelectedGameRitualAsync(); }
    partial void OnSelectedRitualPowerPlanChanged(NamedOption<string?>? value) { if (!_isSyncingRitualUi) _ = SaveSelectedGameRitualAsync(); }
    partial void OnSelectedRitualAudioDeviceChanged(NamedOption<string?>? value) { if (!_isSyncingRitualUi) _ = SaveSelectedGameRitualAsync(); }
    partial void OnSelectedRitualSweepOverrideChanged(NamedOption<BackgroundSweepOverride>? value) { if (!_isSyncingRitualUi) _ = SaveSelectedGameRitualAsync(); }

    [RelayCommand]
    private async Task AddSelectedGameSweepExceptionAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        var raw = (NewSelectedGameSweepExceptionText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        bool addedAny = false;
        foreach (var token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(token)) continue;
            if (!SelectedGameSweepExceptions.Any(e => string.Equals(e, token, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedGameSweepExceptions.Add(token);
                addedAny = true;
            }
        }

        NewSelectedGameSweepExceptionText = string.Empty;
        if (!addedAny) return;

        OnPropertyChanged(nameof(SelectedGameHasSweepExceptions));
        await SaveSelectedGameRitualAsync();
    }

    [RelayCommand]
    private async Task RemoveSelectedGameSweepExceptionAsync(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        var existing = SelectedGameSweepExceptions.FirstOrDefault(e =>
            string.Equals(e, entry, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;

        SelectedGameSweepExceptions.Remove(existing);
        OnPropertyChanged(nameof(SelectedGameHasSweepExceptions));
        await SaveSelectedGameRitualAsync();
    }

    [RelayCommand]
    private async Task AddCompanionAppAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        var exe = _dialogService.PickExecutableFile();
        if (string.IsNullOrWhiteSpace(exe)) return;

        SelectedGameCompanionApps.Add(new CompanionAppItemViewModel(new CompanionAppConfig
        {
            ExecutablePath = exe,
            CloseOnGameExit = true
        }));
        SelectedGameRitualEnabled = true;
        OnPropertyChanged(nameof(SelectedGameHasCompanionApps));
        await SaveSelectedGameRitualAsync();
    }

    [RelayCommand]
    private async Task RemoveCompanionAppAsync(CompanionAppItemViewModel? item)
    {
        if (item is null) return;
        SelectedGameCompanionApps.Remove(item);
        OnPropertyChanged(nameof(SelectedGameHasCompanionApps));
        await SaveSelectedGameRitualAsync();
    }

    [RelayCommand]
    private async Task SaveSelectedGameRitualAsync()
    {
        var card = SelectedGame;
        if (card is null) return;

        var existing = GameRitualService.ParseRitual(card.LaunchRitualJson);
        var ritual = new GameLaunchRitual
        {
            IsEnabled = SelectedGameRitualEnabled,
            EnableFocusQuietMode = SelectedGameRitualQuietMode,
            PowerPlanGuid = SelectedRitualPowerPlan?.Value,
            PowerPlanName = SelectedRitualPowerPlan?.Value is not null ? SelectedRitualPowerPlan.Label : null,
            AudioOutputDeviceId = SelectedRitualAudioDevice?.Value,
            AudioOutputDeviceName = SelectedRitualAudioDevice?.Value is not null ? SelectedRitualAudioDevice.Label : null,
            CompanionApps = SelectedGameCompanionApps.Select(static c => c.Model.Clone()).ToList(),
            CloseAppsBeforeLaunch = existing?.CloseAppsBeforeLaunch ?? new(),
            RelaunchClosedAppsOnExit = existing?.RelaunchClosedAppsOnExit ?? false,
            BackgroundSweepOverride = SelectedRitualSweepOverride?.Value ?? BackgroundSweepOverride.UseGlobal,
            AdditionalSweepExceptions = SelectedGameSweepExceptions.ToList()
        };

        string? json = ritual.IsEnabled ||
                       ritual.CompanionApps.Count > 0 ||
                       !string.IsNullOrWhiteSpace(ritual.PowerPlanGuid) ||
                       !string.IsNullOrWhiteSpace(ritual.AudioOutputDeviceId) ||
                       ritual.CloseAppsBeforeLaunch.Count > 0 ||
                       ritual.HasAnySweepConfig
            ? GameRitualService.SerializeRitual(ritual)
            : null;

        await _repository.SetGameLaunchRitualAsync(card.Id, json);
        card.Model.LaunchRitualJson = json;
        card.LaunchRitualJson = json;
    }
}
