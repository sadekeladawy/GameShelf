using System.IO;
using GameShelf.Core.Discovery;
using GameShelf.Core.Models;
using Xunit;

namespace GameShelf.Tests;

public sealed class DiscoveryProvidersTests : IDisposable
{
    private readonly string _tempRoot;

    public DiscoveryProvidersTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "GameShelf_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    private static void CreateFakeFile(string path, int sizeBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[sizeBytes];
        // Write minimal MZ header so it looks like a binary
        if (sizeBytes >= 2)
        {
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
        }
        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public async Task SteamDiscovery_DetectsMultiLibraryGamesAndFiltersRedistributables()
    {
        var steamPrimary = Path.Combine(_tempRoot, "SteamPrimary");
        var steamSecondary = Path.Combine(_tempRoot, "Second Drive (D)", "SteamLibrary");

        Directory.CreateDirectory(Path.Combine(steamPrimary, "steamapps", "common", "Hades"));
        Directory.CreateDirectory(Path.Combine(steamSecondary, "steamapps", "common", "Café & Knight's Tale (2025)"));
        Directory.CreateDirectory(Path.Combine(steamPrimary, "steamapps", "common", "Steamworks Shared"));

        CreateFakeFile(Path.Combine(steamPrimary, "steamapps", "common", "Hades", "Hades.exe"), 2_500_000);
        CreateFakeFile(Path.Combine(steamSecondary, "steamapps", "common", "Café & Knight's Tale (2025)", "KnightsTale.exe"), 3_000_000);

        // Local Steam artwork cache test
        var artCache = Path.Combine(steamPrimary, "appcache", "librarycache");
        Directory.CreateDirectory(artCache);
        CreateFakeFile(Path.Combine(artCache, "1145360_library_600x900.jpg"), 2048);
        CreateFakeFile(Path.Combine(artCache, "1145360_library_hero.jpg"), 4096);

        var escapedPrimary = steamPrimary.Replace("\\", "\\\\");
        var escapedSecondary = steamSecondary.Replace("\\", "\\\\");

        await File.WriteAllTextAsync(Path.Combine(steamPrimary, "steamapps", "libraryfolders.vdf"), $$"""
            "libraryfolders"
            {
                "0"
                {
                    "path" "{{escapedPrimary}}"
                }
                "1"
                {
                    "path" "{{escapedSecondary}}"
                }
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(steamPrimary, "steamapps", "appmanifest_1145360.acf"), """
            "AppState"
            {
                "appid" "1145360"
                "name" "Hades"
                "StateFlags" "4"
                "installdir" "Hades"
            }
            """);

        // Steamworks Common Redistributables must be ignored
        await File.WriteAllTextAsync(Path.Combine(steamPrimary, "steamapps", "appmanifest_228980.acf"), """
            "AppState"
            {
                "appid" "228980"
                "name" "Steamworks Common Redistributables"
                "StateFlags" "4"
                "installdir" "Steamworks Shared"
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(steamSecondary, "steamapps", "appmanifest_999001.acf"), """
            "AppState"
            {
                "appid" "999001"
                "name" "Café & Knight's Tale (2025)"
                "StateFlags" "4"
                "installdir" "Café & Knight's Tale (2025)"
            }
            """);

        var provider = new SteamDiscoveryProvider(new ExecutableDetector(), [steamPrimary]);
        var discovered = await provider.DiscoverAsync(new AppSettings { EnableSteamScan = true });

        Assert.Equal(2, discovered.Count);
        var hades = discovered.Single(g => g.PlatformGameId == "1145360");
        Assert.Equal("Hades", hades.Title);
        Assert.Equal("steam://rungameid/1145360", hades.LaunchUri);
        Assert.EndsWith("Hades.exe", hades.PrimaryExecutablePath);
        Assert.True(hades.IsInstalled);

        var special = discovered.Single(g => g.PlatformGameId == "999001");
        Assert.Equal("Café & Knight's Tale (2025)", special.Title);
        Assert.EndsWith("KnightsTale.exe", special.PrimaryExecutablePath);

        // Verify local Steam artwork discovery
        var (cover, hero) = SteamDiscoveryProvider.FindLocalSteamArtwork("1145360", [steamPrimary]);
        Assert.NotNull(cover);
        Assert.NotNull(hero);
    }

    [Fact]
    public async Task EpicDiscovery_ParsesItemManifestsAndLauncherInstalledAndSkipsDlcs()
    {
        var manifestDir = Path.Combine(_tempRoot, "EpicManifests");
        Directory.CreateDirectory(manifestDir);

        var game1Dir = Path.Combine(_tempRoot, "Custom Epic Dir", "Alan Wake 2");
        var game2Dir = Path.Combine(_tempRoot, "Custom Epic Dir", "Rocket League");
        CreateFakeFile(Path.Combine(game1Dir, "AlanWake2.exe"), 5_000_000);
        CreateFakeFile(Path.Combine(game2Dir, "Binaries", "Win64", "RocketLeague.exe"), 4_000_000);

        await File.WriteAllTextAsync(Path.Combine(manifestDir, "game1.item"), $$"""
            {
                "DisplayName": "Alan Wake 2",
                "InstallLocation": "{{game1Dir.Replace("\\", "\\\\")}}",
                "LaunchExecutable": "AlanWake2.exe",
                "LaunchCommand": "-dx12",
                "AppName": "AlanWake2App",
                "MainGameAppName": "AlanWake2App",
                "CatalogNamespace": "ns123",
                "CatalogItemId": "item456",
                "bIsIncompleteInstall": false,
                "AppCategories": ["games"]
            }
            """);

        // DLC entry should be filtered out
        await File.WriteAllTextAsync(Path.Combine(manifestDir, "dlc1.item"), $$"""
            {
                "DisplayName": "Alan Wake 2 Deluxe DLC",
                "InstallLocation": "{{game1Dir.Replace("\\", "\\\\")}}",
                "AppName": "AlanWake2DLC",
                "MainGameAppName": "AlanWake2App",
                "bIsIncompleteInstall": false,
                "AppCategories": ["addons"]
            }
            """);

        // Unreal Engine installation should be filtered out
        await File.WriteAllTextAsync(Path.Combine(manifestDir, "ue5.item"), $$"""
            {
                "DisplayName": "Unreal Engine 5.4",
                "InstallLocation": "{{game1Dir.Replace("\\", "\\\\")}}",
                "AppName": "UE_5.4",
                "AppCategories": ["engines"]
            }
            """);

        var installedDat = Path.Combine(_tempRoot, "LauncherInstalled.dat");
        await File.WriteAllTextAsync(installedDat, $$"""
            {
                "InstallationList": [
                    {
                        "InstallLocation": "{{game2Dir.Replace("\\", "\\\\")}}",
                        "NamespaceId": "sugar",
                        "ItemId": "rlitem",
                        "AppName": "Sugar"
                    }
                ]
            }
            """);

        var provider = new EpicDiscoveryProvider(new ExecutableDetector(), [manifestDir], [installedDat]);
        var discovered = await provider.DiscoverAsync(new AppSettings { EnableEpicScan = true });

        Assert.Equal(2, discovered.Count);
        var aw2 = discovered.Single(g => g.Title == "Alan Wake 2");
        Assert.Equal(GamePlatform.Epic, aw2.Platform);
        Assert.Equal("-dx12", aw2.LaunchArguments);
        Assert.Contains("com.epicgames.launcher://apps/ns123%3Aitem456%3AAlanWake2App", aw2.LaunchUri);
        Assert.EndsWith("AlanWake2.exe", aw2.PrimaryExecutablePath);

        var rl = discovered.Single(g => g.Title == "Rocket League");
        Assert.EndsWith("RocketLeague.exe", rl.PrimaryExecutablePath);
    }

    [Fact]
    public void ExecutableDetector_RanksUnrealUnityAndFlagsAmbiguousMultiExeGames()
    {
        var detector = new ExecutableDetector();

        // 1. Unreal Engine game with Shipping exe + wrapper + crash/cef/prereq utilities
        var unrealDir = Path.Combine(_tempRoot, "Star Odyssey");
        CreateFakeFile(Path.Combine(unrealDir, "StarOdyssey.exe"), 180_000);
        CreateFakeFile(Path.Combine(unrealDir, "StarOdyssey", "Binaries", "Win64", "StarOdyssey-Win64-Shipping.exe"), 18_000_000);
        CreateFakeFile(Path.Combine(unrealDir, "Engine", "Binaries", "Win64", "CrashReportClient.exe"), 2_000_000);
        CreateFakeFile(Path.Combine(unrealDir, "Engine", "Binaries", "Win64", "UnrealCEFSubProcess.exe"), 1_500_000);
        CreateFakeFile(Path.Combine(unrealDir, "Engine", "Extras", "Redist", "UEPrereqSetup_x64.exe"), 9_000_000);
        CreateFakeFile(Path.Combine(unrealDir, "unins000.exe"), 1_200_000);

        var ueCandidates = detector.DetectCandidates(unrealDir, "Star Odyssey");
        Assert.NotEmpty(ueCandidates);
        Assert.Equal("StarOdyssey-Win64-Shipping.exe", ueCandidates[0].FileName);
        Assert.Equal(DetectionConfidence.High, detector.EvaluateConfidence(ueCandidates, out _));

        // 2. Unity game with UnityPlayer.dll + UnityCrashHandler64 + redist
        var unityDir = Path.Combine(_tempRoot, "Hollow Spire");
        CreateFakeFile(Path.Combine(unityDir, "HollowSpire.exe"), 640_000);
        CreateFakeFile(Path.Combine(unityDir, "UnityPlayer.dll"), 250_000);
        CreateFakeFile(Path.Combine(unityDir, "UnityCrashHandler64.exe"), 1_400_000);
        CreateFakeFile(Path.Combine(unityDir, "_CommonRedist", "vcredist_x64.exe"), 15_000_000);

        var unityCandidates = detector.DetectCandidates(unityDir, "Hollow Spire");
        Assert.Single(unityCandidates);
        Assert.Equal("HollowSpire.exe", unityCandidates[0].FileName);
        Assert.Equal(DetectionConfidence.High, detector.EvaluateConfidence(unityCandidates, out _));

        // 3. Ambiguous multi-executable folder -> NeedsReview!
        var ambiguousDir = Path.Combine(_tempRoot, "Arcade Collection");
        CreateFakeFile(Path.Combine(ambiguousDir, "ArcadePartOne.exe"), 5_000_000);
        CreateFakeFile(Path.Combine(ambiguousDir, "ArcadePartTwo.exe"), 5_000_000);

        var ambCandidates = detector.DetectCandidates(ambiguousDir, "Arcade Collection");
        Assert.Equal(2, ambCandidates.Count);
        var confidence = detector.EvaluateConfidence(ambCandidates, out var reason);
        Assert.Equal(DetectionConfidence.NeedsReview, confidence);
        Assert.NotNull(reason);

        // 4. Utility-only folder -> ignored cleanly
        var utilDir = Path.Combine(_tempRoot, "InstallerOnly");
        CreateFakeFile(Path.Combine(utilDir, "setup.exe"), 5_000_000);
        CreateFakeFile(Path.Combine(utilDir, "unins000.exe"), 1_000_000);
        CreateFakeFile(Path.Combine(utilDir, "dxsetup.exe"), 500_000);

        var utilCandidates = detector.DetectCandidates(utilDir, "InstallerOnly");
        Assert.Empty(utilCandidates);
    }

    [Fact]
    public async Task GenericDiscovery_RespectsExclusionsSpecialCharsCancellationAndDoesNotModifyFiles()
    {
        var gamesRoot = Path.Combine(_tempRoot, "My Portable Games");
        var excludedDir = Path.Combine(gamesRoot, "SecretExcluded");
        var validGameDir = Path.Combine(gamesRoot, "Éclair's Quest! [Portable]");
        var nestedCatDir1 = Path.Combine(gamesRoot, "Indie", "Celeste");
        var nestedCatDir2 = Path.Combine(gamesRoot, "Indie", "Hollow Knight");

        var validExe = Path.Combine(validGameDir, "EclairsQuest.exe");
        var nestedExe1 = Path.Combine(nestedCatDir1, "Celeste.exe");
        var nestedExe2 = Path.Combine(nestedCatDir2, "HollowKnight.exe");
        CreateFakeFile(validExe, 3_000_000);
        CreateFakeFile(Path.Combine(validGameDir, "UnityPlayer.dll"), 100_000);
        CreateFakeFile(nestedExe1, 4_000_000);
        CreateFakeFile(nestedExe2, 4_500_000);
        CreateFakeFile(Path.Combine(excludedDir, "ShouldIgnore.exe"), 4_000_000);

        var beforeWriteTime = File.GetLastWriteTimeUtc(validExe);
        var beforeLength = new FileInfo(validExe).Length;

        var settings = new AppSettings
        {
            EnableGenericFolderScan = true,
            ScanDirectories = [gamesRoot],
            ExcludedDirectories = [excludedDir]
        };

        var reported = new List<ScanProgress>();
        var progress = new Progress<ScanProgress>(p => reported.Add(p));
        var provider = new GenericFolderDiscoveryProvider(new ExecutableDetector(), logger: null, disableFixedDriveAutoRoots: true);
        var found = await provider.DiscoverAsync(settings, progress);

        Assert.Equal(3, found.Count);
        Assert.Contains(found, g => g.Title == "Éclair's Quest!" && g.PrimaryExecutablePath == validExe);
        Assert.Contains(found, g => g.Title == "Celeste" && g.PrimaryExecutablePath == nestedExe1);
        Assert.Contains(found, g => g.Title == "Hollow Knight" && g.PrimaryExecutablePath == nestedExe2);
        Assert.DoesNotContain(found, g => g.InstallDirectory.Contains("SecretExcluded"));

        // Verify original files were NEVER modified
        Assert.Equal(beforeWriteTime, File.GetLastWriteTimeUtc(validExe));
        Assert.Equal(beforeLength, new FileInfo(validExe).Length);

        // Verify cancellation works immediately
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.DiscoverAsync(settings, null, cts.Token));
    }
}
