using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class EpicDiscoveryProvider : IDiscoveryProvider
{
    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;
    private readonly IReadOnlyList<string>? _overrideManifestDirectories;
    private readonly IReadOnlyList<string>? _overrideInstalledJsonFiles;

    public string Name => "Epic Games";
    public string SourceName => "Epic";
    public int Priority => 20;

    public EpicDiscoveryProvider(
        IExecutableDetector executableDetector,
        IEnumerable<string>? overrideManifestDirectories = null,
        IEnumerable<string>? overrideInstalledJsonFiles = null,
        IDiscoveryLogger? logger = null)
    {
        _executableDetector = executableDetector;
        _overrideManifestDirectories = overrideManifestDirectories?.ToList();
        _overrideInstalledJsonFiles = overrideInstalledJsonFiles?.ToList();
        _logger = logger;
    }

    public IReadOnlyList<WatchTarget> GetWatchTargets(AppSettings settings)
    {
        if (!settings.EnableEpicScan) return Array.Empty<WatchTarget>();

        var dirs = _overrideManifestDirectories ?? DetectManifestDirectories();
        return dirs.Where(Directory.Exists)
            .Select(d => new WatchTarget(d, "*.item", Name))
            .ToList();
    }

    public Task<IReadOnlyList<DiscoveredGame>> DiscoverAsync(
        AppSettings settings,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DiscoveredGame>>(() =>
        {
            var results = new List<DiscoveredGame>();
            if (!settings.EnableEpicScan) return results;

            var seenAppNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var manifestDirs = _overrideManifestDirectories ?? DetectManifestDirectories();
            var itemFiles = new List<string>();
            foreach (var dir in manifestDirs)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    itemFiles.AddRange(Directory.EnumerateFiles(dir, "*.item", SearchOption.TopDirectoryOnly));
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Unable to read Epic manifest directory {dir}", ex);
                }
            }

            int processed = 0;
            foreach (var itemFile in itemFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                processed++;

                try
                {
                    using var stream = File.OpenRead(itemFile);
                    using var doc = JsonDocument.Parse(stream);
                    var root = doc.RootElement;

                    var displayName = GetStringProp(root, "DisplayName");
                    var installLocation = GetStringProp(root, "InstallLocation");
                    var appName = GetStringProp(root, "AppName");
                    var mainGameAppName = GetStringProp(root, "MainGameAppName");
                    var catalogNamespace = GetStringProp(root, "CatalogNamespace");
                    var catalogItemId = GetStringProp(root, "CatalogItemId");
                    var launchExecutable = GetStringProp(root, "LaunchExecutable");
                    var launchCommand = GetStringProp(root, "LaunchCommand");
                    bool isIncomplete = GetBoolProp(root, "bIsIncompleteInstall");

                    if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(installLocation))
                    {
                        _logger?.LogSkipped(Name, itemFile, "Missing DisplayName or InstallLocation");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(mainGameAppName) &&
                        !string.IsNullOrWhiteSpace(appName) &&
                        !string.Equals(mainGameAppName, appName, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger?.LogSkipped(Name, displayName, "Epic DLC / add-on manifest");
                        continue;
                    }

                    if (IsUnrealEngineOrNonGame(root, displayName))
                    {
                        _logger?.LogSkipped(Name, displayName, "Unreal Engine editor / non-game entry");
                        continue;
                    }

                    var normalizedInstallDir = PathNormalizer.NormalizePath(installLocation);
                    if (!Directory.Exists(normalizedInstallDir))
                    {
                        _logger?.LogSkipped(Name, displayName, $"InstallLocation does not exist: {normalizedInstallDir}");
                        continue;
                    }

                    var platformId = !string.IsNullOrWhiteSpace(appName)
                        ? appName
                        : catalogItemId ?? displayName;

                    if (!seenAppNames.Add(platformId)) continue;
                    seenInstallDirs.Add(PathNormalizer.NormalizeKey(normalizedInstallDir));

                    progress?.Report(new ScanProgress
                    {
                        Stage = "Epic Games",
                        CurrentItem = displayName,
                        ProcessedCount = processed,
                        TotalCount = itemFiles.Count,
                        FoundCount = results.Count
                    });

                    var candidates = _executableDetector.DetectCandidates(normalizedInstallDir, displayName).ToList();
                    string? primaryExe = ResolveEpicExecutable(normalizedInstallDir, launchExecutable, candidates);
                    string? launchUri = BuildEpicLaunchUri(catalogNamespace, catalogItemId, appName);

                    results.Add(new DiscoveredGame
                    {
                        Title = displayName.Trim(),
                        Platform = GamePlatform.Epic,
                        PlatformGameId = platformId,
                        SourceName = SourceName,
                        DetectorName = Name,
                        SourcePriority = Priority,
                        InstallDirectory = normalizedInstallDir,
                        PrimaryExecutablePath = primaryExe,
                        LaunchUri = launchUri,
                        LaunchArguments = string.IsNullOrWhiteSpace(launchCommand) ? null : launchCommand.Trim(),
                        RecommendedLaunchMethod = LaunchMethod.Auto,
                        IsInstalled = !isIncomplete,
                        Candidates = candidates,
                        Confidence = DetectionConfidence.High
                    });

                    _logger?.LogFound(Name, displayName.Trim(), normalizedInstallDir, primaryExe);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Failed parsing {itemFile}", ex);
                }
            }

            // Fallback: LauncherInstalled.dat / installed.json
            var installedFiles = _overrideInstalledJsonFiles ?? DetectInstalledJsonFiles();
            foreach (var installedFile in installedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(installedFile)) continue;

                try
                {
                    using var stream = File.OpenRead(installedFile);
                    using var doc = JsonDocument.Parse(stream);

                    if (!doc.RootElement.TryGetProperty("InstallationList", out var list) ||
                        list.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var entry in list.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var installLocation = GetStringProp(entry, "InstallLocation");
                        var appName = GetStringProp(entry, "AppName");
                        var ns = GetStringProp(entry, "NamespaceId");
                        var itemId = GetStringProp(entry, "ItemId");

                        if (string.IsNullOrWhiteSpace(installLocation) || string.IsNullOrWhiteSpace(appName)) continue;
                        if (appName.StartsWith("UE_", StringComparison.OrdinalIgnoreCase)) continue;

                        var normalizedDir = PathNormalizer.NormalizePath(installLocation);
                        if (!Directory.Exists(normalizedDir)) continue;

                        if (seenAppNames.Contains(appName) || seenInstallDirs.Contains(PathNormalizer.NormalizeKey(normalizedDir))) continue;
                        seenAppNames.Add(appName);
                        seenInstallDirs.Add(PathNormalizer.NormalizeKey(normalizedDir));

                        var inferredTitle = Path.GetFileName(normalizedDir.TrimEnd('\\', '/'));
                        if (string.IsNullOrWhiteSpace(inferredTitle)) inferredTitle = appName;

                        var candidates = _executableDetector.DetectCandidates(normalizedDir, inferredTitle).ToList();
                        var primaryExe = candidates.FirstOrDefault()?.FullPath;

                        results.Add(new DiscoveredGame
                        {
                            Title = inferredTitle,
                            Platform = GamePlatform.Epic,
                            PlatformGameId = appName,
                            SourceName = SourceName,
                            DetectorName = Name,
                            SourcePriority = Priority,
                            InstallDirectory = normalizedDir,
                            PrimaryExecutablePath = primaryExe,
                            LaunchUri = BuildEpicLaunchUri(ns, itemId, appName),
                            RecommendedLaunchMethod = LaunchMethod.Auto,
                            IsInstalled = true,
                            Candidates = candidates,
                            Confidence = DetectionConfidence.High
                        });

                        _logger?.LogFound(Name, inferredTitle, normalizedDir, primaryExe);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Failed reading {installedFile}", ex);
                }
            }

            return results;
        }, cancellationToken);
    }

    private static List<string> DetectManifestDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var norm = PathNormalizer.NormalizePath(path);
            if (!string.IsNullOrEmpty(norm) && Directory.Exists(norm) && seen.Add(norm))
            {
                dirs.Add(norm);
            }
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher", writable: false);
            if (key?.GetValue("AppDataPath") is string appDataPath)
            {
                TryAdd(Path.Combine(appDataPath, "Manifests"));
            }
        }
        catch { }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
        {
            TryAdd(Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests"));
        }

        return dirs;
    }

    private static List<string> DetectInstalledJsonFiles()
    {
        var files = new List<string>();
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
        {
            var candidates = new[]
            {
                Path.Combine(programData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat"),
                Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "installed.json"),
                Path.Combine(programData, "Epic", "UnrealEngineLauncher", "installed.json")
            };

            foreach (var f in candidates)
            {
                if (File.Exists(f)) files.Add(f);
            }
        }

        return files;
    }

    private static string? ResolveEpicExecutable(string installDir, string? launchExecutable, List<ExecutableCandidate> candidates)
    {
        if (!string.IsNullOrWhiteSpace(launchExecutable))
        {
            var combined = Path.IsPathRooted(launchExecutable)
                ? launchExecutable
                : Path.Combine(installDir, launchExecutable.Replace('/', '\\'));

            if (File.Exists(combined))
            {
                return PathNormalizer.NormalizePath(combined);
            }
        }

        return candidates.FirstOrDefault()?.FullPath;
    }

    private static string? BuildEpicLaunchUri(string? catalogNamespace, string? catalogItemId, string? appName)
    {
        if (!string.IsNullOrWhiteSpace(catalogNamespace) &&
            !string.IsNullOrWhiteSpace(catalogItemId) &&
            !string.IsNullOrWhiteSpace(appName))
        {
            var encoded = $"{Uri.EscapeDataString(catalogNamespace)}%3A{Uri.EscapeDataString(catalogItemId)}%3A{Uri.EscapeDataString(appName)}";
            return $"com.epicgames.launcher://apps/{encoded}?action=launch&silent=true";
        }

        if (!string.IsNullOrWhiteSpace(appName))
        {
            return $"com.epicgames.launcher://apps/{Uri.EscapeDataString(appName)}?action=launch&silent=true";
        }

        return null;
    }

    private static bool IsUnrealEngineOrNonGame(JsonElement root, string displayName)
    {
        if (displayName.StartsWith("Unreal Engine", StringComparison.OrdinalIgnoreCase)) return true;

        if (root.TryGetProperty("AppCategories", out var cats) && cats.ValueKind == JsonValueKind.Array)
        {
            bool hasGames = false;
            bool hasNonGame = false;
            foreach (var c in cats.EnumerateArray())
            {
                var val = c.GetString();
                if (string.IsNullOrWhiteSpace(val)) continue;
                if (val.Equals("games", StringComparison.OrdinalIgnoreCase)) hasGames = true;
                if (val.Equals("engines", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                    val.Equals("editors", StringComparison.OrdinalIgnoreCase))
                {
                    hasNonGame = true;
                }
            }

            if (hasNonGame && !hasGames) return true;
        }

        return false;
    }

    private static string? GetStringProp(JsonElement elem, string propName) =>
        elem.TryGetProperty(propName, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static bool GetBoolProp(JsonElement elem, string propName) =>
        elem.TryGetProperty(propName, out var val) && val.ValueKind == JsonValueKind.True;
}
