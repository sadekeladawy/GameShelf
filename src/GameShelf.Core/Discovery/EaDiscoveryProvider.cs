using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;
using Microsoft.Win32;

namespace GameShelf.Core.Discovery;

public sealed class EaDiscoveryProvider : IDiscoveryProvider
{
    private static readonly HashSet<string> IgnoredEaNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "EA app", "EA Desktop", "EA Core", "Origin", "EA AntiCheat", "EA Javelin Anticheat",
        "EA Background Service", "Link2EA"
    };

    private readonly IExecutableDetector _executableDetector;
    private readonly IDiscoveryLogger? _logger;

    public string Name => "EA App / Origin";
    public string SourceName => "EA";
    public int Priority => 40;

    public EaDiscoveryProvider(IExecutableDetector executableDetector, IDiscoveryLogger? logger = null)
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
            if (!settings.EnableEaScan) return results;

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryRegisterEaGame(string? rawName, string? rawDir, string? contentId = null)
            {
                if (string.IsNullOrWhiteSpace(rawDir)) return;
                var dir = PathNormalizer.NormalizePath(rawDir);
                if (!Directory.Exists(dir)) return;

                var title = PathNormalizer.CleanDisplayTitle(string.IsNullOrWhiteSpace(rawName) ? Path.GetFileName(dir) : rawName);
                if (string.IsNullOrWhiteSpace(title) || IgnoredEaNames.Contains(title) ||
                    title.Contains("AntiCheat", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var dirKey = PathNormalizer.NormalizeKey(dir);
                if (!seenDirs.Add(dirKey)) return;

                var candidates = _executableDetector.DetectCandidates(dir, title).ToList();
                var topExe = candidates.FirstOrDefault()?.FullPath;
                if (string.IsNullOrWhiteSpace(topExe))
                {
                    _logger?.LogSkipped(Name, title, $"No plausible game executable in {dir}");
                    return;
                }

                var confidence = _executableDetector.EvaluateConfidence(candidates, out var reason);

                results.Add(new DiscoveredGame
                {
                    Title = title,
                    Platform = GamePlatform.Ea,
                    PlatformGameId = contentId,
                    SourceName = SourceName,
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

                _logger?.LogFound(Name, title, dir, topExe);
            }

            // 1. Registry: HKLM\SOFTWARE\EA Games and Electronic Arts (32-bit & 64-bit views)
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var rootSub in new[] { @"SOFTWARE\EA Games", @"SOFTWARE\Electronic Arts" })
                {
                    try
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                        using var eaKey = baseKey.OpenSubKey(rootSub, writable: false);
                        if (eaKey is null) continue;

                        foreach (var subName in eaKey.GetSubKeyNames())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (IgnoredEaNames.Contains(subName)) continue;

                            try
                            {
                                using var gameKey = eaKey.OpenSubKey(subName, writable: false);
                                if (gameKey is null) continue;

                                var installDir = (gameKey.GetValue("Install Dir") as string)
                                    ?? (gameKey.GetValue("InstallLocation") as string)
                                    ?? (gameKey.GetValue("InstallPath") as string);
                                var displayName = (gameKey.GetValue("DisplayName") as string) ?? subName;
                                TryRegisterEaGame(displayName, installDir);
                            }
                            catch { }
                        }
                    }
                    catch { }
                }

                // 2. EA-published games in Windows Uninstall keys
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var uninstallKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                    if (uninstallKey is null) continue;

                    foreach (var subName in uninstallKey.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            using var appKey = uninstallKey.OpenSubKey(subName, writable: false);
                            if (appKey is null) continue;

                            var publisher = appKey.GetValue("Publisher") as string;
                            if (string.IsNullOrWhiteSpace(publisher) ||
                                !publisher.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            var displayName = appKey.GetValue("DisplayName") as string;
                            var installDir = appKey.GetValue("InstallLocation") as string;
                            TryRegisterEaGame(displayName, installDir, subName);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            // 3. Origin manifests in C:\ProgramData\Origin\LocalContent (*.mfst)
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData))
            {
                var originContent = Path.Combine(programData, "Origin", "LocalContent");
                if (Directory.Exists(originContent))
                {
                    try
                    {
                        foreach (var mfst in Directory.EnumerateFiles(originContent, "*.mfst", SearchOption.AllDirectories))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                var text = File.ReadAllText(mfst);
                                var dir = ExtractQueryParam(text, "dipinstallpath");
                                var id = ExtractQueryParam(text, "id");
                                if (!string.IsNullOrWhiteSpace(dir))
                                {
                                    TryRegisterEaGame(Path.GetFileName(Path.GetDirectoryName(mfst)), dir, id);
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }

            return results;
        }, cancellationToken);
    }

    private static string? ExtractQueryParam(string text, string paramName)
    {
        var needle = paramName + "=";
        int idx = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        int start = idx + needle.Length;
        int end = text.IndexOf('&', start);
        var raw = end > start ? text[start..end] : text[start..];
        try
        {
            return Uri.UnescapeDataString(raw).Trim();
        }
        catch
        {
            return raw.Trim();
        }
    }
}
