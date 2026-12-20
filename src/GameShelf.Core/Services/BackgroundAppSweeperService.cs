using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

/// <summary>
/// On-demand Windows process snapshot provider for Focus Sweep.
/// Zero timers, zero background polling, zero admin privileges required.
/// Uses PROCESS_QUERY_LIMITED_INFORMATION + QueryFullProcessImageNameW for safe path resolution
/// and caches FileVersionInfo per executable path within a single snapshot call.
/// </summary>
public sealed class WindowsRunningProcessSnapshotProvider : IRunningProcessSnapshotProvider
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public int CurrentProcessId => Environment.ProcessId;

    public int CurrentSessionId
    {
        get
        {
            try
            {
                using var current = Process.GetCurrentProcess();
                return current.SessionId;
            }
            catch
            {
                return 1;
            }
        }
    }

    public IReadOnlyList<RunningProcessSnapshot> CaptureSnapshot()
    {
        var list = new List<RunningProcessSnapshot>(128);
        var versionCache = new Dictionary<string, (string? Product, string? Description)>(StringComparer.OrdinalIgnoreCase);

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return list;
        }

        foreach (var proc in processes)
        {
            try
            {
                int pid = proc.Id;
                int sessionId = -1;
                try { sessionId = proc.SessionId; } catch { continue; }

                string procName = proc.ProcessName ?? string.Empty;
                long workingSet = 0;
                try { workingSet = Math.Max(0, proc.WorkingSet64); } catch { }

                bool hasVisibleWindow = false;
                try
                {
                    var hwnd = proc.MainWindowHandle;
                    hasVisibleWindow = hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
                }
                catch { }

                string? exePath = TryGetProcessExecutablePath(proc, pid);
                string? productName = null;
                string? fileDescription = null;

                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    if (!versionCache.TryGetValue(exePath, out var cached))
                    {
                        cached = ReadFileVersionSafe(exePath);
                        versionCache[exePath] = cached;
                    }
                    productName = cached.Product;
                    fileDescription = cached.Description;
                }

                list.Add(new RunningProcessSnapshot(
                    ProcessId: pid,
                    SessionId: sessionId,
                    ProcessName: procName,
                    ExecutablePath: exePath,
                    ProductName: productName,
                    FileDescription: fileDescription,
                    WorkingSetBytes: workingSet,
                    HasVisibleMainWindow: hasVisibleWindow));
            }
            catch
            {
                // Process exited or denied access mid-snapshot — skip safely
            }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        return list;
    }

    private static string? TryGetProcessExecutablePath(Process proc, int pid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                int len = sb.Capacity;
                if (QueryFullProcessImageNameW(handle, 0, sb, ref len) && len > 0)
                {
                    return sb.ToString(0, len);
                }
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

        try
        {
            return proc.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static (string? Product, string? Description) ReadFileVersionSafe(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return (null, null);
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            var product = string.IsNullOrWhiteSpace(vi.ProductName) ? null : vi.ProductName.Trim();
            var desc = string.IsNullOrWhiteSpace(vi.FileDescription) ? null : vi.FileDescription.Trim();
            return (product, desc);
        }
        catch
        {
            return (null, null);
        }
    }
}

