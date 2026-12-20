using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

public sealed record ExecutableInspectionResult(
    bool Exists,
    bool WorkingDirectoryExists,
    bool RequiresElevationManifest,
    bool HasZoneIdentifier,
    string? BitnessHint,
    long? FreeDiskSpaceBytes,
    string? DriveName);

/// <summary>
/// Read-only Crash Doctor engine:
/// - Diagnoses launch failures and unexpected exits using targeted Windows Event Log lookups,
///   safe local inspections (PE bitness, manifest requireAdministrator, Zone.Identifier, missing VC++/DX DLLs,
///   low disk space), and an embedded local rules knowledge base.
/// - NEVER modifies files, NEVER runs installers, NEVER elevates automatically, NEVER uploads data.
/// - Every fix action requires an explicit user click.
/// </summary>
public sealed class CrashDoctorService
{
    public const int ShortSessionThresholdSeconds = 20;
    public const long LowDiskSpaceThresholdBytes = 512L * 1024 * 1024; // 512 MB

    private const uint InvalidFileAttributes = 0xFFFFFFFF;

    private static readonly HashSet<uint> KnownCrashExitCodes =
    [
        0xC0000005, // STATUS_ACCESS_VIOLATION
        0xC0000135, // STATUS_DLL_NOT_FOUND
        0xC000007B, // STATUS_INVALID_IMAGE_FORMAT
        0xC0000409, // STATUS_STACK_BUFFER_OVERRUN
        0xC0000142, // STATUS_DLL_INIT_FAILED
        0xC00000FD, // STATUS_STACK_OVERFLOW
        0xC000001D, // STATUS_ILLEGAL_INSTRUCTION
        0xC0000094, // STATUS_INTEGER_DIVIDE_BY_ZERO
        0x80000003, // STATUS_BREAKPOINT
        0xE0434352, // CLR (.NET) unhandled exception
        0x887A0005, // DXGI_ERROR_DEVICE_REMOVED
        0x887A0006, // DXGI_ERROR_DEVICE_HUNG
        0x887A0007  // DXGI_ERROR_DEVICE_RESET
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IGameRepository _repository;
    private readonly ICrashEventLogReader? _eventLogReader;
    private readonly Func<bool> _isLauncherElevated;
    private readonly Lazy<IReadOnlyList<CrashRuleDefinition>> _rules;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string lpFileName);

    public CrashDoctorService(
        IGameRepository repository,
        ICrashEventLogReader? eventLogReader = null,
        Func<bool>? isLauncherElevatedProvider = null)
    {
        _repository = repository;
        _eventLogReader = eventLogReader;
        _isLauncherElevated = isLauncherElevatedProvider ?? (() => false);
        _rules = new Lazy<IReadOnlyList<CrashRuleDefinition>>(LoadEmbeddedRules);
    }

    public static bool IsKnownCrashExitCode(int exitCode)
    {
        uint code = unchecked((uint)exitCode);
        if (KnownCrashExitCodes.Contains(code)) return true;
        // Standard Windows NTSTATUS error severity range 0xC0000000..0xCFFFFFFF
        return (code & 0xF0000000u) == 0xC0000000u;
    }

    public static string FormatHexCode(int code) => $"0x{unchecked((uint)code):X8}";

