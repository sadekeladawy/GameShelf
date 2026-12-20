using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using GameShelf.App;
using GameShelf.App.Controls;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.App.Views;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using GameShelf.Core.Services.PlaytimeImport;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V165HideToTrayTests
{
    private const int WmHotkey = 0x0312;
    private const int WmTrayLButtonUp = 0x0202;

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_HideToTray_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static void RunOnSta(Action action) => WpfStaTestHost.Run(action);

    private static void PumpUi(int waitMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            Application.Current?.Dispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(static () => { }));
            Thread.Sleep(15);
        }
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            Application.Current?.Dispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(static () => { }));
            Thread.Sleep(15);
        }
    }

    private static string GetWindowedTestExePath() =>
        Path.Combine(AppContext.BaseDirectory, "TestGame", "GameShelf.TestGame.exe");

    private static void TerminateProcessSafe(int? pid)
    {
        if (!pid.HasValue || pid.Value <= 0) return;
        try
        {
            using var proc = Process.GetProcessById(pid.Value);
            if (!proc.HasExited)
            {
                proc.CloseMainWindow();
                if (!proc.WaitForExit(400))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1000);
                }
            }
        }
        catch { }
    }

    // ==================== 1. DB MIGRATION (v8 -> v9) & SETTINGS UPGRADE MIGRATION ====================

    [Fact]
    public async Task Migration_V8ToV9_CreatesBackup_PreservesData_AndMigratesSettingsToDefaultOn()
    {
        var tempDir = CreateTempDir("mig9");
        try
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            // Seed a genuine v1.6.5 (SchemaVersion = 8) database without hide_on_launch_override
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (8, '2026-11-29T16:00:00Z');
                    CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NULL, UpdatedUtc TEXT NOT NULL);
                    CREATE TABLE Games (
                        Id TEXT PRIMARY KEY,
                        Title TEXT NOT NULL,
                        Platform INTEGER NOT NULL,
                        PlatformGameId TEXT NULL,
                        DiscoverySource TEXT NOT NULL DEFAULT '',
                        InstallDirectory TEXT NOT NULL,
                        NormalizedInstallDir TEXT NOT NULL,
                        ExecutablePath TEXT NOT NULL,
                        NormalizedExecutablePath TEXT NOT NULL,
                        LaunchMethod INTEGER NOT NULL DEFAULT 0,
                        LaunchUri TEXT NULL,
                        LaunchArguments TEXT NULL,
                        WorkingDirectory TEXT NULL,
                        CoverImagePath TEXT NULL,
                        CoverKind INTEGER NOT NULL DEFAULT 0,
                        BackgroundImagePath TEXT NULL,
                        IconImagePath TEXT NULL,
                        IconPixelWidth INTEGER NOT NULL DEFAULT 0,
                        IconPixelHeight INTEGER NOT NULL DEFAULT 0,
                        GeneratedCoverSignature TEXT NULL,
                        ArtworkLastFailedUtc TEXT NULL,
                        ReleaseYear INTEGER NULL,
                        IsFavorite INTEGER NOT NULL DEFAULT 0,
                        IsInstalled INTEGER NOT NULL DEFAULT 1,
                        NeedsAttention INTEGER NOT NULL DEFAULT 0,
                        AttentionReason TEXT NULL,
                        CandidateExecutablesJson TEXT NULL,
                        UserCustomizedTitle INTEGER NOT NULL DEFAULT 0,
                        UserCustomizedExecutable INTEGER NOT NULL DEFAULT 0,
                        UserCustomizedCover INTEGER NOT NULL DEFAULT 0,
                        LastPlayedUtc TEXT NULL,
                        TotalPlaytimeSeconds INTEGER NOT NULL DEFAULT 0,
                        imported_playtime_seconds INTEGER NOT NULL DEFAULT 0,
                        imported_source TEXT NULL,
                        imported_at TEXT NULL,
                        imported_last_played TEXT NULL,
                        playtime_locked INTEGER NOT NULL DEFAULT 0,
                        ambient_color TEXT NULL,
                        suppress_resume_note_prompt INTEGER NOT NULL DEFAULT 0,
                        manual_typical_session_minutes INTEGER NULL,
                        manual_typical_session_max_minutes INTEGER NULL,
                        run_as_administrator INTEGER NOT NULL DEFAULT 0,
                        suppress_crash_doctor INTEGER NOT NULL DEFAULT 0,
                        AddedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    INSERT INTO Games (Id, Title, Platform, DiscoverySource, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, LaunchMethod, TotalPlaytimeSeconds, imported_playtime_seconds, AddedUtc, UpdatedUtc)
                    VALUES ('g1', 'Hades II', 1, 'Steam', 'C:\Games\HadesII', 'c:\games\hadesii', 'C:\Games\HadesII\Hades2.exe', 'c:\games\hadesii\hades2.exe', 0, 7200, 3600, '2026-11-01T00:00:00Z', '2026-11-29T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            // Verify backup was created before migrating v8 -> v9
            var backups = Directory.GetFiles(paths.DataDirectory, "gameshelf.db.v8_*.bak");
            Assert.NotEmpty(backups);

            await using (var vConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await vConn.OpenAsync();
                await using var vCmd = vConn.CreateCommand();
                vCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                Assert.True(Convert.ToInt32(await vCmd.ExecuteScalarAsync()) >= 9);
            }

            var loaded = await repo.GetByIdAsync("g1");
            Assert.NotNull(loaded);
            Assert.Equal("Hades II", loaded!.Title);
            Assert.Equal(7200, loaded.TotalPlaytimeSeconds);
            Assert.Equal(3600, loaded.ImportedPlaytimeSeconds);
            Assert.Equal(HideOnLaunchOverride.Default, loaded.HideOnLaunchOverride);

            await repo.SetGameHideOnLaunchOverrideAsync("g1", HideOnLaunchOverride.Never);
            Assert.Equal(HideOnLaunchOverride.Never, (await repo.GetByIdAsync("g1"))!.HideOnLaunchOverride);

            await repo.SetGameHideOnLaunchOverrideAsync("g1", HideOnLaunchOverride.Always);
            Assert.Equal(HideOnLaunchOverride.Always, (await repo.GetByIdAsync("g1"))!.HideOnLaunchOverride);

            // Settings migration: simulate an older v1.6.4 settings JSON that had MinimizeOnGameLaunch=false
            // and did NOT have HideToTrayOnGameLaunch / HideToTrayOnGameLaunchUserSet
            await repo.SetSettingAsync("AppSettingsJson", """
                {
                  "MinimizeOnGameLaunch": false,
                  "KeepRunningInTray": true,
                  "EnableAnimations": false
                }
                """);

            var settingsSvc = new SettingsService(repo);
            var migrated = await settingsSvc.LoadAsync();
            Assert.True(migrated.HideToTrayOnGameLaunch); // Migrated to ON for upgrading users!
            Assert.False(migrated.HideToTrayOnGameLaunchUserSet);

            // Now user explicitly turns it OFF -> must remain OFF on future loads
            migrated.HideToTrayOnGameLaunch = false;
            migrated.HideToTrayOnGameLaunchUserSet = true;
            await settingsSvc.SaveAsync(migrated);

            var settingsSvc2 = new SettingsService(repo);
            var reloaded = await settingsSvc2.LoadAsync();
            Assert.False(reloaded.HideToTrayOnGameLaunch);
            Assert.True(reloaded.HideToTrayOnGameLaunchUserSet);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void GroupedCopiesCanChooseLaunchMethodAndSaveProgress()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("grouped");
            try
            {
                using var harness = TestWindowHarness.Create(tempDir, uriStarter:null);
                var a = new Game { Id="steam", Title="Shared", Platform=GamePlatform.Steam,
                    InstallDirectory=tempDir,ExecutablePath=Path.Combine(tempDir,"steamgame.exe"),
                    LaunchUri="steam://rungameid/123",IsInstalled=true };
                var b = new Game { Id="epic", Title="Shared", Platform=GamePlatform.Epic,
                    InstallDirectory=Path.Combine(tempDir,"epic"), ExecutablePath=Path.Combine(tempDir,"epic","test.exe"),
                    LaunchUri="com.epicgames.launcher://test",IsInstalled=true };
                harness.SeedGames(a,b);
                var vm=harness.MainVm;
                vm.NavigateCommand.Execute(NavigationSection.AllGames);
                vm.SelectedGame=Assert.Single(vm.FilteredGames);
                Assert.Equal(4,vm.Targets.Count);
                harness.RunAsync(()=>vm.ChooseTargetAsync(vm.Targets.Single(t=>t.Id=="epic:exe")));
                Assert.Equal("epic",Assert.Single(vm.FilteredGames).Id);
                Assert.Equal("epic:exe",vm.CurrentTarget);
                Assert.Equal(LaunchMethod.DirectExecutable,vm.SelectedGame!.LaunchMethod);
                vm.ProgressText="65";
                vm.Milestones="Through the gate";
                harness.RunAsync(()=>vm.SaveProgressCommand.ExecuteAsync(null));
                vm.SelectedGame=null;
                vm.SelectedGame=vm.FilteredGames.Single();
                Assert.Equal("65",vm.ProgressText);
                Assert.Equal("Through the gate",vm.Milestones);
                vm.Layout.SeparateCopies=true;
                harness.RunAsync(vm.SavePreferencesAsync);
                Assert.Equal(2,vm.FilteredGames.Count);
            }
            finally { Cleanup(tempDir); }
        });
    }

    [Fact]
    public void TrayUnavailableKeepsWindowReachableInTaskbar()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("missingtray");
            try
            {
                using var harness = TestWindowHarness.Create(tempDir, uriStarter:null, simulateTrayFailure:true);
                harness.MainWindow.Show();
                Assert.False(harness.RunAsync(()=>harness.WindowTrayService.HideForGameAsync(false)));
                Assert.False(harness.TrayService.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);
                Assert.True(harness.MainWindow.IsVisible);
                Assert.Equal(WindowState.Minimized,harness.MainWindow.WindowState);
            }
            finally { Cleanup(tempDir); }
        });
    }

    // ==================== 2. SCENARIO 1: REAL DIRECT EXE FROM LIBRARY CARD + FOCUS CHECK ====================

    [Fact]
    public void Scenario1_DirectExeFromLibraryCard_HidesWindow_RemovesTaskbar_AndKeepsGameFocus()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen1_direct_exe");
            int? launchedPid = null;
            try
            {
                using var harness = TestWindowHarness.Create(tempDir, uriStarter: null);
                var testExe = GetWindowedTestExePath();
                Assert.True(File.Exists(testExe), "Classic Win32 test executable must exist for real direct-EXE test");

                var game = new Game
                {
                    Id = "direct_notepad",
                    Title = "Direct Test App",
                    Platform = GamePlatform.Custom,
                    InstallDirectory = Path.GetDirectoryName(testExe)!,
                    ExecutablePath = testExe,
                    LaunchMethod = LaunchMethod.DirectExecutable,
                    IsInstalled = true
                };
                harness.SeedGames(game);

                // Ensure MainWindow is genuinely visible & in taskbar before launch
                harness.MainWindow.Show();
                harness.MainWindow.ShowInTaskbar = true;
                harness.MainWindow.Activate();
                PumpUi(200);
                var mainHwnd = new WindowInteropHelper(harness.MainWindow).Handle;
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(IsWindowVisible(mainHwnd));
                Assert.True(harness.MainWindow.ShowInTaskbar);

                // Track any spurious activation during/after launch (must be 0!)
                int activationsAfterLaunch = 0;
                harness.MainWindow.Activated += (_, _) => activationsAfterLaunch++;

                // Launch via Library card path
                var card = harness.MainVm.FilteredGames.First(g => g.Id == "direct_notepad");
                var result = harness.RunAsync(() =>
                    harness.MainVm.PlayGameFromSourcePathAsync(card, LaunchSource.MainWindow, "Library card"));

                Assert.True(result.Success, result.ErrorMessage);
                launchedPid = result.ProcessId;
                Assert.True(launchedPid.HasValue && launchedPid.Value > 0);

                // Wait for the test window to appear and settle
                WaitUntil(() => !harness.MainWindow.IsVisible, 2500);
                PumpUi(350);

                // Verify GameShelf is truly hidden (not merely minimized) & removed from taskbar
                Assert.False(harness.MainWindow.IsVisible);
                Assert.False(IsWindowVisible(mainHwnd));
                Assert.False(harness.MainWindow.ShowInTaskbar);
                Assert.Equal(0, activationsAfterLaunch);
                Assert.Equal(1.0, harness.MainWindow.Opacity, precision: 2);
                Assert.True(harness.TrayService.IsVisible);
                Assert.True(harness.TrayService.IsAttached);
                Assert.True(harness.TrayService.HasIconHandle);

                // Verify launched EXE opened a real visible window and GameShelf did NOT steal focus back
                using (var proc = Process.GetProcessById(launchedPid.Value))
                {
                    proc.WaitForInputIdle(2500);
                    WaitUntil(() => { proc.Refresh(); return proc.MainWindowHandle != IntPtr.Zero; }, 2500);
                    Assert.NotEqual(IntPtr.Zero, proc.MainWindowHandle);
                    Assert.True(IsWindowVisible(proc.MainWindowHandle));
                }

                IntPtr fgHwnd = GetForegroundWindow();
                uint fgPid = 0;
                if (fgHwnd != IntPtr.Zero)
                {
                    _ = GetWindowThreadProcessId(fgHwnd, out fgPid);
                    Assert.Equal((uint)launchedPid.Value, fgPid);
                }

                Assert.NotEqual(mainHwnd, fgHwnd);
                Assert.NotEqual((uint)Environment.ProcessId, fgPid);

                // Verify exact debug log line in memory and in discovery.log
                var logLine = Assert.Single(harness.MainVm.RecentLaunchLogEntries);
                Assert.Equal(
                    "Launch requested: Direct Test App via Library card | result: success | hide-to-tray: executed (global setting ON)",
                    logLine);
                var diskLog = File.ReadAllText(harness.Logger.LogFilePath);
                Assert.Contains(logLine, diskLog);
            }
            finally
            {
                TerminateProcessSafe(launchedPid);
                Cleanup(tempDir);
            }
        });
    }

    // ==================== 3. SCENARIOS 2 & 3: STEAM / EPIC / GOG / EA URI LAUNCHES ====================

    [Fact]
    public void Scenarios2And3_UriLaunches_SteamEpicGogEa_HideAfterProcessConfirmation()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen23_uri");
            try
            {
                var startedUris = new List<string>();
                // Simulate OS ShellExecute URI handoff returning null Process (standard when Steam/Epic/GOG/EA handles URI)
                Process? UriStarter(ProcessStartInfo psi)
                {
                    Assert.True(psi.UseShellExecute);
                    startedUris.Add(psi.FileName);
                    return null;
                }

                using var harness = TestWindowHarness.Create(tempDir, uriStarter: UriStarter);
                var games = new[]
                {
                    new Game
                    {
                        Id = "steam_ets2",
                        Title = "Euro Truck Simulator 2",
                        Platform = GamePlatform.Steam,
                        PlatformGameId = "227300",
                        LaunchMethod = LaunchMethod.Auto,
                        LaunchUri = "steam://rungameid/227300",
                        InstallDirectory = tempDir,
                        ExecutablePath = Path.Combine(tempDir, "eurotrucks2.exe"),
                        IsInstalled = true
                    },
                    new Game
                    {
                        Id = "epic_fn",
                        Title = "Fortnite",
                        Platform = GamePlatform.Epic,
                        PlatformGameId = "Fortnite",
                        LaunchMethod = LaunchMethod.Auto,
                        LaunchUri = "com.epicgames.launcher://apps/Fortnite?action=launch&silent=true",
                        InstallDirectory = tempDir,
                        ExecutablePath = Path.Combine(tempDir, "FortniteBootstrapper.exe"),
                        IsInstalled = true
                    },
                    new Game
                    {
                        Id = "gog_tw3",
                        Title = "The Witcher 3",
                        Platform = GamePlatform.Gog,
                        PlatformGameId = "1207664643",
                        LaunchMethod = LaunchMethod.Auto,
                        LaunchUri = "goggalaxy://openGameView/1207664643",
                        InstallDirectory = tempDir,
                        ExecutablePath = Path.Combine(tempDir, "witcher3.exe"),
                        IsInstalled = true
                    },
                    new Game
                    {
                        Id = "ea_fc",
                        Title = "EA SPORTS FC",
                        Platform = GamePlatform.Ea,
                        PlatformGameId = "Origin.OFR.50.0001",
                        LaunchMethod = LaunchMethod.Auto,
                        LaunchUri = "origin2://game/launch/?offerIds=Origin.OFR.50.0001",
                        InstallDirectory = tempDir,
                        ExecutablePath = Path.Combine(tempDir, "FC27.exe"),
                        IsInstalled = true
                    }
                };
                harness.SeedGames(games);

                foreach (var game in games)
                {
                    harness.MainWindow.RestoreFromTray();
                    PumpUi(100);
                    Assert.True(harness.MainWindow.IsVisible);
                    Assert.True(harness.MainWindow.ShowInTaskbar);

                    var res = harness.RunAsync(() =>
                        harness.MainVm.PlayGameByIdAsync(game.Id, LaunchSource.MainWindow, "Library card"));

                    Assert.True(res.Success, $"{game.Title} URI launch should succeed even when Process.Start returns null");
                    Assert.True(res.LaunchedViaUri);
                    Assert.Null(res.ProcessId);

                    WaitUntil(() => !harness.MainWindow.IsVisible, 2000);
                    Assert.False(harness.MainWindow.IsVisible, $"{game.Title} must hide MainWindow");
                    Assert.False(harness.MainWindow.ShowInTaskbar, $"{game.Title} must remove taskbar button");
                    Assert.True(harness.TrayService.IsVisible, $"{game.Title} must keep tray icon visible");
                }

                Assert.Equal(4, startedUris.Count);
                Assert.Contains("steam://rungameid/227300", startedUris);
                Assert.Contains("com.epicgames.launcher://apps/Fortnite?action=launch&silent=true", startedUris);
                Assert.Contains("goggalaxy://openGameView/1207664643", startedUris);
                Assert.Contains("origin2://game/launch/?offerIds=Origin.OFR.50.0001", startedUris);

                foreach (var game in games)
                {
                    Assert.Contains(
                        $"Launch requested: {game.Title} via Library card | result: success | hide-to-tray: executed (global setting ON)",
                        harness.MainVm.RecentLaunchLogEntries);
                }
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    // ==================== 4. SCENARIO 4: EVERY SINGLE LAUNCH ENTRY POINT ====================

    [Fact]
    public void Scenario4_AllLaunchEntryPoints_HideThroughOneCentralMethod()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen4_all_paths");
            try
            {
                Process? UriStarter(ProcessStartInfo _) => null;
                using var harness = TestWindowHarness.Create(tempDir, uriStarter: UriStarter);

                var now = DateTime.UtcNow;
                Game MakeUriGame(string id, string title, int appId, int hoursAgo) => new()
                {
                    Id = id,
                    Title = title,
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = $"steam://rungameid/{appId}",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, $"{id}.exe"),
                    LastPlayedUtc = now.AddHours(-hoursAgo),
                    TotalPlaytimeSeconds = 3600,
                    ManualTypicalSessionMinutes = 30,
                    IsInstalled = true
                };

                var games = new[]
                {
                    MakeUriGame("g_hero", "Hero Odyssey", 1001, 1),
                    MakeUriGame("g_details", "Details Quest", 1002, 2),
                    MakeUriGame("g_context", "Context Crusade", 1003, 3),
                    MakeUriGame("g_resume", "Resume Runner", 1004, 4),
                    MakeUriGame("g_fit", "Fit Forty", 1005, 5),
                    MakeUriGame("g_surprise", "Surprise Shuffle", 1006, 6),
                    MakeUriGame("g_ql_vis", "Quick Visible", 1007, 7),
                    MakeUriGame("g_ql_hid", "Quick Hidden", 1008, 8),
                    MakeUriGame("g_tray_menu", "Tray Launch", 1009, 9)
                };
                harness.SeedGames(games);

                var mainHwnd = new WindowInteropHelper(harness.MainWindow).EnsureHandle();

                void ShowMain()
                {
                    harness.MainWindow.RestoreFromTray();
                    PumpUi(120);
                    Assert.True(harness.MainWindow.IsVisible);
                    Assert.True(harness.MainWindow.ShowInTaskbar);
                }

                void AssertHiddenAndLogged(string expectedPath)
                {
                    WaitUntil(() => !harness.MainWindow.IsVisible, 2000);
                    Assert.False(harness.MainWindow.IsVisible, $"Window should hide after launch via {expectedPath}");
                    Assert.False(IsWindowVisible(mainHwnd), $"Win32 HWND should be hidden after launch via {expectedPath}");
                    Assert.False(harness.MainWindow.ShowInTaskbar, $"Taskbar icon should be removed after {expectedPath}");
                    Assert.True(harness.TrayService.IsVisible);
                    Assert.Contains(
                        harness.MainVm.RecentLaunchLogEntries,
                        l => l.Contains($"via {expectedPath} | result: success | hide-to-tray: executed", StringComparison.Ordinal));
                }

                // (a) Hero card Play button
                ShowMain();
                harness.RunAsync(() => harness.MainVm.PlayHeroGameCommand.ExecuteAsync(harness.MainVm.HeroGame));
                AssertHiddenAndLogged("Hero card");

                // (b) Details panel Play button
                ShowMain();
                harness.MainVm.OpenGameDetailsById("g_details");
                PumpUi(80);
                harness.RunAsync(() => harness.MainVm.PlayDetailsGameCommand.ExecuteAsync(harness.MainVm.SelectedGame));
                AssertHiddenAndLogged("Details panel");

                // (c) Context menu Play
                ShowMain();
                var cardCtx = harness.MainVm.FilteredGames.First(c => c.Id == "g_context");
                harness.RunAsync(() => harness.MainVm.PlayGameFromSourcePathAsync(cardCtx, LaunchSource.MainWindow, "Context menu"));
                AssertHiddenAndLogged("Context menu");

                // (d) Resume row Play
                ShowMain();
                var cardResume = harness.MainVm.FilteredGames.First(c => c.Id == "g_resume");
                harness.RunAsync(() => harness.MainVm.PlayGameFromSourcePathAsync(cardResume, LaunchSource.MainWindow, "Resume row"));
                AssertHiddenAndLogged("Resume row");

                // (e) "I have time" suggestion Play
                ShowMain();
                harness.MainVm.ToggleHomeHaveTimePresetCommand.Execute("40");
                PumpUi(80);
                var suggestion = harness.MainVm.FitMyTime.Suggestions.FirstOrDefault(s => !harness.Launcher.IsGameRunning(s.GameId));
                Assert.NotNull(suggestion);
                harness.RunAsync(() => harness.MainVm.PlayFitMyTimeGameCommand.ExecuteAsync(suggestion));
                AssertHiddenAndLogged("I have time");

                // (f) "Surprise me" Play
                ShowMain();
                FitMyTimeCardViewModel? surprised = null;
                for (int attempt = 0; attempt < 25; attempt++)
                {
                    harness.MainVm.SurpriseMeHomeHaveTimeCommand.Execute(null);
                    PumpUi(40);
                    if (harness.MainVm.FitMyTime.SurprisedCard is { } cand && !harness.Launcher.IsGameRunning(cand.GameId))
                    {
                        surprised = cand;
                        break;
                    }
                }
                Assert.NotNull(surprised);
                harness.RunAsync(() => harness.MainVm.PlayFitMyTimeGameCommand.ExecuteAsync(surprised));
                AssertHiddenAndLogged("Surprise me");

                // (g) Quick launch Enter (while MainWindow is visible -> overlay closes first, then MainWindow hides)
                ShowMain();
                harness.MainWindow.OpenQuickLaunchOverlay();
                PumpUi(120);
                Assert.True(harness.QuickLaunchWindow.IsOverlayOpen);
                harness.QuickLaunchWindow.ViewModel.SearchText = "Quick Visible";
                PumpUi(80);
                Assert.NotEmpty(harness.QuickLaunchWindow.ViewModel.Results);
                harness.QuickLaunchWindow.ConfirmSelectedItem();
                WaitUntil(() => !harness.QuickLaunchWindow.IsVisible && !harness.MainWindow.IsVisible, 2500);
                Assert.False(harness.QuickLaunchWindow.IsOverlayOpen);
                Assert.False(harness.QuickLaunchWindow.IsVisible);
                AssertHiddenAndLogged("Quick launch");

                // (h) Quick launch Enter while MainWindow is ALREADY hidden -> MainWindow stays hidden (never pops up!)
                harness.MainWindow.OpenQuickLaunchOverlay();
                PumpUi(120);
                Assert.True(harness.QuickLaunchWindow.IsOverlayOpen);
                Assert.False(harness.MainWindow.IsVisible);
                harness.QuickLaunchWindow.ViewModel.SearchText = "Quick Hidden";
                PumpUi(80);
                harness.QuickLaunchWindow.ConfirmSelectedItem();
                PumpUi(200);
                Assert.False(harness.QuickLaunchWindow.IsVisible);
                Assert.False(harness.MainWindow.IsVisible);
                Assert.False(harness.MainWindow.ShowInTaskbar);

                // (i) Tray menu "Play <RecentGame>"
                ShowMain();
                harness.TrayService.UpdateQuickPlayGame("g_tray_menu", "Tray Launch");
                harness.TrayService.ExecuteMenuCommand(TrayIconService.CmdPlayRecent);
                AssertHiddenAndLogged("Tray menu");
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    // ==================== 5. SCENARIO 5: LAUNCHING FROM HOME, LIBRARY, AND SETTINGS PAGES ====================

    [Fact]
    public void Scenario5_LaunchingFromHomeLibraryAndSettingsPages_AlwaysHides()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen5_pages");
            try
            {
                Process? UriStarter(ProcessStartInfo _) => null;
                using var harness = TestWindowHarness.Create(tempDir, uriStarter: UriStarter);
                var gHome = new Game
                {
                    Id = "g_page_home",
                    Title = "Home Page Game",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/5551",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "page1.exe"),
                    IsInstalled = true
                };
                var gLib = new Game
                {
                    Id = "g_page_lib",
                    Title = "Library Page Game",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/5552",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "page2.exe"),
                    IsInstalled = true
                };
                var gSettings = new Game
                {
                    Id = "g_page_settings",
                    Title = "Settings Page Game",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/5553",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "page3.exe"),
                    IsInstalled = true
                };
                harness.SeedGames(gHome, gLib, gSettings);

                var pages = new[]
                {
                    (NavigationSection.Home, "g_page_home", "Hero card", LaunchSource.MainWindow),
                    (NavigationSection.AllGames, "g_page_lib", "Library card", LaunchSource.MainWindow),
                    (NavigationSection.Settings, "g_page_settings", "Quick launch", LaunchSource.QuickLaunch)
                };

                foreach (var (section, gameId, pathLabel, source) in pages)
                {
                    harness.MainWindow.RestoreFromTray();
                    harness.MainVm.NavigateCommand.Execute(section);
                    PumpUi(120);
                    Assert.Equal(section, harness.MainVm.SelectedSection);
                    Assert.True(harness.MainWindow.IsVisible);

                    if (source == LaunchSource.QuickLaunch)
                    {
                        harness.MainWindow.OpenQuickLaunchOverlay();
                        PumpUi(100);
                        harness.QuickLaunchWindow.ViewModel.SearchText = "Settings Page Game";
                        PumpUi(80);
                        harness.QuickLaunchWindow.ConfirmSelectedItem();
                    }
                    else
                    {
                        harness.RunAsync(() => harness.MainVm.PlayGameByIdAsync(gameId, source, pathLabel));
                    }

                    WaitUntil(() => !harness.MainWindow.IsVisible, 2500);
                    Assert.False(harness.MainWindow.IsVisible, $"Window did not hide while on {section}");
                    Assert.False(harness.MainWindow.ShowInTaskbar, $"Taskbar icon remained while on {section}");
                }
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    // ==================== 6. SCENARIO 6: GLOBAL SETTING OFF + PER-GAME ALWAYS / NEVER OVERRIDES ====================

    [Fact]
    public void Scenario6_GlobalSettingOff_AndPerGameAlwaysNeverOverrides()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen6_overrides");
            try
            {
                Process? UriStarter(ProcessStartInfo _) => null;
                using var harness = TestWindowHarness.Create(tempDir, uriStarter: UriStarter);
                var gDefault = new Game
                {
                    Id = "g_ov_default",
                    Title = "Override Default",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/7771",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "ov1.exe"),
                    IsInstalled = true
                };
                var gAlways = new Game
                {
                    Id = "g_ov_always",
                    Title = "Override Always",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/7772",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "ov2.exe"),
                    IsInstalled = true
                };
                var gNever = new Game
                {
                    Id = "g_ov_never",
                    Title = "Override Never",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/7773",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "ov3.exe"),
                    IsInstalled = true
                };
                harness.SeedGames(gDefault, gAlways, gNever);
                var cardDefault = harness.MainVm.FilteredGames.First(c => c.Id == "g_ov_default");
                var cardAlways = harness.MainVm.FilteredGames.First(c => c.Id == "g_ov_always");
                var cardNever = harness.MainVm.FilteredGames.First(c => c.Id == "g_ov_never");

                // (a) Global toggle OFF + per-game Default -> window STAYS visible
                harness.MainVm.Settings.HideToTrayOnGameLaunch = false;
                PumpUi(80);
                Assert.False(harness.SettingsService.Current.HideToTrayOnGameLaunch);
                Assert.True(harness.SettingsService.Current.HideToTrayOnGameLaunchUserSet);

                harness.MainWindow.RestoreFromTray();
                PumpUi(100);
                harness.RunAsync(() => harness.MainVm.PlayGameFromSourcePathAsync(cardDefault, LaunchSource.MainWindow, "Library card"));
                PumpUi(150);
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);
                Assert.Contains(
                    "Launch requested: Override Default via Library card | result: success | hide-to-tray: skipped (global setting OFF)",
                    harness.MainVm.RecentLaunchLogEntries);

                // (b) Global toggle OFF + per-game Always -> window HIDES
                harness.RunAsync(() => harness.MainVm.SetGameHideOnLaunchOverrideAsync(cardAlways, HideOnLaunchOverride.Always));
                harness.RunAsync(() => harness.MainVm.PlayGameFromSourcePathAsync(cardAlways, LaunchSource.MainWindow, "Library card"));
                WaitUntil(() => !harness.MainWindow.IsVisible, 2000);
                Assert.False(harness.MainWindow.IsVisible);
                Assert.False(harness.MainWindow.ShowInTaskbar);
                Assert.Contains(
                    "Launch requested: Override Always via Library card | result: success | hide-to-tray: executed (per-game override: Always)",
                    harness.MainVm.RecentLaunchLogEntries);

                // (c) Global toggle ON + per-game Never -> window STAYS visible
                harness.MainWindow.RestoreFromTray();
                harness.MainVm.Settings.HideToTrayOnGameLaunch = true;
                PumpUi(80);
                harness.RunAsync(() => harness.MainVm.SetGameHideOnLaunchOverrideAsync(cardNever, HideOnLaunchOverride.Never));
                harness.RunAsync(() => harness.MainVm.PlayGameFromSourcePathAsync(cardNever, LaunchSource.MainWindow, "Details panel"));
                PumpUi(150);
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);
                Assert.Contains(
                    "Launch requested: Override Never via Details panel | result: success | hide-to-tray: skipped (per-game override: Never)",
                    harness.MainVm.RecentLaunchLogEntries);
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    // ==================== 7. SCENARIO 7: INTENTIONAL FAILED LAUNCH (RENAMED EXE) ====================

    [Fact]
    public void Scenario7_FailedLaunchRenamedExe_StaysVisibleAndShowsError()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen7_failed_exe");
            try
            {
                var gameDir = Path.Combine(tempDir, "BrokenGame");
                Directory.CreateDirectory(gameDir);
                var originalExe = Path.Combine(gameDir, "MyGame.exe");
                var renamedExe = Path.Combine(gameDir, "MyGame_RENAMED.exe");
                File.Copy(GetWindowedTestExePath(), originalExe);

                using var harness = TestWindowHarness.Create(tempDir, uriStarter: null);
                var g = new Game
                {
                    Id = "g_broken",
                    Title = "Broken Frontier",
                    Platform = GamePlatform.Custom,
                    InstallDirectory = gameDir,
                    ExecutablePath = originalExe,
                    LaunchMethod = LaunchMethod.DirectExecutable,
                    IsInstalled = true
                };
                harness.SeedGames(g);

                // Intentionally rename the EXE so launch fails
                File.Move(originalExe, renamedExe);
                Assert.False(File.Exists(originalExe));

                harness.MainWindow.RestoreFromTray();
                PumpUi(100);
                Assert.True(harness.MainWindow.IsVisible);

                var card = harness.MainVm.FilteredGames.First(c => c.Id == "g_broken");
                var res = harness.RunAsync(() =>
                    harness.MainVm.PlayGameFromSourcePathAsync(card, LaunchSource.MainWindow, "Library card"));

                Assert.False(res.Success);
                Assert.True(res.MissingExecutable);
                PumpUi(150);

                // Window must stay visible and show Crash Doctor or missing-executable prompt
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);
                Assert.True(harness.MainVm.CrashDoctorCard.IsVisible || harness.DialogService.ConfirmOrAlertShownCount > 0);
                Assert.Contains(
                    harness.MainVm.RecentLaunchLogEntries,
                    l => l.StartsWith("Launch requested: Broken Frontier via Library card | result: fail | hide-to-tray: skipped (", StringComparison.Ordinal));
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    // ==================== 8. SCENARIO 8: TRAY ICON, LEFT CLICK, OPEN MENU, HOTKEY & SECOND INSTANCE ====================

    [Fact]
    public void Scenario8_AfterHidingEvenWhenKeepInTrayOff_TrayRestore_MenuOpen_Hotkey_AndSecondInstanceWork()
    {
        RunOnSta(() =>
        {
            var tempDir = CreateTempDir("scen8_restore");
            try
            {
                Process? UriStarter(ProcessStartInfo _) => null;
                using var harness = TestWindowHarness.Create(tempDir, uriStarter: UriStarter, keepRunningInTray: false, enableAnimations: true);

                // Remove tray icon initially to prove HideForGameAsync recreates it even with KeepRunningInTray == OFF!
                harness.TrayService.Remove();
                Assert.False(harness.SettingsService.Current.KeepRunningInTray);
                Assert.False(harness.TrayService.IsVisible);

                var g1 = new Game
                {
                    Id = "g_tray_1",
                    Title = "Tray Revival 1",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/9091",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "tray1.exe"),
                    IsInstalled = true
                };
                var g2 = new Game
                {
                    Id = "g_tray_2",
                    Title = "Tray Revival 2",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/9092",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "tray2.exe"),
                    IsInstalled = true
                };
                var g3 = new Game
                {
                    Id = "g_tray_3",
                    Title = "Tray Revival 3",
                    Platform = GamePlatform.Steam,
                    LaunchMethod = LaunchMethod.PlatformUri,
                    LaunchUri = "steam://rungameid/9093",
                    InstallDirectory = tempDir,
                    ExecutablePath = Path.Combine(tempDir, "tray3.exe"),
                    IsInstalled = true
                };
                harness.SeedGames(g1, g2, g3);

                var mainHwnd = new WindowInteropHelper(harness.MainWindow).EnsureHandle();
                harness.MainWindow.RestoreFromTray();
                PumpUi(120);
                Assert.True(harness.MainWindow.IsVisible);

                // Launch with animations ON (tests 150ms fade-out -> Hide -> ShowInTaskbar=false -> tray icon created)
                harness.RunAsync(() => harness.MainVm.PlayGameByIdAsync("g_tray_1", LaunchSource.MainWindow, "Library card"));
                WaitUntil(() => !harness.MainWindow.IsVisible, 2500);
                Assert.False(harness.MainWindow.IsVisible);
                Assert.False(IsWindowVisible(mainHwnd));
                Assert.False(harness.MainWindow.ShowInTaskbar);
                Assert.True(harness.TrayService.IsVisible, "Tray icon MUST be created even when KeepRunningInTray is OFF");

                // (a) Left-click on tray icon restores window
                bool handled = harness.TrayService.ProcessWndProc(TrayIconService.WmTrayIcon, IntPtr.Zero, new IntPtr(WmTrayLButtonUp));
                Assert.True(handled);
                WaitUntil(() => harness.MainWindow.IsVisible, 1500);
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);
                Assert.Equal(1.0, harness.MainWindow.Opacity, precision: 2);

                // Hide again via launch
                harness.RunAsync(() => harness.MainVm.PlayGameByIdAsync("g_tray_2", LaunchSource.MainWindow, "Library card"));
                WaitUntil(() => !harness.MainWindow.IsVisible, 2500);
                Assert.False(harness.MainWindow.IsVisible);

                // (b) Tray menu "Open GameShelf" restores window
                harness.TrayService.ExecuteMenuCommand(TrayIconService.CmdOpen);
                WaitUntil(() => harness.MainWindow.IsVisible, 1500);
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);

                // Hide again via launch
                harness.RunAsync(() => harness.MainVm.PlayGameByIdAsync("g_tray_3", LaunchSource.MainWindow, "Library card"));
                WaitUntil(() => !harness.MainWindow.IsVisible, 2500);
                Assert.False(harness.MainWindow.IsVisible);

                // (c) Quick launch hotkey opens Quick Launch overlay while MainWindow stays hidden
                bool hotkeyHandled = harness.HotkeyService.ProcessWndProc(WmHotkey, new IntPtr(0x4753));
                Assert.True(hotkeyHandled);
                WaitUntil(() => harness.QuickLaunchWindow.IsOverlayOpen, 1500);
                Assert.True(harness.QuickLaunchWindow.IsOverlayOpen);
                Assert.False(harness.MainWindow.IsVisible);
                harness.QuickLaunchWindow.HideOverlay(restorePreviousFocus: false);
                PumpUi(80);
                Assert.False(harness.QuickLaunchWindow.IsVisible);
                Assert.False(harness.MainWindow.IsVisible);

                // (d) Starting a second GameShelf instance posts ActivateExistingInstanceMessage -> restores window
                Assert.NotEqual(0u, global::GameShelf.App.App.ActivateExistingInstanceMessage);
                _ = PostMessageW(mainHwnd, global::GameShelf.App.App.ActivateExistingInstanceMessage, IntPtr.Zero, IntPtr.Zero);
                WaitUntil(() => harness.MainWindow.IsVisible, 2000);
                Assert.True(harness.MainWindow.IsVisible);
                Assert.True(harness.MainWindow.ShowInTaskbar);
                Assert.Equal(1.0, harness.MainWindow.Opacity, precision: 2);
            }
            finally
            {
                Cleanup(tempDir);
            }
        });
    }

    // ==================== TEST HARNESS ====================

    private sealed class TestWindowHarness : IDisposable
    {
        public AppPaths Paths { get; }
        public SqliteGameRepository Repo { get; }
        public SettingsService SettingsService { get; }
        public DiscoveryLogger Logger { get; }
        public GameLauncherService Launcher { get; }
        public ArtworkService Artwork { get; }
        public ArtworkQueueService ArtworkQueue { get; }
        public ImageCacheService ImageCache { get; }
        public LibraryWatcherService Watcher { get; }
        public ExternalGameTrackerService ExternalTracker { get; }
        public RecordingDialogService DialogService { get; }
        public GlobalHotkeyService HotkeyService { get; }
        public TrayIconService TrayService { get; }
        public WindowTrayService WindowTrayService { get; }
        public QuickLaunchWindow QuickLaunchWindow { get; }
        public MainViewModel MainVm { get; }
        public MainWindow MainWindow { get; }

        private TestWindowHarness(
            AppPaths paths,
            SqliteGameRepository repo,
            SettingsService settingsSvc,
            DiscoveryLogger logger,
            GameLauncherService launcher,
            ArtworkService artwork,
            ArtworkQueueService artworkQueue,
            ImageCacheService imageCache,
            LibraryWatcherService watcher,
            ExternalGameTrackerService extTracker,
            RecordingDialogService dialog,
            GlobalHotkeyService hotkey,
            TrayIconService tray,
            WindowTrayService windowTray,
            QuickLaunchWindow quickLaunch,
            MainViewModel mainVm,
            MainWindow mainWindow)
        {
            Paths = paths;
            Repo = repo;
            SettingsService = settingsSvc;
            Logger = logger;
            Launcher = launcher;
            Artwork = artwork;
            ArtworkQueue = artworkQueue;
            ImageCache = imageCache;
            Watcher = watcher;
            ExternalTracker = extTracker;
            DialogService = dialog;
            HotkeyService = hotkey;
            TrayService = tray;
            WindowTrayService = windowTray;
            QuickLaunchWindow = quickLaunch;
            MainVm = mainVm;
            MainWindow = mainWindow;
        }

        public static TestWindowHarness Create(
            string tempDir,
            Func<ProcessStartInfo, Process?>? uriStarter,
            bool keepRunningInTray = true,
            bool enableAnimations = false,
            bool simulateTrayFailure = false)
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            var repo = new SqliteGameRepository(paths);
            repo.InitializeAsync().GetAwaiter().GetResult();

            var settingsSvc = new SettingsService(repo);
            var cfg = settingsSvc.LoadAsync().GetAwaiter().GetResult();
            cfg.AutoFetchArtwork = false;
            cfg.PreferLocalSteamArtwork = false;
            cfg.EnableAutomaticScanning = false;
            cfg.EnableAnimations = enableAnimations;
            cfg.KeepRunningInTray = keepRunningInTray;
            cfg.HideToTrayOnGameLaunch = true;
            cfg.HasSeenPlaytimeImportPrompt = true;
            settingsSvc.SaveAsync(cfg).GetAwaiter().GetResult();

            var logger = new DiscoveryLogger(paths);
            var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
            var watcher = new LibraryWatcherService(orchestrator, logger);
            // A store accepting the URI is not a game start. Supply a confirmed process separately.
            // The real timeout path is covered by V25ReliabilityTests.HandoffWithoutProcessNeverStartsPresence.
            var launcher = new GameLauncherService(repo, uriProcessStarter: uriStarter,
                processFinder:(_,_)=>Process.GetCurrentProcess());
            var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>(),
                artworkProvider: new DirectSteamGridDbArtworkProvider(keyResolver: () => null, retryBaseDelayMs: 0));
            var imageCache = new ImageCacheService();
            LazyImage.CacheService = imageCache;
            var artworkQueue = new ArtworkQueueService(artwork, settingsSvc);
            var dialog = new RecordingDialogService();
            var settingsVm = new SettingsViewModel(settingsSvc, artwork, imageCache, dialog, logger, paths);
            var statsSvc = new PlaytimeStatsService();
            var budgetSvc = new PlayBudgetService();
            var statsVm = new StatsViewModel(repo, statsSvc, settingsSvc, budgetSvc);
            var importSvc = new PlaytimeImportService(repo, logger: logger);
            var extTracker = new ExternalGameTrackerService(repo, launcher, logger);
            var hotkey = new GlobalHotkeyService();
            // Shell registration is separate from the hide/restore contract.
            var tray = new TrayIconService((msg,hwnd,cbMsg,hIcon,tip)=>
                !simulateTrayFailure && hwnd!=IntPtr.Zero && cbMsg==TrayIconService.WmTrayIcon && hIcon!=IntPtr.Zero);
            var windowTray = new WindowTrayService();

            var mainVm = new MainViewModel(
                repo, orchestrator, watcher, logger, launcher, artwork, artworkQueue, imageCache, settingsSvc, dialog, settingsVm,
                playtimeStatsService: statsSvc, statsViewModel: statsVm, playBudgetService: budgetSvc,
                playtimeImportService: importSvc, externalGameTracker: extTracker, windowTrayService: windowTray);

            var quickLaunch = new QuickLaunchWindow(new QuickLaunchViewModel(mainVm.QuickLaunchSearch));
            var mainWindow = new MainWindow(mainVm, settingsSvc, hotkey, tray, quickLaunch, imageCache, windowTray)
            {
                Width = 980,
                Height = 640,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 80,
                Top = 80
            };

            return new TestWindowHarness(
                paths, repo, settingsSvc, logger, launcher, artwork, artworkQueue, imageCache,
                watcher, extTracker, dialog, hotkey, tray, windowTray, quickLaunch, mainVm, mainWindow);
        }

        public void SeedGames(params Game[] games)
        {
            foreach (var g in games)
            {
                Repo.UpsertGameAsync(g).GetAwaiter().GetResult();
            }

            MainWindow.Show();
            PumpUi(150);
            RunAsync(() => MainVm.InitializeAsync(allowAutoScan: false));
            PumpUi(120);
        }

        public T RunAsync<T>(Func<Task<T>> work)
        {
            var task = work();
            WaitUntil(() => task.IsCompleted, 5000);
            return task.GetAwaiter().GetResult();
        }

        public void RunAsync(Func<Task> work)
        {
            var task = work();
            WaitUntil(() => task.IsCompleted, 5000);
            task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            try { QuickLaunchWindow.HideOverlay(restorePreviousFocus: false); } catch { }
            try { QuickLaunchWindow.Close(); } catch { }
            try { MainWindow.CloseWithoutShutdown(); } catch { }
            try { TrayService.Dispose(); } catch { }
            try { HotkeyService.Dispose(); } catch { }
            try { ExternalTracker.Dispose(); } catch { }
            try { Watcher.Dispose(); } catch { }
            try { ArtworkQueue.Dispose(); } catch { }
            try { Artwork.Dispose(); } catch { }
            try { Launcher.Dispose(); } catch { }
            try { MainVm.Dispose(); } catch { }
        }
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public int ConfirmOrAlertShownCount { get; private set; }
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false)
        {
            ConfirmOrAlertShownCount++;
            return false;
        }
        public void ShowAlertDialog(string title, string message) => ConfirmOrAlertShownCount++;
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
