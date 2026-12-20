using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using GameShelf.Core.Models;

namespace GameShelf.App.ViewModels;

public enum CollectionChipKind
{
    All = 0,
    UserCollection = 1,
    SmartRecentlyAdded = 2,
    SmartNeverPlayed = 3,
    SmartNotInstalled = 4,
    SmartNeedsAttention = 5,
    SmartPlayingNow = 6,
    SmartUpNext = 7,
    SmartAlmostDone = 8,
    SmartDustyShelf = 9,
    SmartArchived = 10
}

public static class CollectionColorPalette
{
    private static readonly Brush CoralBrush = Freeze(0xFF, 0x8A, 0x5C);
    private static readonly Brush AuroraGreenBrush = Freeze(0x52, 0xD1, 0x9A);
    private static readonly Brush OceanBlueBrush = Freeze(0x58, 0xA6, 0xFF);
    private static readonly Brush VioletBrush = Freeze(0xB0, 0x84, 0xF5);
    private static readonly Brush NeutralSmartBrush = Freeze(0xB0, 0xA4, 0xAC);

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static Brush GetBrush(AccentColorPreset preset) => preset switch
    {
        AccentColorPreset.AuroraGreen => AuroraGreenBrush,
        AccentColorPreset.OceanBlue => OceanBlueBrush,
        AccentColorPreset.Violet => VioletBrush,
        _ => CoralBrush
    };

    public static Brush SmartBrush => NeutralSmartBrush;

    public static Brush FromHex(string hex)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
            {
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }
        }
        catch { }

        return CoralBrush;
    }
}

public sealed partial class CollectionChipViewModel : ObservableObject
{
    public const string AllId = "__all__";
    public const string SmartRecentlyAddedId = "__smart_recently_added__";
    public const string SmartNeverPlayedId = "__smart_never_played__";
    public const string SmartNotInstalledId = "__smart_not_installed__";
    public const string SmartNeedsAttentionId = "__smart_needs_attention__";
    public const string SmartPlayingNowId = "__smart_playing_now__";
    public const string SmartUpNextId = "__smart_up_next__";
    public const string SmartAlmostDoneId = "__smart_almost_done__";
    public const string SmartDustyShelfId = "__smart_dusty_shelf__";
    public const string SmartArchivedId = "__smart_archived__";

    public string Id { get; }
    public CollectionChipKind Kind { get; }
    public GameCollection? CollectionModel { get; }

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _iconGlyph = "\uE7FC";
    [ObservableProperty] private AccentColorPreset _colorPreset = AccentColorPreset.Coral;
    [ObservableProperty] private int _count;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isDropTargetHighlighted;
    [ObservableProperty] private bool _pinnedToHome;
    [ObservableProperty] private bool _canMoveLeft;
    [ObservableProperty] private bool _canMoveRight;

    public bool IsUserCollection => Kind == CollectionChipKind.UserCollection;
    public bool IsSmartCollection => Kind is CollectionChipKind.SmartRecentlyAdded
        or CollectionChipKind.SmartNeverPlayed
        or CollectionChipKind.SmartNotInstalled
        or CollectionChipKind.SmartNeedsAttention
        or CollectionChipKind.SmartPlayingNow
        or CollectionChipKind.SmartUpNext
        or CollectionChipKind.SmartAlmostDone
        or CollectionChipKind.SmartDustyShelf
        or CollectionChipKind.SmartArchived;
    public bool IsAllChip => Kind == CollectionChipKind.All;
    public bool CanAcceptDrop => IsUserCollection;
    public bool ShowColorDot => IsUserCollection;
    public bool ShowIconGlyph => !IsAllChip;
    public Brush AccentBrush => IsUserCollection
        ? CollectionColorPalette.GetBrush(ColorPreset)
        : CollectionColorPalette.SmartBrush;

    public string PinMenuLabel => PinnedToHome ? "Unpin from Home" : "Pin to Home";

    public CollectionChipViewModel(
        string id,
        string name,
        string iconGlyph,
        CollectionChipKind kind,
        int count,
        AccentColorPreset colorPreset = AccentColorPreset.Coral,
        GameCollection? model = null)
    {
        Id = id;
        _name = name;
        _iconGlyph = iconGlyph;
        Kind = kind;
        _count = count;
        _colorPreset = colorPreset;
        CollectionModel = model;
        _pinnedToHome = model?.PinnedToHome ?? false;
    }

    partial void OnColorPresetChanged(AccentColorPreset value) => OnPropertyChanged(nameof(AccentBrush));
    partial void OnPinnedToHomeChanged(bool value) => OnPropertyChanged(nameof(PinMenuLabel));
}

public sealed class PinnedCollectionRowViewModel
{
    public string CollectionId { get; }
    public string Name { get; }
    public string IconGlyph { get; }
    public Brush AccentBrush { get; }
    public int TotalCount { get; }
    public ObservableCollection<GameCardViewModel> Games { get; } = new();

    public PinnedCollectionRowViewModel(
        GameCollection collection,
        IEnumerable<GameCardViewModel> games,
        int totalCount)
    {
        CollectionId = collection.Id;
        Name = collection.Name;
        IconGlyph = collection.IconGlyph;
        AccentBrush = CollectionColorPalette.GetBrush(collection.ColorPreset);
        TotalCount = totalCount;
        foreach (var g in games) Games.Add(g);
    }
}

public sealed record GameCollectionTagViewModel(
    string CollectionId,
    string Name,
    string IconGlyph,
    Brush AccentBrush);
