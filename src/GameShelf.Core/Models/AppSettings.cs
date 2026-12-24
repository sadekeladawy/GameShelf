namespace GameShelf.Core.Models;

public sealed class AppSettings
{
    public List<string> ScanDirectories { get; set; } = CreateDefaultScanDirectories();
    public List<string> ExcludedDirectories { get; set; } = CreateDefaultExcludedDirectories();

    public bool EnableAutomaticScanning { get; set; } = true;
    public bool EnableSteamScan { get; set; } = true;
    public bool EnableEpicScan { get; set; } = true;
    public bool EnableGogScan { get; set; } = true;
    public bool EnableEaScan { get; set; } = true;
    public bool EnableUbisoftScan { get; set; } = true;
    public bool EnableXboxScan { get; set; } = true;
    public bool EnableBattleNetRockstarScan { get; set; } = true;
    public bool EnableUninstallRegistryScan { get; set; } = true;
    public bool EnableGenericFolderScan { get; set; } = true;

    public bool AutoScanOnStartup { get; set; } = true;
    public int ScheduledScanIntervalHours { get; set; }

    public bool AutoFetchArtwork { get; set; } = true;
    public bool PreferLocalSteamArtwork { get; set; } = true;

    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.DarkCharcoal;
    public WindowBackdropMode BackdropMode { get; set; } = WindowBackdropMode.Acrylic;
    public int TransparencyPercent { get; set; } = 70;
    public bool EnableAnimations { get; set; } = true;
    public AccentColorPreset AccentPreset { get; set; } = AccentColorPreset.Coral;
    public CoverCardSize CardSize { get; set; } = CoverCardSize.Medium;

    public LaunchMethod DefaultPlatformLaunchMethod { get; set; } = LaunchMethod.Auto;
    public bool MinimizeOnGameLaunch { get; set; }
    /// <summary>Hide GameShelf completely to the system tray when a game launches successfully. Defaults ON for new and upgrading users.</summary>
    public bool HideToTrayOnGameLaunch { get; set; } = true;
    /// <summary>True once the user has explicitly toggled HideToTrayOnGameLaunch in Settings so migration preserves explicit user choices.</summary>
    public bool HideToTrayOnGameLaunchUserSet { get; set; }

