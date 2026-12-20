using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.App.Views;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V22BackgroundAppSweeperTests
{
    private const long Mb = 1024L * 1024L;

    [Fact]
    public void HardSafetyShield_BlocksSession0_OtherSessions_WindowsPaths_EdgeWebView_AndAntiCheat_NeverBypassable()
    {
        var snapshots = new List<RunningProcessSnapshot>
        {
            // Session 0 & foreign session — NEVER touchable even if non-Windows path
            new(101, 0, "userapp_s0", @"D:\Apps\App.exe", "User App", "App", 200 * Mb, false),
            new(102, 2, "other_user_chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", "Chrome", 500 * Mb, true),
            // Windows OS folders & EdgeWebView
            new(103, 1, "custom_in_win", @"C:\Windows\System32\customtool.exe", "Tool", "Tool", 50 * Mb, true),
            new(104, 1, "syswow_tool", @"C:\Windows\SysWOW64\helper.exe", "Helper", "Helper", 40 * Mb, false),
            new(105, 1, "msedgewebview2", @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\130\msedgewebview2.exe", "Edge WebView2", "WebView", 120 * Mb, false),
            new(106, 1, "explorer", @"C:\Windows\explorer.exe", "Windows Explorer", "Explorer", 90 * Mb, true),
            new(107, 1, "ctfmon", @"C:\Windows\System32\ctfmon.exe", "CTF Loader", "CTF", 12 * Mb, false),
            new(108, 1, "TextInputHost", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS\TextInputHost.exe", "TextInputHost", "TextInput", 45 * Mb, false),
            // Anti-Cheat (ALWAYS protected even if ProtectHardwareAndGpuApps = false)
            new(109, 1, "vgtray", @"C:\Program Files\Riot Vanguard\vgtray.exe", "Riot Vanguard", "Vanguard", 18 * Mb, false),
            new(110, 1, "EasyAntiCheat_EOS", @"C:\Program Files (x86)\EasyAntiCheat_EOS\EasyAntiCheat_EOS.exe", "Easy Anti-Cheat", "EAC", 22 * Mb, false),
            new(111, 1, "GameBarFTServer", @"C:\Program Files\WindowsApps\Microsoft.XboxGamingOverlay\GameBarFTServer.exe", "Game Bar", "Game Bar", 25 * Mb, false),
            // Unreadable elevated background process (null path, no window)
            new(112, 1, "ElevatedDaemon", null, null, null, 30 * Mb, false),
            // Regular user desktop app — SHOULD be swept
            new(200, 1, "slack", @"C:\Users\User\AppData\Local\slack\slack.exe", "Slack", "Slack", 320 * Mb, true)
        };

        var sweeper = new BackgroundAppSweeperService(
            new FakeSnapshotProvider(sessionId: 1, currentPid: 999, snapshots),
            new FakeTerminationController(),
            windowsDirectoryOverride: @"C:\Windows",
            gracefulWaitTimeoutMs: 40,
            pollIntervalMs: 10);

        // Even with hardware shield OFF, empty exceptions, and aggressive tray mode, NONE of 101..112 can EVER be in WillClose
        var settings = new AppSettings
        {
            EnableBackgroundAppSweep = true,
            BackgroundSweepMode = BackgroundSweepMode.IncludeTrayBackgroundApps,
            ProtectHardwareAndGpuApps = false,
            BackgroundSweepExceptions = []
        };

        var preview = sweeper.BuildPreview(settings);

        Assert.Single(preview.WillClose);
        Assert.Equal("slack", preview.WillClose[0].ProcessName);
        Assert.DoesNotContain(preview.WillClose, g => g.ProcessIds.Any(id => id is >= 101 and <= 112));
        Assert.Contains(preview.Protected, g => g.ProcessName == "vgtray" && g.Status == SweepProtectionStatus.ProtectedHardware);
        Assert.Contains(preview.Protected, g => g.ProcessName == "EasyAntiCheat_EOS" && g.Status == SweepProtectionStatus.ProtectedHardware);
        Assert.Contains(preview.Protected, g => g.ProcessName == "userapp_s0" && g.Status == SweepProtectionStatus.ProtectedSystem);
        Assert.Contains(preview.Protected, g => g.ProcessName == "other_user_chrome" && g.Status == SweepProtectionStatus.ProtectedSystem);
        Assert.Contains(preview.Protected, g => g.ProcessName == "msedgewebview2" && g.Status == SweepProtectionStatus.ProtectedSystem);
    }

    [Fact]
    public void HardwareGpuAudioPeripheralShield_ProtectsWhenEnabled_AndRespectsToggle()
    {
        var snapshots = new List<RunningProcessSnapshot>
        {
            new(301, 1, "nvcontainer", @"C:\Program Files\NVIDIA Corporation\NvContainer\nvcontainer.exe", "NVIDIA Container", "NVIDIA", 85 * Mb, false),
            new(302, 1, "NVIDIA Overlay", @"C:\Program Files\NVIDIA Corporation\NVIDIA App\CEF\NVIDIA Overlay.exe", "NVIDIA Overlay", "NVIDIA", 160 * Mb, false),
            new(303, 1, "RadeonSoftware", @"C:\Program Files\AMD\CNext\RadeonSoftware.exe", "AMD Software", "AMD", 140 * Mb, false),
            new(304, 1, "lghub_agent", @"C:\Program Files\LGHUB\lghub_agent.exe", "Logitech G HUB", "LGHUB", 95 * Mb, false),
            new(305, 1, "RazerCentral", @"C:\Program Files (x86)\Razer\Razer Services\RazerCentral.exe", "Razer Central", "Razer", 70 * Mb, false),
            new(306, 1, "Voicemeeter", @"C:\Program Files (x86)\VB\Voicemeeter\voicemeeter.exe", "Voicemeeter", "Audio Mixer", 45 * Mb, true),
            new(307, 1, "DS4Windows", @"D:\Tools\DS4Windows\DS4Windows.exe", "DS4Windows", "Controller", 50 * Mb, false),
            new(308, 1, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", "Chrome", 600 * Mb, true)
        };

        var sweeper = new BackgroundAppSweeperService(
            new FakeSnapshotProvider(1, 999, snapshots),
            new FakeTerminationController(),
            @"C:\Windows");

        var protectedSettings = new AppSettings
        {
            EnableBackgroundAppSweep = true,
            ProtectHardwareAndGpuApps = true,
            BackgroundSweepExceptions = [] // empty so we verify built-in hardware shield alone!
        };

        var previewOn = sweeper.BuildPreview(protectedSettings);
        Assert.Single(previewOn.WillClose);
        Assert.Equal("chrome", previewOn.WillClose[0].ProcessName);
        Assert.Equal(7, previewOn.Protected.Count(g => g.Status == SweepProtectionStatus.ProtectedHardware));
        Assert.All(previewOn.Protected, g => Assert.Contains("Hardware", g.StatusReason));

        // When ProtectHardwareAndGpuApps is explicitly toggled OFF, non-anti-cheat peripheral apps become eligible unless user-excepted
        protectedSettings.ProtectHardwareAndGpuApps = false;
        protectedSettings.BackgroundSweepExceptions = ["NVIDIA"];
        var previewOff = sweeper.BuildPreview(protectedSettings);
        Assert.Contains(previewOff.Protected, g => g.ProcessName == "nvcontainer" && g.Status == SweepProtectionStatus.ProtectedUserException);
        Assert.Contains(previewOff.Protected, g => g.ProcessName == "NVIDIA Overlay" && g.Status == SweepProtectionStatus.ProtectedUserException);
        Assert.Contains(previewOff.WillClose, g => g.ProcessName == "lghub_agent");
    }

    [Fact]
    public void DynamicPlatformLauncherShield_ProtectsActiveGamesLauncher_WhileSweepingUnusedLaunchers()
    {
        var snapshots = new List<RunningProcessSnapshot>
        {
            new(401, 1, "steam", @"C:\Program Files (x86)\Steam\steam.exe", "Steam", "Steam", 180 * Mb, false),
            new(402, 1, "steamwebhelper", @"C:\Program Files (x86)\Steam\bin\cef\steamwebhelper.exe", "Steam Client WebHelper", "WebHelper", 260 * Mb, false),
            new(403, 1, "EpicGamesLauncher", @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe", "Epic Games Launcher", "Epic", 310 * Mb, false),
            new(404, 1, "EADesktop", @"C:\Program Files\Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe", "EA App", "EA", 190 * Mb, false),
            new(405, 1, "upc", @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\upc.exe", "Ubisoft Connect", "Ubisoft", 170 * Mb, false),
            new(406, 1, "GalaxyClient", @"C:\Program Files (x86)\GOG Galaxy\GalaxyClient.exe", "GOG Galaxy", "GOG", 150 * Mb, false),
            new(407, 1, "Battle.net", @"C:\Program Files (x86)\Battle.net\Battle.net.exe", "Battle.net", "Blizzard", 210 * Mb, false),
            new(408, 1, "Launcher", @"C:\Program Files\Rockstar Games\Launcher\Launcher.exe", "Rockstar Games Launcher", "Rockstar", 130 * Mb, false),
            new(409, 1, "XboxPcApp", @"C:\Program Files\WindowsApps\Microsoft.GamingApp\XboxPcApp.exe", "Xbox", "Xbox", 160 * Mb, false)
        };

        var sweeper = new BackgroundAppSweeperService(
            new FakeSnapshotProvider(1, 999, snapshots),
            new FakeTerminationController(),
            @"C:\Windows");

        var settings = new AppSettings
        {
            EnableBackgroundAppSweep = true,
            BackgroundSweepExceptions = []
        };

        // Launching Steam game -> steam & steamwebhelper protected, Epic/EA/Ubisoft/GOG/Battle.net/Rockstar/Xbox swept!
        var steamGame = new Game { Id = "g1", Title = "Hades II", Platform = GamePlatform.Steam, InstallDirectory = @"D:\Steam\Hades2", ExecutablePath = @"D:\Steam\Hades2\Hades2.exe" };
        var steamPreview = sweeper.BuildPreview(settings, steamGame);
        Assert.Contains(steamPreview.Protected, g => g.ProcessName == "steam" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(steamPreview.Protected, g => g.ProcessName == "steamwebhelper" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(steamPreview.WillClose, g => g.ProcessName == "EpicGamesLauncher");
        Assert.Contains(steamPreview.WillClose, g => g.ProcessName == "EADesktop");
        Assert.Contains(steamPreview.WillClose, g => g.ProcessName == "GalaxyClient");

        // Launching Epic game -> Epic protected, Steam swept!
        var epicGame = new Game { Id = "g2", Title = "Alan Wake 2", Platform = GamePlatform.Epic, InstallDirectory = @"D:\Epic\AW2", ExecutablePath = @"D:\Epic\AW2\aw2.exe" };
        var epicPreview = sweeper.BuildPreview(settings, epicGame);
        Assert.Contains(epicPreview.Protected, g => g.ProcessName == "EpicGamesLauncher" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(epicPreview.WillClose, g => g.ProcessName == "steam");
        Assert.Contains(epicPreview.WillClose, g => g.ProcessName == "steamwebhelper");

        // Launching Rockstar game -> Rockstar Launcher protected!
        var rockstarGame = new Game { Id = "g3", Title = "Red Dead Redemption 2", Platform = GamePlatform.Rockstar, InstallDirectory = @"D:\Games\RDR2", ExecutablePath = @"D:\Games\RDR2\RDR2.exe" };
        var rockstarPreview = sweeper.BuildPreview(settings, rockstarGame);
        Assert.Contains(rockstarPreview.Protected, g => g.ProcessName == "Launcher" && g.Status == SweepProtectionStatus.ProtectedPlatform);

        // Launching EA / Ubisoft / GOG / Battle.net / Xbox -> each respective client protected!
        Assert.Contains(sweeper.BuildPreview(settings, new Game { Platform = GamePlatform.Ea }).Protected, g => g.ProcessName == "EADesktop" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(sweeper.BuildPreview(settings, new Game { Platform = GamePlatform.Ubisoft }).Protected, g => g.ProcessName == "upc" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(sweeper.BuildPreview(settings, new Game { Platform = GamePlatform.Gog }).Protected, g => g.ProcessName == "GalaxyClient" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(sweeper.BuildPreview(settings, new Game { Platform = GamePlatform.BattleNet }).Protected, g => g.ProcessName == "Battle.net" && g.Status == SweepProtectionStatus.ProtectedPlatform);
        Assert.Contains(sweeper.BuildPreview(settings, new Game { Platform = GamePlatform.Xbox }).Protected, g => g.ProcessName == "XboxPcApp" && g.Status == SweepProtectionStatus.ProtectedPlatform);
    }

    [Fact]
    public void TargetGame_InstallDirChildren_GameShelf_AndCompanionApps_AreAlwaysProtected()
    {
        var snapshots = new List<RunningProcessSnapshot>
        {
            new(999, 1, "GameShelf", @"C:\Users\Admin\AppData\Local\Programs\GameShelf\GameShelf.exe", "GameShelf", "GameShelf", 150 * Mb, true),
            new(501, 1, "eldenring", @"D:\Games\EldenRing\Game\eldenring.exe", "ELDEN RING", "Elden Ring", 4000 * Mb, true),
            new(502, 1, "modengine2_launcher", @"D:\Games\EldenRing\Mods\modengine2_launcher.exe", "ModEngine2", "Mod Loader", 40 * Mb, false),
            new(503, 1, "OverwolfCompanion", @"D:\Companions\OverlayHelper\OverwolfCompanion.exe", "Helper", "Helper", 90 * Mb, true),
            new(504, 1, "brave", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", "Brave Browser", "Brave", 700 * Mb, true)
        };

        var game = new Game
        {
            Id = "g_er",
            Title = "Elden Ring",
            Platform = GamePlatform.Manual,
            InstallDirectory = @"D:\Games\EldenRing",
            ExecutablePath = @"D:\Games\EldenRing\Game\eldenring.exe"
        };

        var ritual = new GameLaunchRitual
        {
            IsEnabled = true,
            CompanionApps = [new CompanionAppConfig { ExecutablePath = @"D:\Companions\OverlayHelper\OverwolfCompanion.exe" }]
        };

        var sweeper = new BackgroundAppSweeperService(new FakeSnapshotProvider(1, 999, snapshots), new FakeTerminationController(), @"C:\Windows");
        var preview = sweeper.BuildPreview(new AppSettings { EnableBackgroundAppSweep = true, BackgroundSweepExceptions = [] }, game, ritual);

        Assert.Single(preview.WillClose);
        Assert.Equal("brave", preview.WillClose[0].ProcessName);
        Assert.Contains(preview.Protected, g => g.ProcessName == "GameShelf" && g.Status == SweepProtectionStatus.ProtectedSelfOrTarget);
        Assert.Contains(preview.Protected, g => g.ProcessName == "eldenring" && g.Status == SweepProtectionStatus.ProtectedSelfOrTarget);
        Assert.Contains(preview.Protected, g => g.ProcessName == "modengine2_launcher" && g.Status == SweepProtectionStatus.ProtectedSelfOrTarget);
        Assert.Contains(preview.Protected, g => g.ProcessName == "OverwolfCompanion" && g.Status == SweepProtectionStatus.ProtectedCompanion);
    }

    [Fact]
    public async Task MultiProcessGrouping_CombinesRam_AndDeduplicatesRelaunchPathToExactlyOnce()
    {
        var chromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
        var snapshots = new List<RunningProcessSnapshot>();
        for (int i = 0; i < 10; i++)
        {
            snapshots.Add(new RunningProcessSnapshot(
                ProcessId: 600 + i,
                SessionId: 1,
                ProcessName: "chrome",
                ExecutablePath: chromePath,
                ProductName: "Google Chrome",
                FileDescription: "Google Chrome",
                WorkingSetBytes: 150 * Mb,
                HasVisibleMainWindow: i == 0));
        }

        var terminator = new FakeTerminationController();
        // When main window PID 600 receives WM_CLOSE, all 10 Chrome processes exit cleanly!
        terminator.OnGracefulClose = pid =>
        {
            if (pid == 600)
            {
                for (int i = 0; i < 10; i++) terminator.MarkExited(600 + i);
            }
            return true;
        };

        var sweeper = new BackgroundAppSweeperService(
            new FakeSnapshotProvider(1, 999, snapshots),
            terminator,
            @"C:\Windows",
            gracefulWaitTimeoutMs: 60,
            pollIntervalMs: 10);

        var settings = new AppSettings
        {
            EnableBackgroundAppSweep = true,
            BackgroundSweepMode = BackgroundSweepMode.SafeGracefulOnly,
            BackgroundSweepExceptions = []
        };

        var preview = sweeper.BuildPreview(settings);
        Assert.Single(preview.WillClose);
        Assert.Equal("Google Chrome", preview.WillClose[0].FriendlyName);
        Assert.Equal(10, preview.WillClose[0].ProcessCount);
        Assert.Equal(1500 * Mb, preview.WillClose[0].TotalWorkingSetBytes);
        Assert.Equal(1500 * Mb, preview.EstimatedRamToFreeBytes);

        var game = new Game { Id = "g_test", Title = "Test Game", Platform = GamePlatform.Manual };
        var exec = await sweeper.ExecuteSweepAsync(game, settings);

        Assert.True(exec.WasEnabled);
        Assert.Equal(1, exec.ClosedAppCount);
        Assert.Equal(10, exec.ClosedProcessCount);
        Assert.Equal(1500 * Mb, exec.EstimatedRamFreedBytes);
        Assert.Single(exec.RelaunchExecutablePaths); // Deduplicated: exactly ONE chrome.exe relaunch!
        Assert.Equal(chromePath, exec.RelaunchExecutablePaths[0], ignoreCase: true);
        Assert.Empty(terminator.TerminatedBackgroundPids);
    }

    [Fact]
    public void UserExceptionsAndPerGameOverrides_MatchProcessName_Exe_ProductKeyword_FullPath_AndPerGameExtras()
    {
        var snapshots = new List<RunningProcessSnapshot>
        {
            new(701, 1, "Spotify", @"C:\Users\U\AppData\Roaming\Spotify\Spotify.exe", "Spotify", "Spotify", 220 * Mb, true),
            new(702, 1, "Discord", @"C:\Users\U\AppData\Local\Discord\Discord.exe", "Discord", "Discord", 310 * Mb, true),
            new(703, 1, "nvprofileinspector", @"D:\Utils\NVPI\nvprofileinspector.exe", "NVIDIA Profile Inspector", "NVIDIA Tool", 40 * Mb, true),
            new(704, 1, "Code", @"C:\Users\U\AppData\Local\Programs\Microsoft VS Code\Code.exe", "Visual Studio Code", "Code", 450 * Mb, true),
            new(705, 1, "mytool", @"D:\CustomTools\MyTool\mytool.exe", "Custom Utility", "MyTool", 60 * Mb, false),
            new(706, 1, "obs64", @"C:\Program Files\obs-studio\bin\64bit\obs64.exe", "OBS Studio", "OBS", 280 * Mb, true),
            new(707, 1, "firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe", "Firefox", "Firefox", 520 * Mb, true)
        };

        var sweeper = new BackgroundAppSweeperService(new FakeSnapshotProvider(1, 999, snapshots), new FakeTerminationController(), @"C:\Windows");

        var settings = new AppSettings
        {
            EnableBackgroundAppSweep = true,
            ProtectHardwareAndGpuApps = false,
            BackgroundSweepExceptions =
            [
                "spotify",                          // case-insensitive process name
                "NVIDIA",                           // friendly product keyword
                "VS Code",                          // friendly quick-add alias
                @"D:\CustomTools\MyTool\mytool.exe",// full executable path
                "OBS"                               // quick-add alias -> obs64
            ]
        };

        var ritualWithDiscord = new GameLaunchRitual
        {
            BackgroundSweepOverride = BackgroundSweepOverride.UseGlobal,
            AdditionalSweepExceptions = ["Discord.exe"] // .exe filename per-game exception!
        };

        var preview = sweeper.BuildPreview(settings, new Game { Id = "g_mp", Title = "Co-op Game" }, ritualWithDiscord);

        Assert.Single(preview.WillClose);
        Assert.Equal("firefox", preview.WillClose[0].ProcessName);
        Assert.Equal(6, preview.Protected.Count);
        Assert.Contains(preview.Protected, g => g.ProcessName == "Spotify" && g.MatchedUserException == "spotify");
        Assert.Contains(preview.Protected, g => g.ProcessName == "Discord" && g.StatusReason == "Per-Game Exception");
        Assert.Contains(preview.Protected, g => g.ProcessName == "nvprofileinspector" && g.MatchedUserException == "NVIDIA");
        Assert.Contains(preview.Protected, g => g.ProcessName == "Code" && g.MatchedUserException == "VS Code");
        Assert.Contains(preview.Protected, g => g.ProcessName == "mytool");
        Assert.Contains(preview.Protected, g => g.ProcessName == "obs64");

        // Per-game override logic
        Assert.True(sweeper.ShouldRunSweep(new AppSettings { EnableBackgroundAppSweep = true }, new GameLaunchRitual { BackgroundSweepOverride = BackgroundSweepOverride.UseGlobal }));
        Assert.False(sweeper.ShouldRunSweep(new AppSettings { EnableBackgroundAppSweep = true }, new GameLaunchRitual { BackgroundSweepOverride = BackgroundSweepOverride.ForceDisable }));
        Assert.True(sweeper.ShouldRunSweep(new AppSettings { EnableBackgroundAppSweep = false }, new GameLaunchRitual { BackgroundSweepOverride = BackgroundSweepOverride.ForceEnable }));
        Assert.False(sweeper.ShouldRunSweep(new AppSettings { EnableBackgroundAppSweep = false }, new GameLaunchRitual { BackgroundSweepOverride = BackgroundSweepOverride.UseGlobal }));
    }

    [Fact]
    public async Task SafeGracefulOnly_Vs_IncludeTrayBackgroundApps_NeverForceKillsVisibleUnsavedWindows()
    {
        var snapshots = new List<RunningProcessSnapshot>
        {
            // App A: Visible window with UNSAVED document (refuses WM_CLOSE and keeps visible window open!)
            new(801, 1, "WINWORD", @"C:\Program Files\Microsoft Office\WINWORD.EXE", "Microsoft Word", "Word", 300 * Mb, true),
            // App B: Hidden tray/background app (no visible window)
            new(802, 1, "Telegram", @"C:\Users\U\AppData\Roaming\Telegram Desktop\Telegram.exe", "Telegram Desktop", "Telegram", 180 * Mb, false),
            // App C: Normal browser window that exits cleanly on WM_CLOSE
            new(803, 1, "firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe", "Firefox", "Firefox", 420 * Mb, true)
        };

        var game = new Game { Id = "g_mode", Title = "Mode Test", Platform = GamePlatform.Manual };

        // 1. SafeGracefulOnly: ONLY closes Firefox via WM_CLOSE; leaves Word AND hidden Telegram untouched!
        var termSafe = new FakeTerminationController();
        termSafe.VisibleWindowPids.Add(801);
        termSafe.VisibleWindowPids.Add(803);
        termSafe.OnGracefulClose = pid =>
        {
            if (pid == 803) termSafe.MarkExited(803);
            // PID 801 stays alive with visible unsaved-changes dialog!
            return true;
        };

        var sweeperSafe = new BackgroundAppSweeperService(new FakeSnapshotProvider(1, 999, snapshots), termSafe, @"C:\Windows", gracefulWaitTimeoutMs: 50, pollIntervalMs: 10);
        var safeResult = await sweeperSafe.ExecuteSweepAsync(game, new AppSettings
        {
            EnableBackgroundAppSweep = true,
            BackgroundSweepMode = BackgroundSweepMode.SafeGracefulOnly,
            BackgroundSweepExceptions = []
        });

        Assert.Equal(1, safeResult.ClosedAppCount);
        Assert.Contains("Firefox", safeResult.ClosedAppNames);
        Assert.Equal(1, safeResult.SkippedUnsavedWindowCount);
        Assert.Empty(termSafe.TerminatedBackgroundPids); // ZERO background kills in SafeGracefulOnly
        Assert.Single(safeResult.RelaunchExecutablePaths);
        Assert.DoesNotContain(safeResult.RelaunchExecutablePaths, p => p.Contains("WINWORD", StringComparison.OrdinalIgnoreCase));

        // 2. IncludeTrayBackgroundApps: closes Firefox via WM_CLOSE, terminates hidden Telegram (no window),
        //    and STILL REFUSES to force-kill Word because it still has a visible window!
        var termTray = new FakeTerminationController();
        termTray.VisibleWindowPids.Add(801);
        termTray.VisibleWindowPids.Add(803);
        termTray.OnGracefulClose = pid =>
        {
            if (pid == 803) termTray.MarkExited(803);
            return true;
        };

        var sweeperTray = new BackgroundAppSweeperService(new FakeSnapshotProvider(1, 999, snapshots), termTray, @"C:\Windows", gracefulWaitTimeoutMs: 50, pollIntervalMs: 10);
        var trayResult = await sweeperTray.ExecuteSweepAsync(game, new AppSettings
        {
            EnableBackgroundAppSweep = true,
            BackgroundSweepMode = BackgroundSweepMode.IncludeTrayBackgroundApps,
            BackgroundSweepExceptions = []
        });

        Assert.Equal(2, trayResult.ClosedAppCount);
        Assert.Equal(1, trayResult.SkippedUnsavedWindowCount);
        Assert.Single(termTray.TerminatedBackgroundPids);
        Assert.Equal(802, termTray.TerminatedBackgroundPids[0]); // ONLY hidden Telegram terminated
        Assert.DoesNotContain(801, termTray.TerminatedBackgroundPids); // Word NEVER killed!
        Assert.Equal(2, trayResult.RelaunchExecutablePaths.Count);
        Assert.DoesNotContain(trayResult.RelaunchExecutablePaths, p => p.Contains("WINWORD", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GameRitualService_PersistsDeduplicatedSweptApps_AndCrashRecoveryRelaunchesOnce_PlusCrashDoctorHint()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_V22_Ritual_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var logger = new DiscoveryLogger(paths);

            var appsDir = Path.Combine(tempDir, "apps");
            var gameDir = Path.Combine(tempDir, "game");
            Directory.CreateDirectory(appsDir);
            Directory.CreateDirectory(gameDir);

            var chromeStubExe = Path.Combine(appsDir, "chrome.exe");
            var telegramStubExe = Path.Combine(appsDir, "telegram.exe");
            var gameExe = Path.Combine(gameDir, "starfield.exe");
            await File.WriteAllBytesAsync(chromeStubExe, new byte[64]);
            await File.WriteAllBytesAsync(telegramStubExe, new byte[64]);
            await File.WriteAllBytesAsync(gameExe, new byte[64]);

            var game = new Game
            {
                Id = "g_sf",
                Title = "Starfield",
                Platform = GamePlatform.Steam,
                InstallDirectory = gameDir,
                ExecutablePath = gameExe
            };
            await repo.UpsertGameAsync(game);

            var snapshots = new List<RunningProcessSnapshot>
            {
                new(901, 1, "chrome", chromeStubExe, "Google Chrome", "Chrome", 400 * Mb, true),
                new(902, 1, "chrome", chromeStubExe, "Google Chrome", "Chrome", 350 * Mb, false),
                new(903, 1, "chrome", chromeStubExe, "Google Chrome", "Chrome", 250 * Mb, false),
                new(904, 1, "telegram", telegramStubExe, "Telegram", "Telegram", 120 * Mb, false),
                new(905, 1, "steam", @"C:\Steam\steam.exe", "Steam", "Steam", 200 * Mb, false)
            };

            var terminator = new FakeTerminationController();
            terminator.VisibleWindowPids.Add(901);
            terminator.OnGracefulClose = pid =>
            {
                if (pid == 901)
                {
                    terminator.MarkExited(901);
                    terminator.MarkExited(902);
                    terminator.MarkExited(903);
                }
                return true;
            };

            var sweeper = new BackgroundAppSweeperService(
                new FakeSnapshotProvider(1, 9999, snapshots),
                terminator,
                @"C:\Windows",
                gracefulWaitTimeoutMs: 50,
                pollIntervalMs: 10);

            var relaunchedPaths = new List<string>();
            var ritualSvc = new GameRitualService(
                repo,
                logger: logger,
                processStarter: psi => { relaunchedPaths.Add(psi.FileName); return null; },
                backgroundSweeper: sweeper);

            var settings = new AppSettings
            {
                EnableBackgroundAppSweep = true,
                BackgroundSweepMode = BackgroundSweepMode.IncludeTrayBackgroundApps,
                RelaunchSweptAppsOnExit = true,
                BackgroundSweepExceptions = []
            };

            // 1. Pre-launch runs Focus Sweep even when game has NO custom GameLaunchRitual!
            var preResult = await ritualSvc.ExecutePreLaunchRitualAsync(game, settings);
            Assert.True(preResult.RitualApplied);
            Assert.NotNull(preResult.SweepResult);
            Assert.Equal(2, preResult.SweepResult!.ClosedAppCount); // Chrome (3 procs grouped -> 1) + Telegram
            Assert.Equal(1120 * Mb, preResult.SweepResult.EstimatedRamFreedBytes);

            // Closed apps are NOT persisted for auto-relaunch and stay closed when the game exits!
            Assert.Null(await repo.GetActiveRitualStateAsync(game.Id));
            await ritualSvc.ExecutePostExitRitualAsync(game.Id);
            Assert.Empty(relaunchedPaths);

            // 2. Even if a legacy ActiveRitualState row had ClosedProcessPaths from an older build, recovery NEVER reopens them!
            await repo.UpsertActiveRitualStateAsync(new ActiveRitualState
            {
                GameId = game.Id,
                StartedAtUtc = DateTime.UtcNow,
                ClosedProcessPaths = [chromeStubExe, telegramStubExe]
            });

            var freshAfterCrash = new GameRitualService(
                repo,
                processStarter: psi => { relaunchedPaths.Add(psi.FileName); return null; });
            int recovered = await freshAfterCrash.RecoverCrashedRitualsOnStartupAsync();
            Assert.Equal(1, recovered);
            Assert.Empty(relaunchedPaths);
            Assert.Null(await repo.GetActiveRitualStateAsync(game.Id));

            // 3. Crash Doctor high_memory_pressure suggests Focus Sweep when EnableBackgroundAppSweep is OFF
            var crashDoctor = new CrashDoctorService(repo);
            var health = new SessionHealthSummary
            {
                GameId = game.Id,
                SampleCount = 4,
                PeakGameRamBytes = 10L * 1024 * Mb,
                AvgGameRamBytes = 8L * 1024 * Mb,
                PeakSystemRamPercent = 96,
                LastSystemRamPercent = 96,
                HadMemoryPressure = true,
                HighMemoryPressureSeconds = 45
            };
            var crashExit = new GameSessionEndedEventArgs
            {
                GameId = game.Id,
                StartedUtc = DateTime.UtcNow.AddMinutes(-20),
                EndedUtc = DateTime.UtcNow,
                RawDurationSeconds = 1200,
                EffectiveDurationSeconds = 1200,
                WasRecorded = true,
                ExitCode = unchecked((int)0xC0000005),
                ExitCodeAvailable = true,
                ExecutablePath = gameExe,
                WorkingDirectory = tempDir
            };

            var diagOff = await crashDoctor.DiagnoseSessionExitAsync(game, crashExit, new AppSettings { EnableCrashDoctor = true, EnableBackgroundAppSweep = false }, sessionHealth: health);
            Assert.True(diagOff.HasValue);
            Assert.Contains("Focus Sweep", diagOff!.Value.Details.PlainSummary);
            Assert.Contains(diagOff.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.OpenFocusSweepSettings);
            Assert.Contains(diagOff.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.OpenLaunchRitual);

            // When Focus Sweep is already ON, OpenFocusSweepSettings action is omitted
            var diagOn = await crashDoctor.DiagnoseSessionExitAsync(game, crashExit, new AppSettings { EnableCrashDoctor = true, EnableBackgroundAppSweep = true }, sessionHealth: health);
            Assert.True(diagOn.HasValue);
            Assert.DoesNotContain(diagOn!.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.OpenFocusSweepSettings);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsViewAndDetailsPanel_RenderFocusSweepUi_AndCaptureShowcaseWhenRequested()
    {
        var outDir = Environment.GetEnvironmentVariable("GAMESHELF_V220_SCREENSHOT_DIR");
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_V22_Ui_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            WpfStaTestHost.Run(() =>
            {
                var paths = new AppPaths(tempDir);
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                settingsSvc.LoadAsync().GetAwaiter().GetResult();
                settingsSvc.Current.EnableBackgroundAppSweep = true;
                settingsSvc.Current.BackgroundSweepMode = BackgroundSweepMode.IncludeTrayBackgroundApps;
                settingsSvc.Current.RelaunchSweptAppsOnExit = true;
                settingsSvc.Current.ProtectHardwareAndGpuApps = true;
                settingsSvc.Current.BackgroundSweepExceptions = ["Spotify", "NVIDIA", "Discord"];
                settingsSvc.Current.AutoFetchArtwork = false;
                settingsSvc.Current.UseOnlineGameInfo = false;
                settingsSvc.SaveAsync(settingsSvc.Current).GetAwaiter().GetResult();

                var fakeSnaps = new List<RunningProcessSnapshot>
                {
                    new(1001, 1, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", "Chrome", 1420 * Mb, true),
                    new(1002, 1, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", "Chrome", 380 * Mb, false),
                    new(1003, 1, "Code", @"C:\Users\U\AppData\Local\Programs\Microsoft VS Code\Code.exe", "Visual Studio Code", "VS Code", 640 * Mb, true),
                    new(1004, 1, "Telegram", @"C:\Users\U\AppData\Roaming\Telegram Desktop\Telegram.exe", "Telegram Desktop", "Telegram", 210 * Mb, false),
                    new(1005, 1, "Spotify", @"C:\Users\U\AppData\Roaming\Spotify\Spotify.exe", "Spotify", "Spotify", 260 * Mb, true),
                    new(1006, 1, "Discord", @"C:\Users\U\AppData\Local\Discord\Discord.exe", "Discord", "Discord", 310 * Mb, true),
                    new(1007, 1, "NVIDIA Overlay", @"C:\Program Files\NVIDIA Corporation\NVIDIA App\CEF\NVIDIA Overlay.exe", "NVIDIA Overlay", "NVIDIA", 150 * Mb, false),
                    new(1008, 1, "lghub_agent", @"C:\Program Files\LGHUB\lghub_agent.exe", "Logitech G HUB", "LGHUB", 85 * Mb, false)
                };

                var sweeper = new BackgroundAppSweeperService(new FakeSnapshotProvider(1, 9999, fakeSnaps), new FakeTerminationController(), @"C:\Windows");
                var logger = new DiscoveryLogger(paths);
                var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new StubDialogService();

                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths, backgroundAppSweeper: sweeper);
                settingsVm.LoadFromCurrent();
                PumpUntil(settingsVm.ToggleSweepPreviewCommand.ExecuteAsync(null));
                settingsVm.ToggleSweepProtectedCommand.Execute(null);

                Assert.Equal(3, settingsVm.SweepPreviewWillClose.Count);
                Assert.Contains("3 apps will close", settingsVm.SweepPreviewSummaryText);

                // Verify 1-click "Keep (Exception)" moves Telegram into Protected immediately!
                var telegramRow = settingsVm.SweepPreviewWillClose.First(x => x.ProcessName == "Telegram");
                PumpUntil(settingsVm.KeepAppFromPreviewCommand.ExecuteAsync(telegramRow));
                Assert.Equal(2, settingsVm.SweepPreviewWillClose.Count);
                Assert.Contains(settingsVm.BackgroundSweepExceptions, e => string.Equals(e, "Telegram", StringComparison.OrdinalIgnoreCase));

                // Restore 3-app preview for screenshot showcase
                PumpUntil(settingsVm.RemoveSweepExceptionCommand.ExecuteAsync("Telegram"));
                Assert.Equal(3, settingsVm.SweepPreviewWillClose.Count);

                // Render SettingsView & capture Focus Sweep card when screenshot dir is set
                var settingsView = new SettingsView { DataContext = settingsVm };
                var hostWin = new Window
                {
                    Width = 1120,
                    Height = 920,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    Background = new SolidColorBrush(Color.FromRgb(18, 20, 26)),
                    Content = settingsView
                };
                hostWin.Show();
                WpfStaTestHost.Pump(160);

                if (settingsView.FindName("FocusSweepSettingsCard") is FrameworkElement cardEl &&
                    FindDescendant<ScrollViewer>(settingsView) is { } sv)
                {
                    var pt = cardEl.TranslatePoint(new Point(0, -28), settingsView);
                    sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset + pt.Y));
                    WpfStaTestHost.Pump(160);
                }

                if (!string.IsNullOrWhiteSpace(outDir))
                {
                    Directory.CreateDirectory(outDir);
                    CaptureElement(hostWin, Path.Combine(outDir, "v220_01_settings_focus_sweep.png"));
                }
                hostWin.Close();

                // Also verify Per-Game Focus Sweep UI in GameDetailsPanel!
                var dummyExe = Path.Combine(tempDir, "helldivers2.exe");
                File.WriteAllBytes(dummyExe, new byte[64]);
                var ritual = new GameLaunchRitual
                {
                    IsEnabled = false,
                    BackgroundSweepOverride = BackgroundSweepOverride.ForceEnable,
                    AdditionalSweepExceptions = ["Discord", "OBS"]
                };
                var game = new Game
                {
                    Id = "g_hd2",
                    Title = "Helldivers 2",
                    Platform = GamePlatform.Steam,
                    InstallDirectory = tempDir,
                    ExecutablePath = dummyExe,
                    LaunchRitualJson = GameRitualService.SerializeRitual(ritual)
                };
                repo.UpsertGameAsync(game).GetAwaiter().GetResult();

                var orch = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orch, logger);
                using var launcher = new GameLauncherService(repo);
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                using var mainVm = new MainViewModel(repo, orch, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm);
                PumpUntil(mainVm.InitializeAsync(allowAutoScan: false));
                mainVm.SelectedGame = mainVm.AllGamesSnapshot.First(g => g.Id == "g_hd2");

                Assert.Equal(BackgroundSweepOverride.ForceEnable, mainVm.SelectedRitualSweepOverride?.Value);
                Assert.Equal(2, mainVm.SelectedGameSweepExceptions.Count);
                Assert.Contains("Discord", mainVm.SelectedGameSweepExceptions);
                Assert.Contains("OBS", mainVm.SelectedGameSweepExceptions);

                var detailsPanel = new GameDetailsPanel { DataContext = mainVm };
                var detailsWin = new Window
                {
                    Width = 480,
                    Height = 760,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    Background = new SolidColorBrush(Color.FromRgb(18, 20, 26)),
                    Content = detailsPanel
                };
                detailsWin.Show();
                WpfStaTestHost.Pump(160);

                if (FindDescendant<ScrollViewer>(detailsPanel) is { } dsv)
                {
                    dsv.ScrollToVerticalOffset(dsv.ScrollableHeight * 0.62);
                    WpfStaTestHost.Pump(160);
                }

                if (!string.IsNullOrWhiteSpace(outDir))
                {
                    CaptureElement(detailsWin, Path.Combine(outDir, "v220_02_details_per_game_sweep.png"));
                }
                detailsWin.Close();
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void PumpUntil(Task task, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            WpfStaTestHost.Pump(25);
        }
        if (!task.IsCompleted)
        {
            throw new TimeoutException($"Async WPF task did not complete within {timeoutMs} ms.");
        }
        task.GetAwaiter().GetResult();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static void CaptureElement(FrameworkElement element, string outputPath)
    {
        element.UpdateLayout();
        int w = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private sealed class FakeSnapshotProvider : IRunningProcessSnapshotProvider
    {
        private readonly IReadOnlyList<RunningProcessSnapshot> _snapshots;
        public FakeSnapshotProvider(int sessionId, int currentPid, IReadOnlyList<RunningProcessSnapshot> snapshots)
        {
            CurrentSessionId = sessionId;
            CurrentProcessId = currentPid;
            _snapshots = snapshots;
        }
        public int CurrentSessionId { get; }
        public int CurrentProcessId { get; }
        public IReadOnlyList<RunningProcessSnapshot> CaptureSnapshot() => _snapshots;
    }

    private sealed class FakeTerminationController : IProcessTerminationController
    {
        private readonly HashSet<int> _exited = new();
        public HashSet<int> VisibleWindowPids { get; } = new();
        public List<int> GracefulRequestedPids { get; } = new();
        public List<int> TerminatedBackgroundPids { get; } = new();
        public Func<int, bool>? OnGracefulClose { get; set; }

        public void MarkExited(int pid) => _exited.Add(pid);

        public bool TryRequestGracefulClose(int processId)
        {
            GracefulRequestedPids.Add(processId);
            return OnGracefulClose?.Invoke(processId) ?? true;
        }

        public bool HasProcessExited(int processId) => _exited.Contains(processId);

        public bool HasVisibleMainWindow(int processId) => !_exited.Contains(processId) && VisibleWindowPids.Contains(processId);

        public bool TryTerminateBackgroundProcess(int processId)
        {
            if (VisibleWindowPids.Contains(processId) && !_exited.Contains(processId)) return false;
            TerminatedBackgroundPids.Add(processId);
            _exited.Add(processId);
            return true;
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false) => false;
        public void ShowAlertDialog(string title, string message) { }
        public string? PickImageFile(string title = "Select Cover Image") => null;
        public string? PickExecutableFile(string? initialDirectory = null) => null;
        public string? PickGameExecutableOrShortcut(string? initialDirectory = null) => null;
        public string? PickFolder(string title = "Select Folder") => null;
        public string? PickSaveLogPath(string defaultFileName = "discovery.log") => null;
        public string? PickSaveCsvPath(string defaultFileName = "GameShelf_playtime.csv") => null;
        public string? PickSaveMarkdownPath(string defaultFileName = "GameShelf_journal.md") => null;
        public GameCollection? ShowCollectionEditorDialog(GameCollection? existing, Func<string, bool> isDuplicateName, bool canPinToHome) => null;
        public IReadOnlyList<string>? ShowCollectionGamePickerDialog(string collectionName, IReadOnlyList<Game> allGames, IReadOnlySet<string> alreadyInCollection) => null;
        public void OpenFolderInExplorer(string path) { }
        public void OpenFileWithDefaultApp(string filePath) { }
    }
}
