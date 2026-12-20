namespace GameShelf.Core.Models;

public enum GamePlatform
{
    Custom = 0,
    Steam = 1,
    Epic = 2,
    Gog = 3,
    Ea = 4,
    Ubisoft = 5,
    Other = 6,
    Xbox = 7,
    BattleNet = 8,
    Rockstar = 9,
    Manual = 10
}

public enum LaunchMethod
{
    Auto = 0,
    DirectExecutable = 1,
    PlatformUri = 2
}

public enum DetectionConfidence
{
    High = 0,
    NeedsReview = 1
}

public enum NavigationSection
{
    Home = 0,
    AllGames = 1,
    RecentlyPlayed = 2,
    Favorites = 3,
    Installed = 4,
    Settings = 5,
    NeedsAttention = 6,
    Stats = 7,
    NeverPlayed = 8
}

public enum GameSortOption
{
    TitleAscending = 0,
    TitleDescending = 1,
    RecentlyPlayed = 2,
    MostPlayed = 3,
    RecentlyAdded = 4
}

public enum AppThemeMode
{
    DarkCharcoal = 0,
    Obsidian = 1,
    Graphite = 2,
    Light = 3
}

public enum CoverCardSize
{
    Compact = 0,
    Medium = 1,
    Large = 2
}

public enum WindowBackdropMode
{
    Mica = 0,
    Acrylic = 1,
    SolidFallback = 2
}

public enum AccentColorPreset
{
    Coral = 0,
    AuroraGreen = 1,
    OceanBlue = 2,
    Violet = 3
}

public enum CoverKind
{
    None = 0,
    RealCover = 1,
    GeneratedCover = 2,
    CustomCover = 3
}

public enum StatsRange
{
    ThisWeek = 0,
    ThisMonth = 1,
    ThisYear = 2,
    AllTime = 3
}

public enum LaunchSource
{
    MainWindow = 0,
    QuickLaunch = 1,
    TrayMenu = 2
}

public enum HideOnLaunchOverride
{
    Default = 0,
    Always = 1,
    Never = 2
}

public enum CompletionStatus
{
    Unset = 0,
    PlayingNow = 1,
    UpNext = 2,
    OnHold = 3,
    Beaten = 4,
    Completed100 = 5,
    Endless = 6,
    Dropped = 7
}

public enum GameMood
{
    Any = 0,
    Chill = 1,
    Story = 2,
    Action = 3,
    PodcastFriendly = 4,
    CoopMulti = 5
}

public enum WrappedPeriod
{
    ThisMonth = 0,
    LastMonth = 1,
    ThisYear = 2,
    AllTime = 3
}

public enum StatsTab
{
    Playtime = 0,
    Storage = 1
}
