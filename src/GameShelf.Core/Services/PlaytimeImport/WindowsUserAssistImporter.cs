using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Services.PlaytimeImport;

public sealed record RawUserAssistEntry(string GuidSubkey, string EncodedValueName, byte[] Data);

public sealed record ParsedUserAssistRecord(
    int RunCount,
    int FocusCount,
    long FocusTimeMilliseconds,
    DateTime? LastRunUtc);

/// <summary>
/// Read-only Windows Explorer UserAssist history reader (no admin rights; never touches Prefetch, SRUM, or ETW).
/// Reads HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{CEBFF5CD-...} and {F4E57C4B-...},
/// ROT13-decodes value names, resolves Known Folder GUIDs and .lnk shortcuts, parses the Windows 7+ 72-byte
/// binary struct defensively, and matches ONLY against games in the user's GameShelf library.
/// Always tagged as an Estimate.
/// </summary>
public sealed class WindowsUserAssistImporter
{
    public const string HonestyNotice = "Estimate based on Windows activity history. May be incomplete.";
    public const string ExeGuid = "{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}";
    public const string ShortcutGuid = "{F4E57C4B-2036-45F0-A9AB-443BCFE33D9F}";
    public const int ExpectedWin7StructSize = 72;

    private const long MaxPlausibleFocusMs = 100_000L * 3_600_000L; // 100,000 hours sanity guard

    private static readonly string[] UserAssistGuids = [ExeGuid, ShortcutGuid];

