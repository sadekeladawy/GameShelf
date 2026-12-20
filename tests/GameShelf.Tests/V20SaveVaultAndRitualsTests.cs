using System.Diagnostics;
using System.IO;
using GameShelf.Core.Data;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V20SaveVaultAndRitualsTests
{
    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"GameShelf_v20_sv_{tag}_{Guid.NewGuid():N}");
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

    [Fact]
    public async Task SaveVault_StreamsZip_SkipsUnchanged_PrunesOnlyUnpinned_AndCreatesSafetyBackupOnRestore()
    {
        var tempDir = CreateTempDir("vault");
        try
        {
            var appData = Path.Combine(tempDir, "AppData");
            var customCloudVault = Path.Combine(tempDir, "OneDrive_CloudSaves");
            var saveDir = Path.Combine(tempDir, "Saves_EldenRing");
            Directory.CreateDirectory(saveDir);
            Directory.CreateDirectory(Path.Combine(saveDir, "slot1"));

            var paths = new AppPaths(appData);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var game = new Game
            {
                Id = "g_er",
                Title = "Elden Ring",
                Platform = GamePlatform.Steam,
                PlatformGameId = "1245620",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "er.exe"),
                SaveFolderPath = saveDir
            };
            await repo.UpsertGameAsync(game);

            var settings = new AppSettings
            {
                SaveVaultCustomRootPath = customCloudVault,
                SaveVaultMaxAutoSnapshotsPerGame = 2
            };

            var clock = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
            var vault = new SaveVaultService(paths, repo, utcNowProvider: () => clock);

            // 1. Write v1 save and create pinned bookmark snapshot
            var saveFile = Path.Combine(saveDir, "slot1", "ER0000.sl2");
            await File.WriteAllTextAsync(saveFile, "SAVE_STATE_V1_BEFORE_BOSS");

            var s1 = await vault.CreateSnapshotAsync(game, settings, sessionId: "sess1", label: "Before Malenia", isPinned: true);
            Assert.True(s1.Created);
            Assert.NotNull(s1.Snapshot);
            Assert.True(File.Exists(s1.Snapshot!.ZipPath));
            Assert.StartsWith(customCloudVault, s1.Snapshot.ZipPath, StringComparison.OrdinalIgnoreCase);

            // 2. Unchanged save folder must be skipped automatically (zero redundant zips!)
            clock = clock.AddMinutes(5);
            var skipped = await vault.CreateSnapshotAsync(game, settings);
            Assert.False(skipped.Created);
            Assert.True(skipped.SkippedUnchanged);

            // 3. Create 3 unpinned auto snapshots -> retention limit = 2 prunes oldest auto while keeping pinned s1!
            for (int i = 2; i <= 4; i++)
            {
                clock = clock.AddMinutes(10);
                await File.WriteAllTextAsync(saveFile, $"SAVE_STATE_V{i}_PROGRESS_{Guid.NewGuid():N}");
                var r = await vault.CreateSnapshotAsync(game, settings);
                Assert.True(r.Created);
            }

            var snapsAfterPrune = await repo.GetSaveSnapshotsForGameAsync("g_er");
            Assert.Equal(3, snapsAfterPrune.Count); // 1 pinned + 2 latest auto
            Assert.Contains(snapsAfterPrune, s => s.Id == s1.Snapshot.Id && s.IsPinned);

            // 4. Link snapshot to a real PlaySession + GameNote and verify persistence
            var session = await repo.StartPlaySessionAsync("g_er", clock.AddMinutes(-30), "MainWindow");
            await repo.CompletePlaySessionAsync(session.Id, clock, 1800);

            var notesSvc = new GameNotesService(paths, repo);
            var note = await notesSvc.SaveNoteAsync("g_er", "Stopped right before fog gate", sessionId: session.Id, saveSnapshotId: s1.Snapshot.Id);
            Assert.Equal(s1.Snapshot.Id, note.SaveSnapshotId);
            var loadedNotes = await repo.GetNotesForGameAsync("g_er");
            Assert.Equal(s1.Snapshot.Id, loadedNotes[0].SaveSnapshotId);

            // 5. Restore pinned V1 snapshot -> MUST create pre_restore_*.zip safety backup AND restore V1 content!
            clock = clock.AddMinutes(10);
            var restoreRes = await vault.RestoreSnapshotAsync(game, s1.Snapshot, settings);
            Assert.True(restoreRes.Success, restoreRes.ErrorMessage);
            Assert.NotNull(restoreRes.SafetyBackupZipPath);
            Assert.True(File.Exists(restoreRes.SafetyBackupZipPath));
            Assert.Contains("pre_restore_", Path.GetFileName(restoreRes.SafetyBackupZipPath));
            Assert.Equal("SAVE_STATE_V1_BEFORE_BOSS", await File.ReadAllTextAsync(saveFile));

            // 6. Auto-detect Steam userdata remote folder read-only
            var fakeSteam = Path.Combine(tempDir, "FakeSteam");
            var fakeRemote = Path.Combine(fakeSteam, "userdata", "12345", "1245620", "remote");
            Directory.CreateDirectory(fakeRemote);
            await File.WriteAllTextAsync(Path.Combine(fakeRemote, "cloud.sav"), "abc");
            var detected = vault.DetectSaveFolders(game, overrideSteamRoots: [fakeSteam]);
            Assert.Contains(detected, d => string.Equals(d.FolderPath, fakeRemote, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public async Task GameRituals_SwitchesPowerAndAudio_BlocksSystemProcesses_AndRecoversAfterCrash()
    {
        var tempDir = CreateTempDir("rituals");
        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var balancedGuid = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
            var highPerfGuid = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

            var fakePower = new FakePowerPlanProvider(balancedGuid, highPerfGuid);
            var fakeAudio = new FakeAudioDeviceProvider("speakers-1", "headset-2");
            var closedApps = new List<string>();
            var relaunched = new List<string>();
            var companionDummyExe = Path.Combine(tempDir, "companion.exe");
            await File.WriteAllTextAsync(companionDummyExe, "stub");

            var ritual = new GameLaunchRitual
            {
                IsEnabled = true,
                PowerPlanGuid = highPerfGuid.ToString(),
                PowerPlanName = "High Performance",
                AudioOutputDeviceId = "headset-2",
                AudioOutputDeviceName = "Gaming Headset",
                EnableFocusQuietMode = true,
                CloseAppsBeforeLaunch = ["explorer.exe", "lsass.exe", "MyBackgroundTool.exe"],
                RelaunchClosedAppsOnExit = true,
                CompanionApps = [new CompanionAppConfig { ExecutablePath = companionDummyExe, CloseOnGameExit = true }]
            };

            var game = new Game
            {
                Id = "g_rit",
                Title = "Cyberpunk 2077",
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "cp.exe"),
                LaunchRitualJson = GameRitualService.SerializeRitual(ritual)
            };
            await repo.UpsertGameAsync(game);

            var closedPids = new List<int>();
            var svc = new GameRitualService(
                repo,
                fakePower,
                fakeAudio,
                processStarter: psi => { relaunched.Add(psi.FileName); return null; },
                processCloser: pid => closedPids.Add(pid),
                closeAppByNameOrPath: name =>
                {
                    closedApps.Add(name);
                    return companionDummyExe; // Return existing path to verify relaunch
                });

            // 1. Pre-launch applies High Performance + Headset + Quiet Mode, NEVER touches explorer/lsass
            bool applied = await svc.ExecutePreLaunchRitualAsync(game);
            Assert.True(applied);
            Assert.Equal(highPerfGuid, fakePower.ActiveGuid);
            Assert.Equal("headset-2", fakeAudio.DefaultId);
            Assert.True(svc.IsQuietModeActive);
            Assert.Single(closedApps);
            Assert.Equal("MyBackgroundTool.exe", closedApps[0]);
            Assert.True(GameRitualService.IsProtectedSystemProcess("explorer.exe"));
            Assert.True(GameRitualService.IsProtectedSystemProcess("lsass"));
            Assert.True(GameRitualService.IsProtectedSystemProcess("GameShelf.exe"));

            // Verify crash-safe rollback state persisted in SQLite!
            var persisted = await repo.GetActiveRitualStateAsync("g_rit");
            Assert.NotNull(persisted);
            Assert.Equal(balancedGuid.ToString(), persisted!.PreviousPowerPlanGuid);
            Assert.Equal("speakers-1", persisted.PreviousAudioDeviceId);

            // 2. Simulate unexpected crash & fresh app startup -> RecoverCrashedRitualsOnStartupAsync restores Power & Audio, and NEVER reopens closed apps!
            var postRecoveryStarted = new List<string>();
            var freshSvcAfterCrash = new GameRitualService(
                repo,
                fakePower,
                fakeAudio,
                processStarter: psi => { postRecoveryStarted.Add(psi.FileName); return null; },
                processCloser: pid => closedPids.Add(pid));

            int recovered = await freshSvcAfterCrash.RecoverCrashedRitualsOnStartupAsync();
            Assert.Equal(1, recovered);
            Assert.Equal(balancedGuid, fakePower.ActiveGuid);
            Assert.Equal("speakers-1", fakeAudio.DefaultId);
            Assert.Null(await repo.GetActiveRitualStateAsync("g_rit"));
            Assert.Empty(postRecoveryStarted);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    private sealed class FakePowerPlanProvider : IPowerPlanProvider
    {
        private readonly Guid _initial;
        private readonly Guid _secondary;
        public FakePowerPlanProvider(Guid initial, Guid secondary)
        {
            _initial = initial;
            _secondary = secondary;
            ActiveGuid = initial;
        }
        public Guid ActiveGuid { get; private set; }
        public IReadOnlyList<PowerPlanInfo> GetPowerPlans() =>
            [new(_initial, "Balanced", ActiveGuid == _initial), new(_secondary, "High Performance", ActiveGuid == _secondary)];
        public Guid? GetActivePowerPlanGuid() => ActiveGuid;
        public bool SetActivePowerPlan(Guid schemeGuid) { ActiveGuid = schemeGuid; return true; }
    }

    private sealed class FakeAudioDeviceProvider : IAudioDeviceProvider
    {
        private readonly string _initial;
        private readonly string _secondary;
        public FakeAudioDeviceProvider(string initial, string secondary)
        {
            _initial = initial;
            _secondary = secondary;
            DefaultId = initial;
        }
        public string DefaultId { get; private set; }
        public IReadOnlyList<AudioOutputDeviceInfo> GetPlaybackDevices() =>
            [new(_initial, "Speakers", DefaultId == _initial), new(_secondary, "Gaming Headset", DefaultId == _secondary)];
        public string? GetDefaultPlaybackDeviceId() => DefaultId;
        public bool SetDefaultPlaybackDevice(string deviceId) { DefaultId = deviceId; return true; }
    }
}
