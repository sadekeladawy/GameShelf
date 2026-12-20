using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.App.Services;

/// <summary>
/// Read-only Windows Application Event Log inspector using EventLogReader with a strict XPath
/// time-window and EventID filter (1000 Application Error, 1001 WER, 1002 Application Hang, 1026 .NET Runtime).
/// Never reads the full log and never modifies system state.
/// </summary>
public sealed partial class WindowsEventLogCrashReader : ICrashEventLogReader
{
    private const int MaxEventsToInspect = 25;

    [GeneratedRegex(@"0x[0-9a-fA-F]{8}", RegexOptions.CultureInvariant)]
    private static partial Regex HexCodeRegex();

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public CrashEventLogHit? QueryApplicationCrash(
        string executableFileName,
        DateTime windowStartUtc,
        DateTime windowEndUtc)
    {
        if (string.IsNullOrWhiteSpace(executableFileName)) return null;

        try
        {
            var startIso = windowStartUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var endIso = windowEndUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

            string xpath =
                $"*[System[(EventID=1000 or EventID=1001 or EventID=1002 or EventID=1026) and " +
                $"TimeCreated[@SystemTime>='{startIso}' and @SystemTime<='{endIso}']]]";

            var query = new EventLogQuery("Application", PathType.LogName, xpath)
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            int checkedCount = 0;
            var targetExe = Path.GetFileName(executableFileName);

            while (checkedCount < MaxEventsToInspect)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                checkedCount++;

                var hit = TryParseMatchingRecord(record, targetExe);
                if (hit is not null)
                {
                    return hit;
                }
            }
        }
        catch
        {
            // Never crash or throw if Event Log service is unavailable or restricted
        }

        return null;
    }

    private static CrashEventLogHit? TryParseMatchingRecord(EventRecord record, string targetExeName)
    {
        var props = record.Properties?
            .Select(static p => p.Value?.ToString() ?? string.Empty)
            .ToList() ?? new List<string>();

        string desc = string.Empty;
        try { desc = record.FormatDescription() ?? string.Empty; } catch { }

        bool mentionsExe =
            props.Any(p => p.Contains(targetExeName, StringComparison.OrdinalIgnoreCase)) ||
            desc.Contains(targetExeName, StringComparison.OrdinalIgnoreCase);

        if (!mentionsExe) return null;

        int eventId = record.Id;
        string provider = record.ProviderName ?? "Application";
        var createdUtc = (record.TimeCreated ?? DateTime.UtcNow).ToUniversalTime();

        string? faultingAppPath = null;
        string? faultingModule = null;
        string? exceptionHex = null;

        if (eventId == 1000 && props.Count >= 7)
        {
            // Event 1000 (Application Error) standard property slots:
            // [0]=AppName, [3]=ModuleName, [6]=ExceptionCode, [10]=FaultingAppPath
            faultingModule = NormalizeToken(props[3]);
            exceptionHex = NormalizeHex(props[6]);
            if (props.Count > 10) faultingAppPath = NormalizeToken(props[10]);
            faultingAppPath ??= NormalizeToken(props[0]);
        }
        else if (eventId == 1002 && props.Count >= 1)
        {
            // Event 1002 (Application Hang)
            faultingAppPath = NormalizeToken(props[0]);
            faultingModule = "Application Hang";
        }
        else if (eventId == 1026)
        {
            // .NET Runtime unhandled exception
            faultingAppPath = targetExeName;
            exceptionHex = "0xE0434352";
            faultingModule = ".NET Runtime";
        }
        else
        {
            // Event 1001 (Windows Error Reporting) or fallback text parsing
            var hex = HexCodeRegex().Match(desc);
            if (hex.Success) exceptionHex = hex.Value.ToUpperInvariant();
            faultingAppPath = props.FirstOrDefault(p => p.Contains(targetExeName, StringComparison.OrdinalIgnoreCase));
        }

        if (string.IsNullOrWhiteSpace(exceptionHex))
        {
            var hex = HexCodeRegex().Match(desc);
            if (hex.Success) exceptionHex = hex.Value.ToUpperInvariant();
        }

        string rawSummary = $"EventID={eventId}; Provider={provider}; Module={faultingModule ?? "unknown"}; Exception={exceptionHex ?? "none"}";
        return new CrashEventLogHit(eventId, provider, createdUtc, faultingAppPath, faultingModule, exceptionHex, rawSummary);
    }

    private static string? NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return string.Equals(trimmed, "unknown", StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    private static string? NormalizeHex(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return trimmed.ToUpperInvariant();
        if (trimmed.Length == 8 && uint.TryParse(trimmed, System.Globalization.NumberStyles.HexNumber, null, out uint val))
            return $"0x{val:X8}";
        return trimmed;
    }
}