/// <summary>
/// Live Windows process closer with strict visible-window re-verification before any background kill.
/// </summary>
public sealed class WindowsProcessTerminationController : IProcessTerminationController
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public bool TryRequestGracefulClose(int processId)
    {
        if (processId <= 0 || processId == Environment.ProcessId) return false;
        try
        {
            using var proc = Process.GetProcessById(processId);
            if (proc.HasExited) return true;
            return proc.CloseMainWindow();
        }
        catch
        {
            return false;
        }
    }

    public bool HasProcessExited(int processId)
    {
        if (processId <= 0) return true;
        try
        {
            using var proc = Process.GetProcessById(processId);
            return proc.HasExited;
        }
        catch (ArgumentException)
        {
            return true; // Process no longer exists
        }
        catch
        {
            return false;
        }
    }

    public bool HasVisibleMainWindow(int processId)
    {
        if (processId <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(processId);
            if (proc.HasExited) return false;
            var hwnd = proc.MainWindowHandle;
            return hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
        }
        catch
        {
            return false;
        }
    }

    public bool TryTerminateBackgroundProcess(int processId)
    {
        if (processId <= 0 || processId == Environment.ProcessId) return false;
        try
        {
            using var proc = Process.GetProcessById(processId);
            if (proc.HasExited) return true;

            // Defense-in-depth: NEVER force-kill a process with an active visible window
            var hwnd = proc.MainWindowHandle;
            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd))
            {
                return false;
            }

            proc.Kill(entireProcessTree: false);
            return true;
        }
        catch (ArgumentException)
        {
            return true; // Already exited
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Smart Background App Sweeper ("Focus Sweep") engine.
/// Evaluates multi-layer non-bypassable OS/hardware/anti-cheat/platform/companion safety shields,
/// groups multi-process desktop apps logically, safely closes eligible background apps on launch,
/// and returns deduplicated executable paths for crash-safe auto-relaunch on game exit.
/// </summary>
public sealed class BackgroundAppSweeperService : IBackgroundAppSweeperService
{
    public static readonly IReadOnlyList<string> CommonQuickExceptions =
    [
        "Spotify",
        "Discord",
        "NVIDIA",
        "OBS",
        "MSI Afterburner",
        "RivaTuner",
        "Chrome",
        "Brave",
        "Edge",
        "Telegram",
        "WhatsApp",
        "VS Code"
    ];

    // Layer 1: Hard OS & Shell Core processes (NEVER bypassable)
    private static readonly HashSet<string> HardProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "svchost", "dwm", "explorer", "fontdrvhost", "sihost",
        "taskhostw", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost",
        "SearchHost", "MsMpEng", "SecurityHealthService", "NisSrv", "conhost",
        "ctfmon", "TextInputHost", "ApplicationFrameHost", "UserOOBEBroker",
        "backgroundTaskHost", "dllhost", "SearchApp", "SearchIndexer",
        "Widgets", "WidgetService", "PhoneExperienceHost", "LockApp",
        "CompPkgSrv", "AggregatorHost", "WmiPrvSE", "smartscreen",
        "SecurityHealthSystray", "audiodg", "TabTip", "OpenConsole",
        "WerFault", "WUDFHost", "dasHost", "spoolsv", "SystemSettings",
        "CredentialUIBroker", "MoUsoCoreWorker", "TiWorker", "TrustedInstaller",
        "msedgewebview2", "ChsIME", "ShellHost", "CrossDeviceResume"
    };

    private static readonly HashSet<string> SelfProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "GameShelf",
        "GameShelf.App"
    };

    // Layer 2: Anti-Cheat & Core Game Runtime (ALWAYS protected, never disabled)
    private static readonly HashSet<string> HardProtectedAntiCheatAndRuntimeProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "vgc", "vgtray",
        "EasyAntiCheat", "EasyAntiCheat_EOS",
        "BEService",
        "PnkBstrA", "PnkBstrB",
        "GamingServices", "GamingServicesNet",
        "GameBar", "GameBarFTServer"
    };

    // Layer 3: Essential Hardware, GPU, Audio & Peripheral Utilities (protected by default when ProtectHardwareAndGpuApps = true)
    private static readonly HashSet<string> HardwareAndPeripheralProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // GPU / Display
        "nvcontainer", "NVDisplay.Container", "NVIDIA Overlay", "NVIDIA Share", "NVIDIA App",
        "nvsphelper64", "NvBroadcast", "NVTelemetryContainer",
        "RadeonSoftware", "AMDRSServ", "AMDNoiseSuppression",
        "igfxEM", "igfxHK", "igfxTray", "IntelGraphicsCommandCenter",
        // Audio & Input / Peripherals
        "audiodg", "RtkAudUService64", "RtkNGUI64", "NahimicService", "NahimicSvc64",
        "Voicemeeter", "voicemeeterpro", "voicemeeter8",
        "lghub", "lghub_agent", "lghub_updater", "LogiOverlay", "logioptionsplus_agent",
        "RazerAppEngine", "RazerCentral", "iCUE", "DS4Windows", "GameSirConnect"
    };

    // Friendly exception aliases so clicking Quick-Add chips (e.g., "VS Code", "OBS", "Edge") matches reliably
    private static readonly Dictionary<string, string[]> ExceptionAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OBS"] = ["obs64", "obs32", "obs", "OBS Studio"],
        ["MSI Afterburner"] = ["MSIAfterburner", "MSI Afterburner"],
        ["RivaTuner"] = ["RTSS", "RTSSHooksLoader64", "RivaTuner"],
        ["Edge"] = ["msedge", "Microsoft Edge"],
        ["Chrome"] = ["chrome", "Google Chrome"],
        ["Brave"] = ["brave", "Brave Browser"],
        ["VS Code"] = ["Code", "Code - Insiders", "Visual Studio Code"],
        ["NVIDIA"] = ["nvcontainer", "NVDisplay.Container", "NVIDIA Overlay", "NVIDIA Share", "NVIDIA App", "nvsphelper64", "NvBroadcast", "NVIDIA"],
        ["Spotify"] = ["Spotify"],
        ["Discord"] = ["Discord", "DiscordPTB", "DiscordCanary"],
        ["Telegram"] = ["Telegram", "Telegram Desktop"],
        ["WhatsApp"] = ["WhatsApp"]
    };

    private static readonly HashSet<string> GenericProductNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft® Windows® Operating System",
        "Microsoft Windows Operating System",
        "Operating System",
        "Electron",
        "Chromium",
        "Application"
    };

    private readonly IRunningProcessSnapshotProvider _snapshotProvider;
    private readonly IProcessTerminationController _terminator;
    private readonly string _windowsDirectoryNormalized;
    private readonly int _gracefulWaitTimeoutMs;
    private readonly int _pollIntervalMs;

    public BackgroundAppSweeperService(
        IRunningProcessSnapshotProvider? snapshotProvider = null,
        IProcessTerminationController? terminationController = null,
        string? windowsDirectoryOverride = null,
        int gracefulWaitTimeoutMs = 1800,
        int pollIntervalMs = 100)
    {
        _snapshotProvider = snapshotProvider ?? new WindowsRunningProcessSnapshotProvider();
        _terminator = terminationController ?? new WindowsProcessTerminationController();
        var winDir = !string.IsNullOrWhiteSpace(windowsDirectoryOverride)
            ? windowsDirectoryOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(winDir)) winDir = @"C:\Windows";
        _windowsDirectoryNormalized = EnsureTrailingSeparator(PathNormalizer.NormalizePath(winDir));
        _gracefulWaitTimeoutMs = Math.Clamp(gracefulWaitTimeoutMs, 0, 10000);
        _pollIntervalMs = Math.Clamp(pollIntervalMs, 10, 500);
    }

    public bool ShouldRunSweep(AppSettings settings, GameLaunchRitual? ritual = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (ritual is not null)
        {
            if (ritual.BackgroundSweepOverride == BackgroundSweepOverride.ForceDisable) return false;
            if (ritual.BackgroundSweepOverride == BackgroundSweepOverride.ForceEnable) return true;
        }
        return settings.EnableBackgroundAppSweep;
    }

    public BackgroundSweepPreview BuildPreview(AppSettings settings, Game? targetGame = null, GameLaunchRitual? ritual = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var snapshots = _snapshotProvider.CaptureSnapshot();
        int currentSessionId = _snapshotProvider.CurrentSessionId;
        int currentProcessId = _snapshotProvider.CurrentProcessId;

        var globalExceptions = (settings.BackgroundSweepExceptions ?? [])
            .Where(static e => !string.IsNullOrWhiteSpace(e))
            .Select(static e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var perGameExceptions = (ritual?.AdditionalSweepExceptions ?? [])
            .Where(static e => !string.IsNullOrWhiteSpace(e))
            .Select(static e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var companionExePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var companionProcNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ritual?.CompanionApps is { Count: > 0 })
        {
            foreach (var comp in ritual.CompanionApps)
            {
                if (string.IsNullOrWhiteSpace(comp.ExecutablePath)) continue;
                var norm = PathNormalizer.NormalizePath(comp.ExecutablePath);
                if (!string.IsNullOrWhiteSpace(norm)) companionExePaths.Add(norm);
                var name = Path.GetFileNameWithoutExtension(comp.ExecutablePath);
                if (!string.IsNullOrWhiteSpace(name)) companionProcNames.Add(name);
            }
        }

        string? targetExeNormalized = !string.IsNullOrWhiteSpace(targetGame?.ExecutablePath)
            ? PathNormalizer.NormalizePath(targetGame.ExecutablePath)
            : null;
        string? targetInstallDirWithSep = !string.IsNullOrWhiteSpace(targetGame?.InstallDirectory)
            ? EnsureTrailingSeparator(PathNormalizer.NormalizePath(targetGame.InstallDirectory))
            : null;

        // Group processes logically by normalized executable path (or lowercase process name if path unavailable)
        var buckets = new Dictionary<string, List<RunningProcessSnapshot>>(StringComparer.OrdinalIgnoreCase);
        foreach (var snap in snapshots)
        {
            string key = !string.IsNullOrWhiteSpace(snap.ExecutablePath)
                ? PathNormalizer.NormalizePath(snap.ExecutablePath).ToLowerInvariant()
                : "name:" + (snap.ProcessName ?? string.Empty).Trim().ToLowerInvariant();

            if (!buckets.TryGetValue(key, out var list))
            {
                list = new List<RunningProcessSnapshot>();
                buckets[key] = list;
            }
            list.Add(snap);
        }

        var willClose = new List<RunningAppGroup>();
        var protectedGroups = new List<RunningAppGroup>();
        long totalRamToFree = 0;

        foreach (var (key, procs) in buckets)
        {
            var representative = procs.FirstOrDefault(static p => p.HasVisibleMainWindow) ?? procs[0];
            string processName = representative.ProcessName ?? string.Empty;
            string? exePath = procs.Select(static p => p.ExecutablePath).FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));
            string friendlyName = ResolveFriendlyName(procs, processName);
            long combinedRam = 0;
            bool anyVisibleWindow = false;
            var pids = new List<int>(procs.Count);

            // Evaluate highest-priority protection across every process in the group
            var bestStatus = SweepProtectionStatus.WillClose;
            string bestReason = "Will close on launch";
            string? bestMatchedUserException = null;
            int bestPriority = 0;

            foreach (var p in procs)
            {
                combinedRam += Math.Max(0, p.WorkingSetBytes);
                if (p.HasVisibleMainWindow) anyVisibleWindow = true;
                pids.Add(p.ProcessId);

                var (status, reason, matchedUserEx, priority) = EvaluateProcessProtection(
                    p,
                    friendlyName,
                    currentSessionId,
                    currentProcessId,
                    targetGame,
                    targetExeNormalized,
                    targetInstallDirWithSep,
                    companionExePaths,
                    companionProcNames,
                    settings.ProtectHardwareAndGpuApps,
                    globalExceptions,
                    perGameExceptions);

                if (priority > bestPriority)
                {
                    bestPriority = priority;
                    bestStatus = status;
                    bestReason = reason;
                    bestMatchedUserException = matchedUserEx;
                }
            }

            if (bestStatus==SweepProtectionStatus.WillClose && !string.IsNullOrWhiteSpace(settings.SweepAllowList))
            {
                var allowed=settings.SweepAllowList.Split([',',';','\n'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                    .Select(s=>s.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)?s[..^4]:s)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (procs.Any(p=>!allowed.Contains(p.ProcessName)))
                {
                    bestStatus=SweepProtectionStatus.ProtectedUserException;
                    bestReason="Outside your allowed apps";
                }
            }

            var group = new RunningAppGroup(
                GroupKey: key,
                FriendlyName: friendlyName,
                ProcessName: processName,
                ExecutablePath: exePath,
                ProcessCount: procs.Count,
                TotalWorkingSetBytes: combinedRam,
                HasVisibleWindow: anyVisibleWindow,
                Status: bestStatus,
                StatusReason: bestReason,
                MatchedUserException: bestMatchedUserException,
                ProcessIds: pids,
                Processes: procs);

            if (bestStatus == SweepProtectionStatus.WillClose)
            {
                willClose.Add(group);
                totalRamToFree += combinedRam;
            }
            else
            {
                protectedGroups.Add(group);
            }
        }

        // Order WillClose heaviest RAM first; Protected with User Exceptions & Platforms first, then Hardware, then System
        willClose.Sort(static (a, b) =>
        {
            int cmp = b.TotalWorkingSetBytes.CompareTo(a.TotalWorkingSetBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.FriendlyName, b.FriendlyName);
        });

        protectedGroups.Sort(static (a, b) =>
        {
            int rankA = GetProtectedDisplayRank(a.Status);
            int rankB = GetProtectedDisplayRank(b.Status);
            if (rankA != rankB) return rankA.CompareTo(rankB);
            int cmp = b.TotalWorkingSetBytes.CompareTo(a.TotalWorkingSetBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.FriendlyName, b.FriendlyName);
        });

        return new BackgroundSweepPreview(
            WillClose: willClose,
            Protected: protectedGroups,
            EstimatedRamToFreeBytes: totalRamToFree,
            CapturedAtUtc: DateTime.UtcNow);
    }

    public async Task<BackgroundSweepExecutionResult> ExecuteSweepAsync(
        Game targetGame,
        AppSettings settings,
        GameLaunchRitual? ritual = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetGame);
        ArgumentNullException.ThrowIfNull(settings);

        if (!ShouldRunSweep(settings, ritual))
        {
            return new BackgroundSweepExecutionResult(
                WasEnabled: false,
                ClosedAppCount: 0,
                ClosedProcessCount: 0,
                SkippedUnsavedWindowCount: 0,
                EstimatedRamFreedBytes: 0,
                ClosedAppNames: Array.Empty<string>(),
                RelaunchExecutablePaths: Array.Empty<string>());
        }

        var preview = BuildPreview(settings, targetGame, ritual);
        if (preview.WillClose.Count == 0)
        {
            return new BackgroundSweepExecutionResult(
                WasEnabled: true,
                ClosedAppCount: 0,
                ClosedProcessCount: 0,
                SkippedUnsavedWindowCount: 0,
                EstimatedRamFreedBytes: 0,
                ClosedAppNames: Array.Empty<string>(),
                RelaunchExecutablePaths: Array.Empty<string>());
        }

        // Step 1: Send graceful WM_CLOSE to all windowed processes in target groups
        var allTargetedPids = new HashSet<int>();
        bool anyGracefulRequested = false;

        foreach (var group in preview.WillClose)
        {
            foreach (var proc in group.Processes)
            {
                if (proc.ProcessId <= 0 || proc.ProcessId == _snapshotProvider.CurrentProcessId) continue;
                allTargetedPids.Add(proc.ProcessId);

                if (proc.HasVisibleMainWindow)
                {
                    try
                    {
                        if (_terminator.TryRequestGracefulClose(proc.ProcessId))
                        {
                            anyGracefulRequested = true;
                        }
                    }
                    catch { }
                }
            }
        }

        // Wait asynchronously in parallel up to _gracefulWaitTimeoutMs for graceful exits
        if (anyGracefulRequested && _gracefulWaitTimeoutMs > 0)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(_gracefulWaitTimeoutMs);
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                bool allDone = true;
                foreach (var pid in allTargetedPids)
                {
                    if (!_terminator.HasProcessExited(pid))
                    {
                        allDone = false;
                        break;
                    }
                }
                if (allDone) break;

                int remainingMs = Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                await Task.Delay(Math.Min(_pollIntervalMs, remainingMs), cancellationToken).ConfigureAwait(false);
            }
        }

        // Step 2: Mode-specific handling of still-running target processes
        int skippedUnsavedWindows = 0;
        bool terminatedAnyBackground = false;

        foreach (var group in preview.WillClose)
        {
            foreach (var proc in group.Processes)
            {
                if (proc.ProcessId <= 0 || proc.ProcessId == _snapshotProvider.CurrentProcessId) continue;
                if (_terminator.HasProcessExited(proc.ProcessId)) continue;

                bool stillHasVisibleWindow = true;
                try { stillHasVisibleWindow = _terminator.HasVisibleMainWindow(proc.ProcessId); } catch { }

                if (stillHasVisibleWindow)
                {
                    // NEVER force-kill a process with a visible window (may hold unsaved work prompt!)
                    skippedUnsavedWindows++;
                    continue;
                }

                if (settings.BackgroundSweepMode == BackgroundSweepMode.IncludeTrayBackgroundApps)
                {
                    try
                    {
                        if (_terminator.TryTerminateBackgroundProcess(proc.ProcessId))
                        {
                            terminatedAnyBackground = true;
                        }
                    }
                    catch { }
                }
            }
        }

        if (terminatedAnyBackground && _gracefulWaitTimeoutMs > 0)
        {
            await Task.Delay(Math.Min(150, _pollIntervalMs), cancellationToken).ConfigureAwait(false);
        }

        // Step 3: Tally closed groups, freed RAM, and deduplicated single-launch executable paths
        int closedAppCount = 0;
        int closedProcessCount = 0;
        long estimatedRamFreed = 0;
        var closedAppNames = new List<string>();
        var relaunchSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relaunchPaths = new List<string>();

        foreach (var group in preview.WillClose)
        {
            int groupClosedProcs = 0;
            long groupFreedBytes = 0;
            bool anyStillHasVisibleWindow = false;

            foreach (var proc in group.Processes)
            {
                if (_terminator.HasProcessExited(proc.ProcessId))
                {
                    groupClosedProcs++;
                    groupFreedBytes += Math.Max(0, proc.WorkingSetBytes);
                }
                else
                {
                    try
                    {
                        if (_terminator.HasVisibleMainWindow(proc.ProcessId))
                        {
                            anyStillHasVisibleWindow = true;
                        }
                    }
                    catch { }
                }
            }

            if (groupClosedProcs > 0)
            {
                closedAppCount++;
                closedProcessCount += groupClosedProcs;
                estimatedRamFreed += groupFreedBytes;
                closedAppNames.Add(group.FriendlyName);

                if (!anyStillHasVisibleWindow && !string.IsNullOrWhiteSpace(group.ExecutablePath))
                {
                    var normPath = PathNormalizer.NormalizePath(group.ExecutablePath);
                    if (!string.IsNullOrWhiteSpace(normPath) && relaunchSet.Add(normPath))
                    {
                        relaunchPaths.Add(normPath);
                    }
                }
            }
        }

        return new BackgroundSweepExecutionResult(
            WasEnabled: true,
            ClosedAppCount: closedAppCount,
            ClosedProcessCount: closedProcessCount,
            SkippedUnsavedWindowCount: skippedUnsavedWindows,
            EstimatedRamFreedBytes: estimatedRamFreed,
            ClosedAppNames: closedAppNames,
            RelaunchExecutablePaths: relaunchPaths);
    }

    public static bool IsHardSystemPath(string? exePath, string windowsDirectoryNormalized)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        var norm = PathNormalizer.NormalizePath(exePath);
        if (string.IsNullOrWhiteSpace(norm)) return false;

        if (norm.StartsWith(windowsDirectoryNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Catch alternate drive Windows folders and protected system subfolders / EdgeWebView
        return norm.Contains(@"\Windows\", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains(@"\System32\", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains(@"\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains(@"\SystemApps\", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains(@"\WinSxS\", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains(@"\ImmersiveControlPanel\", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains(@"\Microsoft\EdgeWebView\", StringComparison.OrdinalIgnoreCase);
    }

    private (SweepProtectionStatus Status, string Reason, string? MatchedUserException, int Priority) EvaluateProcessProtection(
        RunningProcessSnapshot proc,
        string friendlyName,
        int currentSessionId,
        int currentProcessId,
        Game? targetGame,
        string? targetExeNormalized,
        string? targetInstallDirWithSep,
        HashSet<string> companionExePaths,
        HashSet<string> companionProcNames,
        bool protectHardwareAndGpuApps,
        IReadOnlyList<string> globalExceptions,
        IReadOnlyList<string> perGameExceptions)
    {
        var procName = (proc.ProcessName ?? string.Empty).Trim();
        var normExe = !string.IsNullOrWhiteSpace(proc.ExecutablePath)
            ? PathNormalizer.NormalizePath(proc.ExecutablePath)
            : null;

        // Priority 100 — Hard Non-Bypassable OS Session & Core System Shield
        if (proc.SessionId <= 0 || proc.SessionId != currentSessionId)
        {
            return (SweepProtectionStatus.ProtectedSystem, "Protected · System Session", null, 100);
        }

        if (string.IsNullOrWhiteSpace(procName) ||
            HardProtectedSystemProcesses.Contains(procName) ||
            IsHardSystemPath(normExe, _windowsDirectoryNormalized))
        {
            return (SweepProtectionStatus.ProtectedSystem, "Protected · Hardware/System", null, 100);
        }

        // Conservatively protect unreadable/elevated background processes whose exe path cannot be queried
        if (string.IsNullOrWhiteSpace(normExe) && !proc.HasVisibleMainWindow)
        {
            return (SweepProtectionStatus.ProtectedSystem, "Protected · System / Elevated", null, 98);
        }

        // Priority 95 — GameShelf itself & Target Game
        if (proc.ProcessId == currentProcessId || SelfProcessNames.Contains(procName))
        {
            return (SweepProtectionStatus.ProtectedSelfOrTarget, "Protected · GameShelf", null, 95);
        }

        if (targetGame is not null)
        {
            if (!string.IsNullOrWhiteSpace(targetExeNormalized) &&
                !string.IsNullOrWhiteSpace(normExe) &&
                string.Equals(normExe, targetExeNormalized, StringComparison.OrdinalIgnoreCase))
            {
                return (SweepProtectionStatus.ProtectedSelfOrTarget, $"Protected · {targetGame.Title}", null, 95);
            }

            if (!string.IsNullOrWhiteSpace(targetInstallDirWithSep) &&
                !string.IsNullOrWhiteSpace(normExe) &&
                normExe.StartsWith(targetInstallDirWithSep, StringComparison.OrdinalIgnoreCase))
            {
                return (SweepProtectionStatus.ProtectedSelfOrTarget, $"Protected · {targetGame.Title}", null, 95);
            }
        }

        // Priority 90 — Launch Ritual Companion Apps
        if ((!string.IsNullOrWhiteSpace(normExe) && companionExePaths.Contains(normExe)) ||
            companionProcNames.Contains(procName))
        {
            return (SweepProtectionStatus.ProtectedCompanion, "Protected · Companion App", null, 90);
        }

        // Priority 85 — Anti-Cheat & Core Game Runtime (ALWAYS protected, never disabled)
        if (HardProtectedAntiCheatAndRuntimeProcesses.Contains(procName))
        {
            return (SweepProtectionStatus.ProtectedHardware, "Protected · Anti-Cheat / System", null, 85);
        }

        // Priority 80 — Active Game's Required Platform Launcher
        if (targetGame is not null && IsActivePlatformLauncher(targetGame.Platform, procName, normExe, proc.ProductName))
        {
            return (SweepProtectionStatus.ProtectedPlatform, $"Protected · {FormatPlatformLabel(targetGame.Platform)} client", null, 80);
        }

        // Priority 75 — Essential Hardware, GPU, Audio & Peripheral Shield (when enabled, default ON)
        if (protectHardwareAndGpuApps && HardwareAndPeripheralProcesses.Contains(procName))
        {
            return (SweepProtectionStatus.ProtectedHardware, "Protected · Hardware/System", null, 75);
        }

        // Priority 70 — User-Configured Global Exceptions
        foreach (var ex in globalExceptions)
        {
            if (MatchesExceptionEntry(ex, procName, normExe, proc.ProductName, proc.FileDescription, friendlyName))
            {
                return (SweepProtectionStatus.ProtectedUserException, "User Exception", ex, 70);
            }
        }

        // Priority 65 — Per-Game Extra Exceptions
        foreach (var ex in perGameExceptions)
        {
            if (MatchesExceptionEntry(ex, procName, normExe, proc.ProductName, proc.FileDescription, friendlyName))
            {
                return (SweepProtectionStatus.ProtectedUserException, "Per-Game Exception", null, 65);
            }
        }

        return (SweepProtectionStatus.WillClose, "Will close on launch", null, 10);
    }

    public static bool MatchesExceptionEntry(
        string entry,
        string processName,
        string? normalizedExePath,
        string? productName,
        string? fileDescription,
        string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false;
        var clean = entry.Trim();

        // 1. Full path match
        if ((clean.Contains('\\') || clean.Contains('/')) && !string.IsNullOrWhiteSpace(normalizedExePath))
        {
            var normEntry = PathNormalizer.NormalizePath(clean);
            if (string.Equals(normEntry, normalizedExePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 2. Exact executable filename match (e.g. "Spotify.exe")
        if (!string.IsNullOrWhiteSpace(normalizedExePath))
        {
            var exeFile = Path.GetFileName(normalizedExePath);
            if (string.Equals(exeFile, clean, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 3. Process name match (stripping optional .exe suffix)
        var entryNoExt = clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? clean[..^4]
            : clean;

        if (!string.IsNullOrWhiteSpace(entryNoExt) &&
            string.Equals(processName, entryNoExt, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 4. Built-in friendly aliases (e.g. "VS Code" -> Code, "OBS" -> obs64, "Edge" -> msedge)
        if (ExceptionAliases.TryGetValue(clean, out var aliases))
        {
            foreach (var alias in aliases)
            {
                if (string.Equals(processName, alias, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(productName) &&
                    productName.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(friendlyName) &&
                    friendlyName.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // 5. Friendly product / file description / process keyword match (entries length >= 3 to prevent accidental 1-letter matches)
        if (entryNoExt.Length >= 3)
        {
            if (!string.IsNullOrWhiteSpace(productName) &&
                productName.Contains(entryNoExt, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(fileDescription) &&
                fileDescription.Contains(entryNoExt, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(friendlyName) &&
                friendlyName.Contains(entryNoExt, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (processName.Contains(entryNoExt, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsActivePlatformLauncher(
        GamePlatform platform,
        string processName,
        string? normalizedExePath,
        string? productName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;

        return platform switch
        {
            GamePlatform.Steam => processName.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                                  processName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                                  processName.Equals("steamservice", StringComparison.OrdinalIgnoreCase) ||
                                  processName.Equals("gameoverlayui", StringComparison.OrdinalIgnoreCase) ||
                                  processName.Equals("steamerrorreporter", StringComparison.OrdinalIgnoreCase),

            GamePlatform.Epic => processName.Equals("EpicGamesLauncher", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("EpicWebHelper", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("EOSOverlayRenderer-Win64-Shipping", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("EOSOverlayRenderer-Win32-Shipping", StringComparison.OrdinalIgnoreCase),

            GamePlatform.Ea => processName.Equals("EADesktop", StringComparison.OrdinalIgnoreCase) ||
                               processName.Equals("EABackgroundService", StringComparison.OrdinalIgnoreCase) ||
                               processName.Equals("EALocalHostSvc", StringComparison.OrdinalIgnoreCase) ||
                               processName.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                               processName.Equals("OriginWebHelperService", StringComparison.OrdinalIgnoreCase),

            GamePlatform.Ubisoft => processName.Equals("upc", StringComparison.OrdinalIgnoreCase) ||
                                    processName.Equals("UplayWebCore", StringComparison.OrdinalIgnoreCase) ||
                                    processName.Equals("UbisoftGameLauncher", StringComparison.OrdinalIgnoreCase) ||
                                    processName.Equals("UbisoftConnect", StringComparison.OrdinalIgnoreCase),

            GamePlatform.Gog => processName.Equals("GalaxyClient", StringComparison.OrdinalIgnoreCase) ||
                                processName.Equals("GalaxyClientService", StringComparison.OrdinalIgnoreCase) ||
                                processName.Equals("GalaxyCommunication", StringComparison.OrdinalIgnoreCase) ||
                                processName.Equals("GalaxyClient Helper", StringComparison.OrdinalIgnoreCase),

            GamePlatform.BattleNet => processName.Equals("Battle.net", StringComparison.OrdinalIgnoreCase) ||
                                      processName.Equals("Battle.net Helper", StringComparison.OrdinalIgnoreCase) ||
                                      (processName.Equals("Agent", StringComparison.OrdinalIgnoreCase) &&
                                       ((normalizedExePath?.Contains("Battle.net", StringComparison.OrdinalIgnoreCase) ?? false) ||
                                        (normalizedExePath?.Contains("Blizzard", StringComparison.OrdinalIgnoreCase) ?? false) ||
                                        (productName?.Contains("Battle.net", StringComparison.OrdinalIgnoreCase) ?? false))),

            GamePlatform.Rockstar => processName.Equals("LauncherPatcher", StringComparison.OrdinalIgnoreCase) ||
                                     processName.Equals("SocialClubHelper", StringComparison.OrdinalIgnoreCase) ||
                                     processName.Equals("RockstarService", StringComparison.OrdinalIgnoreCase) ||
                                     (processName.Equals("Launcher", StringComparison.OrdinalIgnoreCase) &&
                                      (string.IsNullOrWhiteSpace(normalizedExePath) ||
                                       normalizedExePath.Contains("Rockstar", StringComparison.OrdinalIgnoreCase) ||
                                       (productName?.Contains("Rockstar", StringComparison.OrdinalIgnoreCase) ?? false))),

            GamePlatform.Xbox => processName.Equals("XboxPcApp", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("XboxAppServices", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("GamingServices", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("GamingServicesNet", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("GameBar", StringComparison.OrdinalIgnoreCase) ||
                                 processName.Equals("GameBarFTServer", StringComparison.OrdinalIgnoreCase),

            _ => false
        };
    }

    private static string ResolveFriendlyName(IReadOnlyList<RunningProcessSnapshot> procs, string processName)
    {
        foreach (var p in procs)
        {
            if (!string.IsNullOrWhiteSpace(p.ProductName) &&
                p.ProductName.Length >= 2 &&
                !GenericProductNames.Contains(p.ProductName))
            {
                return p.ProductName;
            }
        }

        foreach (var p in procs)
        {
            if (!string.IsNullOrWhiteSpace(p.FileDescription) &&
                p.FileDescription.Length >= 2 &&
                !GenericProductNames.Contains(p.FileDescription))
            {
                return p.FileDescription;
            }
        }

        if (string.IsNullOrWhiteSpace(processName)) return "Unknown App";

        return processName.ToLowerInvariant() switch
        {
            "chrome" => "Google Chrome",
            "msedge" => "Microsoft Edge",
            "brave" => "Brave Browser",
            "firefox" => "Mozilla Firefox",
            "code" => "Visual Studio Code",
            "spotify" => "Spotify",
            "discord" => "Discord",
            "telegram" => "Telegram",
            "steam" => "Steam",
            "steamwebhelper" => "Steam WebHelper",
            "epicgameslauncher" => "Epic Games Launcher",
            "eadesktop" => "EA App",
            "upc" => "Ubisoft Connect",
            "galaxyclient" => "GOG Galaxy",
            "obs64" or "obs32" => "OBS Studio",
            _ => char.IsLower(processName[0])
                ? char.ToUpperInvariant(processName[0]) + processName[1..]
                : processName
        };
    }

    private static string FormatPlatformLabel(GamePlatform platform) => platform switch
    {
        GamePlatform.Steam => "Steam",
        GamePlatform.Epic => "Epic Games",
        GamePlatform.Gog => "GOG Galaxy",
        GamePlatform.Ea => "EA App",
        GamePlatform.Ubisoft => "Ubisoft Connect",
        GamePlatform.Xbox => "Xbox",
        GamePlatform.BattleNet => "Battle.net",
        GamePlatform.Rockstar => "Rockstar",
        _ => platform.ToString()
    };

    private static int GetProtectedDisplayRank(SweepProtectionStatus status) => status switch
    {
        SweepProtectionStatus.ProtectedUserException => 0,
        SweepProtectionStatus.ProtectedPlatform => 1,
        SweepProtectionStatus.ProtectedCompanion => 2,
        SweepProtectionStatus.ProtectedHardware => 3,
        SweepProtectionStatus.ProtectedSelfOrTarget => 4,
        SweepProtectionStatus.ProtectedSystem => 5,
        _ => 6
    };

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        double gb = bytes / (1024d * 1024d * 1024d);
        if (gb >= 1.0) return $"{gb:0.0} GB";
        double mb = bytes / (1024d * 1024d);
        return $"{Math.Max(1, Math.Round(mb)):0} MB";
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return path.EndsWith('\\') || path.EndsWith('/') ? path : path + '\\';
    }
}
