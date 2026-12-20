using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class UbisoftDiscoveryProvider : IDiscoveryProvider
{
    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ubisoft Connect", "Ubisoft Game Launcher", "Ubisoft Anti-Cheat", "Uplay", "Sentinel"
    };

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;

    public string Name => "Ubisoft Connect";
    public string SourceName => "Ubisoft";
    public int Priority => 50;

    public UbisoftDiscoveryProvider(IExecutableDetector executableDetector, IDiscoveryLogger? logger = null)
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
            if (!settings.EnableUbisoftScan) return results;

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryRegister(string? titleHint, string? rawDir, string? uplayId)
            {
                if (string.IsNullOrWhiteSpace(rawDir)) return;
                var dir = PathNormalizer.NormalizePath(rawDir);
                if (!Directory.Exists(dir))
                {
                    _logger?.LogSkipped(Name, titleHint ?? rawDir, $"InstallDir does not exist: {dir}");
                    return;
                }

                var title = PathNormalizer.CleanDisplayTitle(
                    !string.IsNullOrWhiteSpace(titleHint) ? titleHint : Path.GetFileName(dir));

                if (string.IsNullOrWhiteSpace(title) || IgnoredNames.Contains(title) ||
                    title.Contains("Anti-Cheat", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var dirKey = PathNormalizer.NormalizeKey(dir);
                if (!seenDirs.Add(dirKey)) return;

                var candidates = _executableDetector.DetectCandidates(dir, title).ToList();
                var topExe = candidates.FirstOrDefault()?.FullPath;
                if (string.IsNullOrWhiteSpace(topExe))
                {
                    _logger?.LogSkipped(Name, title, $"No plausible game executable found in {dir}");
                    return;
                }

                var confidence = _executableDetector.EvaluateConfidence(candidates, out var reason);

                results.Add(new DiscoveredGame
                {
                    Title = title,
                    Platform = GamePlatform.Ubisoft,
                    PlatformGameId = uplayId,
                    SourceName = SourceName,
                    DetectorName = Name,
                    SourcePriority = Priority,
                    InstallDirectory = dir,
                    PrimaryExecutablePath = topExe,
                    LaunchUri = !string.IsNullOrWhiteSpace(uplayId) && int.TryParse(uplayId, out _)
                        ? $"uplay://launch/{uplayId}/0"
                        : null,
                    RecommendedLaunchMethod = LaunchMethod.DirectExecutable,
                    IsInstalled = true,
                    Candidates = candidates,
                    Confidence = confidence,
                    ReviewReason = reason
                });

                _logger?.LogFound(Name, title, dir, topExe);
            }

            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 1. HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\*
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var installsKey = baseKey.OpenSubKey(@"SOFTWARE\Ubisoft\Launcher\Installs", writable: false);
                    if (installsKey is not null)
                    {
                        foreach (var id in installsKey.GetSubKeyNames())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                using var sub = installsKey.OpenSubKey(id, writable: false);
                                var installDir = sub?.GetValue("InstallDir") as string;
                                TryRegister(null, installDir, id);
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                // 2. Ubisoft Uninstall entries (catches games whose Installs key was cleared or stored under Uninstall)
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var uninstallKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                    if (uninstallKey is not null)
                    {
                        foreach (var subName in uninstallKey.GetSubKeyNames())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                using var appKey = uninstallKey.OpenSubKey(subName, writable: false);
                                if (appKey is null) continue;
                                var pub = appKey.GetValue("Publisher") as string;
                                if (string.IsNullOrWhiteSpace(pub) || !pub.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                var name = appKey.GetValue("DisplayName") as string;
                                var dir = appKey.GetValue("InstallLocation") as string;
                                string? uplayId = subName.StartsWith("Uplay Install ", StringComparison.OrdinalIgnoreCase)
                                    ? subName["Uplay Install ".Length..].Trim()
                                    : null;
                                TryRegister(name, dir, uplayId);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            return results;
        }, cancellationToken);
    }
}
