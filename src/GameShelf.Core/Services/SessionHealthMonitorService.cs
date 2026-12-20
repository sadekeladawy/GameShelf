using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

/// <summary>
/// Read-only Win32 memory sampler using GlobalMemoryStatusEx and GetProcessMemoryInfo.
/// Zero DLL injection, zero DirectX/Vulkan hooks, zero admin privileges, and completely tolerant
/// of access-denied anti-cheat processes.
/// </summary>
public sealed class WindowsMemorySampler : IMemorySampler
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr hProcess, out ProcessMemoryCountersEx ppsmemCounters, uint cb);

    public SystemMemorySample? SampleSystemMemory()
    {
        try
        {
            var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return null;

            return new SystemMemorySample(
                MemoryLoadPercent: Math.Clamp((int)status.dwMemoryLoad, 0, 100),
                TotalPhysicalBytes: (long)Math.Min(status.ullTotalPhys, (ulong)long.MaxValue),
                AvailablePhysicalBytes: (long)Math.Min(status.ullAvailPhys, (ulong)long.MaxValue));
        }
        catch
        {
            return null;
        }
    }

    public long SampleGameMemoryBytes(int? primaryProcessId, string? installDirectory, string? executablePath)
    {
        long totalBytes = 0;
        var seenPids = new HashSet<int>();

        if (primaryProcessId is > 4)
        {
            long bytes = TryReadProcessMemoryBytes(primaryProcessId.Value);
            if (bytes > 0)
            {
                totalBytes += bytes;
                seenPids.Add(primaryProcessId.Value);
            }
        }

        var normalizedDir = PathNormalizer.NormalizeKey(installDirectory);
        var targetStem = !string.IsNullOrWhiteSpace(executablePath)
            ? Path.GetFileNameWithoutExtension(executablePath)
            : null;

        if (string.IsNullOrWhiteSpace(normalizedDir) && string.IsNullOrWhiteSpace(targetStem))
        {
            return totalBytes;
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return totalBytes;
        }

        try
        {
            foreach (var proc in processes)
            {
                int pid = 0;
                try
                {
                    pid = proc.Id;
                    if (pid <= 4 || seenPids.Contains(pid)) continue;

                    bool matched = false;
                    if (!string.IsNullOrWhiteSpace(normalizedDir))
                    {
                        var imgPath = TryQueryProcessImagePath(pid);
                        if (!string.IsNullOrWhiteSpace(imgPath))
                        {
                            var normImg = PathNormalizer.NormalizeKey(imgPath);
                            if (normImg.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
                            {
                                matched = true;
                            }
                        }
                    }

                    if (!matched && !string.IsNullOrWhiteSpace(targetStem) &&
                        string.Equals(proc.ProcessName, targetStem, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                    }

                    if (!matched) continue;

                    seenPids.Add(pid);
                    long bytes = TryReadProcessMemoryBytes(pid);
                    if (bytes <= 0)
                    {
                        try { bytes = Math.Max(proc.WorkingSet64, proc.PrivateMemorySize64); } catch { }
                    }
                    if (bytes > 0) totalBytes += bytes;
                }
                catch
                {
                    // Never throw on protected anti-cheat / system processes
                }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }
        catch { }

        return totalBytes;
    }

    private static long TryReadProcessMemoryBytes(int pid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation | ProcessVmRead, false, pid);
            if (handle == IntPtr.Zero)
            {
                handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            }
            if (handle == IntPtr.Zero) return 0;

            var counters = new ProcessMemoryCountersEx { cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>() };
            if (GetProcessMemoryInfo(handle, out counters, counters.cb))
            {
                long ws = (long)counters.WorkingSetSize.ToUInt64();
                long priv = (long)counters.PrivateUsage.ToUInt64();
                return Math.Max(ws, priv);
            }
        }
        catch { }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { CloseHandle(handle); } catch { }
            }
        }
        return 0;
    }

    private static string? TryQueryProcessImagePath(int pid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return null;

            var sb = new StringBuilder(512);
            int size = sb.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, sb, ref size) && size > 0)
            {
                return sb.ToString(0, size);
            }
        }
        catch { }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { CloseHandle(handle); } catch { }
            }
        }
        return null;
    }
}

