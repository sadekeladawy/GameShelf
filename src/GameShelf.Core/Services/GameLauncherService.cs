using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Services;

/// <summary>
/// Event-driven game launcher & reliable playtime session tracker:
/// - Direct EXE: subscribes to Process.Exited (zero polling) + child-process check in install folder on exit.
/// - Platform URI (Steam/Epic): checks every 3s for up to 3 min for a new process in the install folder, then
///   switches to pure Process.Exited and stops polling.
/// - Writes a 60s heartbeat ONLY while a session is active (zero timers when idle).
/// - Subtracts system sleep/hibernate duration via SystemEvents.PowerModeChanged.
/// - Ignores sessions shorter than 60 seconds and recovers orphaned sessions on startup.
/// </summary>
public sealed class GameLauncherService : IGameLauncherService
{
    private const int ErrorElevationRequired = 740;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly IGameRepository _repository;
    private readonly int _minimumSessionSeconds;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _uriDiscoveryInterval;
    private readonly TimeSpan _uriDiscoveryTimeout;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<ProcessStartInfo, Process?> _uriProcessStarter;
    private readonly Func<Game, HashSet<int>, Process?> _processFinder;

    private readonly ConcurrentDictionary<string, ActiveSession> _runningSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _powerLock = new();
    private DateTime? _suspendStartedUtc;
    private bool _disposed;

    public event EventHandler<string>? GameStarted;
    public event EventHandler<GameSessionEndedEventArgs>? GameEnded;
    public event EventHandler<GameSessionHeartbeatEventArgs>? SessionHeartbeat;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public GameLauncherService(
        IGameRepository repository,
        int minimumSessionSeconds = 60,
        int heartbeatIntervalSeconds = 60,
        int uriDiscoveryIntervalSeconds = 3,
        int uriDiscoveryTimeoutSeconds = 180,
        Func<DateTime>? utcNowProvider = null,
        Func<ProcessStartInfo, Process?>? uriProcessStarter = null,
        Func<Game, HashSet<int>, Process?>? processFinder = null)
    {
        _repository = repository;
        _minimumSessionSeconds = Math.Max(0, minimumSessionSeconds);
        _heartbeatInterval = TimeSpan.FromSeconds(Math.Max(1, heartbeatIntervalSeconds));
        _uriDiscoveryInterval = TimeSpan.FromMilliseconds(Math.Max(100, uriDiscoveryIntervalSeconds * 1000));
        _uriDiscoveryTimeout = TimeSpan.FromSeconds(Math.Max(1, uriDiscoveryTimeoutSeconds));
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _uriProcessStarter = uriProcessStarter ?? Process.Start;
        _processFinder = processFinder ?? ((g, existing) => FindMatchingGameProcess(g, existing, null));

        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        catch
        {
            // Safe fallback in restricted/non-interactive environments
        }
    }

    public bool IsLaunchPending(string gameId) => _runningSessions.TryGetValue(gameId, out var s) && s.LaunchedViaUri && s.ProcessId is null;
    public bool IsGameRunning(string gameId) => _runningSessions.ContainsKey(gameId) && !IsLaunchPending(gameId);

    public IReadOnlyCollection<string> GetRunningGameIds() => _runningSessions.Keys.Where(IsGameRunning).ToArray();