    public async Task<(CrashReport Report, CrashIncidentDetails Details)?> DiagnoseLaunchFailureAsync(
        Game game,
        LaunchResult launchResult,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (!settings.EnableCrashDoctor || game.SuppressCrashDoctor) return null;
        if (launchResult.Success || launchResult.AlreadyRunning || launchResult.WasUserCancelled) return null;

        return await Task.Run(async () =>
        {
            var occurredUtc = DateTime.UtcNow;
            var exePath = game.ExecutablePath ?? string.Empty;
            var workDir = game.EffectiveWorkingDirectory;
            var inspection = InspectExecutableReadOnly(exePath, workDir);

            CrashEventLogHit? evHit = null;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                try
                {
                    evHit = _eventLogReader?.QueryApplicationCrash(
                        Path.GetFileName(exePath),
                        occurredUtc.AddSeconds(-15),
                        occurredUtc.AddSeconds(5));
                }
                catch { }
            }

            var details = BuildIncidentDetails(
                game,
                occurredUtc,
                sessionSeconds: 0,
                launchedViaUri: launchResult.LaunchedViaUri,
                exitCode: null,
                launchError: launchResult.ErrorMessage,
                launchWin32Code: launchResult.Win32ErrorCode,
                elevationFlagFromLaunch: launchResult.ElevationRequired,
                inspection: inspection,
                eventHit: evHit);

            var report = CreateAndNormalizeReport(game.Id, occurredUtc, exitCode: null, details);
            await _repository.InsertCrashReportAsync(report, maxPerGame: 20, cancellationToken).ConfigureAwait(false);
            return ((CrashReport, CrashIncidentDetails)?)(report, details);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(CrashReport Report, CrashIncidentDetails Details)?> DiagnoseSessionExitAsync(
        Game game,
        GameSessionEndedEventArgs exitArgs,
        AppSettings settings,
        CancellationToken cancellationToken = default,
        SessionHealthSummary? sessionHealth = null)
    {
        if (!settings.EnableCrashDoctor || game.SuppressCrashDoctor) return null;

        // Rule: Games that exit normally with code 0 are ignored!
        if (exitArgs.ExitCodeAvailable && exitArgs.ExitCode == 0)
        {
            return null;
        }

        long rawDuration = exitArgs.RawDurationSeconds > 0
            ? exitArgs.RawDurationSeconds
            : Math.Max(0, (long)(exitArgs.EndedUtc - exitArgs.StartedUtc).TotalSeconds);

        bool hasNonZeroExit = exitArgs.ExitCodeAvailable && exitArgs.ExitCode.HasValue && exitArgs.ExitCode.Value != 0;
        bool hasKnownCrashCode = hasNonZeroExit && IsKnownCrashExitCode(exitArgs.ExitCode!.Value);
        bool isShortSession = rawDuration < ShortSessionThresholdSeconds;
        bool hasSevereMemoryPressure = sessionHealth is { HasSamples: true } &&
                                       (sessionHealth.PeakSystemRamPercent >= 94 || (sessionHealth.HadMemoryPressure && hasNonZeroExit));

        // Avoid unnecessary Event Log reads on completely normal long sessions without a crash exit code or RAM exhaustion
        if (!isShortSession && !hasKnownCrashCode && !exitArgs.LaunchedViaUri && !hasSevereMemoryPressure)
        {
            return null;
        }

        return await Task.Run(async () =>
        {
            var exePath = !string.IsNullOrWhiteSpace(exitArgs.ExecutablePath) ? exitArgs.ExecutablePath : game.ExecutablePath;
            var workDir = !string.IsNullOrWhiteSpace(exitArgs.WorkingDirectory) ? exitArgs.WorkingDirectory : game.EffectiveWorkingDirectory;

            CrashEventLogHit? evHit = null;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                try
                {
                    evHit = _eventLogReader?.QueryApplicationCrash(
                        Path.GetFileName(exePath),
                        exitArgs.EndedUtc.AddSeconds(-15),
                        exitArgs.EndedUtc.AddSeconds(10));
                }
                catch { }
            }

            // Safety anti-false-alarm rule:
            // - Short sessions (< 20s) are ONLY treated as crashes if exit code is non-zero OR an Event Log crash entry exists!
            // - Long sessions (>= 20s) are ONLY treated as crashes if a known crash code, Event Log entry, OR severe RAM exhaustion (>= 94% with non-zero/unknown exit) exists!
            if (isShortSession)
            {
                if (!hasNonZeroExit && evHit is null && !hasSevereMemoryPressure) return null;
            }
            else
            {
                if (!hasKnownCrashCode && evHit is null && !hasSevereMemoryPressure) return null;
            }

            var inspection = InspectExecutableReadOnly(exePath ?? string.Empty, workDir ?? string.Empty);
            var details = BuildIncidentDetails(
                game,
                exitArgs.EndedUtc,
                sessionSeconds: rawDuration,
                launchedViaUri: exitArgs.LaunchedViaUri,
                exitCode: exitArgs.ExitCodeAvailable ? exitArgs.ExitCode : null,
                launchError: null,
                launchWin32Code: null,
                elevationFlagFromLaunch: false,
                inspection: inspection,
                eventHit: evHit,
                sessionHealth: sessionHealth,
                backgroundAppSweepEnabled: settings.EnableBackgroundAppSweep);

            var report = CreateAndNormalizeReport(game.Id, exitArgs.EndedUtc, exitArgs.ExitCodeAvailable ? exitArgs.ExitCode : null, details);
            await _repository.InsertCrashReportAsync(report, maxPerGame: 20, cancellationToken).ConfigureAwait(false);
            return ((CrashReport, CrashIncidentDetails)?)(report, details);
        }, cancellationToken).ConfigureAwait(false);
    }

    public static CrashIncidentDetails ParseDetails(CrashReport report)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<CrashIncidentDetails>(report.DetailsJson, JsonOptions);
            if (parsed is not null) return parsed;
        }
        catch { }

