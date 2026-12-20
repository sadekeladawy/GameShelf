using System.Diagnostics;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

/// <summary>
/// Game Day Rituals — Per-game launch profiles with crash-safe SQLite auto-restore.
/// Persists original Power Plan and Audio Output Device BEFORE applying changes so even if the game
/// or GameShelf crashes unexpectedly, RecoverCrashedRitualsOnStartupAsync() restores them cleanly.
/// Strictly blocks critical system processes from ever being closed.
/// </summary>
public sealed class GameRitualService : IGameRitualService
{
    private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "svchost", "dwm", "explorer", "fontdrvhost", "sihost",
        "taskhostw", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost",
        "SearchHost", "MsMpEng", "SecurityHealthService", "NisSrv", "conhost",
        "GameShelf", "GameShelf.App"
    };

    private readonly IGameRepository _repository;
    private readonly IPowerPlanProvider _powerPlanProvider;
    private readonly IAudioDeviceProvider _audioDeviceProvider;
    private readonly IDiscoveryLogger? _logger;
    private readonly IBackgroundAppSweeperService? _backgroundSweeper;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly Action<int> _processCloser;
    private readonly Func<string, string?> _closeAppByNameOrPath;
    private readonly object _quietLock = new();
    private readonly HashSet<string> _quietGameIds = new(StringComparer.OrdinalIgnoreCase);

    public bool IsQuietModeActive
    {
        get
        {
            lock (_quietLock) return _quietGameIds.Count > 0;
        }
    }

    public GameRitualService(
        IGameRepository repository,
        IPowerPlanProvider? powerPlanProvider = null,
        IAudioDeviceProvider? audioDeviceProvider = null,
        IDiscoveryLogger? logger = null,
        Func<ProcessStartInfo, Process?>? processStarter = null,
        Action<int>? processCloser = null,
        Func<string, string?>? closeAppByNameOrPath = null,
        IBackgroundAppSweeperService? backgroundSweeper = null)
    {
        _repository = repository;
        _powerPlanProvider = powerPlanProvider ?? new WindowsPowerPlanHelper();
        _audioDeviceProvider = audioDeviceProvider ?? new WindowsAudioDeviceHelper();
        _logger = logger;
        _backgroundSweeper = backgroundSweeper;
        _processStarter = processStarter ?? Process.Start;
        _processCloser = processCloser ?? CloseProcessByIdGracefully;
        _closeAppByNameOrPath = closeAppByNameOrPath ?? CloseUserConfiguredAppGracefully;
    }

    public static GameLaunchRitual? ParseRitual(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<GameLaunchRitual>(json);
        }
        catch
        {
            return null;
        }
    }

    public static string SerializeRitual(GameLaunchRitual ritual) => JsonSerializer.Serialize(ritual);

    public static bool IsProtectedSystemProcess(string processNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(processNameOrPath)) return true;
        var name = Path.GetFileNameWithoutExtension(processNameOrPath.Trim());
        return string.IsNullOrWhiteSpace(name) || ProtectedSystemProcesses.Contains(name);
    }

    public async Task<bool> ExecutePreLaunchRitualAsync(Game game, CancellationToken cancellationToken = default)
    {
        var result = await ExecutePreLaunchRitualAsync(game, new AppSettings(), cancellationToken).ConfigureAwait(false);
        return result.RitualApplied;
    }

    public async Task<PreLaunchRitualResult> ExecutePreLaunchRitualAsync(
        Game game,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(settings);

        var ritual = ParseRitual(game.LaunchRitualJson);
        bool hasRitualActions = ritual is { HasAnyAction: true };
        bool shouldRunSweep = _backgroundSweeper?.ShouldRunSweep(settings, ritual) == true;

        if (!hasRitualActions && !shouldRunSweep)
        {
            return new PreLaunchRitualResult(false, null, false);
        }

        // 1. Capture original system state BEFORE mutating anything
        var state = new ActiveRitualState
        {
            GameId = game.Id,
            StartedAtUtc = DateTime.UtcNow,
            QuietModeActive = hasRitualActions && ritual!.EnableFocusQuietMode
        };

        if (hasRitualActions && !string.IsNullOrWhiteSpace(ritual!.PowerPlanGuid) && Guid.TryParse(ritual.PowerPlanGuid, out var targetPowerGuid))
        {
            var prevGuid = _powerPlanProvider.GetActivePowerPlanGuid();
            if (prevGuid.HasValue && prevGuid.Value != targetPowerGuid)
            {
                state.PreviousPowerPlanGuid = prevGuid.Value.ToString();
            }
        }

        if (hasRitualActions && !string.IsNullOrWhiteSpace(ritual!.AudioOutputDeviceId))
        {
            var prevAudio = _audioDeviceProvider.GetDefaultPlaybackDeviceId();
            if (!string.IsNullOrWhiteSpace(prevAudio) &&
                !string.Equals(prevAudio, ritual.AudioOutputDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                state.PreviousAudioDeviceId = prevAudio;
            }
        }

        // Persist initial rollback state BEFORE applying changes (crash-safe!)
        await _repository.UpsertActiveRitualStateAsync(state, cancellationToken).ConfigureAwait(false);

        if (hasRitualActions)
        {
            // 2. Apply Power Plan switch
            if (!string.IsNullOrWhiteSpace(ritual!.PowerPlanGuid) && Guid.TryParse(ritual.PowerPlanGuid, out var applyGuid))
            {
                if (_powerPlanProvider.SetActivePowerPlan(applyGuid))
                {
                    _logger?.LogInfo("Ritual", $"Switched power plan for {game.Title} to {ritual.PowerPlanName ?? applyGuid.ToString()}");
                }
            }

            // 3. Apply Audio Output Device switch (graceful fallback)
            if (!string.IsNullOrWhiteSpace(ritual.AudioOutputDeviceId))
            {
                if (_audioDeviceProvider.SetDefaultPlaybackDevice(ritual.AudioOutputDeviceId))
                {
                    _logger?.LogInfo("Ritual", $"Switched audio output for {game.Title} to {ritual.AudioOutputDeviceName ?? ritual.AudioOutputDeviceId}");
                }
            }

            // 4. Focus / Quiet Mode
            if (ritual.EnableFocusQuietMode)
            {
                lock (_quietLock) _quietGameIds.Add(game.Id);
            }

            // 5. Close strictly user-configured non-system apps (closed apps stay closed; never auto-relaunched)
            foreach (var appEntry in ritual.CloseAppsBeforeLaunch)
            {
                if (string.IsNullOrWhiteSpace(appEntry) || IsProtectedSystemProcess(appEntry)) continue;
                try
                {
                    _ = _closeAppByNameOrPath(appEntry.Trim());
                }
                catch { }
            }
        }

        // 5b. v2.2.0 Smart Background App Sweeper ("Focus Sweep") — closes apps on launch and leaves them closed
        BackgroundSweepExecutionResult? sweepResult = null;
        if (shouldRunSweep && _backgroundSweeper is not null)
        {
            try
            {
                sweepResult = await _backgroundSweeper.ExecuteSweepAsync(game, settings, ritual, cancellationToken).ConfigureAwait(false);
                if (sweepResult.ClosedAppCount > 0)
                {
                    _logger?.LogInfo(
                        "Ritual",
                        $"Focus Sweep for {game.Title}: closed {sweepResult.ClosedAppCount} {(sweepResult.ClosedAppCount == 1 ? "app" : "apps")}, freed ~{BackgroundAppSweeperService.FormatBytes(sweepResult.EstimatedRamFreedBytes)}");
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError("Ritual", $"Focus Sweep failed for {game.Title}", ex);
            }
        }

        // 6. Launch configured companion app(s)
        if (hasRitualActions)
        {
            foreach (var comp in ritual!.CompanionApps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(comp.ExecutablePath) || !File.Exists(comp.ExecutablePath)) continue;

                if (comp.LaunchDelayMs > 0)
                {
                    await Task.Delay(Math.Clamp(comp.LaunchDelayMs, 0, 15000), cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = comp.ExecutablePath,
                        Arguments = comp.Arguments ?? string.Empty,
                        WorkingDirectory = Path.GetDirectoryName(comp.ExecutablePath) ?? string.Empty,
                        UseShellExecute = true
                    };
                    var proc = _processStarter(psi);
                    if (proc is not null && comp.CloseOnGameExit)
                    {
                        state.LaunchedCompanionPids.Add(proc.Id);
                    }
                    _logger?.LogInfo("Ritual", $"Started companion app '{Path.GetFileName(comp.ExecutablePath)}' for {game.Title}");
                }
                catch (Exception ex)
                {
                    _logger?.LogError("Ritual", $"Companion app '{comp.ExecutablePath}' failed to start", ex);
                }
            }
        }

        bool hasStateToRestore =
            hasRitualActions ||
            !string.IsNullOrWhiteSpace(state.PreviousPowerPlanGuid) ||
            !string.IsNullOrWhiteSpace(state.PreviousAudioDeviceId) ||
            state.LaunchedCompanionPids.Count > 0 ||
            state.ClosedProcessPaths.Count > 0 ||
            state.QuietModeActive;

        if (hasStateToRestore)
        {
            // Re-persist with launched companion PIDs and deduplicated closed process paths (crash-safe!)
            await _repository.UpsertActiveRitualStateAsync(state, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _repository.DeleteActiveRitualStateAsync(game.Id, cancellationToken).ConfigureAwait(false);
        }

        bool applied = hasStateToRestore || (sweepResult?.ClosedAppCount ?? 0) > 0;
        return new PreLaunchRitualResult(applied, sweepResult, state.QuietModeActive);
    }

    public async Task ExecutePostExitRitualAsync(string gameId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return;

        lock (_quietLock) _quietGameIds.Remove(gameId);

        var state = await _repository.GetActiveRitualStateAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (state is null) return;

        await RestoreStateInternalAsync(state, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> RecoverCrashedRitualsOnStartupAsync(CancellationToken cancellationToken = default)
    {
        var dangling = await _repository.GetAllActiveRitualStatesAsync(cancellationToken).ConfigureAwait(false);
        int recovered = 0;
        foreach (var state in dangling)
        {
            try
            {
                await RestoreStateInternalAsync(state, cancellationToken).ConfigureAwait(false);
                recovered++;
                _logger?.LogInfo("Ritual", $"Recovered crashed ritual state for game '{state.GameId}' on startup.");
            }
            catch { }
        }
        return recovered;
    }

    private async Task RestoreStateInternalAsync(ActiveRitualState state, CancellationToken cancellationToken)
    {
        // 1. Gracefully close launched companion apps
        foreach (var pid in state.LaunchedCompanionPids)
        {
            if (pid <= 0 || pid == Environment.ProcessId) continue;
            try { _processCloser(pid); } catch { }
        }

        // 2. Restore original Power Plan
        if (!string.IsNullOrWhiteSpace(state.PreviousPowerPlanGuid) &&
            Guid.TryParse(state.PreviousPowerPlanGuid, out var origPower))
        {
            _ = _powerPlanProvider.SetActivePowerPlan(origPower);
        }

        // 3. Restore original Audio Output Device
        if (!string.IsNullOrWhiteSpace(state.PreviousAudioDeviceId))
        {
            _ = _audioDeviceProvider.SetDefaultPlaybackDevice(state.PreviousAudioDeviceId);
        }

        // Note: Closed background/swept apps are intentionally NOT reopened on game exit or recovery.

        // 4. Remove persisted rollback record
        await _repository.DeleteActiveRitualStateAsync(state.GameId, cancellationToken).ConfigureAwait(false);
    }

    private static void CloseProcessByIdGracefully(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return;
            if (IsProtectedSystemProcess(proc.ProcessName)) return;

            if (proc.CloseMainWindow())
            {
                proc.WaitForExit(1500);
            }
        }
        catch { }
    }

    private static string? CloseUserConfiguredAppGracefully(string nameOrPath)
    {
        string procName = Path.GetFileNameWithoutExtension(nameOrPath);
        if (IsProtectedSystemProcess(procName)) return null;

        string? capturedPath = File.Exists(nameOrPath) ? nameOrPath : null;
        try
        {
            foreach (var proc in Process.GetProcessesByName(procName))
            {
                try
                {
                    if (proc.Id == Environment.ProcessId || proc.HasExited) continue;
                    capturedPath ??= proc.MainModule?.FileName;
                    if (proc.CloseMainWindow())
                    {
                        proc.WaitForExit(1200);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        return capturedPath;
    }
}