    /// <summary>
    /// Recovers any play_sessions left open by an unexpected app close or crash by closing
    /// them at their last heartbeat timestamp.
    /// </summary>
    public async Task<int> RecoverOrphanedSessionsAsync(CancellationToken cancellationToken = default)
    {
        var openSessions = await _repository.GetOpenPlaySessionsAsync(cancellationToken).ConfigureAwait(false);
        int recovered = 0;

        foreach (var open in openSessions)
        {
            if (_runningSessions.ContainsKey(open.GameId)) continue;

            var endedUtc = open.LastHeartbeatAtUtc ?? open.StartedAtUtc;
            if (endedUtc < open.StartedAtUtc) endedUtc = open.StartedAtUtc;

            long durationSeconds = Math.Max(0, (long)(endedUtc - open.StartedAtUtc).TotalSeconds);
            if (durationSeconds >= _minimumSessionSeconds)
            {
                await _repository.CompletePlaySessionAsync(open.Id, endedUtc, durationSeconds, cancellationToken).ConfigureAwait(false);
                recovered++;
            }
            else
            {
                await _repository.DeletePlaySessionAsync(open.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        return recovered;
    }

    /// <summary>
    /// Allows deterministic testing of sleep/hibernate time subtraction across active sessions.
    /// </summary>
    public void RecordSystemSuspendResume(TimeSpan suspendedDuration)
    {
        if (suspendedDuration <= TimeSpan.Zero) return;
        foreach (var session in _runningSessions.Values)
        {
            session.AddSuspendedSeconds(suspendedDuration.TotalSeconds);
        }
    }

    public async Task<LaunchResult> LaunchAsync(
        Game game,
        AppSettings settings,
        LaunchSource launchSource = LaunchSource.MainWindow,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(settings);

        if (_runningSessions.ContainsKey(game.Id))
        {
            return LaunchResult.Fail($"'{game.Title}' is already running.", alreadyRunning: true);
        }

        var method = ResolveLaunchMethod(game, settings);
        if (method == LaunchMethod.PlatformUri)
        {
            return await LaunchViaPlatformUriAsync(game, launchSource, cancellationToken).ConfigureAwait(false);
        }

        return await LaunchDirectExecutableAsync(game, launchSource, cancellationToken).ConfigureAwait(false);
    }

    public static LaunchMethod ResolveLaunchMethod(Game game, AppSettings settings)
    {
        if (game.LaunchMethod == LaunchMethod.DirectExecutable)
        {
            return LaunchMethod.DirectExecutable;
        }

        if (game.LaunchMethod == LaunchMethod.PlatformUri)
        {
            return !string.IsNullOrWhiteSpace(game.LaunchUri)
                ? LaunchMethod.PlatformUri
                : LaunchMethod.DirectExecutable;
        }

        bool hasPlatformUri = !string.IsNullOrWhiteSpace(game.LaunchUri) &&
                              game.Platform is GamePlatform.Steam
                                  or GamePlatform.Epic
                                  or GamePlatform.Gog
                                  or GamePlatform.Ea
                                  or GamePlatform.Ubisoft
                                  or GamePlatform.Xbox
                                  or GamePlatform.BattleNet
                                  or GamePlatform.Rockstar;

        if (hasPlatformUri && settings.DefaultPlatformLaunchMethod != LaunchMethod.DirectExecutable)
        {
            return LaunchMethod.PlatformUri;
        }

        if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
        {
            return LaunchMethod.DirectExecutable;
        }

        return hasPlatformUri ? LaunchMethod.PlatformUri : LaunchMethod.DirectExecutable;
    }

    private async Task<LaunchResult> LaunchDirectExecutableAsync(
        Game game,
        LaunchSource launchSource,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(game.ExecutablePath))
        {
            return LaunchResult.Fail(
                $"No executable is configured for '{game.Title}'. Edit the game to select an executable.",
                missingExecutable: true);
        }

        if (!File.Exists(game.ExecutablePath))
        {
            return LaunchResult.Fail(
                $"Executable file was not found at:\n{game.ExecutablePath}\n\nThe game may have been moved or uninstalled.",
                missingExecutable: true);
        }

        var workingDir = game.EffectiveWorkingDirectory;
        if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
        {
            workingDir = Path.GetDirectoryName(game.ExecutablePath) ?? string.Empty;
        }

        var startedUtc = _utcNow();
        var preExistingPids = CaptureCurrentProcessIds();
        var session = new ActiveSession(game.Clone(), startedUtc, launchSource.ToString(), preExistingPids)
        {
            LaunchedViaUri = false
        };
        if (!_runningSessions.TryAdd(game.Id, session))
        {
            session.Dispose();
            return LaunchResult.Fail($"'{game.Title}' is already running.", alreadyRunning: true);
        }

        Process? process = null;
        try
        {
            process = StartDirectProcess(game.ExecutablePath, workingDir, game.LaunchArguments, game.RunAsAdministrator);
            if (process is null)
            {
                RemoveAndDisposeSession(game.Id);
                return LaunchResult.Fail($"Windows could not start '{Path.GetFileName(game.ExecutablePath)}'.");
            }

            session.ProcessId = process.Id;
            session.LaunchedViaUri = false;
            var dbSession = await _repository.StartPlaySessionAsync(game.Id, startedUtc, session.LaunchSource, cancellationToken).ConfigureAwait(false);
            session.SessionId = dbSession.Id;

            StartHeartbeatTimer(session);
            GameStarted?.Invoke(this, game.Id);

            AttachExitMonitor(session, process);
            return LaunchResult.Ok(process.Id, viaUri: false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED (UAC declined)
        {
            RemoveAndDisposeSession(game.Id);
            process?.Dispose();
            return LaunchResult.Fail("Launch was cancelled by the user.", win32ErrorCode: 1223, wasUserCancelled: true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
        {
            RemoveAndDisposeSession(game.Id);
            process?.Dispose();
            return LaunchResult.Fail(
                $"'{game.Title}' requires administrator permissions to start.",
                win32ErrorCode: ErrorElevationRequired,
                elevationRequired: true);
        }
        catch (Win32Exception ex)
        {
            RemoveAndDisposeSession(game.Id);
            process?.Dispose();
            return LaunchResult.Fail($"Failed to launch '{game.Title}': {ex.Message}", win32ErrorCode: ex.NativeErrorCode);
        }
        catch (Exception ex)
        {
            RemoveAndDisposeSession(game.Id);
            process?.Dispose();
            return LaunchResult.Fail($"Failed to launch '{game.Title}': {ex.Message}");
        }
    }

    private async Task<LaunchResult> LaunchViaPlatformUriAsync(
        Game game,
        LaunchSource launchSource,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(game.LaunchUri))
        {
            return LaunchResult.Fail($"No platform launch URI is configured for '{game.Title}'.");
        }

        bool installMissing = !string.IsNullOrWhiteSpace(game.InstallDirectory) && !Directory.Exists(game.InstallDirectory);
        bool exeMissing = !string.IsNullOrWhiteSpace(game.ExecutablePath) && !File.Exists(game.ExecutablePath);
        if (installMissing && (string.IsNullOrWhiteSpace(game.ExecutablePath) || exeMissing))
        {
            return LaunchResult.Fail(
                $"The installation directory for '{game.Title}' could not be found:\n{game.InstallDirectory}",
                missingExecutable: true);
        }

        var startedUtc = _utcNow();
        var preExistingPids = CaptureCurrentProcessIds();
        var session = new ActiveSession(game.Clone(), startedUtc, launchSource.ToString(), preExistingPids)
        {
            LaunchedViaUri = true
        };
        if (!_runningSessions.TryAdd(game.Id, session))
        {
            session.Dispose();
            return LaunchResult.Fail($"'{game.Title}' is already launching or running.", alreadyRunning: true);
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = game.LaunchUri,
                UseShellExecute = true
            };

            // A successful OS URI handoff (UseShellExecute=true returning without exception)
            // counts as launch success even when Process.Start returns null (typical for Steam/Epic/GOG/EA).
            using var uriProc = _uriProcessStarter(startInfo);
            // Lightweight bounded discovery: checks every 3s for up to 3 minutes, then stops polling
            _ = DiscoverAndTrackPlatformProcessAsync(session, preExistingPids);
            return LaunchResult.Ok(uriProc?.Id, viaUri: true);
        }
        catch (Exception ex)
        {
            RemoveAndDisposeSession(game.Id);
            return LaunchResult.Fail($"Failed to launch '{game.Title}' via {game.Platform}: {ex.Message}");
        }
    }

    private async Task DiscoverAndTrackPlatformProcessAsync(ActiveSession session, HashSet<int> preExistingPids)
    {
        var deadlineUtc = _utcNow().Add(_uriDiscoveryTimeout);

        try
        {
            while (!_disposed && !session.Cts.IsCancellationRequested && _utcNow() < deadlineUtc)
            {
                var found = _processFinder(session.Game, preExistingPids);
                if (found is not null)
                {
                    var realStartUtc = _utcNow();
                    session.StartedUtc = realStartUtc;
                    session.ProcessId = found.Id;

                    try
                    {
                        var dbSession = await _repository.StartPlaySessionAsync(
                            session.Game.Id,
                            realStartUtc,
                            session.LaunchSource,
                            session.Cts.Token).ConfigureAwait(false);
                        session.SessionId = dbSession.Id;
                    }
                    catch { }

                    GameStarted?.Invoke(this, session.Game.Id);
                    StartHeartbeatTimer(session);
                    AttachExitMonitor(session, found);
                    return;
                }
                await Task.Delay(_uriDiscoveryInterval, session.Cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Ignore transient access restrictions
        }

        // Notify the caller separately from a recorded game exit.
        RemoveAndDisposeSession(session.Game.Id);
        GameEnded?.Invoke(this, new GameSessionEndedEventArgs
        {
            GameId = session.Game.Id,
            StartedUtc = session.StartedUtc,
            EndedUtc = _utcNow(),
            EffectiveDurationSeconds = 0,
            LaunchTimedOut = true,
            LaunchedViaUri = true,
            WasRecorded = false
        });
    }

    private void AttachExitMonitor(ActiveSession session, Process process)
    {
        int exitedOnce = 0;

        void OnProcessExited()
        {
            if (Interlocked.Exchange(ref exitedOnce, 1) != 0) return;

            int exitedPid = -1;
            int? capturedExitCode = null;
            bool exitCodeAvailable = false;
            try { exitedPid = process.Id; } catch { }
            try
            {
                capturedExitCode = process.ExitCode;
                exitCodeAvailable = true;
            }
            catch { }
            try { process.Dispose(); } catch { }

            session.LastExitCode = capturedExitCode;
            session.ExitCodeAvailable = exitCodeAvailable;

            if (_disposed || session.Cts.IsCancellationRequested) return;

            // Check ONCE if a NEW child / real game process in the same install folder is still alive
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(750).ConfigureAwait(false);
                    var sibling = FindMatchingGameProcess(session.Game, preExistingPids: session.PreExistingPids, excludePid: exitedPid);
                    if (sibling is not null)
                    {
                        session.ProcessId = sibling.Id;
                        AttachExitMonitor(session, sibling);
                        return;
                    }
                }
                catch { }

                await FinalizeSessionAsync(session).ConfigureAwait(false);
            });
        }

        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => OnProcessExited();
            if (process.HasExited)
            {
                OnProcessExited();
            }
        }
        catch
        {
            OnProcessExited();
        }
    }

    private async Task FinalizeSessionAsync(ActiveSession session)
    {
        if (!session.TryMarkFinalized()) return;

        var endedUtc = _utcNow();
        RemoveAndDisposeSession(session.Game.Id);

        double rawSeconds = (endedUtc - session.StartedUtc).TotalSeconds;
        long effectiveSeconds = Math.Max(0, (long)Math.Round(rawSeconds - session.GetSuspendedSeconds()));
        bool shouldRecord = effectiveSeconds >= _minimumSessionSeconds;

        try
        {
            if (shouldRecord)
            {
                if (!string.IsNullOrWhiteSpace(session.SessionId))
                {
                    await _repository.CompletePlaySessionAsync(session.SessionId, endedUtc, effectiveSeconds).ConfigureAwait(false);
                }
                else
                {
                    await _repository.RecordPlaySessionAsync(session.Game.Id, endedUtc, effectiveSeconds).ConfigureAwait(false);
                }
            }
            else if (!string.IsNullOrWhiteSpace(session.SessionId))
            {
                await _repository.DeletePlaySessionAsync(session.SessionId).ConfigureAwait(false);
            }
        }
        catch
        {
            // Never throw unhandled exceptions on background process-exit callbacks
        }

        GameEnded?.Invoke(this, new GameSessionEndedEventArgs
        {
            GameId = session.Game.Id,
            SessionId = shouldRecord ? session.SessionId : null,
            StartedUtc = session.StartedUtc,
            EndedUtc = endedUtc,
            EffectiveDurationSeconds = shouldRecord ? effectiveSeconds : 0,
            RawDurationSeconds = effectiveSeconds,
            WasRecorded = shouldRecord,
            ExitCode = session.LastExitCode,
            ExitCodeAvailable = session.ExitCodeAvailable,
            LaunchedViaUri = session.LaunchedViaUri,
            ExecutablePath = session.Game.ExecutablePath,
            WorkingDirectory = session.Game.EffectiveWorkingDirectory
        });
    }

    private void StartHeartbeatTimer(ActiveSession session)
    {
        if (string.IsNullOrWhiteSpace(session.SessionId)) return;

        // Timer ONLY exists while this game session is active; disposed immediately when session ends
        session.HeartbeatTimer = new Timer(_ =>
        {
            if (_disposed || session.IsFinalized || string.IsNullOrWhiteSpace(session.SessionId)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var now = _utcNow();
                    await _repository.UpdatePlaySessionHeartbeatAsync(session.SessionId!, now).ConfigureAwait(false);
                    long elapsed = Math.Max(0, (long)Math.Round((now - session.StartedUtc).TotalSeconds - session.GetSuspendedSeconds()));
                    SessionHeartbeat?.Invoke(this, new GameSessionHeartbeatEventArgs
                    {
                        GameId = session.Game.Id,
                        SessionId = session.SessionId,
                        StartedUtc = session.StartedUtc,
                        HeartbeatUtc = now,
                        EffectiveElapsedSeconds = elapsed
                    });
                }
                catch { }
            });
        }, null, _heartbeatInterval, _heartbeatInterval);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        lock (_powerLock)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _suspendStartedUtc = _utcNow();
            }
            else if (e.Mode == PowerModes.Resume && _suspendStartedUtc.HasValue)
            {
                var paused = _utcNow() - _suspendStartedUtc.Value;
                _suspendStartedUtc = null;
                if (paused > TimeSpan.Zero)
                {
                    RecordSystemSuspendResume(paused);
                }
            }
        }
    }

    private static Process? StartDirectProcess(string exePath, string workingDir, string? arguments, bool runAsAdministrator)
    {
        if (runAsAdministrator)
        {
            var elevatedInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = workingDir,
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true,
                Verb = "runas"
            };
            return Process.Start(elevatedInfo);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDir,
            Arguments = arguments ?? string.Empty,
            UseShellExecute = false
        };

        return Process.Start(startInfo);
    }

    private static HashSet<int> CaptureCurrentProcessIds()
    {
        var set = new HashSet<int>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try { set.Add(p.Id); }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return set;
    }

    private static Process? FindMatchingGameProcess(Game game, HashSet<int>? preExistingPids, int? excludePid)
    {
        static bool IsSessionCandidate(bool exact, bool inside, bool stem, string name)
        {
            if (exact || stem) return true;
            return inside && !new[] { "launcher", "crashreport", "updater", "installer", "helper", "unins", "redist", "anticheat" }
                .Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
        var normInstallDir = PathNormalizer.NormalizeKey(game.InstallDirectory);
        if (!string.IsNullOrEmpty(normInstallDir) && !normInstallDir.EndsWith('\\'))
        {
            normInstallDir += "\\";
        }

        var normExe = PathNormalizer.NormalizeKey(game.ExecutablePath);
        var exeStem = !string.IsNullOrWhiteSpace(game.ExecutablePath)
            ? Path.GetFileNameWithoutExtension(game.ExecutablePath)
            : null;

        Process? bestMatch = null;
        try
        {
            var allProcs = Process.GetProcesses();
            foreach (var proc in allProcs)
            {
                bool keep = false;
                try
                {
                    int pid = proc.Id;
                    if (excludePid.HasValue && pid == excludePid.Value) continue;
                    if (preExistingPids is not null && preExistingPids.Contains(pid)) continue;
                    if (proc.HasExited) continue;

                    var fullImagePath = TryGetProcessImagePath(pid);
                    var normProcPath = PathNormalizer.NormalizeKey(fullImagePath);

                    bool matchesExe = !string.IsNullOrEmpty(normExe) &&
                                      !string.IsNullOrEmpty(normProcPath) &&
                                      string.Equals(normProcPath, normExe, StringComparison.OrdinalIgnoreCase);

                    bool insideInstallDir = !string.IsNullOrEmpty(normInstallDir) &&
                                            !string.IsNullOrEmpty(normProcPath) &&
                                            normProcPath.StartsWith(normInstallDir, StringComparison.OrdinalIgnoreCase);

                    bool matchesStemOnly = string.IsNullOrEmpty(normProcPath) &&
                                           !string.IsNullOrWhiteSpace(exeStem) &&
                                           string.Equals(proc.ProcessName, exeStem, StringComparison.OrdinalIgnoreCase);

                    if (IsSessionCandidate(matchesExe, insideInstallDir, matchesStemOnly, proc.ProcessName))
                    {
                        if (bestMatch is null || matchesExe)
                        {
                            bestMatch?.Dispose();
                            bestMatch = proc;
                            keep = true;
                        }
                    }
                }
                catch { }
                finally
                {
                    if (!keep) proc.Dispose();
                }
            }
        }
        catch { }

        return bestMatch;
    }

    private static string? TryGetProcessImagePath(int pid)
    {
        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (hProc == IntPtr.Zero) return null;

            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hProc != IntPtr.Zero) CloseHandle(hProc);
        }
    }

    private void RemoveAndDisposeSession(string gameId)
    {
        if (_runningSessions.TryRemove(gameId, out var session))
        {
            session.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }

        foreach (var kv in _runningSessions.ToArray())
        {
            if (_runningSessions.TryRemove(kv.Key, out var session))
            {
                session.Dispose();
            }
        }
    }

    private sealed class ActiveSession(Game game, DateTime startedUtc, string launchSource, HashSet<int>? preExistingPids = null) : IDisposable
    {
        private readonly object _suspendLock = new();
        private double _suspendedSeconds;
        private int _finalized;

        public Game Game { get; } = game;
        public DateTime StartedUtc { get; set; } = startedUtc;
        public string LaunchSource { get; } = launchSource;
        public HashSet<int>? PreExistingPids { get; } = preExistingPids;
        public string? SessionId { get; set; }
        public int? ProcessId { get; set; }
        public bool LaunchedViaUri { get; set; }
        public int? LastExitCode { get; set; }
        public bool ExitCodeAvailable { get; set; }
        public Timer? HeartbeatTimer { get; set; }
        public CancellationTokenSource Cts { get; } = new();

        public bool IsFinalized => Volatile.Read(ref _finalized) != 0;
        public bool TryMarkFinalized() => Interlocked.Exchange(ref _finalized, 1) == 0;

        public void AddSuspendedSeconds(double seconds)
        {
            lock (_suspendLock) { _suspendedSeconds += Math.Max(0, seconds); }
        }

        public double GetSuspendedSeconds()
        {
            lock (_suspendLock) { return _suspendedSeconds; }
        }

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { HeartbeatTimer?.Dispose(); } catch { }
            HeartbeatTimer = null;
            try { Cts.Dispose(); } catch { }
        }
    }
}
