using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GameShelf.App.Converters;
using GameShelf.Core.Services;

namespace GameShelf.App.ViewModels;

public sealed partial class ModItemViewModel : ObservableObject
{
    public ModItemViewModel(InstalledMod mod)
    {
        Id = mod.Id;
        Name = mod.Name;
        _isOn = mod.State != ModState.Disabled;
        IsInterrupted = mod.State is ModState.Enabling or ModState.Disabling;
        Subtitle = IsInterrupted
            ? "Interrupted. Turn it off to restore the game files."
            : $"{mod.Files.Count} {(mod.Files.Count == 1 ? "file" : "files")} · {GameFormatting.FormatBytes(mod.SizeBytes)} · {ModManagerService.Describe(mod.TargetFolder)}";
    }

    public string Id { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public bool IsInterrupted { get; }
    [ObservableProperty] private bool _isOn;
}

public sealed partial class MainViewModel
{
    private const string OtherFolder = "?";
    private static readonly NamedOption<string?> AutomaticTarget = new("Choose for me", null);

    private readonly IModManagerService _modManager;

    public ObservableCollection<ModItemViewModel> SelectedGameMods { get; } = [];
    public ObservableCollection<ExistingMod> SelectedGameExistingMods { get; } = [];
    public ObservableCollection<NamedOption<string?>> ModTargetOptions { get; } = [];

    [ObservableProperty] private NamedOption<string?>? _selectedModTarget = AutomaticTarget;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeMods))]
    private bool _isModsBusy;
    [ObservableProperty] private string _modsStatus = "";
    [ObservableProperty] private string _modsSummary = "";
    [ObservableProperty] private bool _hasNoMods = true;
    [ObservableProperty] private bool _hasExistingMods;

    public bool CanChangeMods => !IsModsBusy;

    public async Task RefreshSelectedGameModsAsync(GameCardViewModel? card)
    {
        if (card is null) { ShowMods([], [], []); return; }
        try
        {
            var model = card.Model;
            var (mods, existing, targets) = await Task.Run(async () =>
                (await _modManager.GetModsAsync(model), _modManager.FindExistingMods(model), _modManager.GetTargetFolders(model)));
            if (SelectedGame?.Id == card.Id) ShowMods(mods, existing, targets);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _discoveryLogger.LogError("Mods", "Reading the mod list", ex);
            if (SelectedGame?.Id != card.Id) return;
            ShowMods([], [], []);
            ModsStatus = ex.Message;
        }
    }

    private void ShowMods(IReadOnlyList<InstalledMod> mods, IReadOnlyList<ExistingMod> existing, IReadOnlyList<string> targets)
    {
        SelectedGameMods.Clear();
        foreach (var mod in mods.OrderBy(static m => m.Name, StringComparer.CurrentCultureIgnoreCase)) SelectedGameMods.Add(new(mod));
        SelectedGameExistingMods.Clear();
        foreach (var mod in existing) SelectedGameExistingMods.Add(mod);

        var keep = SelectedModTarget?.Value;
        ModTargetOptions.Clear();
        ModTargetOptions.Add(AutomaticTarget);
        foreach (var target in targets) ModTargetOptions.Add(new(target.Length == 0 ? "Game folder" : target, target));
        ModTargetOptions.Add(new("Other folder…", OtherFolder));
        SelectedModTarget = ModTargetOptions.FirstOrDefault(o => o.Value == keep) ?? AutomaticTarget;

        int on = SelectedGameMods.Count(static m => m.IsOn);
        ModsSummary = mods.Count == 0 ? "" : $"{on} of {mods.Count} on";
        HasNoMods = mods.Count == 0;
        HasExistingMods = existing.Count > 0;
    }

    [RelayCommand]
    private Task AddModArchiveAsync() => AddModAsync(_dialogService.PickModArchive);

    [RelayCommand]
    private Task AddModFolderAsync() => AddModAsync(() => _dialogService.PickFolder("Choose the mod's folder"));

    private async Task AddModAsync(Func<string?> pick)
    {
        if (SelectedGame is not { } card || IsModsBusy) return;
        var target = SelectedModTarget?.Value;
        if (target == OtherFolder)
        {
            target = _dialogService.PickFolder($"Choose a folder inside {card.Title}");
            if (target is null) return;
        }
        if (pick() is not { Length: > 0 } source) return;
        await RunModChangeAsync(card, "Adding…", () => _modManager.AddAsync(card.Model, source, target));
    }

    [RelayCommand]
    private async Task ToggleModAsync(ModItemViewModel? item)
    {
        if (item is null || SelectedGame is not { } card) return;
        bool turnOn = item.IsOn;
        await RunModChangeAsync(card, turnOn ? $"Turning on {item.Name}…" : $"Turning off {item.Name}…",
            () => turnOn ? _modManager.EnableAsync(card.Model, item.Id) : _modManager.DisableAsync(card.Model, item.Id),
            needsGameClosed: true);
    }

    [RelayCommand]
    private async Task RemoveModAsync(ModItemViewModel? item)
    {
        if (item is null || SelectedGame is not { } card || IsModsBusy) return;
        if (!_dialogService.ShowConfirmDialog("Remove mod",
                $"Remove {item.Name} from GameShelf? {(item.IsOn ? "It will be turned off first and the original game files put back. " : "")}GameShelf's copy is deleted for good. The file or folder you added it from is not touched.",
                "Remove", isDanger: true)) return;
        await RunModChangeAsync(card, $"Removing {item.Name}…", () => _modManager.RemoveAsync(card.Model, item.Id), needsGameClosed: item.IsOn);
    }

    private async Task RunModChangeAsync(GameCardViewModel card, string progress, Func<Task<ModResult>> change, bool needsGameClosed = false)
    {
        if (IsModsBusy) return;
        if (needsGameClosed && IsInstallationInUse(card))
        {
            ModsStatus = $"Close {card.Title} before changing its mods.";
            await RefreshSelectedGameModsAsync(card);
            return;
        }
        IsModsBusy = true;
        ModsStatus = progress;
        try
        {
            var result = await change();
            if (!result.Success) _discoveryLogger.LogInfo("Mods", result.Message);
            if (SelectedGame?.Id == card.Id) ModsStatus = result.Message;
            else ShowToast(result.Message);
        }
        finally { IsModsBusy = false; }
        await RefreshSelectedGameModsAsync(SelectedGame);
    }

    // Two library entries can point at one installation, so check them all.
    private bool IsInstallationInUse(GameCardViewModel card) => _allGames.Any(g =>
        (g.Id == card.Id || string.Equals(g.InstallDirectory?.TrimEnd('\\'), card.InstallDirectory?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) &&
        (BusyGame(g.Id) || _starting.Contains(g.Id)));
}