/// <summary>
/// Zero-overlay Session Health Pulse monitor (Workstream 3).
/// - Zero timers and 0% CPU when idle or in tray with no tracked game running.
/// - Single 15-second background timer active ONLY while at least one tracked game is running.
/// - Computes lightweight rolling RAM stats per session without ever persisting per-sample time-series rows.
/// </summary>
public sealed class SessionHealthMonitorService : ISessionHealthMonitorService
{
    public const int DefaultSampleIntervalSeconds = 15;
    public const int MemoryPressureThresholdPercent = 90;
    public const int CriticalLastSamplePercent = 93;

    private readonly IMemorySampler _sampler;
    private readonly Func<DateTime> _utcNow;
    private readonly int _sampleIntervalSeconds;
    private readonly bool _enableTimer;

    private readonly ConcurrentDictionary<string, TrackedHealthSession> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _timerLock = new();
    private Timer? _timer;
    private int _samplingInProgress;
    private volatile bool _disposed;

    public bool IsMonitoring
    {
        get
        {
            lock (_timerLock)
            {
                return !_disposed && !_active.IsEmpty && (_timer is not null || !_enableTimer);
            }
        }
    }

    public int ActiveSessionCount => _active.Count;

    public SessionHealthMonitorService(
        IMemorySampler? sampler = null,
        Func<DateTime>? utcNowProvider = null,
        int sampleIntervalSeconds = DefaultSampleIntervalSeconds,
        bool enableTimer = true)
    {
        _sampler = sampler ?? new WindowsMemorySampler();
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _sampleIntervalSeconds = Math.Max(1, sampleIntervalSeconds);
        _enableTimer = enableTimer;
    }

    public void StartMonitoring(Game game, string? sessionId, int? primaryProcessId = null)
    {
        if (_disposed || game is null || string.IsNullOrWhiteSpace(game.Id)) return;

        var tracked = new TrackedHealthSession(
            game.Id,
            sessionId,
            primaryProcessId,
            game.InstallDirectory,
            game.ExecutablePath);

        _active[game.Id] = tracked;

        lock (_timerLock)
        {
            if (!_disposed && _enableTimer && _timer is null)
            {
                int intervalMs = _sampleIntervalSeconds * 1000;
                _timer = new Timer(OnTimerTick, null, intervalMs, intervalMs);
            }
        }
    }

    public SessionHealthSummary? GetCurrentSummary(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return null;
        return _active.TryGetValue(gameId, out var session) ? session.ToSummary() : null;
    }

    public SessionHealthSummary? StopMonitoring(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return null;

        SessionHealthSummary? summary = null;
        if (_active.TryRemove(gameId, out var removed))
        {
            // Capture one final quick sample only if we haven't sampled anything yet?
            // No, the game process already exited, so finalize cleanly from collected rolling samples!
            summary = removed.ToSummary();
        }

        if (_active.IsEmpty)
        {
            StopAndDisposeTimer();
        }

        return summary;
    }

    public void SampleNowForTesting(string gameId)
    {
        if (_disposed || !_active.TryGetValue(gameId, out var session)) return;
        SampleSession(session);
    }

    private void OnTimerTick(object? state)
    {
        if (_disposed || _active.IsEmpty) return;
        if (Interlocked.CompareExchange(ref _samplingInProgress, 1, 0) != 0) return;

        try
        {
            var sysSample = _sampler.SampleSystemMemory();
            var nowUtc = _utcNow();

            foreach (var session in _active.Values)
            {
                if (_disposed) break;
                SampleSessionInternal(session, sysSample, nowUtc);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _samplingInProgress, 0);
        }
    }

