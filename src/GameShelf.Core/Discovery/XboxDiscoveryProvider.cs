using System.Text;
using System.Xml.Linq;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Discovery;

public sealed class XboxDiscoveryProvider : IDiscoveryProvider
{
    private static readonly HashSet<string> IgnoredXboxFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "GameSave", "GamingServices", "System", "Temp", ".GamingRoot"
    };

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;
    private readonly IReadOnlyList<string>? _overrideXboxRoots;

    public string Name => "Xbox / Microsoft Store";
    public string SourceName => "Xbox";
    public int Priority => 60;

    public XboxDiscoveryProvider(
        IExecutableDetector executableDetector,
        IEnumerable<string>? overrideXboxRoots = null,
        IDiscoveryLogger? logger = null)
    {
        _executableDetector = executableDetector;
        _overrideXboxRoots = overrideXboxRoots?.ToList();
        _logger = logger;
    }

    public IReadOnlyList<WatchTarget> GetWatchTargets(AppSettings settings)
    {
        if (!settings.EnableXboxScan) return Array.Empty<WatchTarget>();
        return CollectXboxLibraryRoots()
            .Where(Directory.Exists)
            .Select(r => new WatchTarget(r, "*", Name, WatchDirectoriesOnly: true))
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
            if (!settings.EnableXboxScan) return results;

            var roots = _overrideXboxRoots ?? CollectXboxLibraryRoots();
            if (roots.Count == 0) return results;

            _logger?.LogInfo(Name, $"Inspecting {roots.Count} Xbox library root(s): {string.Join(", ", roots)}");
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(root)) continue;

                IEnumerable<string> gameFolders;
                try
                {
                    gameFolders = Directory.EnumerateDirectories(root);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Unable to enumerate Xbox library {root}", ex);
                    continue;
                }

                foreach (var folder in gameFolders)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var folderName = Path.GetFileName(folder);
                    if (string.IsNullOrWhiteSpace(folderName) || IgnoredXboxFolders.Contains(folderName))
                    {
                        continue;
                    }

                    var contentDir = Path.Combine(folder, "Content");
                    var scanDir = Directory.Exists(contentDir) ? contentDir : folder;
                    var normDir = PathNormalizer.NormalizePath(scanDir);
                    if (!seenDirs.Add(PathNormalizer.NormalizeKey(normDir))) continue;

                    var (configTitle, configExe) = ReadMicrosoftGameConfig(scanDir);
                    var title = PathNormalizer.CleanDisplayTitle(!string.IsNullOrWhiteSpace(configTitle) ? configTitle : folderName);

                    var candidates = _executableDetector.DetectCandidates(scanDir, title).ToList();
                    string? primaryExe = !string.IsNullOrWhiteSpace(configExe) && File.Exists(configExe)
                        ? PathNormalizer.NormalizePath(configExe)
                        : candidates.FirstOrDefault()?.FullPath;

                    if (string.IsNullOrWhiteSpace(primaryExe))
                    {
                        _logger?.LogSkipped(Name, folderName, $"No executable found in {scanDir}");
                        continue;
                    }

                    var confidence = !string.IsNullOrWhiteSpace(configExe) && File.Exists(configExe)
                        ? DetectionConfidence.High
                        : _executableDetector.EvaluateConfidence(candidates, out _);

                    results.Add(new DiscoveredGame
                    {
                        Title = title,
                        Platform = GamePlatform.Xbox,
                        SourceName = SourceName,
                        DetectorName = Name,
                        SourcePriority = Priority,
                        InstallDirectory = normDir,
                        PrimaryExecutablePath = primaryExe,
                        RecommendedLaunchMethod = LaunchMethod.DirectExecutable,
                        IsInstalled = true,
                        Candidates = candidates,
                        Confidence = confidence
                    });

                    _logger?.LogFound(Name, title, normDir, primaryExe);
                }
            }

            return results;
        }, cancellationToken);
    }

    public static IReadOnlyList<string> CollectXboxLibraryRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var norm = PathNormalizer.NormalizePath(path);
            if (!string.IsNullOrEmpty(norm) && Directory.Exists(norm) && seen.Add(norm))
            {
                roots.Add(norm);
            }
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var driveRoot = drive.RootDirectory.FullName;

                // Standard <drive>:\XboxGames
                TryAdd(Path.Combine(driveRoot, "XboxGames"));

                // Read <drive>:\.GamingRoot (binary RGBX header + UTF-16LE relative path)
                var gamingRootFile = Path.Combine(driveRoot, ".GamingRoot");
                if (File.Exists(gamingRootFile))
                {
                    var configuredRel = ParseGamingRootFile(gamingRootFile);
                    if (!string.IsNullOrWhiteSpace(configuredRel))
                    {
                        TryAdd(Path.Combine(driveRoot, configuredRel));
                    }
                }
            }
        }
        catch { }

        return roots;
    }

    public static string? ParseGamingRootFile(string filePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            // Format: 4 bytes 'RGBX', 4 bytes version/flags, then null-terminated UTF-16LE folder name
            if (bytes.Length < 10) return null;
            if (bytes[0] != (byte)'R' || bytes[1] != (byte)'G' || bytes[2] != (byte)'B' || bytes[3] != (byte)'X')
            {
                return null;
            }

            var text = Encoding.Unicode.GetString(bytes, 8, bytes.Length - 8);
            var trimmed = text.Trim('\0', ' ', '\r', '\n', '\\', '/');
            return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        }
        catch
        {
            return null;
        }
    }

    private static (string? Title, string? ExePath) ReadMicrosoftGameConfig(string contentDir)
    {
        var configPath = Path.Combine(contentDir, "MicrosoftGame.config");
        if (!File.Exists(configPath)) return (null, null);

        try
        {
            var doc = XDocument.Load(configPath);
            string? title = doc.Descendants()
                .FirstOrDefault(static e => e.Name.LocalName.Equals("ShellVisuals", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("DefaultDisplayName")?.Value?.Trim();

            string? exeRel = doc.Descendants()
                .FirstOrDefault(static e => e.Name.LocalName.Equals("Executable", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("Name")?.Value?.Trim();

            // Ignore resource indirect strings like ms-resource:...
            if (!string.IsNullOrWhiteSpace(title) && title.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                title = null;
            }

            string? exeFull = !string.IsNullOrWhiteSpace(exeRel)
                ? Path.Combine(contentDir, exeRel.Replace('/', '\\'))
                : null;

            return (title, exeFull);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Reads AppxManifest.xml logo assets for an Xbox / Microsoft Store game, selecting the largest
    /// available Square310x310Logo / Square150x150Logo / StoreLogo (including scale-400/200/150/125/100
    /// qualified asset files) to be used as an ICON-class image for cover generation.
    /// </summary>
    public static (string? FilePath, int Width, int Height, bool HasTransparency) FindXboxManifestLogo(string? installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
        {
            return (null, 0, 0, false);
        }

        var searchRoots = new List<string> { installDirectory };
        var parent = Directory.GetParent(installDirectory)?.FullName;
        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
        {
            searchRoots.Add(parent);
        }

        string? bestPath = null;
        int bestArea = 0;
        int bestW = 0;
        int bestH = 0;
        bool bestAlpha = false;

        foreach (var root in searchRoots)
        {
            var manifestPath = Path.Combine(root, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) continue;

            try
            {
                var doc = XDocument.Load(manifestPath);
                var relativeCandidates = new List<string>();

                // VisualElements: prefer largest square tile assets
                var visual = doc.Descendants().FirstOrDefault(static e => e.Name.LocalName.Equals("VisualElements", StringComparison.OrdinalIgnoreCase));
                if (visual is not null)
                {
                    foreach (var attrName in new[] { "Square310x310Logo", "Square150x150Logo", "Square44x44Logo" })
                    {
                        var val = visual.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(attrName, StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                        if (!string.IsNullOrWhiteSpace(val)) relativeCandidates.Add(val);
                    }
                }

                // DefaultTile may declare Square310x310Logo
                var defaultTile = doc.Descendants().FirstOrDefault(static e => e.Name.LocalName.Equals("DefaultTile", StringComparison.OrdinalIgnoreCase));
                if (defaultTile is not null)
                {
                    foreach (var attrName in new[] { "Square310x310Logo", "Square150x150Logo" })
                    {
                        var val = defaultTile.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(attrName, StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                        if (!string.IsNullOrWhiteSpace(val)) relativeCandidates.Add(val);
                    }
                }

                // Properties/Logo (StoreLogo)
                var storeLogo = doc.Descendants()
                    .FirstOrDefault(static e => e.Name.LocalName.Equals("Logo", StringComparison.OrdinalIgnoreCase))
                    ?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(storeLogo)) relativeCandidates.Add(storeLogo);

                foreach (var rel in relativeCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    foreach (var resolved in ResolveScaledAssetPaths(root, rel))
                    {
                        var info = ImageMetadataHelper.InspectImageFile(resolved, checkTransparency: true);
                        if (info is null || info.Width < 32 || info.Height < 32) continue;

                        int area = info.Width * info.Height;
                        if (area > bestArea)
                        {
                            bestArea = area;
                            bestPath = resolved;
                            bestW = info.Width;
                            bestH = info.Height;
                            bestAlpha = info.HasTransparency;
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed manifest
            }

            if (bestPath is not null) break;
        }

        return (bestPath, bestW, bestH, bestAlpha);
    }

    private static IEnumerable<string> ResolveScaledAssetPaths(string rootDir, string relativePath)
    {
        var normalizedRel = relativePath.Replace('/', '\\').TrimStart('\\');
        var direct = Path.Combine(rootDir, normalizedRel);
        if (File.Exists(direct)) yield return direct;

        var dir = Path.GetDirectoryName(direct);
        var stem = Path.GetFileNameWithoutExtension(direct);
        var ext = Path.GetExtension(direct);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || string.IsNullOrWhiteSpace(stem))
        {
            yield break;
        }

        foreach (var scale in new[] { "scale-400", "scale-200", "scale-150", "scale-125", "scale-100" })
        {
            var scaled = Path.Combine(dir, $"{stem}.{scale}{ext}");
            if (File.Exists(scaled)) yield return scaled;
        }
    }
}
