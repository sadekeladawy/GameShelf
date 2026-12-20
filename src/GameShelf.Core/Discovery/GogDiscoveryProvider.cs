using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class GogDiscoveryProvider : IDiscoveryProvider
{
    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;

    public string Name => "GOG";
    public string SourceName => "GOG";
    public int Priority => 30;

    public GogDiscoveryProvider(IExecutableDetector executableDetector, IDiscoveryLogger? logger = null)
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
            if (!settings.EnableGogScan) return results;

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var gamesKey = baseKey.OpenSubKey(@"SOFTWARE\GOG.com\Games", writable: false);
                    if (gamesKey is null) continue;

                    foreach (var subName in gamesKey.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            using var gameKey = gamesKey.OpenSubKey(subName, writable: false);
                            if (gameKey is null) continue;

                            var gameId = (gameKey.GetValue("gameID") as string) ?? subName;
                            if (!seenIds.Add(gameId)) continue;

                            var gameName = (gameKey.GetValue("gameName") as string)?.Trim();
                            var installPath = PathNormalizer.NormalizePath(gameKey.GetValue("path") as string);
                            var exePath = PathNormalizer.NormalizePath(gameKey.GetValue("exe") as string);
                            var launchParam = (gameKey.GetValue("launchParam") as string)?.Trim();

                            if (string.IsNullOrWhiteSpace(gameName) || string.IsNullOrWhiteSpace(installPath))
                            {
                                continue;
                            }

                            if (!Directory.Exists(installPath))
                            {
                                _logger?.LogSkipped(Name, gameName, $"Install path missing: {installPath}");
                                continue;
                            }

                            var candidates = _executableDetector.DetectCandidates(installPath, gameName).ToList();
                            string? resolvedExe = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath)
                                ? exePath
                                : candidates.FirstOrDefault()?.FullPath;

                            if (string.IsNullOrWhiteSpace(resolvedExe))
                            {
                                _logger?.LogSkipped(Name, gameName, "No valid executable found");
                                continue;
                            }

                            results.Add(new DiscoveredGame
                            {
                                Title = gameName,
                                Platform = GamePlatform.Gog,
                                PlatformGameId = gameId,
                                SourceName = SourceName,
                                DetectorName = Name,
                                SourcePriority = Priority,
                                InstallDirectory = installPath,
                                PrimaryExecutablePath = resolvedExe,
                                LaunchArguments = string.IsNullOrWhiteSpace(launchParam) ? null : launchParam,
                                RecommendedLaunchMethod = LaunchMethod.DirectExecutable,
                                IsInstalled = true,
                                Candidates = candidates,
                                Confidence = DetectionConfidence.High
                            });

                            _logger?.LogFound(Name, gameName, installPath, resolvedExe);
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogError(Name, $"Failed reading GOG registry subkey {subName}", ex);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(Name, $"Failed opening GOG registry ({view})", ex);
                }
            }

            return results;
        }, cancellationToken);
    }
}
