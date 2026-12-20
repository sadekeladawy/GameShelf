using System.IO;
using GameShelf.Core.Data;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V21SessionHealthAndCrashDoctorTests
{
    [Fact]
    public async Task SessionHealthMonitor_ZeroTimerWhenIdle_AggregatesSamples_AndFeedsSmartCrashDoctor()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_V21_Health_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var fakeExe = Path.Combine(tempDir, "cyber.exe");
            await File.WriteAllBytesAsync(fakeExe, new byte[128]);

            var game = new Game
            {
                Id = "g-cyber",
                Title = "Cyberpunk 2077",
                Platform = GamePlatform.Steam,
                InstallDirectory = tempDir,
                ExecutablePath = fakeExe
            };
            await repo.UpsertGameAsync(game);

            var sampler = new FakeMemorySampler();
            var now = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
            using var monitor = new SessionHealthMonitorService(sampler, () => now, sampleIntervalSeconds: 15, enableTimer: false);

            // 1. Strictly idle when no game is running
            Assert.False(monitor.IsMonitoring);
            Assert.Equal(0, monitor.ActiveSessionCount);

            // 2. Start monitoring active session and collect 3 deterministic samples
            var dbSession = await repo.StartPlaySessionAsync(game.Id, now, "MainWindow");
            monitor.StartMonitoring(game, dbSession.Id, primaryProcessId: 9999);
            Assert.True(monitor.IsMonitoring);
            Assert.Equal(1, monitor.ActiveSessionCount);

            const long gb = 1024L * 1024L * 1024L;
            sampler.SystemMemory = new SystemMemorySample(74, 16 * gb, 4 * gb);
            sampler.GameRamBytes = 6 * gb;
            monitor.SampleNowForTesting(game.Id);

            now = now.AddSeconds(15);
            sampler.SystemMemory = new SystemMemorySample(91, 16 * gb, 1 * gb);
            sampler.GameRamBytes = 9 * gb;
            monitor.SampleNowForTesting(game.Id);

            now = now.AddSeconds(15);
            sampler.SystemMemory = new SystemMemorySample(97, 16 * gb, 400 * 1024 * 1024);
            sampler.GameRamBytes = 12 * gb;
            monitor.SampleNowForTesting(game.Id);

            // Anti-cheat exception resilience: sampler throwing must never crash monitoring
            sampler.ThrowOnGameRead = true;
            now = now.AddSeconds(15);
            monitor.SampleNowForTesting(game.Id);
            sampler.ThrowOnGameRead = false;

            var summary = monitor.StopMonitoring(game.Id);
            Assert.False(monitor.IsMonitoring);
            Assert.Equal(0, monitor.ActiveSessionCount);

            Assert.NotNull(summary);
            Assert.Equal(4, summary!.SampleCount);
            Assert.Equal(12 * gb, summary.PeakGameRamBytes);
            Assert.Equal(9 * gb, summary.AvgGameRamBytes); // (6 + 9 + 12) / 3 = 9 GB
            Assert.Equal(97, summary.PeakSystemRamPercent);
            Assert.True(summary.HadMemoryPressure);
            Assert.Equal(45, summary.HighMemoryPressureSeconds); // 3 samples >= 90% * 15s

            // 3. Persist summary to play_sessions and compute rolling footprint
            await repo.CompletePlaySessionAsync(dbSession.Id, now.AddMinutes(30), 1800);
            await repo.UpdatePlaySessionHealthAsync(
                dbSession.Id,
                summary.PeakGameRamBytes,
                summary.AvgGameRamBytes,
                summary.PeakSystemRamPercent,
                summary.HadMemoryPressure);

            var footprint = await repo.GetGameRamFootprintAsync(game.Id);
            Assert.True(footprint.HasData);
            Assert.Contains("Avg RAM ~9.0 GB", footprint.SummaryText);
            Assert.Contains("Peak 12.0 GB", footprint.SummaryText);

            // 4. Smart Crash Doctor diagnoses High Memory Pressure on abnormal exit (0xC0000005)
            var crashDoctor = new CrashDoctorService(repo);
            var settings = new AppSettings { EnableCrashDoctor = true };
            var exitArgs = new GameSessionEndedEventArgs
            {
                GameId = game.Id,
                SessionId = dbSession.Id,
                StartedUtc = now.AddMinutes(-30),
                EndedUtc = now,
                RawDurationSeconds = 1800,
                EffectiveDurationSeconds = 1800,
                WasRecorded = true,
                ExitCode = unchecked((int)0xC0000005),
                ExitCodeAvailable = true,
                ExecutablePath = fakeExe,
                WorkingDirectory = tempDir
            };

            var diagnosed = await crashDoctor.DiagnoseSessionExitAsync(game, exitArgs, settings, sessionHealth: summary);
            Assert.True(diagnosed.HasValue);
            var (report, details) = diagnosed!.Value;

            Assert.Equal("high_memory_pressure", report.DiagnosisKey);
            Assert.Equal(CrashConfidence.High, report.Confidence);
            Assert.Contains("97%", details.PlainSummary);
            Assert.Contains("12.0 GB", details.PlainSummary);
            Assert.Contains(details.RecommendedActions, a => a.Kind == CrashActionKind.OpenLaunchRitual);

            // Plain text report includes RAM telemetry
            var textReport = CrashDoctorService.FormatPlainTextReport(game, report, details);
            Assert.Contains("Peak system RAM: 97%", textReport);
            Assert.Contains("High memory pressure detected: True", textReport);

            // 5. Normal exit code 0 is STILL ignored even if system RAM was high!
            var cleanExit = new GameSessionEndedEventArgs
            {
                GameId = game.Id,
                StartedUtc = now.AddMinutes(-30),
                EndedUtc = now,
                RawDurationSeconds = 1800,
                EffectiveDurationSeconds = 1800,
                WasRecorded = true,
                ExitCode = 0,
                ExitCodeAvailable = true,
                ExecutablePath = fakeExe,
                WorkingDirectory = tempDir
            };
            var cleanDiag = await crashDoctor.DiagnoseSessionExitAsync(game, cleanExit, settings, sessionHealth: summary);
            Assert.Null(cleanDiag);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeMemorySampler : IMemorySampler
    {
        public SystemMemorySample? SystemMemory { get; set; }
        public long GameRamBytes { get; set; }
        public bool ThrowOnGameRead { get; set; }

        public SystemMemorySample? SampleSystemMemory() => SystemMemory;

        public long SampleGameMemoryBytes(int? primaryProcessId, string? installDirectory, string? executablePath)
        {
            if (ThrowOnGameRead) throw new UnauthorizedAccessException("Anti-cheat protected process");
            return GameRamBytes;
        }
    }
}