    private static readonly HashSet<string> GenericHelperExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "unins000.exe", "unins001.exe", "uninstall.exe", "setup.exe", "crashreporter.exe",
        "unitycrashhandler64.exe", "unitycrashhandler32.exe", "ue4prereqsetup_x64.exe",
        "vc_redist.x64.exe", "vc_redist.x86.exe", "dxsetup.exe", "dotnetfx.exe"
    };

    private static readonly Dictionary<Guid, Func<string>> KnownFolderFallbacks = new()
    {
        // ProgramFilesX86
        [new Guid("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E")] = () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        // ProgramFiles
        [new Guid("6D809377-6AF0-444B-8957-A3773F02200E")] = () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        // ProgramFilesCommon
        [new Guid("F7F1ED05-9F6D-47A2-AAAE-29D317C6F066")] = () => Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
        // ProgramFilesCommonX86
        [new Guid("DE974D24-D9C6-4D3E-BF91-F4455120B917")] = () => Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
        // ProgramFiles (alt)
        [new Guid("905E63B6-C1BF-494E-B29C-65B732D3D21A")] = () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        // System32
        [new Guid("1AC14E77-02E7-4E5D-B744-2EB1AE5198B7")] = () => Environment.GetFolderPath(Environment.SpecialFolder.System),
        // SystemX86
        [new Guid("D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27")] = () => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        // Windows
        [new Guid("F38BF404-1D43-42F2-9305-67DE0B28FC23")] = () => Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        // Desktop
        [new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")] = () => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        // PublicDesktop
        [new Guid("C4AA340D-F20F-4863-AFEF-F87EF2E6BA25")] = () => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        // Programs (Start Menu\Programs)
        [new Guid("A77F5D77-2E2B-44C3-A6A2-ABA601054A51")] = () => Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        // CommonPrograms (All Users Start Menu\Programs)
        [new Guid("0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8")] = () => Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        // StartMenu
        [new Guid("625B53C3-AB48-4EC1-BA1F-A1EF4146FC19")] = () => Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        // CommonStartMenu
        [new Guid("A4115719-D62E-491D-AA7C-E74B8BE3B067")] = () => Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
        // UserProfile
        [new Guid("5E6C858F-0E22-4760-9AFE-EA3317B67173")] = () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        // LocalAppData
        [new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091")] = () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        // RoamingAppData
        [new Guid("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D")] = () => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        // Documents
        [new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7")] = () => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        // Downloads
        [new Guid("374DE290-123F-4565-9164-39C4925E467B")] = () => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
    };

    private readonly Func<IReadOnlyList<RawUserAssistEntry>>? _rawEntryReader;
    private readonly Func<string, string?>? _shortcutTargetResolver;
    private readonly Func<Guid, string?>? _knownFolderResolver;
    private readonly IDiscoveryLogger? _logger;

    public WindowsUserAssistImporter(
        Func<IReadOnlyList<RawUserAssistEntry>>? rawEntryReader = null,
        Func<string, string?>? shortcutTargetResolver = null,
        Func<Guid, string?>? knownFolderResolver = null,
        IDiscoveryLogger? logger = null)
    {
        _rawEntryReader = rawEntryReader;
        _shortcutTargetResolver = shortcutTargetResolver;
        _knownFolderResolver = knownFolderResolver;
        _logger = logger;
    }

    public Task<PlaytimeSourceProbeResult> ProbeAsync(
        IReadOnlyList<Game> libraryGames,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ProbeInternal(libraryGames, cancellationToken), cancellationToken);
    }

    private PlaytimeSourceProbeResult ProbeInternal(IReadOnlyList<Game> libraryGames, CancellationToken cancellationToken)
    {
        try
        {
            var rawEntries = _rawEntryReader is not null
                ? _rawEntryReader()
                : ReadRegistryUserAssistEntries();

            if (rawEntries.Count == 0)
            {
                return new PlaytimeSourceProbeResult
                {
                    SourceKind = PlaytimeImportSourceKind.WindowsHistory,
                    DisplayName = "Windows history",
                    IsFound = false,
                    StatusText = "Not found",
                    DetailMessage = HonestyNotice,
                    IsEstimate = true
                };
            }

            // Build fast lookup structures strictly for games in the user's library
            var libraryIndex = BuildLibraryExeIndex(libraryGames);
            var bestByGameId = new Dictionary<string, (long Seconds, DateTime? LastRunUtc, string Reason)>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in rawEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryParseUserAssistBinary(raw.Data, out var parsed)) continue;

                long focusSeconds = parsed.FocusTimeMilliseconds / 1000L;
                if (focusSeconds <= 0) continue;

                var decoded = DecodeRot13(raw.EncodedValueName);
                if (string.IsNullOrWhiteSpace(decoded)) continue;

                var resolvedPath = ResolveKnownFolderPath(decoded, _knownFolderResolver);
                if (string.IsNullOrWhiteSpace(resolvedPath)) continue;

                string? targetExe = null;
                string matchKind = "Windows Explorer";

                if (resolvedPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    targetExe = ResolveShortcutToExe(resolvedPath);
                    matchKind = "Start menu / shortcut";
                }
                else if (resolvedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    targetExe = PathNormalizer.NormalizePath(resolvedPath);
                }

                if (string.IsNullOrWhiteSpace(targetExe)) continue;

                var matchedGame = MatchToLibraryGame(targetExe, libraryIndex);
                if (matchedGame is null) continue; // Strictly ignore everything outside the user's library

                // Use Math.Max across UserAssist GUIDs ({CEBFF5CD} and {F4E57C4B}) so launching a shortcut
                // that Windows logs in both buckets never double-counts focus time
                if (!bestByGameId.TryGetValue(matchedGame.Id, out var prev))
                {
                    bestByGameId[matchedGame.Id] = (focusSeconds, parsed.LastRunUtc, matchKind);
                }
                else
                {
                    long mergedSec = Math.Max(prev.Seconds, focusSeconds);
                    DateTime? mergedLast = prev.LastRunUtc.HasValue && parsed.LastRunUtc.HasValue
                        ? (parsed.LastRunUtc.Value > prev.LastRunUtc.Value ? parsed.LastRunUtc : prev.LastRunUtc)
                        : (parsed.LastRunUtc ?? prev.LastRunUtc);
                    bestByGameId[matchedGame.Id] = (mergedSec, mergedLast, prev.Reason);
                }
            }

            var matches = bestByGameId.Select(kv => new PlaytimeImportMatch(
                GameId: kv.Key,
                SourceKind: PlaytimeImportSourceKind.WindowsHistory,
                SourceLabel: "Estimate",
                SourcePlaytimeSeconds: kv.Value.Seconds,
                SourceLastPlayedUtc: kv.Value.LastRunUtc,
                IsEstimate: true,
                MatchReason: kv.Value.Reason)).ToList();

            _logger?.LogInfo("PlaytimeImport.WindowsHistory", $"Scanned {rawEntries.Count} UserAssist entries, matched {matches.Count} library game(s).");

            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.WindowsHistory,
                DisplayName = "Windows history",
                IsFound = true,
                StatusText = "Found",
                DetailMessage = HonestyNotice,
                IsEstimate = true,
                Matches = matches
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError("PlaytimeImport.WindowsHistory", "Failed reading Windows UserAssist history", ex);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.WindowsHistory,
                DisplayName = "Windows history",
                IsFound = false,
                StatusText = "Unavailable",
                DetailMessage = HonestyNotice,
                ErrorMessage = $"Couldn't read Windows activity history: {ex.Message}",
                IsEstimate = true
            };
        }
    }

    public static string DecodeRot13(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (c is >= 'A' and <= 'Z')
            {
                sb.Append((char)('A' + ((c - 'A' + 13) % 26)));
            }
            else if (c is >= 'a' and <= 'z')
            {
                sb.Append((char)('a' + ((c - 'a' + 13) % 26)));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static string EncodeRot13(string? input) => DecodeRot13(input);

    public static string ResolveKnownFolderPath(string decodedPath, Func<Guid, string?>? customResolver = null)
    {
        if (string.IsNullOrWhiteSpace(decodedPath)) return string.Empty;

        var trimmed = decodedPath.Trim();
        if (trimmed.StartsWith('{'))
        {
            int closeBrace = trimmed.IndexOf('}');
            if (closeBrace == 37) // "{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}"
            {
                var guidSpan = trimmed.Substring(1, 36);
                if (Guid.TryParse(guidSpan, out var folderGuid))
                {
                    string? baseFolder = ResolveGuidToFolder(folderGuid, customResolver);
                    if (!string.IsNullOrWhiteSpace(baseFolder))
                    {
                        var remainder = trimmed[(closeBrace + 1)..].TrimStart('\\', '/');
                        var combined = string.IsNullOrWhiteSpace(remainder)
                            ? baseFolder
                            : Path.Combine(baseFolder, remainder);
                        return PathNormalizer.NormalizePath(combined);
                    }
                }
            }
        }

        return PathNormalizer.NormalizePath(trimmed);
    }

    public static bool TryParseUserAssistBinary(byte[]? data, out ParsedUserAssistRecord record)
    {
        record = new ParsedUserAssistRecord(0, 0, 0, null);
        if (data is null || data.Length != ExpectedWin7StructSize)
        {
            return false;
        }

        int runCount = BitConverter.ToInt32(data, 4);
        int focusCount = BitConverter.ToInt32(data, 8);
        uint focusTimeMsRaw = BitConverter.ToUInt32(data, 12);
        long lastRunFileTime = BitConverter.ToInt64(data, 60);

        if (runCount < 0 || focusCount < 0)
        {
            return false;
        }

        long focusMs = (long)focusTimeMsRaw <= MaxPlausibleFocusMs ? focusTimeMsRaw : 0;

        DateTime? lastRunUtc = null;
        if (lastRunFileTime > 0)
        {
            try
            {
                var dt = DateTime.FromFileTimeUtc(lastRunFileTime);
                if (dt.Year is >= 1995 and <= 2100)
                {
                    lastRunUtc = dt;
                }
            }
            catch
            {
                lastRunUtc = null;
            }
        }

        record = new ParsedUserAssistRecord(runCount, focusCount, focusMs, lastRunUtc);
        return true;
    }

    private string? ResolveShortcutToExe(string lnkPath)
    {
        if (_shortcutTargetResolver is not null)
        {
            var resolved = _shortcutTargetResolver(lnkPath);
            return string.IsNullOrWhiteSpace(resolved) ? null : PathNormalizer.NormalizePath(resolved);
        }

        try
        {
            var info = ShortcutResolver.ResolveFile(lnkPath);
            return info?.ExecutablePath;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveGuidToFolder(Guid folderGuid, Func<Guid, string?>? customResolver)
    {
        if (customResolver is not null)
        {
            var custom = customResolver(folderGuid);
            if (!string.IsNullOrWhiteSpace(custom)) return custom;
        }

        // First try Win32 SHGetKnownFolderPath (works for every Windows Known Folder GUID)
        try
        {
            int hr = SHGetKnownFolderPath(ref folderGuid, 0, IntPtr.Zero, out IntPtr pPath);
            if (hr == 0 && pPath != IntPtr.Zero)
            {
                try
                {
                    var path = Marshal.PtrToStringUni(pPath);
                    if (!string.IsNullOrWhiteSpace(path)) return path;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pPath);
                }
            }
        }
        catch { }

        if (KnownFolderFallbacks.TryGetValue(folderGuid, out var fallbackFn))
        {
            var fb = fallbackFn();
            if (!string.IsNullOrWhiteSpace(fb)) return fb;
        }

        return null;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        ref Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    private static IReadOnlyList<RawUserAssistEntry> ReadRegistryUserAssistEntries()
    {
        var entries = new List<RawUserAssistEntry>();
        const string basePath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

        foreach (var guid in UserAssistGuids)
        {
            try
            {
                using var countKey = Registry.CurrentUser.OpenSubKey($@"{basePath}\{guid}\Count", writable: false);
                if (countKey is null) continue;

                foreach (var valueName in countKey.GetValueNames())
                {
                    if (string.IsNullOrWhiteSpace(valueName)) continue;
                    if (countKey.GetValue(valueName) is byte[] bytes && bytes.Length == ExpectedWin7StructSize)
                    {
                        entries.Add(new RawUserAssistEntry(guid, valueName, bytes));
                    }
                }
            }
            catch
            {
                // Best-effort read-only registry enumeration
            }
        }

        return entries;
    }

    private static LibraryExeIndex BuildLibraryExeIndex(IReadOnlyList<Game> libraryGames)
    {
        var byFullPath = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
        var byFolder = new List<LibraryGameFolderEntry>();

        foreach (var game in libraryGames)
        {
            var allowedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
            {
                var normExe = PathNormalizer.NormalizeKey(game.ExecutablePath);
                if (!string.IsNullOrEmpty(normExe))
                {
                    byFullPath.TryAdd(normExe, game);
                }

                var fileName = Path.GetFileName(game.ExecutablePath);
                if (!string.IsNullOrWhiteSpace(fileName) && !GenericHelperExeNames.Contains(fileName))
                {
                    allowedFileNames.Add(fileName);
                }
            }

            if (!string.IsNullOrWhiteSpace(game.CandidateExecutablesJson))
            {
                try
                {
                    var candidates = JsonSerializer.Deserialize<List<ExecutableCandidate>>(game.CandidateExecutablesJson);
                    if (candidates is not null)
                    {
                        foreach (var c in candidates)
                        {
                            if (string.IsNullOrWhiteSpace(c.FullPath)) continue;
                            var fileName = Path.GetFileName(c.FullPath);
                            if (string.IsNullOrWhiteSpace(fileName) || GenericHelperExeNames.Contains(fileName)) continue;

                            var normCand = PathNormalizer.NormalizeKey(c.FullPath);
                            if (!string.IsNullOrEmpty(normCand))
                            {
                                byFullPath.TryAdd(normCand, game);
                            }
                            allowedFileNames.Add(fileName);
                        }
                    }
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(game.InstallDirectory) && allowedFileNames.Count > 0)
            {
                byFolder.Add(new LibraryGameFolderEntry(game, PathNormalizer.NormalizePath(game.InstallDirectory), allowedFileNames));
            }
        }

        return new LibraryExeIndex(byFullPath, byFolder);
    }

    private static Game? MatchToLibraryGame(string normalizedExePath, LibraryExeIndex index)
    {
        // 1. Exact full EXE path match
        var normKey = PathNormalizer.NormalizeKey(normalizedExePath);
        if (!string.IsNullOrEmpty(normKey) && index.ByFullPath.TryGetValue(normKey, out var exact))
        {
            return exact;
        }

        // 2. EXE filename inside a library game's install folder
        var fileName = Path.GetFileName(normalizedExePath);
        if (string.IsNullOrWhiteSpace(fileName) || GenericHelperExeNames.Contains(fileName))
        {
            return null;
        }

        Game? folderMatch = null;
        foreach (var entry in index.ByFolder)
        {
            if (entry.AllowedFileNames.Contains(fileName) &&
                PathNormalizer.IsSubPathOf(normalizedExePath, entry.InstallDirectory))
            {
                if (folderMatch is not null && !string.Equals(folderMatch.Id, entry.Game.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return null; // Ambiguous
                }
                folderMatch = entry.Game;
            }
        }

        return folderMatch;
    }

    private sealed record LibraryGameFolderEntry(Game Game, string InstallDirectory, HashSet<string> AllowedFileNames);
    private sealed record LibraryExeIndex(Dictionary<string, Game> ByFullPath, List<LibraryGameFolderEntry> ByFolder);
}
