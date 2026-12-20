using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class BattleNetAndRockstarDiscoveryProvider : IDiscoveryProvider
{
    private static readonly string[] KnownBattleNetGameFolders =
    [
        "Hearthstone", "World of Warcraft", "Overwatch", "Diablo IV", "Diablo III",
        "Diablo II Resurrected", "StarCraft II", "StarCraft", "Heroes of the Storm", "Warcraft III"
    ];

    private static readonly HashSet<string> IgnoredLauncherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Battle.net", "Blizzard Battle.net", "Rockstar Games Launcher", "Rockstar Games Social Club",
        "Social Club", "Launcher"
    };

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;

    public string Name => "Battle.net & Rockstar";
    public string SourceName => "Battle.net / Rockstar";
    public int Priority => 70;

    public BattleNetAndRockstarDiscoveryProvider(IExecutableDetector executableDetector, IDiscoveryLogger? logger = null)
    {
        _executableDetector = executableDetector;
        _logger = logger;
    }

    public Task<IReadOnlyList<DiscoveredGame>> DiscoverAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredGame>>(() =>
        {
            var results = new List<DiscoveredGame>();
            if (!settings.EnableBattleNetRockstarScan) return results;

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryRegister(string title, string rawDir, GamePlatform platform, string source)
            {
                if (string.IsNullOrWhiteSpace(rawDir)) return;
                var dir = PathNormalizer.NormalizePath(rawDir);
                if (!Directory.Exists(dir)) return;

                var cleanTitle = PathNormalizer.CleanDisplayTitle(title);
                if (string.IsNullOrWhiteSpace(cleanTitle) || IgnoredLauncherNames.Contains(cleanTitle)) return;
                if (!seenDirs.Add(PathNormalizer.NormalizeKey(dir))) return;

                var candidates = _executableDetector.DetectCandidates(dir, cleanTitle).ToList();
                var topExe = candidates.FirstOrDefault()?.FullPath;
                if (string.IsNullOrWhiteSpace(topExe))
                {
                    _logger?.LogSkipped(Name, cleanTitle, $"No executable found in {dir}");
                    return;
                }

                var confidence = _executableDetector.EvaluateConfidence(candidates, out var reason);

                results.Add(new DiscoveredGame
                {
                    Title = cleanTitle,
                    Platform = platform,
                    SourceName = source,
                    DetectorName = Name,
                    SourcePriority = Priority,
                    InstallDirectory = dir,
                    PrimaryExecutablePath = topExe,
                    RecommendedLaunchMethod = LaunchMethod.DirectExecutable,
                    IsInstalled = true,
                    Candidates = candidates,
                    Confidence = confidence,
                    ReviewReason = reason
                });

                _logger?.LogFound(Name, cleanTitle, dir, topExe);
            }

            // 1. Rockstar Games registry keys (32-bit & 64-bit)
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var rockstar = baseKey.OpenSubKey(@"SOFTWARE\Rockstar Games", writable: false);
                    if (rockstar is not null)
                    {
                        foreach (var subName in rockstar.GetSubKeyNames())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (IgnoredLauncherNames.Contains(subName)) continue;
                            try
                            {
                                using var gameKey = rockstar.OpenSubKey(subName, writable: false);
                                var dir = (gameKey?.GetValue("InstallFolder") as string)
                                    ?? (gameKey?.GetValue("InstallFolderSteam") as string)
                                    ?? (gameKey?.GetValue("InstallFolderEpic") as string);
                                if (!string.IsNullOrWhiteSpace(dir))
                                {
                                    TryRegister(subName, dir, GamePlatform.Rockstar, "Rockstar");
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                // 2. Blizzard / Battle.net + Rockstar entries from Uninstall keys
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                    if (uninstall is not null)
                    {
                        foreach (var subName in uninstall.GetSubKeyNames())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                using var appKey = uninstall.OpenSubKey(subName, writable: false);
                                if (appKey is null) continue;
                                var pub = appKey.GetValue("Publisher") as string;
                                var name = appKey.GetValue("DisplayName") as string;
                                var dir = appKey.GetValue("InstallLocation") as string;

                                if (string.IsNullOrWhiteSpace(pub) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dir))
                                {
                                    continue;
                                }

                                if (pub.Contains("Blizzard", StringComparison.OrdinalIgnoreCase))
                                {
                                    TryRegister(name, dir, GamePlatform.BattleNet, "Battle.net");
                                }
                                else if (pub.Contains("Rockstar Games", StringComparison.OrdinalIgnoreCase))
                                {
                                    TryRegister(name, dir, GamePlatform.Rockstar, "Rockstar");
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            // 3. Default install folders across fixed drives
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    var root = drive.RootDirectory.FullName;

                    foreach (var pf in new[] { "Program Files (x86)", "Program Files" })
                    {
                        foreach (var bnetGame in KnownBattleNetGameFolders)
                        {
                            var candidate = Path.Combine(root, pf, bnetGame);
                            if (Directory.Exists(candidate))
                            {
                                TryRegister(bnetGame, candidate, GamePlatform.BattleNet, "Battle.net");
                            }
                        }

                        var rockstarBase = Path.Combine(root, pf, "Rockstar Games");
                        if (Directory.Exists(rockstarBase))
                        {
                            try
                            {
                                foreach (var sub in Directory.EnumerateDirectories(rockstarBase))
                                {
                                    var name = Path.GetFileName(sub);
                                    if (!string.IsNullOrWhiteSpace(name) && !IgnoredLauncherNames.Contains(name))
                                    {
                                        TryRegister(name, sub, GamePlatform.Rockstar, "Rockstar");
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            return results;
        }, cancellationToken);
    }
}
