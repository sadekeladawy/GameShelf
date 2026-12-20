using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Services;

/// <summary>
/// Optional background tracker for games launched OUTSIDE GameShelf (default OFF).
/// - When OFF: ZERO timers, ZERO background polling, ZERO CPU.
/// - When ON: ONE lightweight timer every 20 seconds comparing running processes against a precomputed
///   in-memory set of normalized library EXE paths/names (cheap Win32 QueryFullProcessImageNameW; no WMI, no admin).
/// - Once a known library game is detected, creates a normal play_session with launch_source = "external",
///   attaches Process.Exited (no per-process polling), applies 60s minimum duration, 60s heartbeat, and sleep subtraction.
/// </summary>
public sealed class ExternalGameTrackerService : IExternalGameTrackerService
{
    public const int DefaultPollIntervalMs = 20_000;
    public const int DefaultMinRecordedSessionSeconds = 60;
    private const int HeartbeatIntervalMs = 60_000;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly HashSet<string> AmbiguousExeFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "game.exe", "launcher.exe", "bootstrap.exe", "bootstrapper.exe", "start.exe",
        "play.exe", "client.exe", "app.exe", "main.exe", "shipping.exe", "setup.exe",
        "unins000.exe", "uninstall.exe", "crashreporter.exe", "unitycrashhandler64.exe"
    };

    private readonly IGameRepository _repository;
    private readonly IGameLauncherService _launcherService;
    private readonly IDiscoveryLogger? _logger;
    private readonly int _pollIntervalMs;
    private readonly int _minRecordedSessionSeconds;

    private readonly object _timerLock = new();
    private Timer? _scanTimer;
    private int _scanInProgress;
    private volatile bool _isEnabled;
    private volatile bool _disposed;

    // Immutable precomputed lookup table swapped atomically on UpdateLibrarySnapshot
    private volatile LibraryExeLookup _lookup = LibraryExeLookup.Empty;

    private readonly ConcurrentDictionary<string, TrackedExternalGame> _activeExternal = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _powerLock = new();
    private DateTime? _suspendedAtUtc;
    private bool _powerSubscribed;

    public event EventHandler<string>? ExternalGameStarted;
    public event EventHandler<GameSessionEndedEventArgs>? ExternalGameEnded;

    public bool IsRunning
    {
        get
        {
            lock (_timerLock)
            {
                return _scanTimer is not null && _isEnabled && !_disposed;
            }
        }
    }

    public ExternalGameTrackerService(
        IGameRepository repository,
        IGameLauncherService launcherService,
        IDiscoveryLogger? logger = null,
        int pollIntervalMs = DefaultPollIntervalMs,
        int minRecordedSessionSeconds = DefaultMinRecordedSessionSeconds)
    {
        _repository = repository;
        _launcherService = launcherService;
        _logger = logger;
        _pollIntervalMs = Math.Max(200, pollIntervalMs);
        _minRecordedSessionSeconds = Math.Max(0, minRecordedSessionSeconds);
    }

    public bool IsGameTrackedExternally(string gameId) => _activeExternal.ContainsKey(gameId);

    public IReadOnlyCollection<string> GetExternallyTrackedGameIds() => _activeExternal.Keys.ToList();

    public void UpdateLibrarySnapshot(IEnumerable<Game> games)
    {
        var byFullPath = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
        var byFileNameCandidates = new Dictionary<string, List<Game>>(StringComparer.OrdinalIgnoreCase);
        var candidateExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RegisterExe(Game game, string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return;
            var norm = PathNormalizer.NormalizeKey(exePath);
            if (!string.IsNullOrEmpty(norm))
            {
                byFullPath.TryAdd(norm, game);
            }

            var fileName = Path.GetFileName(exePath);
            if (string.IsNullOrWhiteSpace(fileName)) return;

            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                candidateExeNames.Add(stem);
            }

            if (AmbiguousExeFileNames.Contains(fileName)) return;

            if (!byFileNameCandidates.TryGetValue(fileName, out var list))
            {
                list = [];
                byFileNameCandidates[fileName] = list;
            }

            if (!list.Any(g => string.Equals(g.Id, game.Id, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(game);
            }
        }

        foreach (var game in games)
        {
            if (!game.IsInstalled) continue;
            RegisterExe(game, game.ExecutablePath);

            if (!string.IsNullOrWhiteSpace(game.CandidateExecutablesJson))
            {
                try
                {
                    var cands = JsonSerializer.Deserialize<List<ExecutableCandidate>>(game.CandidateExecutablesJson);
                    if (cands is not null)
                    {
                        foreach (var c in cands)
                        {
                            RegisterExe(game, c.FullPath);
                        }
                    }
                }
                catch { }
            }
        }

        // Only allow filename-only matching when that EXE filename uniquely belongs to ONE game in the library
        var uniqueByFileName = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fileName, list) in byFileNameCandidates)
        {
            if (list.Count == 1)
            {
                uniqueByFileName[fileName] = list[0];
            }
        }

        _lookup = new LibraryExeLookup(byFullPath, uniqueByFileName, candidateExeNames);
    }

    public void ApplySettings(AppSettings settings)
    {
        if (_disposed) return;

        if (settings.TrackExternalGameLaunches)
        {
            Start();
        }
        else
        {
            Stop();
        }
    }

    public void Start()
    {
        lock (_timerLock)
        {
            if (_disposed) return;
            _isEnabled = true;

            if (!_powerSubscribed)
            {
                try
                {
                    SystemEvents.PowerModeChanged += OnPowerModeChanged;
                    _powerSubscribed = true;
                }
                catch { }
            }

            if (_scanTimer is null)
            {
                _scanTimer = new Timer(OnScanTimerTick, null, _pollIntervalMs, _pollIntervalMs);
                _logger?.LogInfo("ExternalTracker", $"Started external game tracker ({_pollIntervalMs / 1000.0:0.#}s interval).");
            }
        }
    }

    public void Stop()
    {
        lock (_timerLock)
        {
            _isEnabled = false;
            if (_scanTimer is not null)
            {
                try { _scanTimer.Dispose(); } catch { }
                _scanTimer = null;
                _logger?.LogInfo("ExternalTracker", "Stopped external game tracker (zero background timer).");
            }
        }
    }

    /// <summary>
    /// Runs one lightweight scan tick (also directly callable from unit tests).
    /// </summary>
    public async Task ScanOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !_isEnabled) return;

        var lookup = _lookup;
        if (lookup.IsEmpty) return;

        if (Interlocked.CompareExchange(ref _scanInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var launcherRunning = _launcherService.GetRunningGameIds();
            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch
            {
                return;
            }

            try
            {
                foreach (var proc in processes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_isEnabled || _disposed) break;

                    string? procName = null;
                    int pid = 0;
                    try
                    {
                        pid = proc.Id;
                        procName = proc.ProcessName;
                    }
                    catch
                    {
                        continue;
                    }

                    if (pid <= 4 || string.IsNullOrWhiteSpace(procName)) continue;

                    // Fast pre-filter by process name before touching Win32 OpenProcess!
                    // Keeps scan CPU near 0.0% even with hundreds of Windows background processes.
                    if (!lookup.CandidateProcessStems.Contains(procName))
                    {
                        continue;
                    }

                    string? fullPath = TryGetProcessImagePath(pid);
                    Game? matchedGame = null;

                    if (!string.IsNullOrWhiteSpace(fullPath))
                    {
                        var normKey = PathNormalizer.NormalizeKey(fullPath);
                        lookup.ByFullPath.TryGetValue(normKey, out matchedGame);
                    }

                    if (matchedGame is null)
                    {
                        var fileName = procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            ? procName
                            : procName + ".exe";
                        lookup.UniqueByFileName.TryGetValue(fileName, out matchedGame);
                    }

                    if (matchedGame is null) continue;
                    if (_launcherService.IsLaunchPending(matchedGame.Id) || launcherRunning.Contains(matchedGame.Id)) continue;
                    if (_activeExternal.ContainsKey(matchedGame.Id)) continue;

                    await AttachExternalProcessAsync(matchedGame, pid, fullPath ?? matchedGame.ExecutablePath, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var p in processes)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation
        }
        catch (Exception ex)
        {
            _logger?.LogError("ExternalTracker", "External process scan failed", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _scanInProgress, 0);
        }
    }

    private void OnScanTimerTick(object? state)
    {
        if (_disposed || !_isEnabled) return;
        _ = Task.Run(() => ScanOnceAsync());
    }

    private async Task AttachExternalProcessAsync(Game game, int pid, string exePath, CancellationToken ct)
    {
        Process? monitored = null;
        try
        {
            monitored = Process.GetProcessById(pid);
            if (monitored.HasExited)
            {
                monitored.Dispose();
                return;
            }
        }
        catch
        {
            monitored?.Dispose();
            return;
        }

        var startedUtc = DateTime.UtcNow;
        PlaySession session;
        try
        {
            session = await _repository.StartPlaySessionAsync(game.Id, startedUtc, "external", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            monitored.Dispose();
            _logger?.LogError("ExternalTracker", $"Failed starting external session for {game.Title}", ex);
            return;
        }

        var tracked = new TrackedExternalGame(game.Id, game.Title, session.Id, startedUtc, exePath, monitored);
        if (!_activeExternal.TryAdd(game.Id, tracked))
        {
            monitored.Dispose();
            try { await _repository.DeletePlaySessionAsync(session.Id, CancellationToken.None).ConfigureAwait(false); } catch { }
            return;
        }

        _logger?.LogInfo("ExternalTracker", $"Detected externally launched game '{game.Title}' (PID {pid}).");
        ExternalGameStarted?.Invoke(this, game.Id);

        // Start 60s heartbeat timer ONLY while this external game is running
        tracked.StartHeartbeat(async () =>
        {
            if (tracked.IsCompleted || _disposed) return;
            try
            {
                await _repository.UpdatePlaySessionHeartbeatAsync(tracked.SessionId, DateTime.UtcNow, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch { }
        });

        // Switch immediately to Process.Exited (no per-process polling!)
        try
        {
            monitored.EnableRaisingEvents = true;
            monitored.Exited += (_, _) => _ = FinalizeExternalSessionAsync(tracked);
            if (monitored.HasExited)
            {
                _ = FinalizeExternalSessionAsync(tracked);
            }
        }
        catch
        {
            // Access denied for EnableRaisingEvents on an elevated process -> fallback to WaitForExitAsync on threadpool
            _ = Task.Run(async () =>
            {
                try
                {
                    await monitored.WaitForExitAsync().ConfigureAwait(false);
                }
                catch { }
                await FinalizeExternalSessionAsync(tracked).ConfigureAwait(false);
            });
        }
    }

    private async Task FinalizeExternalSessionAsync(TrackedExternalGame tracked)
    {
        if (!tracked.TryMarkCompleted()) return;

        _activeExternal.TryRemove(tracked.GameId, out _);
        tracked.StopHeartbeat();

        var endedUtc = DateTime.UtcNow;
        int? exitCode = null;
        bool exitCodeAvailable = false;
        try
        {
            if (tracked.Process.HasExited)
            {
                exitCode = tracked.Process.ExitCode;
                exitCodeAvailable = true;
            }
        }
        catch { }

        tracked.DisposeProcess();

        long rawDuration = Math.Max(0, (long)Math.Round((endedUtc - tracked.StartedUtc).TotalSeconds));
        long sleepSubtracted = (long)Math.Round(tracked.GetExcludedSleepSeconds(endedUtc));
        long effectiveDuration = Math.Max(0, rawDuration - sleepSubtracted);
        bool shouldRecord = effectiveDuration >= _minRecordedSessionSeconds;

        try
        {
            if (shouldRecord)
            {
                await _repository.CompletePlaySessionAsync(tracked.SessionId, endedUtc, effectiveDuration, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                await _repository.DeletePlaySessionAsync(tracked.SessionId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError("ExternalTracker", $"Failed finalizing external session for {tracked.GameTitle}", ex);
        }

        _logger?.LogInfo("ExternalTracker", $"External game '{tracked.GameTitle}' exited after {effectiveDuration}s (recorded={shouldRecord}).");

        ExternalGameEnded?.Invoke(this, new GameSessionEndedEventArgs
        {
            GameId = tracked.GameId,
            SessionId = shouldRecord ? tracked.SessionId : null,
            StartedUtc = tracked.StartedUtc,
            EndedUtc = endedUtc,
            EffectiveDurationSeconds = effectiveDuration,
            RawDurationSeconds = rawDuration,
            WasRecorded = shouldRecord,
            ExitCode = exitCode,
            ExitCodeAvailable = exitCodeAvailable,
            LaunchedViaUri = false,
            ExecutablePath = tracked.ExecutablePath
        });
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        lock (_powerLock)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _suspendedAtUtc = DateTime.UtcNow;
            }
            else if (e.Mode == PowerModes.Resume && _suspendedAtUtc.HasValue)
            {
                var resumedAt = DateTime.UtcNow;
                var suspendStart = _suspendedAtUtc.Value;
                _suspendedAtUtc = null;

                foreach (var tracked in _activeExternal.Values)
                {
                    var overlapStart = suspendStart > tracked.StartedUtc ? suspendStart : tracked.StartedUtc;
                    var delta = (resumedAt - overlapStart).TotalSeconds;
                    if (delta > 0)
                    {
                        tracked.AddExcludedSleepSeconds(delta);
                    }
                }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        int dwFlags,
        [Out] char[] lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static string? TryGetProcessImagePath(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;

        try
        {
            var buffer = new char[1024];
            int size = buffer.Length;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
            {
                return new string(buffer, 0, size);
            }
        }
        catch { }
        finally
        {
            CloseHandle(handle);
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();

        if (_powerSubscribed)
        {
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            _powerSubscribed = false;
        }

        foreach (var tracked in _activeExternal.Values)
        {
            tracked.StopHeartbeat();
            tracked.DisposeProcess();
        }
        _activeExternal.Clear();
    }

    private sealed class LibraryExeLookup
    {
        public static readonly LibraryExeLookup Empty = new(
            new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        public Dictionary<string, Game> ByFullPath { get; }
        public Dictionary<string, Game> UniqueByFileName { get; }
        public HashSet<string> CandidateProcessStems { get; }
        public bool IsEmpty => CandidateProcessStems.Count == 0;

        public LibraryExeLookup(
            Dictionary<string, Game> byFullPath,
            Dictionary<string, Game> uniqueByFileName,
            HashSet<string> candidateProcessStems)
        {
            ByFullPath = byFullPath;
            UniqueByFileName = uniqueByFileName;
            CandidateProcessStems = candidateProcessStems;
        }
    }

    private sealed class TrackedExternalGame
    {
        private int _completed;
        private Timer? _heartbeatTimer;
        private double _excludedSleepSeconds;
        private readonly object _sleepLock = new();

        public string GameId { get; }
        public string GameTitle { get; }
        public string SessionId { get; }
        public DateTime StartedUtc { get; }
        public string ExecutablePath { get; }
        public Process Process { get; }
        public bool IsCompleted => Volatile.Read(ref _completed) != 0;

        public TrackedExternalGame(string gameId, string gameTitle, string sessionId, DateTime startedUtc, string executablePath, Process process)
        {
            GameId = gameId;
            GameTitle = gameTitle;
            SessionId = sessionId;
            StartedUtc = startedUtc;
            ExecutablePath = executablePath;
            Process = process;
        }

        public bool TryMarkCompleted() => Interlocked.Exchange(ref _completed, 1) == 0;

        public void StartHeartbeat(Func<Task> callback)
        {
            _heartbeatTimer = new Timer(_ => _ = callback(), null, HeartbeatIntervalMs, HeartbeatIntervalMs);
        }

        public void StopHeartbeat()
        {
            var t = Interlocked.Exchange(ref _heartbeatTimer, null);
            try { t?.Dispose(); } catch { }
        }

        public void AddExcludedSleepSeconds(double seconds)
        {
            lock (_sleepLock) { _excludedSleepSeconds += seconds; }
        }

        public double GetExcludedSleepSeconds(DateTime endedUtc)
        {
            lock (_sleepLock) { return _excludedSleepSeconds; }
        }

        public void DisposeProcess()
        {
            try { Process.Dispose(); } catch { }
        }
    }
}
