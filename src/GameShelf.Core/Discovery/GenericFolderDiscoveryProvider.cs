using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Discovery;

public sealed class GenericFolderDiscoveryProvider : IDiscoveryProvider
{
    private static readonly string[] CommonGameContainerNames =
    [
        "Games", "SteamLibrary", "Epic Games", "GOG Games", "Origin Games",
        "EA Games", "Ubisoft", "Riot Games", "XboxGames"
    ];

    private static readonly string[] ProgramFilesContainerNames =
    [
        "Program Files", "Program Files (x86)"
    ];

    private static readonly HashSet<string> BuiltInExcludedFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "windows.old", "windows.old.000", "$windows.~bt", "$recycle.bin",
        "system volume information", "recovery", "perflogs", "programdata", "appdata",
        "temp", "tmp", "cache", "caches", "logs", "node_modules", ".git", ".svn", ".hg",
        ".vs", ".vscode", ".idea", "obj", "packages", "__pycache__", "windowsapps",
        "modifiablewindowsapps", "wpsystem", "common files", "windows defender",
        "windows defender advanced threat protection", "windows mail", "windows media player",
        "windows nt", "windows photo viewer", "windowspowershell", "internet explorer",
        "microsoft", "microsoft office", "microsoft office 15", "microsoft onedrive",
        "microsoft.net", "microsoft gameinput", "dotnet", "nvidia", "nvidia corporation",
        "amd", "intel", "drivers", "_commonredist", "redist", "installers", "downloads_temp",
        "braveSoftware", "google", "mozilla", "adobe", "7-zip", "winrar", "videolan", "git",
        "teamviewer", "anydesk", "rainmeter", "wondershare", "softdeluxe", "jam software",
        "locktime software", "logitech", "lghub", "logi", "handbrake", "huiontablet",
        "crystaldiskinfo", "hard disk sentinel", "display driver uninstaller", "codeblocks",
        "msi afterburner", "rivatuner statistics server", "redragon k689-rgb", "stopupdates10",
        "zerotier", "pasco scientific", "gamesir connect", "seed4.me vpn", "magpie",
        "ldplayer9box", "ldplayer", "android", "msys64", "difx", "steam", "epic games launcher",
        "gog galaxy", "ubisoft game launcher", "ea desktop", "ea", "electronic arts",
        "riot vanguard", "easyanticheat_eos", "xboxservice", "gameshelf", "discord",
        "free download manager", "esd", "ghost toolbox", "users",
        "epic online services", "directxredist", "gameinputredist", "launcher"
    };

    private static readonly HashSet<string> EngineSubdirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "binaries", "bin", "bin64", "bin32", "x64", "x86", "win64", "win32",
        "engine", "content", "data", "assets", "resources", "game", "release",
        "shipping", "windows", "windowsnoeditor", "system", "system64", "retail",
        "client", "app", "application"
    };

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;
    private readonly bool _disableFixedDriveAutoRoots;

    public string Name => "Folder Scan";
    public string SourceName => "Folder scan";
    public int Priority => 100;

    public GenericFolderDiscoveryProvider(
        IExecutableDetector executableDetector,
        IDiscoveryLogger? logger = null,
        bool disableFixedDriveAutoRoots = false)
    {
        _executableDetector = executableDetector;
        _logger = logger;
        _disableFixedDriveAutoRoots = disableFixedDriveAutoRoots;
    }

    public IReadOnlyList<WatchTarget> GetWatchTargets(AppSettings settings)
    {
        if (!settings.EnableGenericFolderScan) return Array.Empty<WatchTarget>();

        var targets = new List<WatchTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddWatch(string path)
        {
            var norm = PathNormalizer.NormalizePath(path);
            if (!string.IsNullOrWhiteSpace(norm) && !IsDriveRoot(norm) && Directory.Exists(norm) && seen.Add(norm))
            {
                targets.Add(new WatchTarget(norm, "*", Name, WatchDirectoriesOnly: true));
            }
        }

        foreach (var custom in settings.ScanDirectories)
        {
            TryAddWatch(custom);
        }

        if (!_disableFixedDriveAutoRoots)
        {
            foreach (var root in DiscoverAutoGameLibraryRoots(settings.ExcludedDirectories))
            {
                // Watch dedicated game library roots (not Program Files which churns with non-game updates)
                var leaf = Path.GetFileName(root);
                if (leaf is not null && !ProgramFilesContainerNames.Contains(leaf, StringComparer.OrdinalIgnoreCase))
                {
                    TryAddWatch(root);
                }
            }
        }

        return targets;
    }

    public Task<IReadOnlyList<DiscoveredGame>> DiscoverAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredGame>>(() =>
        {
            var results = new List<DiscoveredGame>();
            if (!settings.EnableGenericFolderScan) return results;

            var excludedNormalized = settings.ExcludedDirectories
                .Select(PathNormalizer.NormalizePath)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            var candidateFolders = new List<(string FolderPath, bool RequireStrongIndicators)>();
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string path, bool requireStrongIndicators)
            {
                var norm = PathNormalizer.NormalizePath(path);
                if (string.IsNullOrWhiteSpace(norm) || IsDriveRoot(norm) || !Directory.Exists(norm)) return;
                if (IsExcludedDirectory(norm, excludedNormalized)) return;
                if (seenDirs.Add(norm))
                {
                    candidateFolders.Add((norm, requireStrongIndicators));
                }
            }

            // 1. User-configured custom scan folders (depth 1-2, relaxed threshold since user chose them)
            foreach (var rawRoot in settings.ScanDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var root = PathNormalizer.NormalizePath(rawRoot);
                if (string.IsNullOrWhiteSpace(root) || IsDriveRoot(root) || !Directory.Exists(root)) continue;
                if (IsExcludedDirectory(root, excludedNormalized)) continue;

                CollectChildrenFromContainer(root, excludedNormalized, requireStrongIndicators: false, AddCandidate, cancellationToken);
            }

            // 2. Automatic fixed-drive discovery (depth 2-3 inside common game roots, Program Files, *game* folders,
            //    and top-level game-signature folders on secondary drives)
            if (!_disableFixedDriveAutoRoots)
            {
                var autoRoots = DiscoverAutoGameLibraryRoots(excludedNormalized);
                _logger?.LogInfo(Name, $"Auto-discovered {autoRoots.Count} fixed-drive container(s): {string.Join(", ", autoRoots)}");

                foreach (var root in autoRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var leaf = Path.GetFileName(root) ?? string.Empty;
                    bool isProgramFiles = ProgramFilesContainerNames.Contains(leaf, StringComparer.OrdinalIgnoreCase);

                    // SteamLibrary -> inspect steamapps\common
                    if (leaf.Equals("SteamLibrary", StringComparison.OrdinalIgnoreCase))
                    {
                        var common = Path.Combine(root, "steamapps", "common");
                        if (Directory.Exists(common))
                        {
                            CollectChildrenFromContainer(common, excludedNormalized, requireStrongIndicators: false, AddCandidate, cancellationToken);
                        }
                        continue;
                    }

                    CollectChildrenFromContainer(root, excludedNormalized, requireStrongIndicators: isProgramFiles, AddCandidate, cancellationToken);
                }

                // Also check top-level folders on non-system fixed drives (e.g. D:\Fortnite, D:\Uncharted, D:\Lethal Company1)
                // STRICTLY requiring strong game engine signatures so non-game folders are never added!
                var osDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
                try
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        var driveRoot = drive.RootDirectory.FullName;
                        if (string.Equals(driveRoot, osDrive, StringComparison.OrdinalIgnoreCase)) continue;

                        IEnumerable<string> topDirs;
                        try { topDirs = Directory.EnumerateDirectories(driveRoot); }
                        catch { continue; }

                        foreach (var dir in topDirs)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var norm = PathNormalizer.NormalizePath(dir);
                            if (IsExcludedDirectory(norm, excludedNormalized)) continue;
                            if (seenDirs.Contains(norm)) continue;

                            if (_executableDetector.HasStrongGameIndicators(norm))
                            {
                                AddCandidate(norm, requireStrongIndicators: true);
                            }
                        }
                    }
                }
                catch { }
            }

            int processed = 0;
            int total = candidateFolders.Count;

            foreach (var (folder, requireStrongIndicators) in candidateFolders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                var folderName = Path.GetFileName(folder) ?? folder;
                progress?.Report(new ScanProgress
                {
                    Stage = "Folder Scan",
                    CurrentItem = folderName,
                    ProcessedCount = processed,
                    TotalCount = total,
                    FoundCount = results.Count
                });

                var discovered = InspectCandidateFolder(
                    folder,
                    excludedNormalized,
                    allowOneCategoryNest: true,
                    requireStrongIndicators,
                    cancellationToken);

                results.AddRange(discovered);
            }

            return results;
        }, cancellationToken);
    }

    private void CollectChildrenFromContainer(
        string containerRoot,
        List<string> excludedNormalized,
        bool requireStrongIndicators,
        Action<string, bool> addCandidate,
        CancellationToken cancellationToken)
    {
        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateDirectories(containerRoot);
        }
        catch (Exception ex)
        {
            _logger?.LogError(Name, $"Access denied enumerating {containerRoot}", ex);
            return;
        }

        bool anyChildDirs = false;
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            anyChildDirs = true;
            var normChild = PathNormalizer.NormalizePath(child);
            if (IsExcludedDirectory(normChild, excludedNormalized)) continue;

            // Inside Program Files, skip known non-game software dirs immediately
            var leaf = Path.GetFileName(normChild) ?? string.Empty;
            if (requireStrongIndicators && BuiltInExcludedFolderNames.Contains(leaf)) continue;

            addCandidate(normChild, requireStrongIndicators);
        }

        if (!anyChildDirs && !requireStrongIndicators)
        {
            try
            {
                if (Directory.EnumerateFiles(containerRoot, "*.exe", SearchOption.TopDirectoryOnly).Any())
                {
                    addCandidate(containerRoot, false);
                }
            }
            catch { }
        }
    }

    private List<string> DiscoverAutoGameLibraryRoots(List<string> excludedNormalized)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string path)
        {
            var norm = PathNormalizer.NormalizePath(path);
            if (string.IsNullOrWhiteSpace(norm) || !Directory.Exists(norm)) return;
            if (IsExcludedDirectory(norm, excludedNormalized)) return;
            if (seen.Add(norm)) roots.Add(norm);
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var driveRoot = drive.RootDirectory.FullName;

                foreach (var name in CommonGameContainerNames)
                {
                    TryAdd(Path.Combine(driveRoot, name));
                }

                foreach (var pf in ProgramFilesContainerNames)
                {
                    var pfPath = Path.Combine(driveRoot, pf);
                    if (Directory.Exists(pfPath))
                    {
                        TryAdd(pfPath);
                    }
                }

                // Any top-level folder whose name contains "game" (case-insensitive), excluding source code repos
                try
                {
                    foreach (var topDir in Directory.EnumerateDirectories(driveRoot))
                    {
                        var leaf = Path.GetFileName(topDir);
                        if (string.IsNullOrWhiteSpace(leaf)) continue;
                        if (leaf.Contains("game", StringComparison.OrdinalIgnoreCase) && !LooksLikeCodeRepository(topDir))
                        {
                            TryAdd(topDir);
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return roots;
    }

    private List<DiscoveredGame> InspectCandidateFolder(
        string folder,
        List<string> excludedNormalized,
        bool allowOneCategoryNest,
        bool requireStrongIndicators,
        CancellationToken cancellationToken)
    {
        var found = new List<DiscoveredGame>();
        var folderName = Path.GetFileName(folder) ?? string.Empty;

        if (LooksLikeCodeRepository(folder))
        {
            _logger?.LogSkipped(Name, folder, "Source code / development repository");
            return found;
        }

        // Detect 1-level category/publisher grouping folders (e.g. D:\Games\Indie\Celeste, Program Files (x86)\DODI-Repacks\Game)
        if (allowOneCategoryNest && LooksLikeCategoryContainer(folder))
        {
            IEnumerable<string> nestedDirs;
            try
            {
                nestedDirs = Directory.EnumerateDirectories(folder);
            }
            catch
            {
                return found;
            }

            foreach (var sub in nestedDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var normSub = PathNormalizer.NormalizePath(sub);
                if (IsExcludedDirectory(normSub, excludedNormalized)) continue;

                found.AddRange(InspectCandidateFolder(
                    normSub,
                    excludedNormalized,
                    allowOneCategoryNest: false,
                    requireStrongIndicators,
                    cancellationToken));
            }

            if (found.Count > 0)
            {
                return found;
            }
        }

        var cleanTitle = CleanGameTitle(folderName);
        var candidates = _executableDetector.DetectCandidates(folder, cleanTitle);

        if (candidates.Count == 0)
        {
            return found;
        }

        var top = candidates[0];
        if (top.IsLikelyLauncherOrUtility && top.Score <= 0)
        {
            _logger?.LogSkipped(Name, folder, $"Top executable '{top.FileName}' is a utility/launcher (score={top.Score})");
            return found;
        }

        if (requireStrongIndicators && !_executableDetector.HasStrongGameIndicators(folder))
        {
            _logger?.LogSkipped(Name, folder, "No strong game indicators in system/shared container");
            return found;
        }

        var confidence = _executableDetector.EvaluateConfidence(candidates, out var reviewReason);
        var platform = InferPlatformFromPath(folder);

        var title = cleanTitle;
        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(top.ProductName))
        {
            title = CleanGameTitle(top.ProductName);
        }

        found.Add(new DiscoveredGame
        {
            Title = title,
            Platform = platform,
            SourceName = SourceName,
            DetectorName = Name,
            SourcePriority = Priority,
            InstallDirectory = folder,
            PrimaryExecutablePath = top.FullPath,
            RecommendedLaunchMethod = LaunchMethod.DirectExecutable,
            IsInstalled = true,
            Candidates = candidates.ToList(),
            Confidence = confidence,
            ReviewReason = reviewReason
        });

        _logger?.LogFound(Name, title, folder, top.FullPath);
        return found;
    }

    private static bool LooksLikeCodeRepository(string folder)
    {
        try
        {
            return Directory.Exists(Path.Combine(folder, ".git")) ||
                   Directory.Exists(Path.Combine(folder, "node_modules")) ||
                   File.Exists(Path.Combine(folder, "package.json")) ||
                   File.Exists(Path.Combine(folder, "Cargo.toml")) ||
                   File.Exists(Path.Combine(folder, "pyproject.toml")) ||
                   Directory.EnumerateFiles(folder, "*.sln", SearchOption.TopDirectoryOnly).Any() ||
                   Directory.EnumerateFiles(folder, "*.csproj", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeCategoryContainer(string folder)
    {
        try
        {
            if (Directory.EnumerateFiles(folder, "*.exe", SearchOption.TopDirectoryOnly).Any() ||
                Directory.EnumerateFiles(folder, "*.dll", SearchOption.TopDirectoryOnly).Any())
            {
                return false;
            }

            var subDirs = Directory.EnumerateDirectories(folder).ToList();
            if (subDirs.Count == 0) return false;

            var parentName = Path.GetFileName(folder) ?? string.Empty;
            foreach (var sub in subDirs)
            {
                var subName = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(subName)) continue;

                if (EngineSubdirectoryNames.Contains(subName) ||
                    subName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(subName, parentName, StringComparison.OrdinalIgnoreCase) ||
                    Directory.Exists(Path.Combine(sub, "Binaries")))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDriveRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) &&
               string.Equals(path.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcludedDirectory(string directoryPath, List<string> userExcluded)
    {
        var dirName = Path.GetFileName(directoryPath.TrimEnd('\\', '/'));
        if (!string.IsNullOrEmpty(dirName))
        {
            if (dirName.StartsWith('.') || dirName.StartsWith('$') || BuiltInExcludedFolderNames.Contains(dirName))
            {
                return true;
            }
        }

        foreach (var ex in userExcluded)
        {
            if (PathNormalizer.IsSubPathOf(directoryPath, ex))
            {
                return true;
            }
        }

        return false;
    }

    private static GamePlatform InferPlatformFromPath(string folderPath)
    {
        var lower = folderPath.ToLowerInvariant();
        if (lower.Contains("\\steamapps\\", StringComparison.Ordinal)) return GamePlatform.Steam;
        if (lower.Contains("\\epic games\\", StringComparison.Ordinal)) return GamePlatform.Epic;
        if (lower.Contains("\\gog galaxy\\", StringComparison.Ordinal) || lower.Contains("\\gog games\\", StringComparison.Ordinal)) return GamePlatform.Gog;
        if (lower.Contains("\\ea games\\", StringComparison.Ordinal) || lower.Contains("\\origin games\\", StringComparison.Ordinal)) return GamePlatform.Ea;
        if (lower.Contains("\\ubisoft\\", StringComparison.Ordinal)) return GamePlatform.Ubisoft;
        if (lower.Contains("\\xboxgames\\", StringComparison.Ordinal)) return GamePlatform.Xbox;
        return GamePlatform.Custom;
    }

    public static string CleanGameTitle(string rawName) => PathNormalizer.CleanDisplayTitle(rawName);
}