    // v1.4.0 Quick Launch, Tray, Startup & Collections preferences
    public bool EnableQuickLaunchHotkey { get; set; } = true;
    /// <summary>Win32 MOD_* flags: Alt=1, Control=2, Shift=4, Win=8. Default Ctrl+Alt = 3.</summary>
    public int QuickLaunchHotkeyModifiers { get; set; } = 3;
    /// <summary>Win32 virtual-key code. Default 'G' = 0x47.</summary>
    public int QuickLaunchHotkeyKey { get; set; } = 0x47;
    public bool KeepRunningInTray { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool ShowSmartCollections { get; set; } = true;

    // v1.5.0 "Where was I?" Resume Notes & Ambient Mode
    public bool EnableResumeNotePrompt { get; set; } = true;
    public int ResumeNoteMinSessionMinutes { get; set; } = 5;
    public bool PinLatestNoteOnHero { get; set; } = true;
    public bool EnableAmbientColor { get; set; } = true;
    public int AmbientIntensityPercent { get; set; } = 55;
    public bool AmbientInstantFallbackWhenReducedMotion { get; set; }

    // v1.6.0 / v1.6.4 "I have time", Play budget, Crash Doctor
    public bool EnableFitMyTimeHomeChip { get; set; } = true;
    public bool UseOnlineGameInfo { get; set; } = true;
    public bool StrictTimeLimit { get; set; }
    public bool CheckForUpdates { get; set; } = true;
    public string SweepAllowList { get; set; } = string.Empty;
    public int FitMyTimeDefaultSessionMinutes { get; set; } = 45;

    public bool EnablePlayBudget { get; set; }
    public double PlayBudgetWeeklyHours { get; set; } = 15.0;
    /// <summary>-1 = system culture FirstDayOfWeek; otherwise DayOfWeek int (0=Sunday, 1=Monday, 6=Saturday).</summary>
    public int PlayBudgetWeekStartDay { get; set; } = -1;
    public double? PlayBudgetDailyLimitHours { get; set; }
    public PlayBudgetNotificationStyle PlayBudgetNotificationStyle { get; set; } = PlayBudgetNotificationStyle.Toast;
    public bool PlayBudgetKeepRemindingHourly { get; set; }
    public bool PlayBudgetShowStopPointHint { get; set; } = true;
    public DateTime? PlayBudgetSnoozedUntilUtc { get; set; }
    public string? PlayBudgetDisabledForWeekKey { get; set; }

    public bool EnableCrashDoctor { get; set; } = true;

    // v1.6.2 UI source label visibility (default OFF; data remains intact internally)
    public bool ShowGameSourceLabels { get; set; }

    // v1.6.5 Import existing playtime & optional external game tracking
    public bool ImportSteamEnabled { get; set; } = true;
    public string? ImportSteamAccountId { get; set; }
    public string? SteamWebApiKey { get; set; }
    public string? SteamWebApiSteamId { get; set; }
    public bool ImportGogGalaxyEnabled { get; set; } = true;
    public bool ImportPlayniteEnabled { get; set; }
    public string? PlayniteDataPath { get; set; }
    public bool ImportWindowsHistoryEnabled { get; set; }
    public bool HasSeenPlaytimeImportPrompt { get; set; }
    public bool TrackExternalGameLaunches { get; set; }
    public bool PromptResumeNoteForExternalSessions { get; set; }

    // v2.0.0 Save Vault, Controller/Couch Mode, Theme Audio & Discord Rich Presence (conservative low-resource defaults)
    public bool EnableAutoSaveSnapshots { get; set; } = true;
    public bool SaveVaultSnapshotPreLaunch { get; set; }
    public string? SaveVaultCustomRootPath { get; set; }
    public int SaveVaultMaxAutoSnapshotsPerGame { get; set; } = 5;

    public bool EnableControllerNavigation { get; set; } = true;
    public bool EnableCouchModeHotkey { get; set; } = true;
    /// <summary>Default Ctrl+Alt (3) + 'C' (0x43).</summary>
    public int CouchModeHotkeyModifiers { get; set; } = 3;
    public int CouchModeHotkeyKey { get; set; } = 0x43;

    public bool EnableThemeAudio { get; set; }
    public int ThemeAudioMaxVolumePercent { get; set; } = 20;
    public bool ThemeAudioMuted { get; set; }

    public bool EnableDiscordRichPresence { get; set; }
    public bool DiscordShowElapsedTime { get; set; } = true;
    public string? DiscordClientIdOverride { get; set; }

    // v2.1.0 Personal Game Wiki, Welcome Back, Session Health Pulse & LAN Phone Companion
    public bool EnableWelcomeBackCard { get; set; } = true;
    public int WelcomeBackDaysThreshold { get; set; } = 14;
    public bool EnableCompanionPopoutHotkey { get; set; } = true;
    /// <summary>Default Ctrl+Alt (3) + 'W' (0x57).</summary>
    public int CompanionPopoutHotkeyModifiers { get; set; } = 3;
    public int CompanionPopoutHotkeyKey { get; set; } = 0x57;

    public bool EnableSessionHealthPulse { get; set; } = true;

    public bool EnablePhoneCompanion { get; set; }
    public int PhoneCompanionPort { get; set; } = 47821;
    public bool KeepPhoneCompanionActiveWhileGaming { get; set; } = true;
    public bool PausePhoneCompanionWhenIdleInTray { get; set; } = true;

    // v2.2.0 Smart Background App Sweeper ("Focus Sweep")
    public bool EnableBackgroundAppSweep { get; set; }
    public BackgroundSweepMode BackgroundSweepMode { get; set; } = BackgroundSweepMode.SafeGracefulOnly;
    /// <summary>Deprecated legacy setting retained only for JSON backwards compatibility; swept apps are never auto-relaunched.</summary>
    public bool RelaunchSweptAppsOnExit { get; set; }
    public bool ProtectHardwareAndGpuApps { get; set; } = true;
    public List<string> BackgroundSweepExceptions { get; set; } = CreateDefaultBackgroundSweepExceptions();

    public static List<string> CreateDefaultBackgroundSweepExceptions() =>
    [
        "Spotify",
        "NVIDIA"
    ];

    public static List<string> CreateDefaultScanDirectories() =>
    [
        @"C:\Games",
        @"D:\Games",
        @"E:\Games"
    ];

    public static List<string> CreateDefaultExcludedDirectories() =>
    [
        @"C:\Windows",
        @"C:\Windows.old",
        @"C:\$Recycle.Bin",
        @"C:\System Volume Information",
        @"C:\Recovery",
        @"C:\PerfLogs",
        @"C:\ProgramData",
        @"C:\Users\All Users",
        @"C:\Program Files\WindowsApps",
        @"C:\Program Files\Common Files",
        @"C:\Program Files (x86)\Common Files",
        @"C:\Program Files\Windows Defender",
        @"C:\Program Files\dotnet"
    ];
}