    private void SampleSession(TrackedHealthSession session)
    {
        var sysSample = _sampler.SampleSystemMemory();
        SampleSessionInternal(session, sysSample, _utcNow());
    }

    private void SampleSessionInternal(TrackedHealthSession session, SystemMemorySample? sysSample, DateTime sampledUtc)
    {
        long gameBytes = 0;
        try
        {
            gameBytes = _sampler.SampleGameMemoryBytes(
                session.PrimaryProcessId,
                session.InstallDirectory,
                session.ExecutablePath);
        }
        catch
        {
            gameBytes = 0;
        }

        if (sysSample is null && gameBytes <= 0) return;

        int sysPct = sysSample?.MemoryLoadPercent ?? 0;
        session.RecordSample(gameBytes, sysPct, _sampleIntervalSeconds, sampledUtc);
    }

    private void StopAndDisposeTimer()
    {
        lock (_timerLock)
        {
            if (_timer is not null)
            {
                try { _timer.Dispose(); } catch { }
                _timer = null;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _active.Clear();
        StopAndDisposeTimer();
    }

    private sealed class TrackedHealthSession
    {
        private readonly object _lock = new();
        private int _sampleCount;
        private int _gameByteSampleCount;
        private long _sumGameRamBytes;
        private long _peakGameRamBytes;
        private long _lastGameRamBytes;
        private int _peakSystemRamPercent;
        private int _lastSystemRamPercent;
        private int _highMemoryPressureSeconds;
        private DateTime? _lastSampledUtc;

        public string GameId { get; }
        public string? SessionId { get; }
        public int? PrimaryProcessId { get; }
        public string? InstallDirectory { get; }
        public string? ExecutablePath { get; }

        public TrackedHealthSession(string gameId, string? sessionId, int? pid, string? installDir, string? exePath)
        {
            GameId = gameId;
            SessionId = sessionId;
            PrimaryProcessId = pid;
            InstallDirectory = installDir;
            ExecutablePath = exePath;
        }

        public void RecordSample(long gameRamBytes, int systemRamPercent, int intervalSeconds, DateTime sampledUtc)
        {
            lock (_lock)
            {
                _sampleCount++;
                _lastSampledUtc = sampledUtc;

                if (gameRamBytes > 0)
                {
                    _gameByteSampleCount++;
                    _sumGameRamBytes += gameRamBytes;
                    _lastGameRamBytes = gameRamBytes;
                    if (gameRamBytes > _peakGameRamBytes) _peakGameRamBytes = gameRamBytes;
                }

                int clampedSys = Math.Clamp(systemRamPercent, 0, 100);
                _lastSystemRamPercent = clampedSys;
                if (clampedSys > _peakSystemRamPercent) _peakSystemRamPercent = clampedSys;

                if (clampedSys >= MemoryPressureThresholdPercent)
                {
                    _highMemoryPressureSeconds += intervalSeconds;
                }
            }
        }

        public SessionHealthSummary ToSummary()
        {
            lock (_lock)
            {
                long avgBytes = _gameByteSampleCount > 0 ? _sumGameRamBytes / _gameByteSampleCount : 0;
                bool hadPressure = _peakSystemRamPercent >= MemoryPressureThresholdPercent ||
                                   _lastSystemRamPercent >= CriticalLastSamplePercent;

                return new SessionHealthSummary
                {
                    GameId = GameId,
                    SessionId = SessionId,
                    SampleCount = _sampleCount,
                    PeakGameRamBytes = _peakGameRamBytes,
                    AvgGameRamBytes = avgBytes,
                    PeakSystemRamPercent = _peakSystemRamPercent,
                    LastSystemRamPercent = _lastSystemRamPercent,
                    LastGameRamBytes = _lastGameRamBytes,
                    HighMemoryPressureSeconds = _highMemoryPressureSeconds,
                    HadMemoryPressure = hadPressure,
                    LastSampledUtc = _lastSampledUtc
                };
            }
        }
    }
}
