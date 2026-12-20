using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class SteamDiscoveryProvider : IDiscoveryProvider
{
    private static readonly HashSet<string> IgnoredSteamAppIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "228980",  // Steamworks Common Redistributables
        "1070560", // Steam Linux Runtime
        "1391110", // Steam Linux Runtime - Soldier
        "1628350", // Steam Linux Runtime - Sniper
        "1493710", // Proton Experimental
        "1887720", // Proton 7.0
        "2348590", // Proton 8.0
        "2805730", // Proton 9.0
        "250820"   // SteamVR
    };

    private static readonly string[] IgnoredNamePrefixes =
    [
        "Steamworks Common Redistributables",
        "Steam Linux Runtime",
        "Proton "
    ];

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;
    private readonly IReadOnlyList<string>? _overrideSteamRoots;

    public string Name => "Steam";
    public string SourceName => "Steam";
    public int Priority => 10;

    public SteamDiscoveryProvider(
        IExecutableDetector executableDetector,
        IEnumerable<string>? overrideSteamRoots = null,
        IDiscoveryLogger? logger = null)
    {
        _executableDetector = executableDetector;
        _overrideSteamRoots = overrideSteamRoots?.ToList();
        _logger = logger;
    }

    public IReadOnlyList<WatchTarget> GetWatchTargets(AppSettings settings)
    {
        if (!settings.EnableSteamScan)
        {
            return Array.Empty<WatchTarget>();
        }

        var targets = new List<WatchTarget>();
        var steamRoots = _overrideSteamRoots ?? DetectSteamRoots();
        var libraries = CollectAllLibraryFolders(steamRoots);

        foreach (var lib in libraries)
        {
            var steamApps = Path.Combine(lib, "steamapps");
            if (Directory.Exists(steamApps))
            {
                targets.Add(new WatchTarget(steamApps, "*.acf", Name));
                targets.Add(new WatchTarget(steamApps, "libraryfolders.vdf", Name));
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
            if (!settings.EnableSteamScan)
            {
                return results;
            }

            var steamRoots = _overrideSteamRoots ?? DetectSteamRoots();
            if (steamRoots.Count == 0)
            {
                _logger?.LogInfo(Name, "No Steam installation detected.");
                return results;
            }

            progress?.Report(new ScanProgress
            {
                Stage = "Steam",
                CurrentItem = "Reading Steam library folders..."
            });

            var libraryRoots = CollectAllLibraryFolders(steamRoots);
            _logger?.LogInfo(Name, $"Detected {libraryRoots.Count} Steam library folder(s): {string.Join(", ", libraryRoots)}");

            var manifestFiles = new List<(string ManifestPath, string SteamAppsDir)>();

            foreach (var libRoot in libraryRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var steamAppsDir = Path.Combine(libRoot, "steamapps");
                if (!Directory.Exists(steamAppsDir))
                {
                    continue;
                }

                try
                {
                    foreach (var acf in Directory.EnumerateFiles(steamAppsDir, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                    {
                        manifestFiles.Add((acf, steamAppsDir));
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Could not read {steamAppsDir}", ex);
                }
            }

            var seenAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int processed = 0;

            foreach (var (manifestPath, steamAppsDir) in manifestFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                try
                {
                    var vdf = VdfParser.ParseFile(manifestPath);
                    var appState = vdf["AppState"] ?? vdf;

                    var appId = appState.GetString("appid")?.Trim();
                    var name = appState.GetString("name")?.Trim();
                    var installDirName = appState.GetString("installdir")?.Trim();
                    var stateFlagsRaw = appState.GetString("StateFlags")?.Trim();

                    if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(installDirName))
                    {
                        _logger?.LogSkipped(Name, manifestPath, "Missing appid, name, or installdir");
                        continue;
                    }

                    if (!seenAppIds.Add(appId))
                    {
                        continue;
                    }

                    if (IsNonGameSteamTool(appId, name))
                    {
                        _logger?.LogSkipped(Name, $"{name} ({appId})", "Steam tool / redistributable / runtime");
                        continue;
                    }

                    int.TryParse(stateFlagsRaw, out int stateFlags);
                    bool isMarkedInstalled = stateFlags == 0 || (stateFlags & 4) != 0;

                    var installPath = Path.Combine(steamAppsDir, "common", installDirName);
                    bool folderExists = Directory.Exists(installPath);
                    if (!folderExists)
                    {
                        _logger?.LogSkipped(Name, $"{name} ({appId})", $"Install folder not found: {installPath}");
                        continue;
                    }

                    progress?.Report(new ScanProgress
                    {
                        Stage = "Steam",
                        CurrentItem = name,
                        ProcessedCount = processed,
                        TotalCount = manifestFiles.Count,
                        FoundCount = results.Count
                    });

                    IReadOnlyList<ExecutableCandidate> candidates = _executableDetector.DetectCandidates(installPath, name);
                    var topExe = candidates.FirstOrDefault()?.FullPath;

                    results.Add(new DiscoveredGame
                    {
                        Title = name,
                        Platform = GamePlatform.Steam,
                        PlatformGameId = appId,
                        SourceName = SourceName,
                        DetectorName = Name,
                        SourcePriority = Priority,
                        InstallDirectory = PathNormalizer.NormalizePath(installPath),
                        PrimaryExecutablePath = topExe,
                        LaunchUri = $"steam://rungameid/{appId}",
                        RecommendedLaunchMethod = LaunchMethod.Auto,
                        IsInstalled = folderExists && isMarkedInstalled,
                        Candidates = candidates.ToList(),
                        Confidence = DetectionConfidence.High
                    });

                    _logger?.LogFound(Name, name, installPath, topExe);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Failed parsing {manifestPath}", ex);
                }
            }

            return results;
        }, cancellationToken);
    }

    public static IReadOnlyList<string> DetectSteamRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var normalized = PathNormalizer.NormalizePath(path);
            if (!string.IsNullOrEmpty(normalized) && Directory.Exists(normalized) && seen.Add(normalized))
            {
                roots.Add(normalized);
            }
        }

        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", writable: false);
            TryAdd(hkcu?.GetValue("SteamPath") as string);
        }
        catch { }

        try
        {
            using var hklmWow = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam", writable: false);
            TryAdd(hklmWow?.GetValue("InstallPath") as string);
        }
        catch { }

        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam", writable: false);
            TryAdd(hklm?.GetValue("InstallPath") as string);
        }
        catch { }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var r = drive.RootDirectory.FullName;
                TryAdd(Path.Combine(r, "Program Files (x86)", "Steam"));
                TryAdd(Path.Combine(r, "Program Files", "Steam"));
                TryAdd(Path.Combine(r, "Steam"));
                TryAdd(Path.Combine(r, "SteamLibrary"));
            }
        }
        catch { }

        return roots;
    }

    public static IReadOnlyList<string> CollectAllLibraryFolders(IEnumerable<string> steamRoots)
    {
        var libraries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddLibrary(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var normalized = PathNormalizer.NormalizePath(path);
            if (!string.IsNullOrEmpty(normalized) && Directory.Exists(normalized) && seen.Add(normalized))
            {
                libraries.Add(normalized);
            }
        }

        foreach (var root in steamRoots)
        {
            TryAddLibrary(root);

            var vdfPaths = new[]
            {
                Path.Combine(root, "steamapps", "libraryfolders.vdf"),
                Path.Combine(root, "config", "libraryfolders.vdf")
            };

            foreach (var vdfPath in vdfPaths)
            {
                if (!File.Exists(vdfPath)) continue;

                try
                {
                    var node = VdfParser.ParseFile(vdfPath);
                    var libFolders = node["libraryfolders"] ?? node["LibraryFolders"] ?? node;

                    foreach (var kv in libFolders.Children)
                    {
                        if (!int.TryParse(kv.Key, out _)) continue;
                        TryAddLibrary(kv.Value.IsObject ? kv.Value.GetString("path") : kv.Value.Value);
                    }
                }
                catch { }
            }
        }

        return libraries;
    }

    public static (string? CoverPath, string? BackgroundPath) FindLocalSteamArtwork(string appId, IEnumerable<string>? steamRoots = null)
    {
        if (string.IsNullOrWhiteSpace(appId)) return (null, null);

        var roots = steamRoots?.ToList() ?? DetectSteamRoots().ToList();
        string? cover = null;
        string? hero = null;

        foreach (var root in roots)
        {
            var cacheDir = Path.Combine(root, "appcache", "librarycache");
            if (!Directory.Exists(cacheDir)) continue;

            var appSubDir = Path.Combine(cacheDir, appId);

            if (cover is null)
            {
                // Check standard flat paths and appId subfolder first (ONLY vertical poster files, never landscape header.jpg)
                var directCoverCandidates = new[]
                {
                    Path.Combine(cacheDir, $"{appId}_library_600x900.jpg"),
                    Path.Combine(cacheDir, $"{appId}_library_600x900.png"),
                    Path.Combine(appSubDir, "library_600x900.jpg"),
                    Path.Combine(appSubDir, "library_600x900.png"),
                    Path.Combine(appSubDir, "library_capsule.jpg"),
                    Path.Combine(appSubDir, "library_capsule.png"),
                    Path.Combine(cacheDir, $"{appId}_library_capsule.jpg"),
                    Path.Combine(cacheDir, $"{appId}_library_capsule.png")
                };

                cover = directCoverCandidates.FirstOrDefault(File.Exists);

                // Also check numbered / hashed subfolders used by newer Steam clients (e.g. librarycache\<appid>\<hash>\library_600x900.jpg)
                if (cover is null && Directory.Exists(appSubDir))
                {
                    cover = FindInNestedAppCacheSubfolders(appSubDir, "library_600x900", "library_capsule");
                }
            }

            if (hero is null)
            {
                var directHeroCandidates = new[]
                {
                    Path.Combine(cacheDir, $"{appId}_library_hero.jpg"),
                    Path.Combine(cacheDir, $"{appId}_library_hero.png"),
                    Path.Combine(appSubDir, "library_hero.jpg"),
                    Path.Combine(appSubDir, "library_hero.png"),
                    Path.Combine(cacheDir, $"{appId}_header.jpg"),
                    Path.Combine(appSubDir, "header.jpg")
                };

                hero = directHeroCandidates.FirstOrDefault(File.Exists);

                if (hero is null && Directory.Exists(appSubDir))
                {
                    hero = FindInNestedAppCacheSubfolders(appSubDir, "library_hero", "header");
                }
            }

            if (cover is not null && hero is not null) break;
        }

        return (cover, hero);
    }

    private static string? FindInNestedAppCacheSubfolders(string appSubDir, params string[] preferredStems)
    {
        try
        {
            var subDirs = Directory.EnumerateDirectories(appSubDir).Take(16).ToList();
            foreach (var stem in preferredStems)
            {
                foreach (var sub in subDirs)
                {
                    foreach (var ext in new[] { ".jpg", ".png", ".webp" })
                    {
                        var candidate = Path.Combine(sub, stem + ext);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable cache subfolders
        }

        return null;
    }

    private static bool IsNonGameSteamTool(string appId, string name)
    {
        if (IgnoredSteamAppIds.Contains(appId)) return true;

        foreach (var prefix in IgnoredNamePrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        if (name.EndsWith("Dedicated Server", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("SDK", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Benchmark Tool", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
