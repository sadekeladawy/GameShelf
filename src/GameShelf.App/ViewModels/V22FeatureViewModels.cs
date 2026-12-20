using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed partial class QuickSweepExceptionChipViewModel : ObservableObject
{
    public string Label { get; }

    [ObservableProperty] private bool _isActive;

    public QuickSweepExceptionChipViewModel(string label, bool isActive = false)
    {
        Label = label;
        _isActive = isActive;
    }
}

public sealed class SweepPreviewAppItemViewModel
{
    public RunningAppGroup Model { get; }

    public SweepPreviewAppItemViewModel(RunningAppGroup model)
    {
        Model = model;
    }

    public string FriendlyName => Model.FriendlyName;
    public string ProcessName => Model.ProcessName;
    public string? ExecutablePath => Model.ExecutablePath;
    public string ProcessMetaText => Model.ProcessCount > 1
        ? $"{Model.ProcessName} · {Model.ProcessCount} processes"
        : Model.ProcessName;
    public string RamText => BackgroundAppSweeperService.FormatBytes(Model.TotalWorkingSetBytes);
    public string StatusReason => Model.StatusReason;
    public bool CanKeep => Model.Status == SweepProtectionStatus.WillClose;
    public bool IsUserException => Model.Status == SweepProtectionStatus.ProtectedUserException;
    public bool CanRemoveUserException => IsUserException && !string.IsNullOrWhiteSpace(Model.MatchedUserException);
    public string? MatchedUserException => Model.MatchedUserException;
    public string KeepToken => !string.IsNullOrWhiteSpace(Model.ProcessName) ? Model.ProcessName : Model.FriendlyName;
}
