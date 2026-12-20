using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
using GameShelf.Core.Utilities;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace GameShelf.Tests;

[Collection("WPF UI")]
public sealed class V16FitBudgetCrashDoctorTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SqliteMigrationV5ToV6_BacksUpDatabase_PreservesV15Data_AndStoresCrashReportsAndOverrides()
    {
        var tempDir = CreateTempDir("MigV5V6");
        try
        {
            var paths = new AppPaths(tempDir);
            paths.EnsureDirectoriesExist();

            // 1. Seed a genuine v1.5.0 (SchemaVersion = 5) database
            await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);
                    INSERT INTO SchemaVersion (Version, AppliedUtc) VALUES (5, '2026-11-27T00:00:00Z');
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
                        ambient_color TEXT NULL,
                        suppress_resume_note_prompt INTEGER NOT NULL DEFAULT 0,
                        AddedUtc TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE collections (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        color TEXT NOT NULL DEFAULT 'Coral',
                        icon TEXT NOT NULL DEFAULT 'E7FC',
                        sort_order INTEGER NOT NULL DEFAULT 0,
                        pinned_to_home INTEGER NOT NULL DEFAULT 0,
                        created_at TEXT NOT NULL
                    );

                    CREATE TABLE collection_games (
                        collection_id TEXT NOT NULL,
                        game_id TEXT NOT NULL,
                        added_at TEXT NOT NULL,
                        PRIMARY KEY (collection_id, game_id),
                        FOREIGN KEY (collection_id) REFERENCES collections(id) ON DELETE CASCADE,
                        FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                    );

                    CREATE TABLE play_sessions (
                        id TEXT PRIMARY KEY,
                        game_id TEXT NOT NULL,
                        started_at TEXT NOT NULL,
                        ended_at TEXT NULL,
                        last_heartbeat_at TEXT NULL,
                        duration_seconds INTEGER NOT NULL DEFAULT 0,
                        launch_source TEXT NOT NULL DEFAULT 'MainWindow',
                        FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE
                    );

                    CREATE TABLE game_notes (
                        id TEXT PRIMARY KEY,
                        game_id TEXT NOT NULL,
                        session_id TEXT NULL,
                        note_text TEXT NOT NULL,
                        screenshot_path TEXT NULL,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL,
                        FOREIGN KEY (game_id) REFERENCES Games(Id) ON DELETE CASCADE,
                        FOREIGN KEY (session_id) REFERENCES play_sessions(id) ON DELETE SET NULL
                    );

                    INSERT INTO Games (Id, Title, Platform, DiscoverySource, InstallDirectory, NormalizedInstallDir, ExecutablePath, NormalizedExecutablePath, IsFavorite, IsInstalled, TotalPlaytimeSeconds, ambient_color, AddedUtc, UpdatedUtc)
                    VALUES ('g1', 'Hades II', 1, 'Steam', 'D:\Games\H2', 'd:\games\h2', 'D:\Games\H2\Hades2.exe', 'd:\games\h2\hades2.exe', 1, 1, 18000, '#C84B3E', '2026-10-01T00:00:00Z', '2026-10-01T00:00:00Z');

                    INSERT INTO game_notes (id, game_id, note_text, created_at, updated_at)
                    VALUES ('n1', 'g1', 'Unlocked surface route', '2026-11-26T20:00:00Z', '2026-11-26T20:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. Migrate v5 -> v6 with automatic pre-migration backup
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var backups = Directory.GetFiles(paths.DataDirectory, "gameshelf.db.v5_*.bak");
            Assert.NotEmpty(backups);

            await using (var vConn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
            {
                await vConn.OpenAsync();
                await using var vCmd = vConn.CreateCommand();
                vCmd.CommandText = "SELECT MAX(Version) FROM SchemaVersion;";
                Assert.True(Convert.ToInt32(await vCmd.ExecuteScalarAsync()) >= 6);
            }

            // Preserved v1.5 data
            var g1 = await repo.GetByIdAsync("g1");
            Assert.NotNull(g1);
            Assert.Equal("#C84B3E", g1!.AmbientColorHex);
            Assert.Single(await repo.GetNotesForGameAsync("g1"));

            // Per-game v1.6 overrides
            await repo.SetGameTypicalSessionMinutesAsync("g1", 35);
            await repo.SetGameRunAsAdministratorAsync("g1", true);
            await repo.SetSuppressCrashDoctorAsync("g1", true);
            var updated = await repo.GetByIdAsync("g1");
            Assert.Equal(35, updated!.ManualTypicalSessionMinutes);
            Assert.True(updated.RunAsAdministrator);
            Assert.True(updated.SuppressCrashDoctor);

            // Last-20 crash_reports cap + cascade delete
            for (int i = 0; i < 24; i++)
            {
                await repo.InsertCrashReportAsync(new CrashReport
                {
                    GameId = "g1",
                    OccurredAtUtc = DateTime.UtcNow.AddMinutes(-30 + i),
                    ExitCode = unchecked((int)0xC0000005),
                    ExceptionCode = "0xC0000005",
                    DiagnosisKey = "access_violation_game",
                    Confidence = CrashConfidence.Likely,
                    DetailsJson = "{\"PrimaryTitle\":\"Test\"}"
                }, maxPerGame: 20);
            }

            var stored = await repo.GetCrashReportsForGameAsync("g1", limit: 30);
            Assert.Equal(20, stored.Count);
            Assert.True(stored[0].OccurredAtUtc >= stored[1].OccurredAtUtc);

            await repo.DeleteGameAsync("g1");
            Assert.Empty(await repo.GetCrashReportsForGameAsync("g1"));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void FitMyTime_NoData_FewSessions_ManySessions_ManualOverride_QuickLaunchDurations_AndSurpriseMe()
    {
        var fitService = new FitMyTimeService();
        var settings = new AppSettings { FitMyTimeDefaultSessionMinutes = 45 };
        var now = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc);

        // 1. Duration parser checks
        Assert.True(FitMyTimeService.TryParseDurationMinutes("30m", out int m30) && m30 == 30);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("45 min", out int m45) && m45 == 45);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("1h", out int m60) && m60 == 60);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("1.5h", out int m90a) && m90a == 90);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("90", out int m90b) && m90b == 90);
        Assert.True(FitMyTimeService.TryParseDurationMinutes("1h 30m", out int m90c) && m90c == 90);
        Assert.False(FitMyTimeService.TryParseDurationMinutes("2077", out _)); // Year stays normal title search!
        Assert.False(FitMyTimeService.TryParseDurationMinutes("2", out _));    // Single digit stays title search!

        var gShort = new Game { Id = "g_short", Title = "Hades", IsFavorite = true, IsInstalled = true, LastPlayedUtc = now.AddDays(-2), AddedUtc = now.AddDays(-30) };
        var gLong = new Game { Id = "g_long", Title = "Baldur's Gate 3", IsFavorite = false, IsInstalled = true, LastPlayedUtc = now.AddDays(-5), AddedUtc = now.AddDays(-40) };
        var gJustPlayed = new Game { Id = "g_recent", Title = "Celeste", IsFavorite = false, IsInstalled = true, LastPlayedUtc = now.AddMinutes(-35), AddedUtc = now.AddDays(-20) };
        var gFew = new Game { Id = "g_few", Title = "Vampire Survivors", IsFavorite = false, IsInstalled = true, LastPlayedUtc = now.AddDays(-25), AddedUtc = now.AddDays(-50) };
        var gOverride = new Game { Id = "g_override", Title = "Cyberpunk 2077", IsFavorite = false, IsInstalled = true, ManualTypicalSessionMinutes = 35, AddedUtc = now.AddDays(-10) };

        var games = new List<Game> { gShort, gLong, gJustPlayed, gFew, gOverride };

        // 2. Zero session data (and no manual overrides) -> works from day one via offline Rough guess table
        var noDataGames = games.Select(g => { var c = g.Clone(); c.ManualTypicalSessionMinutes = null; return c; }).ToList();
        var zeroRes = fitService.SuggestGames(40, noDataGames, Array.Empty<PlaySession>(), settings: settings, nowUtc: now);
        Assert.False(zeroRes.HasAnySessionHistory);
        Assert.NotEmpty(zeroRes.Suggestions);
        Assert.Equal("g_short", zeroRes.Suggestions[0].Game.Id); // Favorite + 30-50m fit ranks first
        Assert.All(zeroRes.Suggestions, s => Assert.Equal("Rough guess", s.SourceLabel));

        // 3. Rich session data:
        //    g_short: 5 sessions (~35 min median)
        //    g_long: 4 sessions (~135 min median)
        //    g_recent: 4 sessions (~35 min median, BUT played 35 min ago -> cooldown penalty!)
        //    g_few: only 2 sessions (< 3 -> fallback with "Not enough data yet")
        //    g_override: 0 sessions, ManualTypicalSessionMinutes = 35!
        var sessions = new List<PlaySession>();
        void AddSessions(string gid, params int[] mins)
        {
            foreach (var m in mins)
            {
                sessions.Add(new PlaySession
                {
                    GameId = gid,
                    StartedAtUtc = now.AddDays(-7),
                    EndedAtUtc = now.AddDays(-7).AddMinutes(m),
                    DurationSeconds = m * 60L,
                    LaunchSource = "MainWindow"
                });
            }
        }
        AddSessions("g_short", 28, 32, 35, 38, 42);
        AddSessions("g_long", 120, 130, 140, 160);
        AddSessions("g_recent", 32, 35, 36, 40);
        AddSessions("g_few", 25, 30);

        var notes = new Dictionary<string, GameNote>(StringComparer.OrdinalIgnoreCase)
        {
            ["g_short"] = new GameNote { GameId = "g_short", NoteText = "Beat Elysium duo, ready for Styx" }
        };

        var fit40 = fitService.SuggestGames(40, games, sessions, latestNotes: notes, settings: settings, nowUtc: now);
        Assert.True(fit40.HasAnySessionHistory);
        Assert.Equal("g_short", fit40.Suggestions[0].Game.Id);
        Assert.Contains("35 min", fit40.Suggestions[0].PrimaryReason);
        Assert.Contains("Beat Elysium duo", fit40.Suggestions[0].SecondaryReason);

        // Cooldown: g_short beats g_recent even though both have 35m median
        int shortIdx = fit40.Suggestions.ToList().FindIndex(s => s.Game.Id == "g_short");
        int recentIdx = fit40.Suggestions.ToList().FindIndex(s => s.Game.Id == "g_recent");
        Assert.True(shortIdx < recentIdx);

        // Long game ranks below fitting games and carries "You usually play longer"
        var longEntry = fit40.Suggestions.First(s => s.Game.Id == "g_long");
        Assert.True(longEntry.UsuallyPlaysLonger);
        Assert.Equal("You usually play longer", longEntry.BadgeText);

        // 1-2 sessions game blends 50/50 with offline/online estimate ("From your play", Likely confidence)
        var fewEntry = fit40.Suggestions.First(s => s.Game.Id == "g_few");
        Assert.Equal(SessionEstimateSource.YourPlay, fewEntry.EstimateSource);
        Assert.Equal(SessionEstimateConfidence.Likely, fewEntry.EstimateConfidence);
        Assert.Equal("From your play", fewEntry.SourceLabel);

        // Manual per-game override works cleanly without 3 sessions
        var ovEntry = fit40.Suggestions.First(s => s.Game.Id == "g_override");
        Assert.True(ovEntry.UsesManualOverride);
        Assert.True(ovEntry.HasSufficientData);
        Assert.Equal(35, ovEntry.EstimatedSessionMinutes);

        // 4. Quick Launch duration typing ("30m", "1.5h", "90") vs regular title ("2077")
        var qlEngine = new QuickLaunchSearchEngine();
        qlEngine.RebuildIndex(games, sessions: sessions, latestNotes: notes, settings: settings);

        var r30 = qlEngine.Search("30m");
        Assert.Equal(30, r30.DurationFilterMinutes);
        Assert.NotEmpty(r30.Items);
        // The 35-minute favorite ranks below a game that fits 30 minutes.
        Assert.Equal("g_few", r30.Items[0].Game.Id);
        Assert.True(r30.Items.ToList().FindIndex(x=>x.Game.Id=="g_short")>0);
        Assert.NotNull(r30.Items[0].FitReason);

        var r90a = qlEngine.Search("1.5h");
        Assert.Equal(90, r90a.DurationFilterMinutes);
        Assert.NotEmpty(r90a.Items);

        var r90b = qlEngine.Search("90");
        Assert.Equal(90, r90b.DurationFilterMinutes);
        Assert.NotEmpty(r90b.Items);

        var rTitle = qlEngine.Search("2077");
        Assert.Null(rTitle.DurationFilterMinutes);
        Assert.Single(rTitle.Items);
        Assert.Equal("g_override", rTitle.Items[0].Game.Id);

        // 5. Surprise Me picks a valid suggestion and highlights it
        var panelVm = new FitMyTimePanelViewModel();
        panelVm.ApplyResult(fit40);
        var pick1 = panelVm.PickSurprise();
        Assert.NotNull(pick1);
        Assert.True(pick1!.IsSurprisePicked);
        var pick2 = panelVm.PickSurprise();
        Assert.NotNull(pick2);
        Assert.NotEqual(pick1.GameId, pick2!.GameId);
    }

    [Fact]
    public async Task PlayBudget_DisabledSilent_MidnightAndWeekSplits_80And100OncePerWeek_Snooze_AndTurnOffWeek()
    {
        var tempDir = CreateTempDir("PlayBudget");
        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var settingsSvc = new SettingsService(repo);
            await settingsSvc.LoadAsync();

            var budgetSvc = new PlayBudgetService();
            var utcTz = TimeZoneInfo.Utc;
            // Monday 2026-11-30 10:00 UTC (week starts Monday -> 2026-11-30 .. 2026-12-07)
            var nowUtc = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);
            var game = new Game { Id = "g1", Title = "Hades", ManualTypicalSessionMinutes = 40 };

            // 1. Disabled by default -> nothing shown, zero reminders
            settingsSvc.Current.EnablePlayBudget = false;
            var disabledProg = budgetSvc.ComputeProgress(settingsSvc.Current, Array.Empty<PlaySession>(), nowUtc, timeZone: utcTz);
            Assert.False(disabledProg.IsEnabled);
            Assert.Equal(string.Empty, disabledProg.SummaryText);
            Assert.Null(await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, Array.Empty<PlaySession>(), game, nowUtc.AddHours(-2), 7200, nowUtc, utcTz));

            // 2. Session crossing midnight AND week boundary (Sunday 22:00 UTC -> Monday 02:00 UTC = 4h total: 2h prev week, 2h THIS week!)
            var crossBoundarySession = new PlaySession
            {
                Id = "s_cross",
                GameId = "g1",
                StartedAtUtc = new DateTime(2026, 11, 29, 22, 0, 0, DateTimeKind.Utc), // Sunday 22:00
                EndedAtUtc = new DateTime(2026, 11, 30, 2, 0, 0, DateTimeKind.Utc),    // Monday 02:00
                DurationSeconds = 4 * 3600,
                LaunchSource = "MainWindow"
            };

            settingsSvc.Current.EnablePlayBudget = true;
            settingsSvc.Current.PlayBudgetWeeklyHours = 3.0; // Small 3h test target
            settingsSvc.Current.PlayBudgetWeekStartDay = (int)DayOfWeek.Monday;
            settingsSvc.Current.PlayBudgetDailyLimitHours = null;
            settingsSvc.Current.PlayBudgetNotificationStyle = PlayBudgetNotificationStyle.Toast;
            settingsSvc.Current.PlayBudgetShowStopPointHint = true;
            await settingsSvc.SaveAsync(settingsSvc.Current);

            var splitProg = budgetSvc.ComputeProgress(settingsSvc.Current, [crossBoundarySession], nowUtc, timeZone: utcTz);
            Assert.True(splitProg.IsEnabled);
            Assert.InRange(splitProg.WeeklyPlayedHours, 1.99, 2.01); // Exactly 2.0h in the new Monday week!
            Assert.Equal("2h of 3h this week", splitProg.SummaryText);

            // 3. Active session pushes weekly total from 2.0h to 2.5h (83.3% >= 80%) -> fires 80% reminder + stop-point hint!
            var rem80 = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-30), 30 * 60, nowUtc, utcTz);
            Assert.NotNull(rem80);
            Assert.Equal(80, rem80!.ThresholdPercent);
            Assert.Contains("close to your weekly goal", rem80.Headline, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(rem80.StopPointHint); // Usual 40m - elapsed 30m = "about 10 min"!
            Assert.Contains("10 min", rem80.StopPointHint!);

            // Re-evaluating at 88% MUST NOT repeat 80% reminder!
            var dup80 = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-38), 38 * 60, nowUtc, utcTz);
            Assert.Null(dup80);

            // 4. Push past 100% (2.0h + 1.1h = 3.1h of 3.0h) -> fires 100% reminder ONCE!
            var rem100 = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-66), 66 * 60, nowUtc, utcTz);
            Assert.NotNull(rem100);
            Assert.Equal(100, rem100!.ThresholdPercent);
            Assert.Contains("reached your goal", rem100.Headline, StringComparison.OrdinalIgnoreCase);

            var dup100 = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-75), 75 * 60, nowUtc, utcTz);
            Assert.Null(dup100);

            // 5. Optional +1h step when PlayBudgetKeepRemindingHourly == true, plus Snooze 1h and Turn off this week
            settingsSvc.Current.PlayBudgetKeepRemindingHourly = true;
            await budgetSvc.SnoozeAsync(settingsSvc, TimeSpan.FromHours(1), nowUtc);
            // Snoozed -> suppressed even at +1.1h over budget
            var whileSnoozed = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-126), 126 * 60, nowUtc.AddMinutes(10), utcTz);
            Assert.Null(whileSnoozed);

            // After snooze expires -> +1h gentle check-in fires!
            var afterSnooze = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-126), 126 * 60, nowUtc.AddMinutes(65), utcTz);
            Assert.NotNull(afterSnooze);

            // Turn off this week -> suppresses +2h step in same week, automatically active again next Monday!
            await budgetSvc.TurnOffThisWeekAsync(settingsSvc, nowUtc, utcTz);
            var whileOffThisWeek = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, [crossBoundarySession], game, nowUtc.AddMinutes(-186), 186 * 60, nowUtc.AddMinutes(70), utcTz);
            Assert.Null(whileOffThisWeek);

            // Next week (Monday 2026-12-07) -> reminders automatically active again!
            var nextWeekUtc = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);
            var nextWeekRem = await budgetSvc.EvaluateDuringActiveSessionAsync(
                settingsSvc.Current, repo, Array.Empty<PlaySession>(), game, nextWeekUtc.AddMinutes(-150), 150 * 60, nextWeekUtc, utcTz);
            Assert.NotNull(nextWeekRem);
            Assert.Equal(80, nextWeekRem!.ThresholdPercent);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task CrashDoctor_AllFiveScenarios_Confidence_Actions_CopyReport_AndZeroAutoModification()
    {
        var tempDir = CreateTempDir("CrashDoctor");
        try
        {
            var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();
            var settings = new AppSettings { EnableCrashDoctor = true };

            var fakeEventLog = new StubEventLogReader();
            var doctor = new CrashDoctorService(repo, fakeEventLog, isLauncherElevatedProvider: () => false);

            // === Scenario 1: Missing executable file ===
            var gMissing = new Game
            {
                Id = "g_missing",
                Title = "Lost Arkham",
                Platform = GamePlatform.Steam,
                PlatformGameId = "208650",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "does_not_exist.exe")
            };
            await repo.UpsertGameAsync(gMissing);

            using var launcher = new GameLauncherService(repo, minimumSessionSeconds: 60);
            var missingRes = await launcher.LaunchAsync(gMissing, settings);
            Assert.False(missingRes.Success);
            Assert.True(missingRes.MissingExecutable);

            var diag1 = await doctor.DiagnoseLaunchFailureAsync(gMissing, missingRes, settings);
            Assert.NotNull(diag1);
            Assert.Equal("missing_executable", diag1!.Value.Report.DiagnosisKey);
            Assert.Equal(CrashConfidence.High, diag1.Value.Report.Confidence);
            Assert.Contains(diag1.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.LocateExecutable);
            Assert.Contains(diag1.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.VerifySteamFiles && a.TargetUrlOrParam == "steam://validate/208650");

            // === Scenario 2: Real process exiting with 0xC0000135 (STATUS_DLL_NOT_FOUND) ===
            var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var gDllMissing = new Game
            {
                Id = "g_dll",
                Title = "Shadow Protocol",
                Platform = GamePlatform.Manual,
                InstallDirectory = Path.GetDirectoryName(psExe)!,
                ExecutablePath = psExe,
                LaunchArguments = "-NoProfile -Command \"exit -1073741515\"" // 0xC0000135
            };
            await repo.UpsertGameAsync(gDllMissing);

            var exitTcs2 = new TaskCompletionSource<GameSessionEndedEventArgs>();
            void Handler2(object? _, GameSessionEndedEventArgs e) { if (e.GameId == "g_dll") exitTcs2.TrySetResult(e); }
            launcher.GameEnded += Handler2;
            var launch2 = await launcher.LaunchAsync(gDllMissing, settings);
            Assert.True(launch2.Success);
            var ended2 = await exitTcs2.Task.WaitAsync(TimeSpan.FromSeconds(15));
            launcher.GameEnded -= Handler2;

            Assert.True(ended2.ExitCodeAvailable);
            Assert.Equal(unchecked((int)0xC0000135), ended2.ExitCode);

            var diag2 = await doctor.DiagnoseSessionExitAsync(gDllMissing, ended2, settings);
            Assert.NotNull(diag2);
            Assert.Equal("missing_vc_runtime", diag2!.Value.Report.DiagnosisKey);
            Assert.Equal(CrashConfidence.High, diag2.Value.Report.Confidence);
            Assert.Contains("Visual C++", diag2.Value.Details.PlainSummary);
            Assert.Contains(diag2.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.OpenOfficialLink && a.TargetUrlOrParam!.StartsWith("https://learn.microsoft.com/", StringComparison.OrdinalIgnoreCase));

            // === Scenario 3: Real process crashing with 0xC0000005 (Access Violation) + GPU/Overlay mapping ===
            var gAv = new Game
            {
                Id = "g_av",
                Title = "Starforge Chronicles",
                Platform = GamePlatform.Steam,
                PlatformGameId = "1091500",
                InstallDirectory = Path.GetDirectoryName(psExe)!,
                ExecutablePath = psExe,
                LaunchArguments = "-NoProfile -Command \"exit -1073741819\"" // 0xC0000005
            };
            await repo.UpsertGameAsync(gAv);

            var exitTcs3 = new TaskCompletionSource<GameSessionEndedEventArgs>();
            void Handler3(object? _, GameSessionEndedEventArgs e) { if (e.GameId == "g_av") exitTcs3.TrySetResult(e); }
            launcher.GameEnded += Handler3;
            Assert.True((await launcher.LaunchAsync(gAv, settings)).Success);
            var ended3 = await exitTcs3.Task.WaitAsync(TimeSpan.FromSeconds(15));
            launcher.GameEnded -= Handler3;

            Assert.Equal(unchecked((int)0xC0000005), ended3.ExitCode);
            var diag3 = await doctor.DiagnoseSessionExitAsync(gAv, ended3, settings);
            Assert.NotNull(diag3);
            Assert.Equal("access_violation_game", diag3!.Value.Report.DiagnosisKey);
            Assert.Equal(CrashConfidence.Likely, diag3.Value.Report.Confidence);

            var reportText = CrashDoctorService.FormatPlainTextReport(gAv, diag3.Value.Report, diag3.Value.Details);
            Assert.Contains("0xC0000005", reportText);
            Assert.Contains("Starforge Chronicles", reportText);

            // Also verify NVIDIA driver faulting module detection via Event Log hit
            fakeEventLog.NextHit = new CrashEventLogHit(1000, "Application Error", ended3.EndedUtc, gAv.ExecutablePath, "nvwgf2umx.dll", "0xC0000005", "EventID=1000; Module=nvwgf2umx.dll; Exception=0xC0000005");
            var diagGpu = await doctor.DiagnoseSessionExitAsync(gAv, ended3, settings);
            Assert.NotNull(diagGpu);
            Assert.Equal("gpu_driver_nvidia", diagGpu!.Value.Report.DiagnosisKey);
            Assert.Equal(CrashConfidence.High, diagGpu.Value.Report.Confidence);
            fakeEventLog.NextHit = null;

            // === Scenario 4: requireAdministrator manifest app launched without admin rights (+ Zone.Identifier read-only check) ===
            var adminGameDir = Path.Combine(tempDir, "AdminGame");
            Directory.CreateDirectory(adminGameDir);
            var adminExe = Path.Combine(adminGameDir, "AdminQuest.exe");
            WriteMinimalPeWithAdminManifest(adminExe);
            // Attach a real NTFS Zone.Identifier ADS to test read-only detection & explicit-only unblock
            File.WriteAllText(adminExe + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            var preHash = ComputeSha256(adminExe);

            var gAdmin = new Game
            {
                Id = "g_admin",
                Title = "Admin Quest",
                Platform = GamePlatform.Manual,
                InstallDirectory = adminGameDir,
                ExecutablePath = adminExe,
                RunAsAdministrator = false
            };
            await repo.UpsertGameAsync(gAdmin);

            var insp = CrashDoctorService.InspectExecutableReadOnly(adminExe, adminGameDir);
            Assert.True(insp.Exists);
            Assert.True(insp.RequiresElevationManifest);
            Assert.True(insp.HasZoneIdentifier);
            Assert.Equal("64-bit (x64)", insp.BitnessHint);

            var elevLaunchFail = LaunchResult.Fail("Requires elevation", win32ErrorCode: 740, elevationRequired: true);
            var diag4 = await doctor.DiagnoseLaunchFailureAsync(gAdmin, elevLaunchFail, settings);
            Assert.NotNull(diag4);
            Assert.Equal("elevation_required", diag4!.Value.Report.DiagnosisKey);
            Assert.Equal(CrashConfidence.High, diag4.Value.Report.Confidence);
            Assert.Contains(diag4.Value.Details.RecommendedActions, a => a.Kind == CrashActionKind.RunAsAdministrator);

            // Safety check: NOTHING was modified automatically! RunAsAdministrator is still false, Zone.Identifier still present, EXE hash untouched!
            Assert.False((await repo.GetByIdAsync("g_admin"))!.RunAsAdministrator);
            Assert.True(CrashDoctorService.HasZoneIdentifierAds(adminExe));
            Assert.Equal(preHash, ComputeSha256(adminExe));

            // Explicit user click "Unblock file" removes ONLY Zone.Identifier, leaving EXE bytes 100% identical
            Assert.True(CrashDoctorService.TryUnblockFile(adminExe, out _));
            Assert.False(CrashDoctorService.HasZoneIdentifierAds(adminExe));
            Assert.Equal(preHash, ComputeSha256(adminExe));

            // === Scenario 5: Normal game exiting with exit code 0 in < 5s MUST NOT trigger Crash Doctor! ===
            var gNormal = new Game
            {
                Id = "g_normal",
                Title = "Peaceful Garden",
                Platform = GamePlatform.Manual,
                InstallDirectory = Path.GetDirectoryName(psExe)!,
                ExecutablePath = psExe,
                LaunchArguments = "-NoProfile -Command \"exit 0\""
            };
            await repo.UpsertGameAsync(gNormal);

            var exitTcs5 = new TaskCompletionSource<GameSessionEndedEventArgs>();
            void Handler5(object? _, GameSessionEndedEventArgs e) { if (e.GameId == "g_normal") exitTcs5.TrySetResult(e); }
            launcher.GameEnded += Handler5;
            Assert.True((await launcher.LaunchAsync(gNormal, settings)).Success);
            var ended5 = await exitTcs5.Task.WaitAsync(TimeSpan.FromSeconds(15));
            launcher.GameEnded -= Handler5;

            Assert.True(ended5.ExitCodeAvailable);
            Assert.Equal(0, ended5.ExitCode);
            var diag5 = await doctor.DiagnoseSessionExitAsync(gNormal, ended5, settings);
            Assert.Null(diag5);
            Assert.Empty(await repo.GetCrashReportsForGameAsync("g_normal"));

            // Per-game "Don't diagnose this game" suppresses diagnosis
            gAv.SuppressCrashDoctor = true;
            Assert.Null(await doctor.DiagnoseSessionExitAsync(gAv, ended3, settings));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void V160_VisualVerificationAndPerf_CapturesFitMyTime_BudgetStats_CrashDoctor_AndIdleCheck()
    {
        var tempDir = CreateTempDir("VisualV160");
        var screenshotDir = Environment.GetEnvironmentVariable("GAMESHELF_V160_SCREENSHOT_DIR");

        try
        {
            WpfStaTestHost.Run(() =>
            {
                AnimationHelper.UserAnimationsEnabled = false;

                var paths = new AppPaths(Path.Combine(tempDir, "AppData"));
                paths.EnsureDirectoriesExist();
                var repo = new SqliteGameRepository(paths);
                repo.InitializeAsync().GetAwaiter().GetResult();

                var coverSpecs = new[]
                {
                    ("g_hades", "Hades II", GamePlatform.Steam, "Steam", "1145350", System.Drawing.Color.FromArgb(204, 52, 46), System.Drawing.Color.FromArgb(74, 18, 28), true, 128_000L, DateTime.UtcNow.AddDays(-1)),
                    ("g_balatro", "Balatro", GamePlatform.Steam, "Steam", "2379780", System.Drawing.Color.FromArgb(26, 152, 198), System.Drawing.Color.FromArgb(14, 48, 86), true, 46_200L, DateTime.UtcNow.AddDays(-2)),
                    ("g_celeste", "Celeste", GamePlatform.Gog, "GOG", (string?)null, System.Drawing.Color.FromArgb(148, 72, 212), System.Drawing.Color.FromArgb(46, 20, 88), true, 32_400L, DateTime.UtcNow.AddDays(-24)),
                    ("g_bg3", "Baldur's Gate 3", GamePlatform.Steam, "Steam", "1086940", System.Drawing.Color.FromArgb(212, 132, 34), System.Drawing.Color.FromArgb(82, 38, 16), false, 240_000L, DateTime.UtcNow.AddDays(-4)),
                    ("g_sub", "Subnautica", GamePlatform.Epic, "Epic", (string?)null, System.Drawing.Color.FromArgb(22, 164, 122), System.Drawing.Color.FromArgb(12, 58, 52), false, 52_000L, DateTime.UtcNow.AddDays(-9)),
                    ("g_indie", "Tunic", GamePlatform.Manual, "Manual", (string?)null, System.Drawing.Color.FromArgb(56, 126, 214), System.Drawing.Color.FromArgb(22, 46, 92), false, 9_000L, DateTime.UtcNow.AddDays(-3))
                };

                var games = new List<Game>();
                foreach (var spec in coverSpecs)
                {
                    var coverPath = Path.Combine(paths.CoversCacheDirectory, $"{spec.Item1}_cover.png");
                    SavePosterCover(coverPath, spec.Item2, spec.Item6, spec.Item7);
                    var fakeExe = Path.Combine(tempDir, $"{spec.Item1}.exe");
                    File.WriteAllText(fakeExe, "MZ");
                    games.Add(new Game
                    {
                        Id = spec.Item1,
                        Title = spec.Item2,
                        Platform = spec.Item3,
                        DiscoverySource = spec.Item4,
                        PlatformGameId = spec.Item5,
                        InstallDirectory = tempDir,
                        ExecutablePath = fakeExe,
                        CoverImagePath = coverPath,
                        CoverKind = CoverKind.RealCover,
                        AmbientColorHex = DominantColorExtractor.ExtractDominantHex(coverPath),
                        IsFavorite = spec.Item8,
                        IsInstalled = true,
                        TotalPlaytimeSeconds = spec.Item9,
                        LastPlayedUtc = spec.Item10,
                        AddedUtc = DateTime.UtcNow.AddDays(-35)
                    });
                }
                repo.UpsertGamesAsync(games).GetAwaiter().GetResult();

                // Seed realistic weekly sessions (~12h of 20h budget this week!) + pace history for Fit my time
                void SeedSession(string gid, DateTime startUtc, int mins)
                {
                    var s = repo.StartPlaySessionAsync(gid, startUtc, "MainWindow").GetAwaiter().GetResult();
                    repo.CompletePlaySessionAsync(s.Id, startUtc.AddMinutes(mins), mins * 60L).GetAwaiter().GetResult();
                }

                var nowUtc = DateTime.UtcNow;
                var localToday = DateTime.Now.Date;
                var weekStartDay = PlayBudgetService.ResolveWeekStartDay(-1);
                var (weekStartLocal, _, _) = PlayBudgetService.GetWeekBoundsLocal(DateTime.Now, weekStartDay);
                var baseWeekUtc = TimeZoneInfo.ConvertTimeToUtc(weekStartLocal.AddHours(14));
                if (baseWeekUtc > nowUtc.AddHours(-2)) baseWeekUtc = nowUtc.AddHours(-3);

                // Put 12h of sessions safely inside the current week (Hades ~35m, Balatro ~42m, Celeste ~32m, BG3 ~135m)
                SeedSession("g_hades", baseWeekUtc, 35);
                SeedSession("g_hades", nowUtc.AddHours(-6), 38);
                SeedSession("g_hades", nowUtc.AddDays(-12), 34);
                SeedSession("g_hades", nowUtc.AddDays(-18), 36);

                SeedSession("g_balatro", baseWeekUtc.AddMinutes(45), 40);
                SeedSession("g_balatro", nowUtc.AddHours(-4), 45);
                SeedSession("g_balatro", nowUtc.AddDays(-10), 42);

                SeedSession("g_celeste", nowUtc.AddDays(-24), 30);
                SeedSession("g_celeste", nowUtc.AddDays(-28), 34);
                SeedSession("g_celeste", nowUtc.AddDays(-32), 32);

                SeedSession("g_bg3", baseWeekUtc.AddMinutes(100), 140);
                SeedSession("g_bg3", nowUtc.AddHours(-5), 130);
                SeedSession("g_bg3", nowUtc.AddDays(-11), 150);

                SeedSession("g_sub", baseWeekUtc.AddMinutes(260), 190);
                SeedSession("g_sub", nowUtc.AddDays(-14), 50);
                SeedSession("g_sub", nowUtc.AddDays(-19), 48);

                SeedSession("g_indie", baseWeekUtc.AddMinutes(470), 95); // Only 1 session -> "Not enough data yet"!

                var notesSvc = new GameNotesService(paths, repo, overrideSteamRoots: Array.Empty<string>(), overrideCapturesDir: string.Empty, overridePicturesScreenshotsDir: string.Empty);
                notesSvc.SaveNoteAsync("g_hades", "Reached Mount Olympus summit — try staff aspect next run").GetAwaiter().GetResult();
                notesSvc.SaveNoteAsync("g_balatro", "Ante 7 gold stake flush build — look for Blueprint joker").GetAwaiter().GetResult();

                var settingsSvc = new SettingsService(repo);
                settingsSvc.LoadAsync().GetAwaiter().GetResult();
                settingsSvc.Current.EnableFitMyTimeHomeChip = true;
                settingsSvc.Current.EnablePlayBudget = true;
                settingsSvc.Current.PlayBudgetWeeklyHours = 20.0;
                settingsSvc.Current.PlayBudgetDailyLimitHours = 4.0;
                settingsSvc.Current.EnableCrashDoctor = true;
                settingsSvc.Current.EnableAmbientColor = true;
                settingsSvc.Current.AmbientIntensityPercent = 64;
                settingsSvc.Current.AmbientInstantFallbackWhenReducedMotion = true;
                settingsSvc.SaveAsync(settingsSvc.Current).GetAwaiter().GetResult();

                var logger = new DiscoveryLogger(paths);
                var orchestrator = new GameDiscoveryOrchestrator(Array.Empty<IDiscoveryProvider>(), repo, logger);
                using var watcher = new LibraryWatcherService(orchestrator, logger);
                var launcher = new GameLauncherService(repo);
                using var artwork = new ArtworkService(paths, repo, new WindowsIconExtractor(), overrideSteamRoots: Array.Empty<string>());
                using var artQueue = new ArtworkQueueService(artwork, settingsSvc);
                var imgCache = new ImageCacheService();
                LazyImage.CacheService = imgCache;
                var dialogs = new NoopDialogService();
                var settingsVm = new SettingsViewModel(settingsSvc, artwork, imgCache, dialogs, logger, paths);
                var statsService = new PlaytimeStatsService();
                var budgetSvc = new PlayBudgetService();
                var statsVm = new StatsViewModel(repo, statsService, settingsSvc, budgetSvc);
                var qlEngine = new QuickLaunchSearchEngine();
                var qlVm = new QuickLaunchViewModel(qlEngine);
                using var ambient = new AmbientColorController();
                var fitSvc = new FitMyTimeService();
                var doctorSvc = new CrashDoctorService(repo, new StubEventLogReader(), () => false);

                using var mainVm = new MainViewModel(
                    repo, orchestrator, watcher, logger, launcher, artwork, artQueue, imgCache, settingsSvc, dialogs, settingsVm,
                    quickLaunchSearchEngine: qlEngine,
                    playtimeStatsService: statsService,
                    statsViewModel: statsVm,
                    gameNotesService: notesSvc,
                    ambientController: ambient,
                    fitMyTimeService: fitSvc,
                    playBudgetService: budgetSvc,
                    crashDoctorService: doctorSvc);

                mainVm.InitializeAsync(allowAutoScan: false).GetAwaiter().GetResult();

                AnimationHelper.UserAnimationsEnabled = true;
                settingsSvc.Current.EnableAnimations = true;
                mainVm.Ambient.UpdateSettings(settingsSvc.Current);

                var qlWindow = new QuickLaunchWindow(qlVm);
                var win = new MainWindow(mainVm, settingsSvc, quickLaunchWindow: qlWindow, imageCache: imgCache)
                {
                    Width = 1280,
                    Height = 800,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false
                };

                win.Show();
                WpfStaTestHost.Pump(320);

                // Screenshot 1: Home with "Got time?" chip + subtle Play budget pill + Ambient tint
                Assert.True(mainVm.ShowFitMyTimeHomeChip);
                Assert.True(mainVm.ShowHomePlayBudgetIndicator);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    Directory.CreateDirectory(screenshotDir);
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v160_home_chips_and_budget.png"));
                }

                // Screenshot 2: "Fit my time" glass panel (40 min preset + Surprise Me highlight!)
                mainVm.OpenFitMyTimeCommand.Execute(40);
                mainVm.SurpriseMeFitMyTimeCommand.Execute(null);
                WpfStaTestHost.Pump(260);
                Assert.True(mainVm.FitMyTime.IsOpen);
                Assert.True(mainVm.FitMyTime.Suggestions.Count >= 5);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v160_fit_my_time_panel.png"));
                }
                mainVm.CloseFitMyTimeCommand.Execute(null);
                WpfStaTestHost.Pump(160);

                // Screenshot 3: Crash Doctor glass card above dock (with High confidence, actions & expanded details)
                var sampleReport = new CrashReport
                {
                    GameId = "g_bg3",
                    OccurredAtUtc = DateTime.UtcNow,
                    ExitCode = unchecked((int)0xC0000135),
                    ExceptionCode = "0xC0000135",
                    FaultingModule = "vcruntime140_1.dll",
                    DiagnosisKey = "missing_vc_runtime",
                    Confidence = CrashConfidence.High
                };
                var sampleDetails = new CrashIncidentDetails
                {
                    GameTitle = "Baldur's Gate 3",
                    ExecutablePath = games[3].ExecutablePath,
                    ExecutableExists = true,
                    SessionSeconds = 3,
                    BitnessHint = "64-bit (x64)",
                    MissingRuntimeDlls = ["vcruntime140_1.dll"],
                    FreeDiskSpaceBytes = 148L * 1024 * 1024 * 1024,
                    DriveName = "C:",
                    PrimaryTitle = "Required Visual C++ runtime is missing",
                    PlainSummary = "A required runtime is missing (vcruntime140_1.dll). Installing both the x86 and x64 Visual C++ Redistributable packages from Microsoft usually fixes this.",
                    AllCauses =
                    [
                        new CrashCauseAssessment("missing_vc_runtime", "Required Visual C++ runtime is missing", "Install both x86 and x64 Microsoft Visual C++ Redistributable packages.", CrashConfidence.High, []),
                        new CrashCauseAssessment("access_violation_game", "Verify game installation", "If the runtime is already installed, verify local files in Steam.", CrashConfidence.Possible, [])
                    ],
                    RecommendedActions =
                    [
                        new CrashActionSuggestion("Open download page", CrashActionKind.OpenOfficialLink, "https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist"),
                        new CrashActionSuggestion("Verify files in Steam", CrashActionKind.VerifySteamFiles, "steam://validate/1086940")
                    ]
                };
                mainVm.CrashDoctorCard.Show(games[3], sampleReport, sampleDetails);
                mainVm.CrashDoctorCard.IsDetailsExpanded = true;
                WpfStaTestHost.Pump(260);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v160_crash_doctor_card.png"));
                }
                mainVm.DismissCrashDoctorCommand.Execute(null);
                WpfStaTestHost.Pump(160);

                // Screenshot 4: Stats page with Play Budget progress card ("12h of 20h this week")
                mainVm.NavigateCommand.Execute(NavigationSection.Stats);
                mainVm.Stats.RefreshAsync().GetAwaiter().GetResult();
                WpfStaTestHost.Pump(280);
                Assert.True(mainVm.Stats.ShowBudgetCard);
                Assert.Contains("of 20h this week", mainVm.Stats.BudgetSummaryText);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v160_stats_play_budget.png"));
                }

                // Screenshot 5: Settings page showing Fit my time, Play budget, and Crash Doctor groups
                mainVm.NavigateCommand.Execute(NavigationSection.Settings);
                WpfStaTestHost.Pump(220);
                if (FindDescendant<SettingsView>(win) is { } settingsView &&
                    FindDescendant<ScrollViewer>(settingsView) is { } settingsSv)
                {
                    settingsSv.ScrollToVerticalOffset(1290);
                }
                WpfStaTestHost.Pump(180);
                if (!string.IsNullOrWhiteSpace(screenshotDir))
                {
                    CaptureCompositedWindow(win, Path.Combine(screenshotDir, "v160_settings_v160.png"));
                }

                // Idle CPU verification (near zero when idle)
                var proc = Process.GetCurrentProcess();
                var cpuBefore = proc.TotalProcessorTime;
                WpfStaTestHost.Pump(700);
                var cpuDeltaMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
                output.WriteLine($"v1.6.0 idle CPU over 700 ms: {cpuDeltaMs:0.0} ms");
                Assert.True(cpuDeltaMs < 200.0, $"Idle CPU too high: {cpuDeltaMs:0.0} ms");

                qlWindow.Close();
                win.Close();
            });
        }
        finally
        {
            AnimationHelper.UserAnimationsEnabled = true;
            Cleanup(tempDir);
        }
    }

    private static void WriteMinimalPeWithAdminManifest(string path)
    {
        var bytes = new byte[512];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 60);
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)0x8664).CopyTo(bytes, 0x84); // x64
        var manifest = Encoding.UTF8.GetBytes("<requestedExecutionLevel level=\"requireAdministrator\" uiAccess=\"false\" />");
        manifest.CopyTo(bytes, 0x100);
        File.WriteAllBytes(path, bytes);
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static void SavePosterCover(string path, string title, System.Drawing.Color c1, System.Drawing.Color c2)
    {
        using var bmp = new System.Drawing.Bitmap(600, 900, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        using (var bg = new System.Drawing.Drawing2D.LinearGradientBrush(
                   new System.Drawing.Rectangle(0, 0, 600, 900), c1, c2, 125f))
        {
            g.FillRectangle(bg, 0, 0, 600, 900);
        }

        using (var glow = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(58, 255, 255, 255)))
        {
            g.FillEllipse(glow, 150, 200, 300, 300);
        }
        using (var scrim = new System.Drawing.Drawing2D.LinearGradientBrush(
                   new System.Drawing.Rectangle(0, 620, 600, 280),
                   System.Drawing.Color.FromArgb(0, 12, 10, 16),
                   System.Drawing.Color.FromArgb(215, 12, 10, 16), 90f))
        {
            g.FillRectangle(scrim, 0, 620, 600, 280);
        }

        using var font = new System.Drawing.Font("Segoe UI", 36, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
        using var sf = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center, LineAlignment = System.Drawing.StringAlignment.Center };
        g.DrawString(title.ToUpperInvariant(), font, System.Drawing.Brushes.White, new System.Drawing.RectangleF(36, 710, 528, 130), sf);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static void CaptureCompositedWindow(Window window, string outputPath)
    {
        window.UpdateLayout();
        int w = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x16, 0x1A, 0x28),
                Color.FromRgb(0x21, 0x16, 0x26),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);
        rtb.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v160_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class StubEventLogReader : ICrashEventLogReader
    {
        public CrashEventLogHit? NextHit { get; set; }
        public CrashEventLogHit? QueryApplicationCrash(string executableFileName, DateTime windowStartUtc, DateTime windowEndUtc) => NextHit;
    }

    private sealed class NoopDialogService : IDialogService
    {
        public Game? ShowEditGameDialog(Game game) => null;
        public IReadOnlyList<DiscoveredGame>? ShowScanReviewDialog(IReadOnlyList<DiscoveredGame> pendingGames) => null;
        public void ShowDiscoveryReportDialog(DiscoveryReport? report, string logFilePath) { }
        public bool ShowConfirmDialog(string title, string message, string confirmButtonText = "Confirm", bool isDanger = false) => true;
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
