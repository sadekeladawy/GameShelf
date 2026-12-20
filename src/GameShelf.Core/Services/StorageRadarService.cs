using System.Diagnostics;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using Microsoft.Win32;

namespace GameShelf.Core.Services;

/// <summary>
/// On-demand Storage Radar & Safe Space Advisor.
/// - NEVER scans disk sizes at app startup; uses cached SQLite totals until the user explicitly scans.
/// - Streams file enumeration (skipping reparse points/symlinks & inaccessible files) with cancellation & progress.
/// - Strictly non-destructive: never deletes game folders; only opens install folders, launches official
///   uninstallers, or marks games as Archived.
/// </summary>
public sealed class StorageRadarService : IStorageRadarService
{
    public const int UntouchedDaysThreshold = 90;
    public const long MinSpaceSaverBytes = 1024L * 1024L * 1024L; // 1 GB

    private readonly IGameRepository _repository;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<ProcessStartInfo, Process?> _processStarter;
    private readonly Func<IReadOnlyList<(string Root, string Label, long TotalBytes, long FreeBytes)>> _driveProvider;

    public StorageRadarService(
        IGameRepository repository,
        Func<DateTime>? utcNowProvider = null,
        Func<ProcessStartInfo, Process?>? processStarter = null,
        Func<IReadOnlyList<(string Root, string Label, long TotalBytes, long FreeBytes)>>? driveProvider = null)
    {
        _repository = repository;
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        _processStarter = processStarter ?? Process.Start;
        _driveProvider = driveProvider ?? ReadSystemDrives;
    }

    public Task<StorageRadarReport> BuildCachedReportAsync(IReadOnlyList<Game> games, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(BuildReport(games, _utcNow()));
    }

    public async Task<StorageRadarReport> ScanInstalledGamesAsync(
        IReadOnlyList<Game> games,
        IProgress<(int Completed, int Total, string CurrentGameTitle)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targets = games
            .Where(static g => g.IsInstalled && !g.IsArchived && !string.IsNullOrWhiteSpace(g.InstallDirectory))
            .ToList();

        int completed = 0;
        int total = targets.Count;
        var updatedList = games.Select(static g => g.Clone()).ToList();
        var byId = updatedList.ToDictionary(static g => g.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var game in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((completed, total, game.Title));

            long bytes = await Task.Run(() => CalculateDirectoryBytesStreaming(game.InstallDirectory, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            var scannedUtc = _utcNow();

            await _repository.SetGameInstalledSizeAsync(game.Id, bytes, scannedUtc, cancellationToken).ConfigureAwait(false);
            if (byId.TryGetValue(game.Id, out var cloned))
            {
                cloned.InstalledSizeBytes = bytes;
                cloned.SizeScannedUtc = scannedUtc;
            }

            completed++;
            progress?.Report((completed, total, game.Title));
        }

        return BuildReport(updatedList, _utcNow());
    }

    /// <summary>
    /// Streams directory size cleanly without buffering file lists in RAM, skipping symlinks/reparse points.
    /// </summary>
    public static long CalculateDirectoryBytesStreaming(string? directoryPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return 0;
        }

        long total = 0;
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            var rootInfo = new DirectoryInfo(directoryPath);
            foreach (var file in rootInfo.EnumerateFiles("*", opts))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    total += file.Length;
                }
                catch
                {
                    // Skip transient or unreadable files safely
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Non-fatal IO error
        }

        return total;
    }

    public bool LaunchOfficialUninstaller(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);

        // 1. Steam games: official steam://uninstall/<appid> URI
        if (game.Platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(game.PlatformGameId))
        {
            try
            {
                _ = _processStarter(new ProcessStartInfo
                {
                    FileName = $"steam://uninstall/{game.PlatformGameId.Trim()}",
                    UseShellExecute = true
                });
                return true;
            }
            catch { }
        }

