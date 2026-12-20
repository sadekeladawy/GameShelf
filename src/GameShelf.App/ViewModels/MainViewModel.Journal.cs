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
    // ==================== v1.5.0 "WHERE WAS I?" RESUME NOTES & JOURNAL ====================

    private async Task ReloadLatestNotesInternalAsync()
    {
        var latest = await _repository.GetLatestNotesByGameAsync();
        _latestNotesByGame.Clear();
        foreach (var kv in latest)
        {
            _latestNotesByGame[kv.Key] = kv.Value;
        }

        foreach (var card in _allGames)
        {
            _latestNotesByGame.TryGetValue(card.Id, out var note);
            card.UpdateLatestNote(note);
        }

        OnPropertyChanged(nameof(ShowHeroPinnedNote));
        await RefreshAllWelcomeBackSummariesAsync();
    }

    public async Task RefreshAllWelcomeBackSummariesAsync()
    {
        try
        {
            var settings = _settingsService.Current;
            var uncheckedByGame = await _repository.GetAllUncheckedWikiChecklistItemsAsync().ConfigureAwait(false);
            var gamesWithNotes = await _repository.GetGameIdsWithWikiNotesAsync().ConfigureAwait(false);
            var nowUtc = DateTime.UtcNow;

            await DispatchAsync(() =>
            {
                foreach (var card in _allGames)
                {
                    _latestNotesByGame.TryGetValue(card.Id, out var latestNote);
                    uncheckedByGame.TryGetValue(card.Id, out var uncheckedItems);
                    bool hasWikiNotes = gamesWithNotes.Contains(card.Id);
                    var summary = _wikiService.BuildWelcomeBackSummary(
                        card.Model,
                        latestNote,
                        uncheckedItems,
                        hasWikiNotes,
                        settings,
                        nowUtc);
                    card.UpdateWelcomeBack(summary);
                }
            });
        }
        catch { }
    }

    public async Task RefreshWelcomeBackForGameAsync(string gameId)
    {
        if (!_gamesById.TryGetValue(gameId, out var card)) return;
        try
        {
            var bundle = await _wikiService.LoadWikiAsync(gameId).ConfigureAwait(false);
            _latestNotesByGame.TryGetValue(gameId, out var latestNote);
            var summary = _wikiService.BuildWelcomeBackSummary(
                card.Model,
                latestNote,
                bundle.Checklist.Where(static i => !i.IsCompleted).ToList(),
                bundle.HasMarkdownNotes,
                _settingsService.Current,
                DateTime.UtcNow);
            await DispatchAsync(() => card.UpdateWelcomeBack(summary));
        }
        catch { }
    }

    public async Task RefreshSelectedGameWikiAsync(GameCardViewModel? card)
    {
        if (card is null)
        {
            SelectedGameWiki.Clear();
            return;
        }

        try
        {
            await SelectedGameWiki.LoadForGameAsync(card.Id, card.Title);
        }
        catch { }
    }

    [RelayCommand]
    private void OpenCompanionPopout(GameCardViewModel? card)
    {
        OpenCompanionPopoutRequested?.Invoke(this, card ?? GetPreferredCompanionGame());
    }

    [RelayCommand]
    private void JumpToCompanionWiki()
    {
        SelectedGameWiki.SelectTab("Checklist");
    }

    public GameCardViewModel? GetPreferredCompanionGame()
    {
        var runningId = _launcherService.GetRunningGameIds().FirstOrDefault()
            ?? _externalGameTracker.GetExternallyTrackedGameIds().FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(runningId) && _gamesById.TryGetValue(runningId, out var runningCard))
        {
            return runningCard;
        }
        return SelectedGame ?? HeroGame ?? _allGames.FirstOrDefault();
    }

    public async Task RefreshSelectedGameNotesAsync(GameCardViewModel? card)
    {
        SelectedGameNotes.Clear();
        if (card is null)
        {
            OnPropertyChanged(nameof(SelectedGameHasNotes));
            return;
        }

        try
        {
            var notes = await _repository.GetNotesForGameAsync(card.Id);
            foreach (var n in notes)
            {
                SelectedGameNotes.Add(new GameNoteItemViewModel(n));
            }
            card.UpdateLatestNote(notes.FirstOrDefault());
            if (notes.Count > 0) _latestNotesByGame[card.Id] = notes[0];
            else _latestNotesByGame.Remove(card.Id);
            OnPropertyChanged(nameof(SelectedGameHasNotes));
            OnPropertyChanged(nameof(ShowHeroPinnedNote));
        }
        catch { }
    }

    public async Task HandleSessionEndedForResumeNoteAsync(GameSessionEndedEventArgs e)
    {
        if (!e.WasRecorded) return;
        var s = _settingsService.Current;
        if (!s.EnableResumeNotePrompt) return;
        if (!_gamesById.TryGetValue(e.GameId, out var card)) return;
        if (card.SuppressResumeNotePrompt) return;

        long minSeconds = Math.Max(1, s.ResumeNoteMinSessionMinutes) * 60L;
        if (e.EffectiveDurationSeconds < minSeconds) return;

        var prompt = new PendingResumeNotePrompt(
            GameId: card.Id,
            GameTitle: card.Title,
            CoverImagePath: card.CoverImagePath,
            Platform: card.Platform,
            PlatformGameId: card.PlatformGameId,
            SessionId: e.SessionId,
            SessionStartedUtc: e.StartedUtc,
            SessionEndedUtc: e.EndedUtc,
            SessionDurationSeconds: e.EffectiveDurationSeconds);

        // Short queue (max 3): avoid duplicates for same game; drop oldest if queue already at 3
        if (_resumePromptQueue.Count >= 3)
        {
            _resumePromptQueue.Dequeue();
        }
        _resumePromptQueue.Enqueue(prompt);

        await TryShowNextResumePromptAsync();
    }

    public async Task TryShowNextResumePromptAsync()
    {
        if (ResumeNotePrompt.IsVisible || _resumePromptQueue.Count == 0) return;

        // Never show over a fullscreen exclusive app/game
        bool isFullscreen = IsFullscreenExclusiveProvider?.Invoke() ?? GlobalHotkeyService.IsFullscreenExclusiveGameActive();
        if (isFullscreen) return;

        bool isMainVisible = IsMainWindowVisibleProvider?.Invoke() ?? true;
        if (!isMainVisible)
        {
            // Main window is hidden/in tray: notify tray toast host (keeping prompt in queue until handled or window reopens)
            var peek = _resumePromptQueue.Peek();
            TrayResumeNotePromptRequested?.Invoke(this, peek);
            return;
        }

        var next = _resumePromptQueue.Dequeue();
        var suggestions = await _notesService.FindSuggestedScreenshotsAsync(
            next.Platform,
            next.PlatformGameId,
            next.SessionStartedUtc,
            next.SessionEndedUtc);

        ResumeNotePrompt.ShowPrompt(next, suggestions, _resumePromptQueue.Count);
    }

    public async Task FlushQueuedResumePromptsOnWindowShownAsync()
    {
        await TryShowNextResumePromptAsync();
    }

    public void SkipQueuedHeadResumePrompt()
    {
        if (_resumePromptQueue.Count > 0)
        {
            _resumePromptQueue.Dequeue();
        }
    }

    [RelayCommand]
    private async Task SaveResumeNoteAsync()
    {
        var active = ResumeNotePrompt.CurrentPrompt;
        if (active is null) return;

        var text = ResumeNotePrompt.NoteText.Trim();
        if (string.IsNullOrWhiteSpace(text) && !ResumeNotePrompt.HasAttachedScreenshot)
        {
            await SkipResumeNoteAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            text = "Saved screenshot";
        }

        string? linkedSnapId = null;
        if (!string.IsNullOrWhiteSpace(active.SessionId))
        {
            _sessionSaveSnapshotMap.TryGetValue(active.SessionId, out linkedSnapId);
        }

        var saved = await _notesService.SaveNoteAsync(
            gameId: active.GameId,
            noteText: text,
            sessionId: active.SessionId,
            sourceScreenshotFile: ResumeNotePrompt.AttachedFilePath,
            pastedImageBytes: ResumeNotePrompt.AttachedPastedBytes,
            saveSnapshotId: linkedSnapId);

        saved.SessionDurationSeconds = active.SessionDurationSeconds;
        _latestNotesByGame[active.GameId] = saved;

        if (_gamesById.TryGetValue(active.GameId, out var card))
        {
            card.UpdateLatestNote(saved);
        }

        if (SelectedGame?.Id == active.GameId)
        {
            await RefreshSelectedGameNotesAsync(SelectedGame);
        }

        OnPropertyChanged(nameof(ShowHeroPinnedNote));
        ResumeNotePrompt.Clear();
        ShowToast($"Note saved for {active.GameTitle}");
        await TryShowNextResumePromptAsync();
    }

    [RelayCommand]
    private async Task SkipResumeNoteAsync()
    {
        if (!ResumeNotePrompt.IsVisible) return;
        ResumeNotePrompt.Clear();
        await TryShowNextResumePromptAsync();
    }

    public Task AutoDismissResumeNoteAsync() => SkipResumeNoteAsync();

    [RelayCommand]
    private void PickResumeNoteScreenshot()
    {
        var picked = _dialogService.PickImageFile("Attach Screenshot to Note");
        if (!string.IsNullOrWhiteSpace(picked))
        {
            ResumeNotePrompt.AttachFile(picked);
        }
    }

    [RelayCommand]
    private void SelectSuggestedScreenshot(SuggestedScreenshotItemViewModel? suggestion)
    {
        if (suggestion is null) return;
        ResumeNotePrompt.AttachFile(suggestion.SourceFilePath);
    }

    [RelayCommand]
    private void ClearResumeNoteAttachment() => ResumeNotePrompt.ClearAttachment();

    [RelayCommand]
    private async Task ToggleSuppressResumeNoteAsync(GameCardViewModel? target)
    {
        var card = target ?? SelectedGame;
        if (card is null) return;

        bool next = !card.SuppressResumeNotePrompt;
        await _repository.SetSuppressResumeNotePromptAsync(card.Id, next);
        card.Model.SuppressResumeNotePrompt = next;
        card.SuppressResumeNotePrompt = next;

        ShowToast(next
            ? $"Won't prompt for resume notes on {card.Title}"
            : $"Resume note prompt re-enabled for {card.Title}");
    }

    [RelayCommand]
    private async Task AddManualNoteAsync()
    {
        var card = SelectedGame;
        if (card is null) return;

        var text = (NewManualNoteText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text) && !HasNewManualNoteAttachment) return;
        if (string.IsNullOrWhiteSpace(text)) text = "Saved screenshot";

        var saved = await _notesService.SaveNoteAsync(
            gameId: card.Id,
            noteText: text,
            sourceScreenshotFile: NewManualNoteScreenshotPath,
            pastedImageBytes: NewManualNotePastedBytes);

        NewManualNoteText = string.Empty;
        NewManualNoteScreenshotPath = null;
        NewManualNotePastedBytes = null;
        NotifyManualNoteProperties();

        await RefreshSelectedGameNotesAsync(card);
        ShowToast($"Note added to {card.Title}");
    }

    [RelayCommand]
    private void PickManualNoteScreenshot()
    {
        var picked = _dialogService.PickImageFile("Attach Screenshot to Note");
        if (!string.IsNullOrWhiteSpace(picked))
        {
            NewManualNotePastedBytes = null;
            NewManualNoteScreenshotPath = picked;
            NotifyManualNoteProperties();
        }
    }

    [RelayCommand]
    private void ClearManualNoteScreenshot()
    {
        NewManualNoteScreenshotPath = null;
        NewManualNotePastedBytes = null;
        NotifyManualNoteProperties();
    }

    public void AttachManualNotePastedBytes(byte[] pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0) return;
        NewManualNoteScreenshotPath = null;
        NewManualNotePastedBytes = pngBytes;
        NotifyManualNoteProperties();
    }

    [RelayCommand]
    private void BeginEditNote(GameNoteItemViewModel? item)
    {
        if (item is null) return;
        item.EditText = item.NoteText;
        item.IsEditing = true;
    }

    [RelayCommand]
    private void CancelEditNote(GameNoteItemViewModel? item)
    {
        if (item is null) return;
        item.EditText = item.NoteText;
        item.IsEditing = false;
    }

    [RelayCommand]
    private async Task SaveEditedNoteAsync(GameNoteItemViewModel? item)
    {
        if (item is null) return;
        var trimmed = (item.EditText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return;

        var updated = await _notesService.SaveNoteAsync(
            gameId: item.GameId,
            noteText: trimmed,
            existingNoteId: item.Id,
            existingManagedScreenshotPath: item.ScreenshotPath);

        item.UpdateFrom(updated);
        if (SelectedGame is not null)
        {
            await RefreshSelectedGameNotesAsync(SelectedGame);
        }
        ShowToast("Note updated");
    }

    [RelayCommand]
    private async Task DeleteNoteAsync(GameNoteItemViewModel? item)
    {
        if (item is null) return;
        await _notesService.DeleteNoteAsync(item.Model);
        if (SelectedGame is not null)
        {
            await RefreshSelectedGameNotesAsync(SelectedGame);
        }
        else if (_gamesById.TryGetValue(item.GameId, out var card))
        {
            var remaining = await _repository.GetNotesForGameAsync(item.GameId);
            card.UpdateLatestNote(remaining.FirstOrDefault());
        }
        ShowToast("Note deleted");
    }

    [RelayCommand]
    private void OpenScreenshotLightbox(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            ExpandedScreenshotPath = path;
            OnPropertyChanged(nameof(IsScreenshotLightboxOpen));
        }
    }

    [RelayCommand]
    private void CloseScreenshotLightbox()
    {
        ExpandedScreenshotPath = null;
        OnPropertyChanged(nameof(IsScreenshotLightboxOpen));
    }

    partial void OnNewManualNoteTextChanged(string value)
    {
        if (value.Length > GameNote.MaxNoteLength)
        {
            NewManualNoteText = value[..GameNote.MaxNoteLength];
            return;
        }
        NotifyManualNoteProperties();
    }

    partial void OnNewManualNoteScreenshotPathChanged(string? value) => NotifyManualNoteProperties();
    partial void OnNewManualNotePastedBytesChanged(byte[]? value) => NotifyManualNoteProperties();

    private void NotifyManualNoteProperties()
    {
        OnPropertyChanged(nameof(HasNewManualNoteAttachment));
        OnPropertyChanged(nameof(CanAddManualNote));
    }
}
