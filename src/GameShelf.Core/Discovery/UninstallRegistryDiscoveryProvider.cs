using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class UninstallRegistryDiscoveryProvider : IDiscoveryProvider
{
    private static readonly string[] NonGamePublisherTokens =
    [
        "microsoft", "google", "nvidia", "amd", "advanced micro devices", "intel", "adobe",
        "videolan", "igor pavlov", "7-zip", "git development", "teamviewer", "anydesk",
        "brave software", "mozilla", "opera", "logitech", "redragon", "wondershare",
        "softdeluxe", "jam software", "locktime", "rainmeter", "greatis", "win.rar",
        "gameshelf", "crystal dew", "wagnardsoft", "pasco", "seed4.me", "huion",
        "unwinder", "handbrake", "just okay", "stremio", "zerotier", "discord",
        "jetbrains", "oracle", "python software", "nodejs", "docker", "realtek",
        "corsair", "razer", "steelseries", "asus", "msi", "gigabyte", "hp inc", "dell",
        "lenovo", "apple", "zoom", "slack", "spotify", "obs project", "autodesk"
    ];

    private static readonly string[] NonGameNameTokens =
    [
        "driver", "runtime", "redistributable", "sdk", "framework", "webview", "browser",
        "anti-cheat", "anticheat", "vanguard", "launcher", "updater", "update", "uninstaller",
        "office", "visual studio", "vscode", "vs code", "android studio", "7-zip", "winrar",
        "vlc", "teamviewer", "anydesk", "rainmeter", "netlimiter", "treesize", "crystaldisk",
        "handbrake", "ldplayer", "vpn", "afterburner", "rivatuner", "cursor", "keyboard",
        "mouse", "tablet", "audio", "physx", "shadowplay", "telemetry", "container",
        "copilot", "onedrive", "edge", "chrome", "firefox", "brave", "discord", "git",
        "gameshelf", "download manager", "stopupdates", "recoverit", "premiere", "photoshop",
        "inno setup", "dotnet", ".net ", "directx", "openal", "vulkan runtime", "steam",
        "epic games", "gog galaxy", "ea app", "origin", "ubisoft connect", "battle.net",
        "riot client", "xbox", "sentinel", "hub", "connect"
    ];

    private static readonly string[] KnownGamePublisherTokens =
    [
        "dodi", "elamigos", "fitgirl", "codex", "plaza", "izilla", "scs software",
        "electronic arts", "ubisoft", "valve", "epic games", "blizzard", "rockstar",
        "cd projekt", "fromsoftware", "bandai namco", "capcom", "square enix", "sega",
        "bethesda", "larian", "supergiant", "team cherry", "remedy", "sony", "playstation",
        "naughty dog", "insomniac", "activision", "bungie", "riot games", "take-two",
        "2k", "warner bros", "paradox", "devolver", "focus entertainment", "asobo",
        "klei", "mojang", "coffee stain", "iron gate", "re-logic", "concernedape", "games"
    ];

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;

    public string Name => "Windows Uninstall Registry";
    public string SourceName => "Uninstall Registry";
    public int Priority => 90;

    public UninstallRegistryDiscoveryProvider(IExecutableDetector executableDetector, IDiscoveryLogger? logger = null)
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
            if (!settings.EnableUninstallRegistryScan) return results;

            var excludedNormalized = settings.ExcludedDirectories
                .Select(PathNormalizer.NormalizePath)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var scopes = new (RegistryHive Hive, RegistryView View)[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64),
                (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64),
                (RegistryHive.CurrentUser, RegistryView.Registry32)
            };

            foreach (var (hive, view) in scopes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstallKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                    if (uninstallKey is null) continue;

                    foreach (var subName in uninstallKey.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            using var appKey = uninstallKey.OpenSubKey(subName, writable: false);
                            if (appKey is null) continue;

                            // Skip Windows system components and updates
                            if (appKey.GetValue("SystemComponent") is int sc && sc == 1) continue;
                            if (!string.IsNullOrWhiteSpace(appKey.GetValue("ParentKeyName") as string)) continue;

                            var rawDisplayName = (appKey.GetValue("DisplayName") as string)?.Trim();
                            if (string.IsNullOrWhiteSpace(rawDisplayName)) continue;

                            var publisher = (appKey.GetValue("Publisher") as string)?.Trim() ?? string.Empty;

                            if (IsKnownNonGame(rawDisplayName, publisher))
                            {
                                continue;
                            }

                            var rawLocation = appKey.GetValue("InstallLocation") as string;
                            var rawDisplayIcon = appKey.GetValue("DisplayIcon") as string;
                            var dir = ResolveInstallDirectory(rawLocation, rawDisplayIcon);

                            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                            {
                                continue;
                            }

                            if (IsDriveRoot(dir) || excludedNormalized.Any(ex => PathNormalizer.IsSubPathOf(dir, ex)))
                            {
                                continue;
                            }

                            // Never treat Program Files root or AppData root itself as a game
                            if (IsSystemOrAppContainerRoot(dir))
                            {
                                continue;
                            }

                            var dirKey = PathNormalizer.NormalizeKey(dir);
                            if (!seenDirs.Add(dirKey)) continue;

                            var cleanTitle = PathNormalizer.CleanDisplayTitle(rawDisplayName);
                            var candidates = _executableDetector.DetectCandidates(dir, cleanTitle).ToList();
                            var top = candidates.FirstOrDefault();

                            if (top is null || top.IsLikelyLauncherOrUtility)
                            {
                                _logger?.LogSkipped(Name, rawDisplayName, $"No plausible game EXE in {dir}");
                                continue;
                            }

                            bool hasGameEngine = _executableDetector.HasStrongGameIndicators(dir);
                            bool isKnownGamePub = !string.IsNullOrWhiteSpace(publisher) &&
                                KnownGamePublisherTokens.Any(p => publisher.Contains(p, StringComparison.OrdinalIgnoreCase));
                            bool isOutsideSystemDrive = !dir.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows)[..3], StringComparison.OrdinalIgnoreCase);

                            // Require strong game confidence so arbitrary desktop apps in Program Files are never false-positives
                            bool looksLikeGame = hasGameEngine ||
                                                 (isKnownGamePub && top.Score >= 30) ||
                                                 (isOutsideSystemDrive && top.Score >= 45 && top.FileSizeBytes >= 1_000_000);

                            if (!looksLikeGame)
                            {
                                _logger?.LogSkipped(Name, rawDisplayName, $"Did not pass game heuristic (score={top.Score}, engine={hasGameEngine})");
                                continue;
                            }

                            var confidence = _executableDetector.EvaluateConfidence(candidates, out var reviewReason);

                            results.Add(new DiscoveredGame
                            {
                                Title = cleanTitle,
                                Platform = InferPlatform(publisher, dir),
                                SourceName = SourceName,
                                DetectorName = Name,
                                SourcePriority = Priority,
                                InstallDirectory = dir,
                                PrimaryExecutablePath = top.FullPath,
                                RecommendedLaunchMethod = LaunchMethod.DirectExecutable,
                                IsInstalled = true,
                                Candidates = candidates,
                                Confidence = confidence,
                                ReviewReason = reviewReason
                            });

                            _logger?.LogFound(Name, cleanTitle, dir, top.FullPath);
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Failed reading Uninstall registry ({hive}/{view})", ex);
                }
            }

            return results;
        }, cancellationToken);
    }

    private static bool IsKnownNonGame(string displayName, string publisher)
    {
        var nameLower = displayName.ToLowerInvariant();
        var pubLower = publisher.ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(pubLower) &&
            NonGamePublisherTokens.Any(p => pubLower.Contains(p, StringComparison.Ordinal)))
        {
            return true;
        }

        if (NonGameNameTokens.Any(k => nameLower.Contains(k, StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private static string? ResolveInstallDirectory(string? rawLocation, string? rawDisplayIcon)
    {
        if (!string.IsNullOrWhiteSpace(rawLocation))
        {
            var norm = PathNormalizer.NormalizePath(rawLocation);
            if (!string.IsNullOrWhiteSpace(norm) && Directory.Exists(norm))
            {
                return norm;
            }
        }

        if (!string.IsNullOrWhiteSpace(rawDisplayIcon))
        {
            var normIcon = PathNormalizer.NormalizePath(rawDisplayIcon);
            if (!string.IsNullOrWhiteSpace(normIcon) && normIcon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(normIcon))
            {
                var parent = Path.GetDirectoryName(normIcon);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    return PathNormalizer.NormalizePath(parent);
                }
            }
        }

        return null;
    }

    private static GamePlatform InferPlatform(string publisher, string dir)
    {
        var lower = $"{publisher} {dir}".ToLowerInvariant();
        if (lower.Contains("steamapps", StringComparison.Ordinal)) return GamePlatform.Steam;
        if (lower.Contains("epic games", StringComparison.Ordinal)) return GamePlatform.Epic;
        if (lower.Contains("gog", StringComparison.Ordinal)) return GamePlatform.Gog;
        if (lower.Contains("electronic arts", StringComparison.Ordinal) || lower.Contains("ea games", StringComparison.Ordinal)) return GamePlatform.Ea;
        if (lower.Contains("ubisoft", StringComparison.Ordinal)) return GamePlatform.Ubisoft;
        return GamePlatform.Custom;
    }

    private static bool IsDriveRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) &&
               string.Equals(path.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSystemOrAppContainerRoot(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return name is not null && (
            name.Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("System32", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Users", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AppData", StringComparison.OrdinalIgnoreCase));
    }
}