        // 2. Check Windows Uninstall Registry read-only for a matching official uninstaller string
        var uninstallCmd = FindRegistryUninstallCommand(game);
        if (!string.IsNullOrWhiteSpace(uninstallCmd))
        {
            try
            {
                var (exe, args) = SplitCommandLine(uninstallCmd);
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    _ = _processStarter(new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = args ?? string.Empty,
                        UseShellExecute = true
                    });
                    return true;
                }
            }
            catch { }
        }

        // 3. Safe fallback: Windows Settings -> Installed Apps (never deletes anything automatically)
        try
        {
            _ = _processStarter(new ProcessStartInfo
            {
                FileName = "ms-settings:appsfeatures",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private StorageRadarReport BuildReport(IReadOnlyList<Game> games, DateTime utcNow)
    {
        var installed = games.Where(static g => g.IsInstalled && !g.IsArchived).ToList();
        var rows = new List<GameStorageRow>(installed.Count);

        var bytesByDrive = new Dictionary<string, (long Bytes, int Count)>(StringComparer.OrdinalIgnoreCase);
        long totalLibraryBytes = 0;
        int scanned = 0;
        int unscanned = 0;

        foreach (var g in installed)
        {
            string driveRoot = ExtractDriveRoot(g.InstallDirectory, g.ExecutablePath);
            long size = g.InstalledSizeBytes ?? 0;
            if (g.InstalledSizeBytes.HasValue)
            {
                scanned++;
                totalLibraryBytes += size;
            }
            else
            {
                unscanned++;
            }

            if (!string.IsNullOrWhiteSpace(driveRoot))
            {
                bytesByDrive.TryGetValue(driveRoot, out var prev);
                bytesByDrive[driveRoot] = (prev.Bytes + size, prev.Count + 1);
            }

            var (isCandidate, reason) = EvaluateSpaceSaver(g, size, utcNow);
            rows.Add(new GameStorageRow(
                GameId: g.Id,
                Title: g.Title,
                DriveRoot: driveRoot,
                InstallDirectory: g.InstallDirectory,
                CoverImagePath: g.CoverImagePath,
                SizeBytes: size,
                SizeScannedUtc: g.SizeScannedUtc,
                LastPlayedUtc: g.LastPlayedUtc,
                CompletionStatus: g.CompletionStatus,
                IsArchived: g.IsArchived,
                IsSpaceSaverCandidate: isCandidate,
                SpaceSaverReason: reason));
        }

        rows.Sort((a, b) =>
        {
            int cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
        });

        // Build per-drive footprint info for drives that hold games
        var systemDrives = _driveProvider();
        var driveInfos = new List<DriveFootprintInfo>();
        foreach (var (root, label, totalBytes, freeBytes) in systemDrives)
        {
            if (!bytesByDrive.TryGetValue(root, out var lib)) continue;
            long safeTotal = Math.Max(1, totalBytes);
            long usedBytes = Math.Max(0, totalBytes - freeBytes);
            driveInfos.Add(new DriveFootprintInfo(
                DriveRoot: root,
                VolumeLabel: string.IsNullOrWhiteSpace(label) ? "Local Disk" : label,
                TotalBytes: totalBytes,
                FreeBytes: freeBytes,
                UsedBytes: usedBytes,
                GameShelfBytes: lib.Bytes,
                InstalledGameCount: lib.Count,
                UsedFraction: Math.Clamp((double)usedBytes / safeTotal, 0.0, 1.0),
                GameShelfFraction: Math.Clamp((double)lib.Bytes / safeTotal, 0.0, 1.0)));
        }

        // Also include any virtual/test drive roots not returned by DriveInfo
        foreach (var kv in bytesByDrive)
        {
            if (driveInfos.Any(d => string.Equals(d.DriveRoot, kv.Key, StringComparison.OrdinalIgnoreCase))) continue;
            driveInfos.Add(new DriveFootprintInfo(
                DriveRoot: kv.Key,
                VolumeLabel: "Drive",
                TotalBytes: Math.Max(kv.Value.Bytes, 1),
                FreeBytes: 0,
                UsedBytes: kv.Value.Bytes,
                GameShelfBytes: kv.Value.Bytes,
                InstalledGameCount: kv.Value.Count,
                UsedFraction: 1.0,
                GameShelfFraction: 1.0));
        }

        driveInfos.Sort((a, b) => string.Compare(a.DriveRoot, b.DriveRoot, StringComparison.OrdinalIgnoreCase));

        var candidates = rows.Where(static r => r.IsSpaceSaverCandidate && r.SizeBytes > 0).ToList();
        StorageSpaceInsight? insight = null;
        if (candidates.Count > 0)
        {
            long reclaimBytes = candidates.Sum(static c => c.SizeBytes);
            string sizeLabel = FormatGigabytes(reclaimBytes);
            int beatenCount = candidates.Count(static c => c.CompletionStatus is CompletionStatus.Beaten or CompletionStatus.Dropped);
            string headline = beatenCount == candidates.Count
                ? $"{candidates.Count} {(candidates.Count == 1 ? "beaten/dropped game" : "beaten/dropped games")} using {sizeLabel}"
                : $"{candidates.Count} {(candidates.Count == 1 ? "game" : "games")} ({sizeLabel}) beaten or untouched for {UntouchedDaysThreshold}+ days";
            string detail = "Archive to keep playtime, notes, and Save Vault snapshots intact while freeing space via the official uninstaller.";
            insight = new StorageSpaceInsight(candidates.Count, reclaimBytes, headline, detail);
        }

        return new StorageRadarReport(driveInfos, rows, insight, totalLibraryBytes, scanned, unscanned);
    }

    private static (bool IsCandidate, string? Reason) EvaluateSpaceSaver(Game game, long sizeBytes, DateTime utcNow)
    {
        if (sizeBytes < MinSpaceSaverBytes) return (false, null);

        if (game.CompletionStatus == CompletionStatus.Beaten)
        {
            return (true, $"Beaten · {FormatGigabytes(sizeBytes)}");
        }
        if (game.CompletionStatus == CompletionStatus.Completed100)
        {
            return (true, $"100% completed · {FormatGigabytes(sizeBytes)}");
        }
        if (game.CompletionStatus == CompletionStatus.Dropped)
        {
            return (true, $"Dropped · {FormatGigabytes(sizeBytes)}");
        }

        var referenceDate = game.LastPlayedUtc ?? game.AddedUtc;
        int untouchedDays = (int)Math.Floor((utcNow - referenceDate).TotalDays);
        if (untouchedDays >= UntouchedDaysThreshold)
        {
            return (true, $"Untouched for {untouchedDays} days");
        }

        return (false, null);
    }

    public static string FormatGigabytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 100) return $"{gb:0} GB";
        if (gb >= 1.0) return $"{gb:0.0} GB";
        double mb = bytes / (1024.0 * 1024.0);
        return $"{mb:0} MB";
    }

    private static string ExtractDriveRoot(string? installDir, string? exePath)
    {
        var candidate = !string.IsNullOrWhiteSpace(installDir) ? installDir : exePath;
        if (string.IsNullOrWhiteSpace(candidate)) return string.Empty;
        try
        {
            var root = Path.GetPathRoot(candidate);
            return string.IsNullOrWhiteSpace(root) ? string.Empty : root.ToUpperInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static IReadOnlyList<(string Root, string Label, long TotalBytes, long FreeBytes)> ReadSystemDrives()
    {
        var list = new List<(string, string, long, long)>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    list.Add((d.Name.ToUpperInvariant(), d.VolumeLabel, d.TotalSize, d.AvailableFreeSpace));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static string? FindRegistryUninstallCommand(Game game)
    {
        if (string.IsNullOrWhiteSpace(game.InstallDirectory) && string.IsNullOrWhiteSpace(game.Title))
        {
            return null;
        }

        string normInstall = (game.InstallDirectory ?? string.Empty).TrimEnd('\\', '/');
        var roots = new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, subPath) in roots)
        {
            try
            {
                using var baseKey = hive.OpenSubKey(subPath, writable: false);
                if (baseKey is null) continue;
                foreach (var name in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = baseKey.OpenSubKey(name, writable: false);
                        if (sub is null) continue;
                        var uninstall = sub.GetValue("UninstallString") as string;
                        if (string.IsNullOrWhiteSpace(uninstall)) continue;

                        var loc = (sub.GetValue("InstallLocation") as string)?.TrimEnd('\\', '/');
                        var disp = sub.GetValue("DisplayName") as string;

                        bool matchByPath = !string.IsNullOrWhiteSpace(normInstall) &&
                                           !string.IsNullOrWhiteSpace(loc) &&
                                           string.Equals(normInstall, loc, StringComparison.OrdinalIgnoreCase);
                        bool matchByTitle = !string.IsNullOrWhiteSpace(disp) &&
                                            string.Equals(disp.Trim(), game.Title.Trim(), StringComparison.OrdinalIgnoreCase);

                        if (matchByPath || matchByTitle)
                        {
                            return uninstall;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        return null;
    }

    private static (string Exe, string? Args) SplitCommandLine(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
            {
                string exe = trimmed[1..endQuote];
                string args = trimmed[(endQuote + 1)..].Trim();
                return (exe, args);
            }
        }

        int space = trimmed.IndexOf(' ');
        if (space > 0 && !File.Exists(trimmed))
        {
            return (trimmed[..space], trimmed[(space + 1)..].Trim());
        }

        return (trimmed, null);
    }
}
