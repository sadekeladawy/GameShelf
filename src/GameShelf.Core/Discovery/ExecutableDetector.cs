using System.Diagnostics;
using System.Text.RegularExpressions;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Discovery;

public sealed partial class ExecutableDetector : IExecutableDetector
{
    private static readonly HashSet<string> IgnoredSubdirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "_commonredist", "commonredist", "redist", "redistributables", "directx", "directxredist",
        "gameinputredist", "vcredist", "dotnet", "support", "installers", "installer", "__installer",
        "setup", "uninstall", "_uninstall", "uninstaller", "crashreport", "crashreports",
        "crashhandler", "crs", "easyanticheat", "easyanticheat_eos", "battleye", "anticheat",
        "prerequisites", "prereq", "extras", "bonus", "soundtrack", "ost", "_ost", "artbook",
        "manual", "manuals", "docs", "documentation", "sdk", "modtools", "modding", "tools",
        "editor", "dedicatedserver", "server", "logs", "cache", "temp", "tmp", "temp-dodi",
        "saves", "screenshots", "shadercache", "shader_cache", ".git", "node_modules",
        "__pycache__", "thirdparty", "_crack", "_original clean files", "optiscaler"
    };

    private static readonly HashSet<string> AllowedDeepSubdirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "binaries", "win64", "win32", "x64", "x86", "bin", "bin64", "bin32", "game", "release",
        "shipping", "windows", "windowsnoeditor", "application", "app", "client", "retail",
        "pc", "exec", "exe", "system", "system64", "content", "win_x64", "win_x86",
        "platform", "steam"
    };

    private static readonly string[] HardRejectTokens =
    [
        "unins000", "uninst", "uninstall", "dxsetup", "vcredist", "vc_redist", "dotnetfx",
        "dotnet-", "ndp4", "oalinst", "openal", "physx", "ue4prereq", "ueprereq", "prereqsetup",
        "unitycrashhandler", "crashreportclient", "crashhandler", "crashreporter", "crashsender",
        "crashpad_handler", "crashpad", "crs-handler", "bugsplat", "bsndrpt", "werfault",
        "unrealcefsubprocess", "cefsubprocess", "cefprocess", "zfgamebrowser", "webhelper",
        "webview", "easyanticheat", "eaanticheat", "beservice", "bedaisy", "battleye",
        "epicwebhelper", "epiconlineservices", "userhelper", "eosbootstraper", "steam_monitor",
        "steamcmd", "steamwebhelper", "dedicatedserver", "7z", "7za", "8za", "unrar", "ffmpeg",
        "ffprobe", "conhost", "msiexec", "regsvr32", "rundll32", "taskkill", "vdf", "senddmp",
        "minidump", "diagnostics", "telemetry", "redist", "directx", "autorun", "checkenv",
        "touchup", "cleanup", "uninstallhelper", "epicgameslauncher", "galaxyclient", "eadesktop",
        "eabackgroundservice", "ealauncher", "ubisoftconnect", "upc", "battle.net",
        "riotclientservices", "riotclientux", "vgc", "vgtray", "gameshelf"
    ];

    private static readonly HashSet<string> HardRejectExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "install", "installer", "uninstall", "uninstaller", "updater", "update",
        "patch", "patcher", "config", "configurator", "settings", "options", "crashreport",
        "redist", "dxsetup", "vcredist", "autorun", "steam", "origin", "uplay", "cleanup",
        "touchup", "checkenv", "chrome", "msedge", "brave", "firefox", "opera", "discord",
        "code", "devenv", "winrar", "7zfm", "vlc", "anydesk", "teamviewer", "rainmeter",
        "python", "node", "java", "javaw", "git", "bash", "sh", "cmd", "powershell", "pwsh"
    };

    private static readonly string[] UtilityNameTokens =
    [
        "setup", "install", "installer", "patch", "patcher", "update", "updater", "autoupdate",
        "config", "configurator", "settings", "options", "benchmark", "editor", "modmanager",
        "modtool", "workshop", "server", "helper", "daemon", "service", "agent", "watchdog",
        "overlay", "downloader", "reporter", "activation", "activate", "register", "license",
        "tool", "utility", "browser", "sync", "console", "debug", "test", "dump", "crash"
    ];

    private static readonly string[] LauncherTokens =
    [
        "launcher", "bootstrap", "bootstrapper", "play", "start", "preloader"
    ];

    private static readonly string[] SecondaryVariantTokens =
    [
        "_trial", "-trial", "_showcase", "-showcase", "_demo", "-demo", "_eac_eos", "_be"
    ];

    private static readonly string[] UtilityMetadataKeywords =
    [
        "installer", "uninstaller", "setup", "crash report", "crash handler", "updater",
        "redistributable", "anti-cheat", "anticheat", "web helper", "browser subprocess",
        "telemetry", "diagnostic", "benchmark", "game launcher", "store client"
    ];

    private static readonly string[] StrongGameFileIndicators =
    [
        "UnityPlayer.dll", "GameAssembly.dll", "steam_api64.dll", "steam_api.dll",
        "EOSSDK-Win64-Shipping.dll", "Galaxy64.dll", "bink2w64.dll", "dstorage.dll",
        "dstoragecore.dll", "nvngx_dlss.dll", "amd_ags_x64.dll", "fmod.dll", "fmod64.dll",
        "fmodstudio.dll", "SDL2.dll", "PhysX3_x64.dll", "OnlineFix64.dll", "SteamOverlay64.dll",
        "EAAntiCheat.cfg", "MicrosoftGame.config", "Game.rgss3a", "nw.dll"
    ];

    private static readonly string[] StrongGameSubdirIndicators =
    [
        "_CommonRedist", "MonoBleedingEdge", "D3D12", "Shaders", "SOUNDBANKS", ".egstore"
    ];

    public bool HasStrongGameIndicators(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return false;
        }

        try
        {
            // Never treat a source code repository as a game
            if (Directory.Exists(Path.Combine(gameDirectory, ".git")) ||
                File.Exists(Path.Combine(gameDirectory, "package.json")) ||
                File.Exists(Path.Combine(gameDirectory, "Cargo.toml")) ||
                File.Exists(Path.Combine(gameDirectory, "pyproject.toml")) ||
                Directory.EnumerateFiles(gameDirectory, "*.sln", SearchOption.TopDirectoryOnly).Any() ||
                Directory.EnumerateFiles(gameDirectory, "*.csproj", SearchOption.TopDirectoryOnly).Any())
            {
                return false;
            }

            foreach (var indicator in StrongGameFileIndicators)
            {
                if (File.Exists(Path.Combine(gameDirectory, indicator)))
                {
                    return true;
                }
            }

            foreach (var dir in StrongGameSubdirIndicators)
            {
                if (Directory.Exists(Path.Combine(gameDirectory, dir)))
                {
                    return true;
                }
            }

            // Unity *_Data or Uncharted*_data or Unreal Engine/<Game>/Binaries/Win64
            bool hasEngineDir = false;
            foreach (var subDir in Directory.EnumerateDirectories(gameDirectory))
            {
                var name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name)) continue;

                if (name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (name.Equals("Engine", StringComparison.OrdinalIgnoreCase))
                {
                    hasEngineDir = true;
                }

                if (Directory.Exists(Path.Combine(subDir, "Binaries", "Win64")) ||
                    Directory.Exists(Path.Combine(subDir, "Binaries", "Win32")))
                {
                    return true;
                }
            }

            if (hasEngineDir && Directory.Exists(Path.Combine(gameDirectory, "Engine", "Binaries")))
            {
                return true;
            }

            // Godot .pck or game .pak archives
            if (Directory.EnumerateFiles(gameDirectory, "*.pck", SearchOption.TopDirectoryOnly).Any() ||
                Directory.EnumerateFiles(gameDirectory, "*.pak", SearchOption.TopDirectoryOnly).Any())
            {
                return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    public IReadOnlyList<ExecutableCandidate> DetectCandidates(string gameDirectory, string? expectedGameTitle = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return Array.Empty<ExecutableCandidate>();
        }

        var folderName = Path.GetFileName(gameDirectory.TrimEnd('\\', '/')) ?? string.Empty;
        var referenceTitle = !string.IsNullOrWhiteSpace(expectedGameTitle) ? expectedGameTitle : folderName;
        var referenceTokens = Tokenize(referenceTitle);

        var discoveredFiles = new List<(string FullPath, int Depth)>();
        CollectCandidateFiles(gameDirectory, gameDirectory, depth: 0, discoveredFiles, referenceTokens);

        if (discoveredFiles.Count == 0)
        {
            return Array.Empty<ExecutableCandidate>();
        }

        bool hasShippingExe = discoveredFiles.Any(f =>
        {
            var fn = Path.GetFileName(f.FullPath);
            var stem = Path.GetFileNameWithoutExtension(f.FullPath);
            return !IsHardRejectedByName(stem, Path.GetRelativePath(gameDirectory, f.FullPath)) &&
                   (fn.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) ||
                    fn.EndsWith("-Win32-Shipping.exe", StringComparison.OrdinalIgnoreCase));
        });

        var candidates = new List<ExecutableCandidate>();

        foreach (var (fullPath, depth) in discoveredFiles)
        {
            var fileName = Path.GetFileName(fullPath);
            var stem = Path.GetFileNameWithoutExtension(fullPath);
            var relativePath = Path.GetRelativePath(gameDirectory, fullPath);

            if (IsHardRejectedByName(stem, relativePath))
            {
                continue;
            }

            long fileSize;
            try
            {
                fileSize = new FileInfo(fullPath).Length;
            }
            catch
            {
                continue;
            }

            if (fileSize == 0)
            {
                continue;
            }

            string? productName = null;
            string? fileDescription = null;
            string? companyName = null;
            try
            {
                var versionInfo = FileVersionInfo.GetVersionInfo(fullPath);
                productName = CleanMeta(versionInfo.ProductName);
                fileDescription = CleanMeta(versionInfo.FileDescription);
                companyName = CleanMeta(versionInfo.CompanyName);
            }
            catch
            {
                // Non-PE or unreadable version info is fine
            }

            var candidate = ScoreCandidate(
                fullPath,
                relativePath,
                fileName,
                stem,
                depth,
                fileSize,
                productName,
                fileDescription,
                companyName,
                referenceTitle,
                referenceTokens,
                hasShippingExe);

            if (candidate.Score > -50)
            {
                candidates.Add(candidate);
            }
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.IsLikelyLauncherOrUtility.CompareTo(b.IsLikelyLauncherOrUtility);
            if (cmp != 0) return cmp;
            return b.FileSizeBytes.CompareTo(a.FileSizeBytes);
        });

        return candidates;
    }

    public DetectionConfidence EvaluateConfidence(IReadOnlyList<ExecutableCandidate> candidates, out string? reviewReason)
    {
        if (candidates.Count == 0)
        {
            reviewReason = "No suitable game executable was detected in this directory.";
            return DetectionConfidence.NeedsReview;
        }

        var top = candidates[0];
        if (top.IsLikelyLauncherOrUtility)
        {
            reviewReason = $"Top executable '{top.FileName}' looks like a launcher or helper utility.";
            return DetectionConfidence.NeedsReview;
        }

        if (top.Score < 35)
        {
            reviewReason = $"Low confidence executable detection for '{top.FileName}'.";
            return DetectionConfidence.NeedsReview;
        }

        if (candidates.Count > 1)
        {
            var second = candidates[1];
            if (!second.IsLikelyLauncherOrUtility && second.Score >= 35 && (top.Score - second.Score) < 16)
            {
                reviewReason = $"Multiple plausible game executables found ({top.FileName}, {second.FileName}).";
                return DetectionConfidence.NeedsReview;
            }
        }

        reviewReason = null;
        return DetectionConfidence.High;
    }

    private static void CollectCandidateFiles(
        string rootDir,
        string currentDir,
        int depth,
        List<(string FullPath, int Depth)> results,
        HashSet<string> referenceTokens)
    {
        if (depth > 3 || results.Count >= 64)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir, "*.exe", SearchOption.TopDirectoryOnly))
            {
                results.Add((file, depth));
                if (results.Count >= 64)
                {
                    return;
                }
            }
        }
        catch
        {
            return;
        }

        if (depth >= 3)
        {
            return;
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(currentDir);
        }
        catch
        {
            return;
        }

        foreach (var subDir in subDirs)
        {
            var dirName = Path.GetFileName(subDir);
            if (string.IsNullOrEmpty(dirName) || IgnoredSubdirectoryNames.Contains(dirName))
            {
                continue;
            }

            if (dirName.StartsWith('.') || dirName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) || dirName.EndsWith("_dumps", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip Engine\Extras and Engine\Binaries helper trees
            if (dirName.Equals("Engine", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool hasUnrealBinaries = depth == 0 && Directory.Exists(Path.Combine(subDir, "Binaries"));

            bool descend = depth == 0
                || hasUnrealBinaries
                || AllowedDeepSubdirectoryNames.Contains(dirName)
                || HasTokenOverlap(Tokenize(dirName), referenceTokens);

            if (descend)
            {
                CollectCandidateFiles(rootDir, subDir, depth + 1, results, referenceTokens);
            }
        }
    }

    private static ExecutableCandidate ScoreCandidate(
        string fullPath,
        string relativePath,
        string fileName,
        string stem,
        int depth,
        long fileSize,
        string? productName,
        string? fileDescription,
        string? companyName,
        string referenceTitle,
        HashSet<string> referenceTokens,
        bool hasShippingExe)
    {
        int score = 0;
        var reasons = new List<string>();
        bool isLauncherOrUtility = false;

        var stemLower = stem.ToLowerInvariant();
        var relLower = relativePath.ToLowerInvariant();
        var exeDir = Path.GetDirectoryName(fullPath) ?? string.Empty;

        // 1. Unreal Engine Shipping binary detection
        bool isUnrealShipping = stemLower.EndsWith("-win64-shipping", StringComparison.Ordinal) ||
                                stemLower.EndsWith("-win32-shipping", StringComparison.Ordinal);
        if (isUnrealShipping)
        {
            score += 80;
            reasons.Add("Unreal Engine shipping binary");
        }
        else if (hasShippingExe && depth == 0 && fileSize < 2_000_000)
        {
            score -= 22;
            reasons.Add("Unreal outer wrapper stub");
        }

        // Penalize secondary variants (Trial / Showcase / Demo / EAC wrapper) so primary binary wins cleanly
        if (SecondaryVariantTokens.Any(v => stemLower.Contains(v, StringComparison.Ordinal)))
        {
            score -= 22;
            reasons.Add("Secondary/variant executable");
        }

        // 2. Utility & launcher token checks
        var stemTokens = Tokenize(stem);
        bool matchesUtility = UtilityNameTokens.Any(u => stemTokens.Contains(u) || stemLower.Contains(u, StringComparison.Ordinal));
        bool matchesLauncher = LauncherTokens.Any(l => stemTokens.Contains(l) || stemLower.EndsWith(l, StringComparison.Ordinal));

        if (matchesUtility)
        {
            score -= 65;
            isLauncherOrUtility = true;
            reasons.Add("Utility/setup keyword in name");
        }
        else if (matchesLauncher)
        {
            score -= 30;
            isLauncherOrUtility = true;
            reasons.Add("Launcher/bootstrapper keyword in name");
        }

        // 3. Name similarity with folder / title
        int titleScore = ComputeNameSimilarityScore(stem, referenceTitle, stemTokens, referenceTokens);
        if (titleScore > 0)
        {
            score += titleScore;
            reasons.Add($"Title match (+{titleScore})");
        }

        // 4. PE metadata scoring
        var combinedMeta = $"{productName} {fileDescription}".ToLowerInvariant();
        if (UtilityMetadataKeywords.Any(k => combinedMeta.Contains(k, StringComparison.Ordinal)))
        {
            score -= 80;
            isLauncherOrUtility = true;
            reasons.Add("Utility metadata description");
        }
        else if (!string.IsNullOrWhiteSpace(productName) && HasTokenOverlap(Tokenize(productName), referenceTokens))
        {
            score += 25;
            reasons.Add("PE ProductName matches title");
        }

        if (!string.IsNullOrWhiteSpace(companyName))
        {
            var cLower = companyName.ToLowerInvariant();
            if ((cLower.Contains("microsoft") || cLower.Contains("python") || cLower.Contains("google") ||
                 cLower.Contains("7-zip") || cLower.Contains("nvidia") || cLower.Contains("brave") ||
                 cLower.Contains("videolan") || cLower.Contains("win.rar"))
                && titleScore < 30)
            {
                score -= 55;
                isLauncherOrUtility = true;
                reasons.Add("System/non-game publisher");
            }
        }

        // 5. Adjacent engine indicators (Unity, Godot, RPG Maker, Steam/EOS, DirectX/SDL)
        bool isUnityExe = File.Exists(Path.Combine(exeDir, "UnityPlayer.dll")) ||
                          Directory.Exists(Path.Combine(exeDir, $"{stem}_Data"));
        if (isUnityExe && !isLauncherOrUtility)
        {
            score += 45;
            reasons.Add("Unity runtime detected");
        }

        if (File.Exists(Path.Combine(exeDir, $"{stem}.pck")))
        {
            score += 45;
            reasons.Add("Godot .pck archive match");
        }

        if (File.Exists(Path.Combine(exeDir, "nw.dll")) || File.Exists(Path.Combine(exeDir, "Game.rgss3a")))
        {
            score += 30;
            reasons.Add("RPG Maker / NW.js runtime");
        }

        if (File.Exists(Path.Combine(exeDir, "steam_api64.dll")) ||
            File.Exists(Path.Combine(exeDir, "steam_api.dll")) ||
            File.Exists(Path.Combine(exeDir, "EOSSDK-Win64-Shipping.dll")) ||
            File.Exists(Path.Combine(exeDir, "Galaxy64.dll")))
        {
            score += 18;
            reasons.Add("Game platform SDK nearby");
        }

        if (File.Exists(Path.Combine(exeDir, "SDL2.dll")) ||
            File.Exists(Path.Combine(exeDir, "fmod.dll")) ||
            File.Exists(Path.Combine(exeDir, "fmod64.dll")) ||
            File.Exists(Path.Combine(exeDir, "bink2w64.dll")) ||
            File.Exists(Path.Combine(exeDir, "dstorage.dll")) ||
            File.Exists(Path.Combine(exeDir, "nvngx_dlss.dll")))
        {
            score += 14;
            reasons.Add("Game engine libraries nearby");
        }

        // 6. Directory depth & architecture preference
        if (depth == 0)
        {
            score += 18;
            reasons.Add("Root game directory");
        }
        else if (relLower.Contains("binaries\\win64", StringComparison.Ordinal) ||
                 relLower.Contains("\\x64\\", StringComparison.Ordinal) ||
                 relLower.StartsWith("bin\\", StringComparison.Ordinal))
        {
            score += 14;
            reasons.Add("Standard binary subdirectory");
        }
        else if (depth >= 2)
        {
            score -= 8;
        }

        if (stemLower.Contains("64", StringComparison.Ordinal) || relLower.Contains("win64", StringComparison.Ordinal) || relLower.Contains("x64", StringComparison.Ordinal))
        {
            score += 8;
            reasons.Add("64-bit build");
        }

        // 7. File size heuristics
        if (fileSize >= 10 * 1024 * 1024)
        {
            score += 24;
            reasons.Add("Large game binary");
        }
        else if (fileSize >= 1 * 1024 * 1024)
        {
            score += 12;
        }
        else if (fileSize >= 150 * 1024)
        {
            score += 4;
        }
        else if (!isUnityExe)
        {
            score -= 18;
            reasons.Add("Very small stub executable");
        }

        return new ExecutableCandidate
        {
            FullPath = fullPath,
            RelativePath = relativePath,
            FileName = fileName,
            FileSizeBytes = fileSize,
            ProductName = productName,
            FileDescription = fileDescription,
            CompanyName = companyName,
            Score = score,
            Reasons = reasons,
            IsLikelyLauncherOrUtility = isLauncherOrUtility
        };
    }

    private static bool IsHardRejectedByName(string stem, string relativePath)
    {
        var lower = stem.ToLowerInvariant();
        var relLower = relativePath.ToLowerInvariant();

        if (HardRejectExactNames.Contains(lower) ||
            lower.StartsWith("unins", StringComparison.Ordinal) ||
            lower.StartsWith("setup", StringComparison.Ordinal) ||
            lower.StartsWith("install", StringComparison.Ordinal) ||
            lower.EndsWith("_setup", StringComparison.Ordinal) ||
            lower.EndsWith("-setup", StringComparison.Ordinal) ||
            lower.EndsWith("_installer", StringComparison.Ordinal) ||
            lower.EndsWith("-installer", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var token in HardRejectTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (relLower.Contains("\\_commonredist\\", StringComparison.Ordinal) ||
            relLower.Contains("\\redist\\", StringComparison.Ordinal) ||
            relLower.Contains("\\directx\\", StringComparison.Ordinal) ||
            relLower.Contains("\\engine\\extras\\", StringComparison.Ordinal) ||
            relLower.Contains("\\thirdparty\\", StringComparison.Ordinal) ||
            relLower.Contains("\\__installer\\", StringComparison.Ordinal) ||
            relLower.Contains("\\prerequisites\\", StringComparison.Ordinal) ||
            relLower.Contains("\\easyanticheat\\", StringComparison.Ordinal) ||
            relLower.Contains("\\battleye\\", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static int ComputeNameSimilarityScore(
        string exeStem,
        string referenceTitle,
        HashSet<string> stemTokens,
        HashSet<string> referenceTokens)
    {
        var cleanExe = AlphaNumOnly(exeStem);
        var cleanRef = AlphaNumOnly(referenceTitle);

        if (string.IsNullOrEmpty(cleanExe) || string.IsNullOrEmpty(cleanRef))
        {
            return 0;
        }

        if (string.Equals(cleanExe, cleanRef, StringComparison.OrdinalIgnoreCase))
        {
            return 65;
        }

        var strippedExe = cleanExe
            .Replace("win64shipping", "", StringComparison.OrdinalIgnoreCase)
            .Replace("win32shipping", "", StringComparison.OrdinalIgnoreCase)
            .Replace("x64", "", StringComparison.OrdinalIgnoreCase)
            .Replace("win64", "", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(strippedExe) && string.Equals(strippedExe, cleanRef, StringComparison.OrdinalIgnoreCase))
        {
            return 60;
        }

        if (cleanExe.Length >= 4 && (cleanRef.Contains(cleanExe, StringComparison.OrdinalIgnoreCase) ||
                                     cleanExe.Contains(cleanRef, StringComparison.OrdinalIgnoreCase)))
        {
            return 42;
        }

        // Acronym match: e.g. "Phantom Blade Zero" -> "PBZ", "EA SPORTS FC 27" -> "FC27", "Cyberpunk 2077" -> "cp2077"
        var orderedWords = WordTokenRegex().Matches(referenceTitle)
            .Select(static m => m.Value)
            .Where(static w => w.Length > 0)
            .ToList();

        if (orderedWords.Count >= 2)
        {
            var acronym = string.Concat(orderedWords.Select(static w => w[0]));
            if (acronym.Length >= 2 &&
                (string.Equals(cleanExe, acronym, StringComparison.OrdinalIgnoreCase) ||
                 cleanExe.StartsWith(acronym, StringComparison.OrdinalIgnoreCase)))
            {
                return 40;
            }
        }

        // Check if exe matches the last two tokens concatenated (e.g., "EA SPORTS FC 27" -> "FC27")
        if (orderedWords.Count >= 2)
        {
            var tailPair = orderedWords[^2] + orderedWords[^1];
            if (tailPair.Length >= 3 && string.Equals(cleanExe, tailPair, StringComparison.OrdinalIgnoreCase))
            {
                return 52;
            }
        }

        if (stemTokens.Count == 0 || referenceTokens.Count == 0)
        {
            return 0;
        }

        int overlap = stemTokens.Count(t => referenceTokens.Contains(t));
        if (overlap == 0)
        {
            return 0;
        }

        double ratio = (double)overlap / Math.Max(stemTokens.Count, referenceTokens.Count);
        return (int)Math.Round(ratio * 45);
    }

    private static bool HasTokenOverlap(HashSet<string> a, HashSet<string> b)
    {
        return a.Count > 0 && b.Count > 0 && a.Overlaps(b);
    }

    private static HashSet<string> Tokenize(string? input)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(input))
        {
            return result;
        }

        var spaced = CamelCaseSplitRegex().Replace(input, "$1 $2");
        foreach (Match m in WordTokenRegex().Matches(spaced))
        {
            var token = m.Value.ToLowerInvariant();
            if (token.Length >= 2 && token is not ("the" or "and" or "for" or "with" or "win64" or "win32" or "x64" or "x86" or "exe" or "game" or "shipping"))
            {
                result.Add(token);
            }
        }

        return result;
    }

    private static string AlphaNumOnly(string input) => NonAlphaNumRegex().Replace(input, string.Empty);

    private static string? CleanMeta(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    [GeneratedRegex(@"([a-z])([A-Z])")]
    private static partial Regex CamelCaseSplitRegex();

    [GeneratedRegex(@"[A-Za-z0-9]+")]
    private static partial Regex WordTokenRegex();

    [GeneratedRegex(@"[^A-Za-z0-9]")]
    private static partial Regex NonAlphaNumRegex();
}
