using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed partial class MainViewModel
{
    // Null in tests and tools that do not supply one: those never contact GitHub.
    private readonly IUpdateService? _updateService;
    private readonly CancellationTokenSource _updateCts = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateTitle))]
    private ReleaseInfo? _availableUpdate;

    /// <summary>The notice above the dock. Closing it keeps the release reachable from Settings.</summary>
    [ObservableProperty] private bool _isUpdateNoticeOpen;
    public string UpdateTitle => AvailableUpdate is { } u ? $"GameShelf {u.Version} is available" : "";

    private async Task WatchForUpdatesAsync()
    {
        if (_updateService is null) return;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
            do
            {
                if (!_settingsService.Current.CheckForUpdates) continue;
                if (await _updateService.CheckIfDueAsync(Settings.AppVersion, _updateCts.Token) is { } update)
                    await DispatchAsync(() => ShowUpdate(update));
            }
            while (await timer.WaitForNextTickAsync(_updateCts.Token));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _discoveryLogger.LogError("Updates", "Background update check", ex); }
    }

    private void ShowUpdate(ReleaseInfo update)
    {
        AvailableUpdate = update;
        IsUpdateNoticeOpen = true;
        Settings.UpdateStatus = UpdateTitle;
        Settings.HasUpdate = true;
    }

    private async Task CheckForUpdatesNowAsync()
    {
        if (_updateService is null || Settings.IsCheckingForUpdates) return;
        Settings.IsCheckingForUpdates = true;
        Settings.UpdateStatus = "Checking…";
        try
        {
            var result = await _updateService.CheckAsync(Settings.AppVersion, _updateCts.Token);
            Settings.UpdateStatus = result.Message;
            if (result.Update is { } update) ShowUpdate(update);
        }
        catch (OperationCanceledException) { }
        finally { Settings.IsCheckingForUpdates = false; }
    }

    [RelayCommand]
    private void OpenUpdatePage()
    {
        if (AvailableUpdate is not { } update || !UpdateService.IsTrustedReleasePage(update.PageUrl)) return;
        try
        {
            Process.Start(new ProcessStartInfo(update.PageUrl) { UseShellExecute = true })?.Dispose();
            IsUpdateNoticeOpen = false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowToast("Could not open your browser. The release is at " + update.PageUrl, 12000);
        }
    }

    [RelayCommand]
    private void DismissUpdate() => IsUpdateNoticeOpen = false;

    [RelayCommand]
    private async Task SkipUpdateAsync()
    {
        if (AvailableUpdate is not { } update || _updateService is null) return;
        IsUpdateNoticeOpen = false;
        await _updateService.SkipAsync(update.Version);
    }
}