        return new CrashIncidentDetails
        {
            PrimaryTitle = "Unexpected exit",
            PlainSummary = "I'm not sure what caused this."
        };
    }

    /// <summary>
    /// Safe READ-ONLY local inspection of the executable, working directory, PE bitness,
    /// embedded manifest requireAdministrator, NTFS Zone.Identifier ADS, and drive free space.
    /// </summary>
    public static ExecutableInspectionResult InspectExecutableReadOnly(string exePath, string workingDir)
    {
        bool exeExists = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);
        bool workDirExists = string.IsNullOrWhiteSpace(workingDir) || Directory.Exists(workingDir);
        bool requiresElevation = false;
        bool hasZoneIdentifier = false;
        string? bitnessHint = null;
        long? freeDiskBytes = null;
        string? driveName = null;

        if (exeExists)
        {
            hasZoneIdentifier = HasZoneIdentifierAds(exePath);
            InspectPeHeaderAndManifestReadOnly(exePath, out bitnessHint, out requiresElevation);
        }

        try
        {
            var pathForDrive = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir)
                ? workingDir
                : exePath;
            if (!string.IsNullOrWhiteSpace(pathForDrive))
            {
                var root = Path.GetPathRoot(pathForDrive);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    var drive = new DriveInfo(root);
                    if (drive.IsReady)
                    {
                        freeDiskBytes = drive.AvailableFreeSpace;
                        driveName = drive.Name.TrimEnd('\\');
                    }
                }
            }
        }
        catch { }

        return new ExecutableInspectionResult(
            exeExists,
            workDirExists,
            requiresElevation,
            hasZoneIdentifier,
            bitnessHint,
            freeDiskBytes,
            driveName);
    }

    public static bool HasZoneIdentifierAds(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        try
        {
            uint attrs = GetFileAttributesW(filePath + ":Zone.Identifier");
            return attrs != InvalidFileAttributes;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Explicit user-triggered action ONLY: removes the NTFS Zone.Identifier Mark-of-the-Web stream
    /// from the specified executable file without altering its contents.
    /// </summary>
    public static bool TryUnblockFile(string filePath, out string message)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            message = "Executable file could not be found.";
            return false;
        }

        if (!HasZoneIdentifierAds(filePath))
        {
            message = "This file is already unblocked.";
            return true;
        }

        try
        {
            bool deleted = DeleteFileW(filePath + ":Zone.Identifier");
            if (deleted)
            {
                message = "Removed the Windows download block (Zone.Identifier) from this executable.";
                return true;
            }

            int err = Marshal.GetLastWin32Error();
            message = $"Could not unblock the file (Win32 error {err}).";
            return false;
        }
        catch (Exception ex)
        {
            message = $"Could not unblock the file: {ex.Message}";
            return false;
        }
    }

    public static string FormatPlainTextReport(Game game, CrashReport report, CrashIncidentDetails details)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"GameShelf Crash Doctor Report — {game.Title}");
        sb.AppendLine($"Time (UTC): {report.OccurredAtUtc:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"Primary assessment ({report.Confidence}): {details.PrimaryTitle}");
        sb.AppendLine($"Summary: {details.PlainSummary}");
        sb.AppendLine();
        sb.AppendLine("Technical Facts:");
        if (!string.IsNullOrWhiteSpace(details.ExecutablePath))
            sb.AppendLine($"  Executable: {details.ExecutablePath} (Exists: {details.ExecutableExists})");
        if (details.SessionSeconds > 0)
            sb.AppendLine($"  Runtime before exit: {details.SessionSeconds}s");
        if (report.ExitCode.HasValue)
            sb.AppendLine($"  Exit code: {report.ExitCode.Value} ({FormatHexCode(report.ExitCode.Value)})");
        if (!string.IsNullOrWhiteSpace(report.ExceptionCode))
            sb.AppendLine($"  Exception code: {report.ExceptionCode}");
        if (!string.IsNullOrWhiteSpace(report.FaultingModule))
            sb.AppendLine($"  Faulting module: {report.FaultingModule}");
        if (details.LaunchFailureWin32Code.HasValue)
            sb.AppendLine($"  Launch Win32 error: {details.LaunchFailureWin32Code.Value} ({details.LaunchFailureError})");
        if (details.EventId.HasValue)
            sb.AppendLine($"  Windows Application Event ID: {details.EventId.Value} ({details.EventTimeUtc:O})");
        if (!string.IsNullOrWhiteSpace(details.BitnessHint))
            sb.AppendLine($"  Executable architecture: {details.BitnessHint}");
        if (details.RequiresElevation)
            sb.AppendLine($"  Manifest requires admin: True (Launcher elevated: {details.LauncherIsElevated})");
        if (details.HasZoneIdentifier)
            sb.AppendLine("  Mark-of-the-Web (Zone.Identifier): Present");
        if (details.MissingRuntimeDlls.Count > 0)
            sb.AppendLine($"  Missing runtime DLLs detected: {string.Join(", ", details.MissingRuntimeDlls)}");
        if (details.FreeDiskSpaceBytes.HasValue)
            sb.AppendLine($"  Free space on {details.DriveName}: {FormatDiskSpace(details.FreeDiskSpaceBytes.Value)}");
        if (details.PeakSystemRamPercent.HasValue)
        {
            var peakGb = details.PeakGameRamBytes is > 0 ? $" (Game peak ~{details.PeakGameRamBytes.Value / (1024d * 1024d * 1024d):0.0} GB)" : string.Empty;
            sb.AppendLine($"  Peak system RAM: {details.PeakSystemRamPercent.Value}%{peakGb}");
        }
        if (details.AvgGameRamBytes is > 0)
            sb.AppendLine($"  Average game RAM: ~{details.AvgGameRamBytes.Value / (1024d * 1024d * 1024d):0.0} GB");
        if (details.HadMemoryPressure)
            sb.AppendLine("  High memory pressure detected: True");

        if (details.AllCauses.Count > 1)
        {
            sb.AppendLine();
            sb.AppendLine("Other Possible Causes:");
            foreach (var c in details.AllCauses.Skip(1))
            {
                sb.AppendLine($"  - [{c.Confidence}] {c.Title}: {c.PlainExplanation}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private CrashIncidentDetails BuildIncidentDetails(
        Game game,
        DateTime occurredUtc,
        long sessionSeconds,
        bool launchedViaUri,
        int? exitCode,
        string? launchError,
        int? launchWin32Code,
        bool elevationFlagFromLaunch,
        ExecutableInspectionResult inspection,
        CrashEventLogHit? eventHit,
        SessionHealthSummary? sessionHealth = null,
        bool backgroundAppSweepEnabled = false)
    {
        bool launcherElevated = false;
        try { launcherElevated = _isLauncherElevated(); } catch { }

        string? exceptionHex = eventHit?.ExceptionCodeHex;
        if (string.IsNullOrWhiteSpace(exceptionHex) && exitCode.HasValue && IsKnownCrashExitCode(exitCode.Value))
        {
            exceptionHex = FormatHexCode(exitCode.Value);
        }

        string? faultingModule = eventHit?.FaultingModuleName;
        var missingDlls = DetectMissingRuntimeDlls(inspection.BitnessHint, game.EffectiveWorkingDirectory, faultingModule, exceptionHex);

        bool elevationMismatch = (elevationFlagFromLaunch || launchWin32Code == 740 || inspection.RequiresElevationManifest) && !launcherElevated;
        bool lowDiskSpace = inspection.FreeDiskSpaceBytes.HasValue && inspection.FreeDiskSpaceBytes.Value < LowDiskSpaceThresholdBytes;

        var details = new CrashIncidentDetails
        {
            GameTitle = game.Title,
            ExecutablePath = game.ExecutablePath,
            SessionSeconds = sessionSeconds,
            LaunchedViaUri = launchedViaUri,
            LaunchFailureError = launchError,
            LaunchFailureWin32Code = launchWin32Code,
            EventId = eventHit?.EventId,
            EventTimeUtc = eventHit?.TimeCreatedUtc,
            FaultingApplicationPath = eventHit?.FaultingApplicationPath,
            EventLogSummary = eventHit?.RawSummary,
            ExecutableExists = inspection.Exists,
            WorkingDirectoryExists = inspection.WorkingDirectoryExists,
            RequiresElevation = inspection.RequiresElevationManifest || elevationFlagFromLaunch || launchWin32Code == 740,
            LauncherIsElevated = launcherElevated,
            HasZoneIdentifier = inspection.HasZoneIdentifier,
            BitnessHint = inspection.BitnessHint,
            MissingRuntimeDlls = missingDlls,
            FreeDiskSpaceBytes = inspection.FreeDiskSpaceBytes,
            DriveName = inspection.DriveName,
            PeakGameRamBytes = sessionHealth is { HasSamples: true, PeakGameRamBytes: > 0 } ? sessionHealth.PeakGameRamBytes : null,
            AvgGameRamBytes = sessionHealth is { HasSamples: true, AvgGameRamBytes: > 0 } ? sessionHealth.AvgGameRamBytes : null,
            PeakSystemRamPercent = sessionHealth is { HasSamples: true, PeakSystemRamPercent: > 0 } ? sessionHealth.PeakSystemRamPercent : null,
            LastSystemRamPercent = sessionHealth is { HasSamples: true, LastSystemRamPercent: > 0 } ? sessionHealth.LastSystemRamPercent : null,
            HadMemoryPressure = sessionHealth is { HasSamples: true, HadMemoryPressure: true }
        };

        // Evaluate embedded local rules
        var matchedCauses = EvaluateRules(
            game,
            details,
            exceptionHex,
            faultingModule,
            elevationMismatch,
            lowDiskSpace,
            exitCode,
            backgroundAppSweepEnabled);

        if (matchedCauses.Count == 0)
        {
            var facts = new List<string>();
            if (!string.IsNullOrWhiteSpace(exceptionHex)) facts.Add($"code {exceptionHex}");
            else if (exitCode.HasValue) facts.Add($"exit code {exitCode.Value}");
            if (!string.IsNullOrWhiteSpace(faultingModule)) facts.Add($"module {faultingModule}");

            string unknownSummary = facts.Count > 0
                ? $"I'm not sure what caused this ({string.Join(", ", facts)}). Expand Details or copy the report for troubleshooting."
                : "I'm not sure what caused this. Expand Details or copy the report for troubleshooting.";

            var unknownActions = FilterActionsForGame(game, [
                new CrashActionSuggestion("Verify files in Steam", CrashActionKind.VerifySteamFiles),
                new CrashActionSuggestion("Open install folder", CrashActionKind.OpenInstallFolder)
            ]);

            matchedCauses.Add(new CrashCauseAssessment(
                "unknown_crash",
                "Cause could not be identified",
                unknownSummary,
                CrashConfidence.Possible,
                unknownActions));
        }

        details.AllCauses = matchedCauses;
        var primary = matchedCauses[0];
        details.PrimaryTitle = primary.Title;
        details.PlainSummary = primary.PlainExplanation;

        // Collect up to 2 primary action buttons cleanly
        var actions = new List<CrashActionSuggestion>();
        foreach (var cause in matchedCauses)
        {
            foreach (var act in cause.Actions)
            {
                if (actions.Count >= 2) break;
                if (!actions.Any(a => a.Kind == act.Kind && string.Equals(a.TargetUrlOrParam, act.TargetUrlOrParam, StringComparison.OrdinalIgnoreCase)))
                {
                    actions.Add(act);
                }
            }
            if (actions.Count >= 2) break;
        }
        details.RecommendedActions = actions;

        return details;
    }

    private List<CrashCauseAssessment> EvaluateRules(
        Game game,
        CrashIncidentDetails details,
        string? exceptionHex,
        string? faultingModule,
        bool elevationMismatch,
        bool lowDiskSpace,
        int? exitCode = null,
        bool backgroundAppSweepEnabled = false)
    {
        var matches = new List<(int Priority, CrashCauseAssessment Assessment)>();
        var modLower = (faultingModule ?? string.Empty).ToLowerInvariant();
        var exUpper = (exceptionHex ?? string.Empty).ToUpperInvariant();

        bool missingDx = details.MissingRuntimeDlls.Any(static d =>
            d.StartsWith("d3dx", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("xinput1_3", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("d3dcompiler", StringComparison.OrdinalIgnoreCase));

        bool missingVc = details.MissingRuntimeDlls.Any(static d =>
            d.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("msvcp", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("msvcr", StringComparison.OrdinalIgnoreCase) ||
            d.StartsWith("api-ms-win-crt", StringComparison.OrdinalIgnoreCase));

        foreach (var rule in _rules.Value)
        {
            bool matched = false;
            int priority = 50;

            if (!string.IsNullOrWhiteSpace(rule.Condition))
            {
                matched = rule.Condition switch
                {
                    "executable_missing" => !details.ExecutableExists && !details.LaunchedViaUri,
                    "elevation_required" => elevationMismatch,
                    "zone_identifier_blocked" => details.HasZoneIdentifier,
                    "missing_directx_dll" => missingDx,
                    "missing_vc_dll" => missingVc,
                    "low_disk_space" => lowDiskSpace,
                    _ => false
                };

                if (matched)
                {
                    priority = rule.Condition switch
                    {
                        "executable_missing" => 100,
                        "elevation_required" => 98,
                        "missing_directx_dll" => 95,
                        "missing_vc_dll" => 94,
                        "zone_identifier_blocked" => 78,
                        "low_disk_space" => 40,
                        _ => 60
                    };
                }
            }

            if (!matched && rule.ModulePatterns is { Count: > 0 } && !string.IsNullOrEmpty(modLower))
            {
                if (rule.ModulePatterns.Any(p => modLower.Contains(p, StringComparison.OrdinalIgnoreCase)))
                {
                    matched = true;
                    priority = 92;
                }
            }

            if (!matched && rule.Win32Codes is { Count: > 0 } && details.LaunchFailureWin32Code.HasValue)
            {
                if (rule.Win32Codes.Contains(details.LaunchFailureWin32Code.Value))
                {
                    matched = true;
                    priority = 90;
                }
            }

            if (!matched && rule.EventIds is { Count: > 0 } && details.EventId.HasValue)
            {
                if (rule.EventIds.Contains(details.EventId.Value))
                {
                    matched = true;
                    priority = 76;
                }
            }

            if (!matched && rule.ExceptionCodes is { Count: > 0 } && !string.IsNullOrEmpty(exUpper))
            {
                if (rule.ExceptionCodes.Any(c => string.Equals(c, exUpper, StringComparison.OrdinalIgnoreCase)))
                {
                    matched = true;
                    priority = rule.Key == "missing_vc_runtime" ? 88 : 72;
                }
            }

            if (!matched) continue;

            // Avoid double-blaming the game's own code if an overlay/GPU driver module was already identified
            string explanation = rule.Explanation;
            if (rule.Key == "low_disk_space" && details.FreeDiskSpaceBytes.HasValue)
            {
                explanation = $"Drive {details.DriveName} has only {FormatDiskSpace(details.FreeDiskSpaceBytes.Value)} free, which can prevent startup, shader cache writes, or save files.";
            }
            else if (rule.Key == "missing_vc_runtime" && details.MissingRuntimeDlls.Count > 0)
            {
                explanation = $"A required runtime is missing ({string.Join(", ", details.MissingRuntimeDlls)}). Installing both the x86 and x64 Visual C++ Redistributable packages from Microsoft usually fixes this.";
            }

            var actions = FilterActionsForGame(game, (rule.Actions ?? [])
                .Select(static a => new CrashActionSuggestion(a.Label, a.Kind, a.Target, a.Explanation))
                .ToList());

            matches.Add((priority, new CrashCauseAssessment(
                rule.Key,
                rule.Title,
                explanation,
                rule.Confidence,
                actions)));
        }

        // v2.1.0 Smart Session Health Pulse memory-exhaustion diagnosis
        bool hasMemoryCrashSignal =
            string.Equals(exUpper, "0xC0000005", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exUpper, "0xE0434352", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exUpper, "0x887A0005", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exUpper, "0x887A0006", StringComparison.OrdinalIgnoreCase) ||
            (exitCode.HasValue && exitCode.Value != 0);

        if (details.PeakSystemRamPercent >= 94 || (details.HadMemoryPressure && hasMemoryCrashSignal))
        {
            bool isHighConfidence = details.PeakSystemRamPercent >= 94;
            int peakPct = details.PeakSystemRamPercent ?? details.LastSystemRamPercent ?? 90;
            string gameUsageText = details.PeakGameRamBytes is > 0
                ? $" (Game used ~{details.PeakGameRamBytes.Value / (1024d * 1024d * 1024d):0.0} GB)"
                : string.Empty;

            string ramExplanation =
                $"System memory reached {peakPct}%{gameUsageText} right before the game closed. Closing memory-heavy background apps (such as browsers) before launching often prevents this crash.";

            var ramActions = new List<CrashActionSuggestion>
            {
                new(
                    "Configure Launch Ritual to close heavy apps",
                    CrashActionKind.OpenLaunchRitual,
                    Explanation: "Opens this game's Launch Ritual editor so GameShelf can automatically close heavy background apps before playing.")
            };

            if (!backgroundAppSweepEnabled)
            {
                ramExplanation += " Tip: enable Focus Sweep in Settings to automatically close non-essential background apps when launching games.";
                ramActions.Add(new CrashActionSuggestion(
                    "Enable Focus Sweep in Settings",
                    CrashActionKind.OpenFocusSweepSettings,
                    Explanation: "Opens Focus Sweep in Settings so GameShelf can safely close non-essential background apps when launching games."));
            }

            matches.Add((
                isHighConfidence ? 96 : 86,
                new CrashCauseAssessment(
                    "high_memory_pressure",
                    "High memory pressure / possible RAM exhaustion",
                    ramExplanation,
                    isHighConfidence ? CrashConfidence.High : CrashConfidence.Likely,
                    ramActions)));
        }

        // If a specific GPU driver or overlay module was matched, demote generic "access_violation_game"
        bool hasSpecificModuleMatch = matches.Any(m => m.Assessment.DiagnosisKey is "gpu_driver_nvidia" or "gpu_driver_amd" or "gpu_driver_intel" or "overlay_or_av_hook");
        if (hasSpecificModuleMatch)
        {
            matches = matches
                .Select(m => m.Assessment.DiagnosisKey == "access_violation_game"
                    ? (30, m.Assessment with { Confidence = CrashConfidence.Possible })
                    : m)
                .ToList();
        }

        return matches
            .OrderByDescending(static m => m.Priority)
            .ThenByDescending(static m => m.Assessment.Confidence)
            .Select(static m => m.Assessment)
            .ToList();
    }

    private static List<CrashActionSuggestion> FilterActionsForGame(Game game, IReadOnlyList<CrashActionSuggestion> raw)
    {
        var list = new List<CrashActionSuggestion>();
        foreach (var act in raw)
        {
            if (act.Kind == CrashActionKind.VerifySteamFiles)
            {
                if (game.Platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(game.PlatformGameId))
                {
                    list.Add(act with { TargetUrlOrParam = $"steam://validate/{game.PlatformGameId.Trim()}" });
                }
                continue;
            }

            if (act.Kind == CrashActionKind.OpenOfficialLink)
            {
                // Safety rule: only official HTTPS links
                if (string.IsNullOrWhiteSpace(act.TargetUrlOrParam) ||
                    !act.TargetUrlOrParam.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            list.Add(act);
        }
        return list;
    }

    private static CrashReport CreateAndNormalizeReport(
        string gameId,
        DateTime occurredUtc,
        int? exitCode,
        CrashIncidentDetails details)
    {
        var primary = details.AllCauses.FirstOrDefault();
        string? faultingModule = null;
        if (!string.IsNullOrWhiteSpace(details.EventLogSummary))
        {
            // Keep faulting module from event hit if set
        }

        string? exceptionCode = null;
        if (exitCode.HasValue && IsKnownCrashExitCode(exitCode.Value))
        {
            exceptionCode = FormatHexCode(exitCode.Value);
        }

        // Extract faulting module / exception from EventLogSummary if available
        if (details.EventId.HasValue && details.EventLogSummary is not null)
        {
            var modMatch = System.Text.RegularExpressions.Regex.Match(details.EventLogSummary, @"Module=([^;]+)");
            if (modMatch.Success) faultingModule = modMatch.Groups[1].Value.Trim();
            var exMatch = System.Text.RegularExpressions.Regex.Match(details.EventLogSummary, @"Exception=(0x[0-9A-Fa-f]+)");
            if (exMatch.Success) exceptionCode = exMatch.Groups[1].Value.Trim().ToUpperInvariant();
        }

        return new CrashReport
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            OccurredAtUtc = occurredUtc.ToUniversalTime(),
            ExitCode = exitCode,
            FaultingModule = faultingModule,
            ExceptionCode = exceptionCode,
            DiagnosisKey = primary?.DiagnosisKey ?? "unknown_crash",
            Confidence = primary?.Confidence ?? CrashConfidence.Possible,
            DetailsJson = JsonSerializer.Serialize(details, JsonOptions)
        };
    }

    private static List<string> DetectMissingRuntimeDlls(
        string? bitnessHint,
        string? gameDir,
        string? faultingModule,
        string? exceptionHex)
    {
        var missing = new List<string>();
        bool shouldCheckDlls =
            string.Equals(exceptionHex, "0xC0000135", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exceptionHex, "0xC000007B", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(faultingModule) &&
             (faultingModule.Contains("vcruntime", StringComparison.OrdinalIgnoreCase) ||
              faultingModule.Contains("msvcp", StringComparison.OrdinalIgnoreCase) ||
              faultingModule.Contains("msvcr", StringComparison.OrdinalIgnoreCase) ||
              faultingModule.Contains("d3dx", StringComparison.OrdinalIgnoreCase) ||
              faultingModule.Contains("xinput", StringComparison.OrdinalIgnoreCase)));

        if (!shouldCheckDlls) return missing;

        var sysDir = string.Equals(bitnessHint, "32-bit (x86)", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64")
            : Environment.SystemDirectory;

        // Check specific faulting DLL if named, otherwise check core VC++ runtime DLLs
        var toCheck = new List<string>();
        if (!string.IsNullOrWhiteSpace(faultingModule) && faultingModule.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            toCheck.Add(faultingModule);
        }
        else
        {
            toCheck.AddRange(["vcruntime140.dll", "msvcp140.dll"]);
        }

        foreach (var dll in toCheck.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            bool inSys = !string.IsNullOrWhiteSpace(sysDir) && File.Exists(Path.Combine(sysDir, dll));
            bool inGame = !string.IsNullOrWhiteSpace(gameDir) && File.Exists(Path.Combine(gameDir, dll));
            if (!inSys && !inGame)
            {
                missing.Add(dll);
            }
        }

        return missing;
    }

    private static void InspectPeHeaderAndManifestReadOnly(
        string exePath,
        out string? bitnessHint,
        out bool requiresElevation)
    {
        bitnessHint = null;
        requiresElevation = false;

        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 64) return;

            var dos = new byte[64];
            if (fs.Read(dos, 0, 64) == 64 && dos[0] == (byte)'M' && dos[1] == (byte)'Z')
            {
                int peOffset = BitConverter.ToInt32(dos, 60);
                if (peOffset > 0 && peOffset + 6 <= fs.Length)
                {
                    fs.Seek(peOffset, SeekOrigin.Begin);
                    var peSig = new byte[6];
                    if (fs.Read(peSig, 0, 6) == 6 && peSig[0] == (byte)'P' && peSig[1] == (byte)'E' && peSig[2] == 0 && peSig[3] == 0)
                    {
                        ushort machine = BitConverter.ToUInt16(peSig, 4);
                        bitnessHint = machine switch
                        {
                            0x014C => "32-bit (x86)",
                            0x8664 => "64-bit (x64)",
                            0xAA64 => "ARM64",
                            _ => null
                        };
                    }
                }
            }

            // Check external side-by-side .manifest first
            var sidecarManifest = exePath + ".manifest";
            if (File.Exists(sidecarManifest))
            {
                var sidecarText = File.ReadAllText(sidecarManifest);
                if (sidecarText.Contains("requireAdministrator", StringComparison.OrdinalIgnoreCase))
                {
                    requiresElevation = true;
                    return;
                }
            }

            // Scan bounded tail/resource window (up to 2 MB) for embedded UTF-8 XML manifest requesting requireAdministrator
            long maxScan = Math.Min(fs.Length, 2L * 1024 * 1024);
            fs.Seek(Math.Max(0, fs.Length - maxScan), SeekOrigin.Begin);
            var buf = new byte[maxScan];
            int totalRead = 0;
            while (totalRead < buf.Length)
            {
                int n = fs.Read(buf, totalRead, buf.Length - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }

            var needle = Encoding.ASCII.GetBytes("requireAdministrator");
            if (IndexOfBytes(buf.AsSpan(0, totalRead), needle) >= 0)
            {
                requiresElevation = true;
            }
        }
        catch { }
    }

    private static int IndexOfBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return -1;
        return haystack.IndexOf(needle);
    }

    private static string FormatDiskSpace(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{Math.Max(1, bytes / 1024)} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.#} GB";
    }

    private static IReadOnlyList<CrashRuleDefinition> LoadEmbeddedRules()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("crash_rules.json", StringComparison.OrdinalIgnoreCase));
            if (resName is null) return Array.Empty<CrashRuleDefinition>();

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is null) return Array.Empty<CrashRuleDefinition>();

            var kb = JsonSerializer.Deserialize<CrashRulesDocument>(stream, JsonOptions);
            return kb?.Rules ?? (IReadOnlyList<CrashRuleDefinition>)Array.Empty<CrashRuleDefinition>();
        }
        catch
        {
            return Array.Empty<CrashRuleDefinition>();
        }
    }

    private sealed class CrashRulesDocument
    {
        public string Version { get; set; } = string.Empty;
        public List<CrashRuleDefinition> Rules { get; set; } = new();
    }

    private sealed class CrashRuleDefinition
    {
        public string Key { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Explanation { get; set; } = string.Empty;
        public CrashConfidence Confidence { get; set; } = CrashConfidence.Possible;
        public string? Condition { get; set; }
        public List<string>? ExceptionCodes { get; set; }
        public List<string>? ModulePatterns { get; set; }
        public List<int>? Win32Codes { get; set; }
        public List<int>? EventIds { get; set; }
        public List<CrashRuleAction>? Actions { get; set; }
    }

    private sealed class CrashRuleAction
    {
        public string Label { get; set; } = string.Empty;
        public CrashActionKind Kind { get; set; }
        public string? Target { get; set; }
        public string? Explanation { get; set; }
    }
}
