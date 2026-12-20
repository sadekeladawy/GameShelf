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
    // ==================== v2.0.0 MEMORY GALLERY COMMANDS ====================

    public async Task RefreshSelectedGameGalleryAsync(GameCardViewModel? card)
    {
        SelectedGameScreenshots.Clear();
        if (card is null)
        {
            OnPropertyChanged(nameof(SelectedGameHasScreenshots));
            return;
        }

        try
        {
            var entries = await _repository.GetScreenshotsForGameAsync(card.Id);
            foreach (var e in entries)
            {
                if (File.Exists(e.FilePath))
                {
                    SelectedGameScreenshots.Add(new GalleryScreenshotItemViewModel(e));
                }
            }
        }
        catch { }
        OnPropertyChanged(nameof(SelectedGameHasScreenshots));
    }

    [RelayCommand]
    private async Task ScanSelectedGameScreenshotsAsync()
    {
        var card = SelectedGame;
        if (card is null || IsGalleryScanning) return;

        IsGalleryScanning = true;
        try
        {
            var notes = await _repository.GetNotesForGameAsync(card.Id);
            var indexed = await _memoryGalleryService.ScanAndIndexScreenshotsAsync(card.Model, _cachedSessions, notes);
            SelectedGameScreenshots.Clear();
            foreach (var e in indexed)
            {
                SelectedGameScreenshots.Add(new GalleryScreenshotItemViewModel(e));
            }
            OnPropertyChanged(nameof(SelectedGameHasScreenshots));
            ShowToast(indexed.Count > 0
                ? $"Found {indexed.Count} {(indexed.Count == 1 ? "screenshot" : "screenshots")} for {card.Title}"
                : "No screenshots found in Steam, Xbox Game Bar, NVIDIA, AMD, or Pictures");
        }
        finally
        {
            IsGalleryScanning = false;
        }
    }

    [RelayCommand]
    private async Task AddGalleryScreenshotAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        var picked = _dialogService.PickImageFile($"Add Screenshot to {card.Title}");
        if (string.IsNullOrWhiteSpace(picked)) return;

        var entry = await _memoryGalleryService.ImportScreenshotAsync(card.Id, picked);
        if (entry is not null)
        {
            await RefreshSelectedGameGalleryAsync(card);
            ShowToast($"Added screenshot to {card.Title} gallery");
        }
    }

    [RelayCommand]
    private async Task ToggleFavoriteScreenshotAsync(GalleryScreenshotItemViewModel? item)
    {
        if (item is null) return;
        bool next = !item.IsFavorite;
        await _repository.SetScreenshotFavoriteAsync(item.Id, next);
        item.IsFavorite = next;
        ShowToast(next ? "Starred for GameShelf Wrapped" : "Removed star");
    }

    [RelayCommand]
    private async Task SetScreenshotAsBackgroundAsync(GalleryScreenshotItemViewModel? item)
    {
        var card = SelectedGame;
        if (card is null || item is null || !File.Exists(item.FilePath)) return;

        try
        {
            var savedPath = await _artworkService.ImportCustomBackgroundAsync(card.Id, item.FilePath);
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                _imageCache.Invalidate(savedPath);
                card.UpdateArtwork(null, savedPath, null, null, forceReloadCover: false);
                ShowToast($"Updated hero backdrop for {card.Title}");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Could not set background: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ToggleThemeAudioMute()
    {
        _themeAudioService.SetMuted(!_themeAudioService.IsMuted);
        if (!_themeAudioService.IsMuted && SelectedGame is not null && !string.IsNullOrWhiteSpace(SelectedGame.ThemeAudioPath))
        {
            _themeAudioService.PlayForGame(SelectedGame.ThemeAudioPath, _settingsService.Current);
        }
        OnPropertyChanged(nameof(IsThemeAudioMuted));
        OnPropertyChanged(nameof(ThemeAudioMuteGlyph));
        OnPropertyChanged(nameof(ThemeAudioMuteTooltip));
    }

    public void StopThemeAudioForFocusLoss()
    {
        _themeAudioService.StopAndClose();
    }

    [RelayCommand]
    private async Task PickSelectedGameThemeAudioAsync()
    {
        var card = SelectedGame;
        if (card is null) return;
        var audioPath = _dialogService.PickAudioFile($"Select Theme Audio for {card.Title}");
        if (string.IsNullOrWhiteSpace(audioPath)) return;

        await _repository.SetGameThemeAudioPathAsync(card.Id, audioPath);
        card.Model.ThemeAudioPath = audioPath;
        card.ThemeAudioPath = audioPath;
        _themeAudioService.PlayForGame(audioPath, _settingsService.Current);
        ShowToast($"Theme audio set for {card.Title}");
    }

    [RelayCommand]
    private async Task ClearSelectedGameThemeAudioAsync()
    {
        var card = SelectedGame;
        if (card is null) return;

        await _repository.SetGameThemeAudioPathAsync(card.Id, null);
        card.Model.ThemeAudioPath = null;
        card.ThemeAudioPath = null;
        _themeAudioService.StopAndClose();
        ShowToast($"Cleared theme audio for {card.Title}");
    }
}
