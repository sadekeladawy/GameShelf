using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

/// <summary>
/// Full v1.3.0 artwork pipeline:
/// 1. User custom cover (always wins, never overwritten)
/// 2. Steam local librarycache (including modern hashed/numbered subfolders) -> Steam CDN 600x900
/// 3. SteamGridDB (when API key configured; strict normalized-title matching >= 0.85; 600x900/342x482 static SFW grids + heroes)
/// 4. Xbox / Microsoft Store AppxManifest.xml logo assets (ICON-class -> generated cover)
/// 5. Epic/GOG/EA/Ubisoft -> SteamGridDB if available, else continue
/// 6. Highest-resolution EXE/ICO/Registry/Shortcut icon -> pre-rendered 600x900 PNG generated cover
/// Rate-limited (max 3 concurrent remote requests), exponential backoff retry, 7-day failure memory, 100% offline safe.
/// </summary>
public sealed class ArtworkService : IArtworkService, IDisposable
{
    private const string SteamCdnBaseUrl = "https://cdn.cloudflare.steamstatic.com/steam/apps";
    private const string GeneratedTemplateVersion = "v1.3.0";
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromDays(7);

    private readonly AppPaths _paths;
    private readonly IGameRepository _repository;
    private readonly IIconExtractor _iconExtractor;
    private readonly IGeneratedCoverRenderer? _coverRenderer;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IArtworkProvider _artworkProvider;
    private readonly bool _ownsArtworkProvider;
    private readonly IEnumerable<string>? _overrideSteamRoots;
    private readonly SemaphoreSlim _remoteRateLimit = new(3, 3);
    private readonly int _retryBaseDelayMs;

    public ArtworkServiceStatus ArtworkServiceStatus => _artworkProvider.Status;
    public bool IsArtworkProviderAvailable => _artworkProvider.IsAvailable;
    public event EventHandler<ArtworkServiceStatus>? ArtworkServiceStatusChanged;

    public ArtworkService(
        AppPaths paths,
        IGameRepository repository,
        IIconExtractor iconExtractor,
        HttpClient? httpClient = null,
        IEnumerable<string>? overrideSteamRoots = null,
        IGeneratedCoverRenderer? coverRenderer = null,
        int retryBaseDelayMs = 450,
        IArtworkProvider? artworkProvider = null)
    {
        _paths = paths;
        _repository = repository;
        _iconExtractor = iconExtractor;
        _coverRenderer = coverRenderer;
        _overrideSteamRoots = overrideSteamRoots;
        _retryBaseDelayMs = Math.Max(0, retryBaseDelayMs);

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("GameShelf/1.6");
            _ownsHttpClient = true;
        }

        if (artworkProvider is not null)
        {
            _artworkProvider = artworkProvider;
            _ownsArtworkProvider = false;
        }
        else
        {
            _artworkProvider = ArtworkProviderFactory.CreateDefault(_httpClient, _remoteRateLimit, _retryBaseDelayMs);
            _ownsArtworkProvider = true;
        }

        _artworkProvider.StatusChanged += OnArtworkProviderStatusChanged;
    }

    private void OnArtworkProviderStatusChanged(object? sender, ArtworkServiceStatus status)
    {
        ArtworkServiceStatusChanged?.Invoke(this, status);
    }

    public async Task<ArtworkResult> FetchArtworkAsync(
        Game game,
        AppSettings settings,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectoriesExist();

        // Priority 1: User's custom cover ALWAYS wins and is NEVER overwritten
        if (game.UserCustomizedCover && FileExists(game.CoverImagePath))
        {
            var customResult = new ArtworkResult
            {
                CoverImagePath = game.CoverImagePath,
                CoverKind = CoverKind.CustomCover,
                BackgroundImagePath = FileExists(game.BackgroundImagePath) ? game.BackgroundImagePath : null,
                IconImagePath = FileExists(game.IconImagePath) ? game.IconImagePath : null,
                IconPixelWidth = game.IconPixelWidth,
                IconPixelHeight = game.IconPixelHeight,
                GeneratedCoverSignature = game.GeneratedCoverSignature,
                ArtworkLastFailedUtc = game.ArtworkLastFailedUtc,
                ReleaseYear = game.ReleaseYear,
                Source = "Custom Cover"
            };

            if (game.CoverKind != CoverKind.CustomCover || string.IsNullOrWhiteSpace(game.AmbientColorHex))
            {
                game.CoverKind = CoverKind.CustomCover;
                customResult.AmbientColorHex = game.AmbientColorHex ?? DominantColorExtractor.ExtractDominantHex(game.CoverImagePath);
                await PersistMetadataAsync(game, customResult, cancellationToken).ConfigureAwait(false);
                customResult.CoverChanged = true;
            }
            else
            {
                customResult.AmbientColorHex = game.AmbientColorHex;
            }

            return customResult;
        }

        var result = new ArtworkResult
        {
            CoverImagePath = !forceRefresh && FileExists(game.CoverImagePath) ? game.CoverImagePath : null,
            CoverKind = !forceRefresh && FileExists(game.CoverImagePath) ? game.CoverKind : CoverKind.None,
            BackgroundImagePath = !forceRefresh && FileExists(game.BackgroundImagePath) ? game.BackgroundImagePath : null,
            IconImagePath = !forceRefresh && FileExists(game.IconImagePath) ? game.IconImagePath : null,
            IconPixelWidth = !forceRefresh ? game.IconPixelWidth : 0,
            IconPixelHeight = !forceRefresh ? game.IconPixelHeight : 0,
            GeneratedCoverSignature = !forceRefresh ? game.GeneratedCoverSignature : null,
            ArtworkLastFailedUtc = forceRefresh ? null : game.ArtworkLastFailedUtc,
            ReleaseYear = game.ReleaseYear
        };

        // Classify legacy v1.2.x cached covers (CoverKind == None but CoverImagePath exists)
        if (result.CoverImagePath is not null && result.CoverKind == CoverKind.None)
        {
            var dim = ImageMetadataHelper.InspectImageFile(result.CoverImagePath);
            if (dim is not null && dim.IsRealCover)
            {
                result.CoverKind = CoverKind.RealCover;
            }
            else
            {
                // Reject legacy landscape header.jpg or tiny icon mistakenly stored as cover
                result.CoverImagePath = null;
                result.CoverKind = CoverKind.None;
            }
        }

        // If we already have a real poster and aren't force-refreshing, validate it still exists
        bool hasRealCover = result.CoverKind == CoverKind.RealCover && FileExists(result.CoverImagePath);
        if (!hasRealCover && result.CoverKind == CoverKind.RealCover)
        {
            result.CoverImagePath = null;
            result.CoverKind = CoverKind.None;
        }

        bool inFailureCooldown = !forceRefresh &&
                                 result.ArtworkLastFailedUtc.HasValue &&
                                 (DateTime.UtcNow - result.ArtworkLastFailedUtc.Value) < FailureCooldown;

        bool attemptedRemoteForRealCover = false;

        // Priority 2a: Steam local librarycache (instant, 100% offline, supports numbered/hashed subfolders)
        if (game.Platform == GamePlatform.Steam &&
            !string.IsNullOrWhiteSpace(game.PlatformGameId) &&
            settings.PreferLocalSteamArtwork &&
            (!hasRealCover || result.BackgroundImagePath is null))
        {
            var (steamCover, steamHero) = SteamDiscoveryProvider.FindLocalSteamArtwork(game.PlatformGameId, _overrideSteamRoots);

            if (!hasRealCover && steamCover is not null && IsValidRealCoverFile(steamCover))
            {
                var cached = CopyToCache(steamCover, _paths.CoversCacheDirectory, $"{game.Id}_steam");
                if (cached is not null)
                {
                    result.CoverImagePath = cached;
                    result.CoverKind = CoverKind.RealCover;
                    result.Source = "Steam Local Cache";
                    result.ArtworkLastFailedUtc = null;
                    hasRealCover = true;
                }
            }

            if (result.BackgroundImagePath is null && steamHero is not null)
            {
                var cachedHero = CopyToCache(steamHero, _paths.BackgroundsCacheDirectory, $"{game.Id}_steam_bg");
                if (cachedHero is not null)
                {
                    result.BackgroundImagePath = cachedHero;
                    result.Source ??= "Steam Local Cache";
                }
            }
        }

        // Priority 2b: Steam CDN fallback (vertical 600x900 only, never landscape header.jpg as card cover)
        if (game.Platform == GamePlatform.Steam &&
            !string.IsNullOrWhiteSpace(game.PlatformGameId) &&
            settings.AutoFetchArtwork &&
            !inFailureCooldown &&
            (!hasRealCover || result.BackgroundImagePath is null))
        {
            try
            {
                var appId = Uri.EscapeDataString(game.PlatformGameId.Trim());

                if (!hasRealCover)
                {
                    attemptedRemoteForRealCover = true;
                    var cdnCover = await DownloadRealCoverAsync(
                        $"{SteamCdnBaseUrl}/{appId}/library_600x900.jpg",
                        _paths.CoversCacheDirectory,
                        $"{game.Id}_steamcdn",
                        cancellationToken).ConfigureAwait(false);

                    if (cdnCover is not null)
                    {
                        result.CoverImagePath = cdnCover;
                        result.CoverKind = CoverKind.RealCover;
                        result.Source = "Steam CDN";
                        result.ArtworkLastFailedUtc = null;
                        hasRealCover = true;
                    }
                }

                if (result.BackgroundImagePath is null)
                {
                    var cdnHero = await DownloadToCacheAsync(
                        $"{SteamCdnBaseUrl}/{appId}/library_hero.jpg",
                        _paths.BackgroundsCacheDirectory,
                        $"{game.Id}_steamcdn_bg",
                        cancellationToken).ConfigureAwait(false);

                    if (cdnHero is not null)
                    {
                        result.BackgroundImagePath = cdnHero;
                        result.Source ??= "Steam CDN";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Offline or transient failure: continue safely
            }
        }

        // Priority 3 (& 5 for Epic/GOG/EA/Ubisoft): SteamGridDB via built-in Direct or Proxy provider
        bool providerDisabledDuringAttempt = false;
        if (settings.AutoFetchArtwork &&
            !inFailureCooldown &&
            _artworkProvider.IsAvailable &&
            (!hasRealCover || result.BackgroundImagePath is null || !result.ReleaseYear.HasValue))
        {
            bool attemptedProviderForCover = !hasRealCover;
            if (attemptedProviderForCover) attemptedRemoteForRealCover = true;
            try
            {
                bool gotSgdbCover = await TryFetchFromArtworkProviderAsync(
                    game,
                    result,
                    needCover: !hasRealCover,
                    cancellationToken).ConfigureAwait(false);

                if (gotSgdbCover)
                {
                    hasRealCover = true;
                    result.ArtworkLastFailedUtc = null;
                }
                else if (attemptedProviderForCover && (!_artworkProvider.IsAvailable || _artworkProvider.Status == ArtworkServiceStatus.Unavailable))
                {
                    // Do not lock games into a 7-day cooldown when the service was offline or disabled by 401/403
                    providerDisabledDuringAttempt = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Offline or transient failure: continue safely
                if (attemptedProviderForCover) providerDisabledDuringAttempt = true;
            }
        }

        // Record 7-day failure memory if remote real-cover search ran while reachable and found no real poster
        if (attemptedRemoteForRealCover && !hasRealCover && !providerDisabledDuringAttempt)
        {
            result.ArtworkLastFailedUtc = DateTime.UtcNow;
        }

        // Priority 4 & 6: Extract ICON-class art (Xbox AppxManifest.xml logos or high-res EXE/ICO/Registry/Shortcut icon)
        bool iconHasTransparency = false;
        if (!hasRealCover)
        {
            await EnsureBestIconAsync(game, result, forceRefresh, cancellationToken).ConfigureAwait(false);

            if (FileExists(result.IconImagePath))
            {
                var iconInfo = ImageMetadataHelper.InspectImageFile(result.IconImagePath, checkTransparency: true);
                if (iconInfo is not null)
                {
                    result.IconPixelWidth = iconInfo.Width;
                    result.IconPixelHeight = iconInfo.Height;
                    iconHasTransparency = iconInfo.HasTransparency;
                }
            }

            // Render / reuse crisp 600x900 generated cover PNG
            await EnsureGeneratedCoverAsync(game, settings, result, iconHasTransparency, forceRegenerate: forceRefresh, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (result.IconImagePath is null && !string.IsNullOrWhiteSpace(game.ExecutablePath) && File.Exists(game.ExecutablePath))
        {
            // Keep high-res icon cached opportunistically for metadata even when real cover exists
            await EnsureBestIconAsync(game, result, forceRefresh: false, cancellationToken).ConfigureAwait(false);
        }

        // Compute dominant cover ambient color ONCE when cover changes or is not yet cached
        bool coverPathChanged = !string.Equals(result.CoverImagePath, game.CoverImagePath, StringComparison.OrdinalIgnoreCase) || result.CoverChanged;
        if (FileExists(result.CoverImagePath) && (coverPathChanged || string.IsNullOrWhiteSpace(game.AmbientColorHex)))
        {
            result.AmbientColorHex = await Task.Run(() => DominantColorExtractor.ExtractDominantHex(result.CoverImagePath), cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            result.AmbientColorHex = game.AmbientColorHex;
        }

        // Persist if anything changed
        bool changed =
            !string.Equals(result.CoverImagePath, game.CoverImagePath, StringComparison.OrdinalIgnoreCase) ||
            result.CoverKind != game.CoverKind ||
            !string.Equals(result.BackgroundImagePath, game.BackgroundImagePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(result.IconImagePath, game.IconImagePath, StringComparison.OrdinalIgnoreCase) ||
            result.IconPixelWidth != game.IconPixelWidth ||
            result.IconPixelHeight != game.IconPixelHeight ||
            !string.Equals(result.GeneratedCoverSignature, game.GeneratedCoverSignature, StringComparison.Ordinal) ||
            !string.Equals(result.AmbientColorHex, game.AmbientColorHex, StringComparison.OrdinalIgnoreCase) ||
            result.ArtworkLastFailedUtc != game.ArtworkLastFailedUtc ||
            result.ReleaseYear != game.ReleaseYear ||
            result.CoverChanged;

        if (changed)
        {
            await PersistMetadataAsync(game, result, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<ArtworkResult> RegenerateGeneratedCoverAsync(
        Game game,
        AppSettings settings,
        bool forceRegenerate = true,
        CancellationToken cancellationToken = default)
    {
        _paths.EnsureDirectoriesExist();

        // Never touch user custom covers or real posters
        if ((game.UserCustomizedCover || game.CoverKind == CoverKind.CustomCover) && FileExists(game.CoverImagePath))
        {
            return new ArtworkResult
            {
                CoverImagePath = game.CoverImagePath,
                CoverKind = CoverKind.CustomCover,
                BackgroundImagePath = game.BackgroundImagePath,
                IconImagePath = game.IconImagePath,
                IconPixelWidth = game.IconPixelWidth,
                IconPixelHeight = game.IconPixelHeight,
                GeneratedCoverSignature = game.GeneratedCoverSignature,
                ArtworkLastFailedUtc = game.ArtworkLastFailedUtc,
                ReleaseYear = game.ReleaseYear,
                Source = "Custom Cover"
            };
        }

        if (game.CoverKind == CoverKind.RealCover && FileExists(game.CoverImagePath))
        {
            return new ArtworkResult
            {
                CoverImagePath = game.CoverImagePath,
                CoverKind = CoverKind.RealCover,
                BackgroundImagePath = game.BackgroundImagePath,
                IconImagePath = game.IconImagePath,
                IconPixelWidth = game.IconPixelWidth,
                IconPixelHeight = game.IconPixelHeight,
                GeneratedCoverSignature = game.GeneratedCoverSignature,
                ArtworkLastFailedUtc = game.ArtworkLastFailedUtc,
                ReleaseYear = game.ReleaseYear,
                Source = "Real Cover"
            };
        }

        var result = new ArtworkResult
        {
            CoverImagePath = game.CoverImagePath,
            CoverKind = game.CoverKind,
            BackgroundImagePath = game.BackgroundImagePath,
            IconImagePath = FileExists(game.IconImagePath) ? game.IconImagePath : null,
            IconPixelWidth = game.IconPixelWidth,
            IconPixelHeight = game.IconPixelHeight,
            GeneratedCoverSignature = game.GeneratedCoverSignature,
            ArtworkLastFailedUtc = game.ArtworkLastFailedUtc,
            ReleaseYear = game.ReleaseYear
        };

        await EnsureBestIconAsync(game, result, forceRefresh: forceRegenerate && result.IconPixelWidth == 0, cancellationToken)
            .ConfigureAwait(false);

        bool iconHasTransparency = false;
        if (FileExists(result.IconImagePath))
        {
            var iconInfo = ImageMetadataHelper.InspectImageFile(result.IconImagePath, checkTransparency: true);
            if (iconInfo is not null)
            {
                result.IconPixelWidth = iconInfo.Width;
                result.IconPixelHeight = iconInfo.Height;
                iconHasTransparency = iconInfo.HasTransparency;
            }
        }

        await EnsureGeneratedCoverAsync(game, settings, result, iconHasTransparency, forceRegenerate, cancellationToken)
            .ConfigureAwait(false);

        if (FileExists(result.CoverImagePath))
        {
            result.AmbientColorHex = await Task.Run(() => DominantColorExtractor.ExtractDominantHex(result.CoverImagePath), cancellationToken)
                .ConfigureAwait(false);
        }

        await PersistMetadataAsync(game, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<ArtworkResult> ResetToAutomaticCoverAsync(
        Game game,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var oldCustomPath = game.UserCustomizedCover ? game.CoverImagePath : null;

        game.UserCustomizedCover = false;
        game.CoverImagePath = null;
        game.CoverKind = CoverKind.None;
        game.GeneratedCoverSignature = null;
        game.ArtworkLastFailedUtc = null;
        await _repository.UpsertGameAsync(game, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(oldCustomPath) && IsInsideDirectory(oldCustomPath, _paths.CustomCoversDirectory))
        {
            try { if (File.Exists(oldCustomPath)) File.Delete(oldCustomPath); } catch { }
        }

        var res = await FetchArtworkAsync(game, settings, forceRefresh: true, cancellationToken).ConfigureAwait(false);
        res.CoverChanged = true;
        return res;
    }

    public async Task<string> ImportCustomCoverAsync(string gameId, string sourceFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Selected cover image file was not found.", sourceFilePath);
        }

        _paths.EnsureDirectoriesExist();
        var ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";

        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var destPath = Path.Combine(_paths.CustomCoversDirectory, $"{gameId}_custom_{stamp}{ext}");

        await Task.Run(() => File.Copy(sourceFilePath, destPath, overwrite: true), cancellationToken).ConfigureAwait(false);

        var game = await _repository.GetByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is not null)
        {
            var oldPath = game.CoverImagePath;
            game.CoverImagePath = destPath;
            game.CoverKind = CoverKind.CustomCover;
            game.UserCustomizedCover = true;
            game.AmbientColorHex = await Task.Run(() => DominantColorExtractor.ExtractDominantHex(destPath), cancellationToken)
                .ConfigureAwait(false);
            await _repository.UpsertGameAsync(game, cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(oldPath) &&
                !string.Equals(oldPath, destPath, StringComparison.OrdinalIgnoreCase) &&
                IsInsideCacheOrCovers(oldPath))
            {
                try { if (File.Exists(oldPath)) File.Delete(oldPath); } catch { }
            }
        }

        return destPath;
    }

    public async Task<string> ImportCustomBackgroundAsync(string gameId, string sourceFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Selected background image file was not found.", sourceFilePath);
        }

        _paths.EnsureDirectoriesExist();
        var ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";

        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var destPath = Path.Combine(_paths.BackgroundsCacheDirectory, $"{gameId}_bgcustom_{stamp}{ext}");

        await Task.Run(() => File.Copy(sourceFilePath, destPath, overwrite: true), cancellationToken).ConfigureAwait(false);

        var game = await _repository.GetByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is not null)
        {
            var oldPath = game.BackgroundImagePath;
            await _repository.UpdateArtworkAsync(gameId, game.CoverImagePath, destPath, game.IconImagePath, game.ReleaseYear, cancellationToken)
                .ConfigureAwait(false);
            TryDeleteIfInsideManagedCache(oldPath);
        }

        return destPath;
    }

    public async Task<long> ClearCacheAsync(bool resetDatabasePaths = true, CancellationToken cancellationToken = default)
    {
        long bytesFreed = 0;

        await Task.Run(() =>
        {
            foreach (var dir in new[] { _paths.CacheDirectory, _paths.CoversCacheDirectory })
            {
                if (!Directory.Exists(dir)) continue;

                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // NEVER delete user custom covers during cache clear!
                    if (IsInsideDirectory(file, _paths.CustomCoversDirectory))
                    {
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(file);
                        long len = info.Length;
                        info.Delete();
                        bytesFreed += len;
                    }
                    catch { }
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        if (resetDatabasePaths)
        {
            var games = await _repository.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
            var updated = new List<Game>();

            foreach (var g in games)
            {
                bool mod = false;

                // Preserve user custom covers untouched!
                if (!g.UserCustomizedCover && IsInsideCacheOrCovers(g.CoverImagePath) && !FileExists(g.CoverImagePath))
                {
                    g.CoverImagePath = null;
                    g.CoverKind = CoverKind.None;
                    g.GeneratedCoverSignature = null;
                    g.AmbientColorHex = null;
                    mod = true;
                }

                if (IsInsideCacheOrCovers(g.BackgroundImagePath) && !FileExists(g.BackgroundImagePath))
                {
                    g.BackgroundImagePath = null;
                    mod = true;
                }

                if (IsInsideCacheOrCovers(g.IconImagePath) && !FileExists(g.IconImagePath))
                {
                    g.IconImagePath = null;
                    g.IconPixelWidth = 0;
                    g.IconPixelHeight = 0;
                    mod = true;
                }

                if (g.ArtworkLastFailedUtc.HasValue)
                {
                    g.ArtworkLastFailedUtc = null;
                    mod = true;
                }

                if (mod) updated.Add(g);
            }

            if (updated.Count > 0)
            {
                await _repository.UpsertGamesAsync(updated, cancellationToken).ConfigureAwait(false);
            }
        }

        return bytesFreed;
    }

    public Task<string?> ExtractExecutableIconAsync(string gameId, string executablePath, CancellationToken cancellationToken = default)
    {
        return Task.Run<string?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath)) return null;

            _paths.EnsureDirectoriesExist();
            var iconPath = Path.Combine(_paths.IconsCacheDirectory, $"{gameId}_icon.png");
            if (File.Exists(iconPath)) return iconPath;

            var req = new IconExtractionRequest(
                gameId,
                Path.GetFileNameWithoutExtension(executablePath),
                executablePath,
                Path.GetDirectoryName(executablePath));

            var info = _iconExtractor.ExtractBestIconToPng(req, iconPath);
            return info?.FilePath;
        }, cancellationToken);
    }

    public static string ComputeGeneratedCoverSignature(
        string title,
        string sourceLabel,
        string? iconPath,
        int iconW,
        int iconH,
        AccentColorPreset accentPreset)
    {
        long iconTicks = 0;
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            try { iconTicks = File.GetLastWriteTimeUtc(iconPath).Ticks; } catch { }
        }

        var payload = $"{GeneratedTemplateVersion}|{title?.Trim()}|{sourceLabel?.Trim()}|{iconPath ?? ""}|{iconTicks}|{iconW}x{iconH}|{(int)accentPreset}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes.AsSpan(0, 12));
    }

    private async Task EnsureBestIconAsync(
        Game game,
        ArtworkResult result,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (!forceRefresh && FileExists(result.IconImagePath) && result.IconPixelWidth > 0 && result.IconPixelHeight > 0)
        {
            return;
        }

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _paths.EnsureDirectoriesExist();

            // Priority 4: Xbox / Microsoft Store AppxManifest.xml logo asset (ICON-class)
            if (game.Platform == GamePlatform.Xbox && !string.IsNullOrWhiteSpace(game.InstallDirectory))
            {
                var (logoPath, w, h, _) = XboxDiscoveryProvider.FindXboxManifestLogo(game.InstallDirectory);
                if (!string.IsNullOrWhiteSpace(logoPath) && w > 0 && h > 0)
                {
                    var copied = CopyToCache(logoPath, _paths.IconsCacheDirectory, $"{game.Id}_xbox_icon");
                    if (copied is not null)
                    {
                        result.IconImagePath = copied;
                        result.IconPixelWidth = w;
                        result.IconPixelHeight = h;
                        result.Source ??= "Xbox Manifest Logo";
                        return;
                    }
                }
            }

            // Priority 6: Highest-resolution EXE / Shell / .ico / DisplayIcon / .lnk icon
            var iconPath = Path.Combine(_paths.IconsCacheDirectory, $"{game.Id}_icon.png");
            var req = new IconExtractionRequest(
                GameId: game.Id,
                Title: game.Title,
                ExecutablePath: game.ExecutablePath,
                InstallDirectory: game.InstallDirectory,
                Platform: game.Platform);

            var extracted = _iconExtractor.ExtractBestIconToPng(req, iconPath);
            if (extracted is not null)
            {
                result.IconImagePath = extracted.FilePath;
                result.IconPixelWidth = extracted.PixelWidth;
                result.IconPixelHeight = extracted.PixelHeight;
                result.Source ??= extracted.Source;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureGeneratedCoverAsync(
        Game game,
        AppSettings settings,
        ArtworkResult result,
        bool iconHasTransparency,
        bool forceRegenerate,
        CancellationToken cancellationToken)
    {
        if (_coverRenderer is null) return;

        var sourceChip = settings.ShowGameSourceLabels ? game.EffectiveSource : string.Empty;
        var signature = ComputeGeneratedCoverSignature(
            game.Title,
            sourceChip,
            result.IconImagePath,
            result.IconPixelWidth,
            result.IconPixelHeight,
            settings.AccentPreset);

        var outputPath = Path.Combine(_paths.GeneratedCoversDirectory, $"{game.Id}.png");

        bool alreadyUpToDate =
            !forceRegenerate &&
            result.CoverKind == CoverKind.GeneratedCover &&
            string.Equals(result.CoverImagePath, outputPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(result.GeneratedCoverSignature, signature, StringComparison.Ordinal) &&
            FileExists(outputPath);

        if (alreadyUpToDate)
        {
            return;
        }

        var renderReq = new GeneratedCoverRequest(
            GameId: game.Id,
            Title: game.Title,
            SourceLabel: sourceChip,
            IconImagePath: result.IconImagePath,
            IconPixelWidth: result.IconPixelWidth,
            IconPixelHeight: result.IconPixelHeight,
            IconHasTransparency: iconHasTransparency,
            AccentPreset: settings.AccentPreset,
            OutputPngPath: outputPath);

        var renderedPath = await _coverRenderer.RenderCoverPngAsync(renderReq, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(renderedPath) && File.Exists(renderedPath))
        {
            result.CoverImagePath = renderedPath;
            result.CoverKind = CoverKind.GeneratedCover;
            result.GeneratedCoverSignature = signature;
            result.CoverChanged = true;
            result.Source = string.IsNullOrWhiteSpace(result.IconImagePath)
                ? "Generated Cover (Monogram)"
                : "Generated Cover";
        }
    }

    private async Task<bool> TryFetchFromArtworkProviderAsync(
        Game game,
        ArtworkResult result,
        bool needCover,
        CancellationToken cancellationToken)
    {
        int? sgdbId = null;

        if (game.Platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(game.PlatformGameId))
        {
            var steamMatch = await _artworkProvider.FindGameBySteamAppIdAsync(game.PlatformGameId, cancellationToken)
                .ConfigureAwait(false);
            if (steamMatch is not null)
            {
                sgdbId = steamMatch.Id;
                if (!result.ReleaseYear.HasValue && steamMatch.ReleaseYear.HasValue)
                {
                    result.ReleaseYear = steamMatch.ReleaseYear;
                }
            }
        }

        if (!sgdbId.HasValue && !string.IsNullOrWhiteSpace(game.Title) && _artworkProvider.IsAvailable)
        {
            var candidates = await _artworkProvider.SearchGamesAsync(game.Title.Trim(), cancellationToken)
                .ConfigureAwait(false);

            int? bestId = null;
            double bestScore = 0.0;
            int? bestReleaseYear = null;

            foreach (var candidate in candidates)
            {
                double similarity = TitleSimilarityMatcher.ComputeSimilarity(game.Title, candidate.Name);
                if (similarity >= TitleSimilarityMatcher.AcceptanceThreshold && similarity > bestScore)
                {
                    bestScore = similarity;
                    bestId = candidate.Id;
                    bestReleaseYear = candidate.ReleaseYear;
                }
            }

            if (bestId.HasValue)
            {
                sgdbId = bestId.Value;
                if (!result.ReleaseYear.HasValue && bestReleaseYear.HasValue)
                {
                    result.ReleaseYear = bestReleaseYear;
                }
            }
        }

        if (!sgdbId.HasValue || !_artworkProvider.IsAvailable) return false;

        bool gotCover = false;

        if (needCover)
        {
            var gridUrl = await GetBestGridUrlAsync(sgdbId.Value, cancellationToken).ConfigureAwait(false);
            if (gridUrl is not null)
            {
                var downloaded = await DownloadRealCoverAsync(
                    gridUrl,
                    _paths.CoversCacheDirectory,
                    $"{game.Id}_sgdb",
                    cancellationToken).ConfigureAwait(false);

                if (downloaded is not null)
                {
                    result.CoverImagePath = downloaded;
                    result.CoverKind = CoverKind.RealCover;
                    result.Source = "SteamGridDB";
                    result.CoverChanged = true;
                    gotCover = true;
                }
            }
        }

        if (result.BackgroundImagePath is null && _artworkProvider.IsAvailable)
        {
            var heroUrl = await GetBestHeroUrlAsync(sgdbId.Value, cancellationToken).ConfigureAwait(false);
            if (heroUrl is not null)
            {
                var downloaded = await DownloadToCacheAsync(
                    heroUrl,
                    _paths.BackgroundsCacheDirectory,
                    $"{game.Id}_sgdb_bg",
                    cancellationToken).ConfigureAwait(false);

                if (downloaded is not null)
                {
                    result.BackgroundImagePath = downloaded;
                    result.Source ??= "SteamGridDB";
                }
            }
        }

        return gotCover;
    }

    private async Task<string?> GetBestGridUrlAsync(int sgdbId, CancellationToken cancellationToken)
    {
        var grids = await _artworkProvider.GetGridsAsync(sgdbId, cancellationToken).ConfigureAwait(false);
        if (grids.Count == 0) return null;

        string? bestUrl = null;
        double bestRank = double.MinValue;

        foreach (var item in grids)
        {
            if (item.IsNsfw || item.IsHumor || item.IsEpilepsy) continue;

            var mime = item.Mime ?? string.Empty;
            if (mime.Contains("gif", StringComparison.OrdinalIgnoreCase)) continue;

            if (string.IsNullOrWhiteSpace(item.Url)) continue;

            if (item.Width > 0 && item.Height > 0 && !new ImageDimensionInfo(item.Width, item.Height).IsRealCover) continue;

            int score = item.Score + item.Upvotes - item.Downvotes;
            bool is600x900 = item.Width == 600 && item.Height == 900;
            double rank = (is600x900 ? 10000.0 : 0.0) + score + (item.Width >= 600 ? 500.0 : 0.0);

            if (rank > bestRank)
            {
                bestRank = rank;
                bestUrl = item.Url;
            }
        }

        return bestUrl;
    }

    private async Task<string?> GetBestHeroUrlAsync(int sgdbId, CancellationToken cancellationToken)
    {
        var heroes = await _artworkProvider.GetHeroesAsync(sgdbId, cancellationToken).ConfigureAwait(false);
        if (heroes.Count == 0) return null;

        string? bestUrl = null;
        int bestScore = int.MinValue;

        foreach (var item in heroes)
        {
            if (item.IsNsfw || item.IsHumor || item.IsEpilepsy) continue;
            if (string.IsNullOrWhiteSpace(item.Url)) continue;

            int score = item.Score + item.Upvotes;
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = item.Url;
            }
        }

        return bestUrl;
    }

    private async Task<string?> DownloadRealCoverAsync(string url, string targetDir, string fileBaseName, CancellationToken cancellationToken)
    {
        var path = await DownloadToCacheAsync(url, targetDir, fileBaseName, cancellationToken).ConfigureAwait(false);
        if (path is null) return null;

        if (!IsValidRealCoverFile(path))
        {
            try { File.Delete(path); } catch { }
            return null;
        }

        return path;
    }

    private async Task<string?> DownloadToCacheAsync(string url, string targetDir, string fileBaseName, CancellationToken cancellationToken)
    {
        using var resp = await SendWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, url),
            cancellationToken,
            HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);

        if (resp is null || !resp.IsSuccessStatusCode) return null;

        var ext = GuessImageExtension(url, resp.Content.Headers.ContentType?.MediaType);
        var finalPath = Path.Combine(targetDir, $"{fileBaseName}{ext}");
        var tempPath = finalPath + ".tmp";

        try
        {
            await using (var remote = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var local = File.Create(tempPath))
            {
                await remote.CopyToAsync(local, cancellationToken).ConfigureAwait(false);
            }

            if (new FileInfo(tempPath).Length == 0)
            {
                try { File.Delete(tempPath); } catch { }
                return null;
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return null;
        }
    }

    private async Task<HttpResponseMessage?> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        const int maxAttempts = 3;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await _remoteRateLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
            HttpResponseMessage? resp = null;
            try
            {
                using var req = requestFactory();
                resp = await _httpClient.SendAsync(req, completionOption, cancellationToken).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode ||
                    resp.StatusCode == HttpStatusCode.NotFound ||
                    resp.StatusCode == HttpStatusCode.Unauthorized ||
                    resp.StatusCode == HttpStatusCode.Forbidden ||
                    resp.StatusCode == HttpStatusCode.BadRequest)
                {
                    return resp;
                }

                // Retryable: 429 or 5xx
                bool retryable = resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500;
                if (!retryable || attempt == maxAttempts)
                {
                    return resp;
                }

                TimeSpan delay = ComputeBackoffDelay(attempt, resp);
                resp.Dispose();
                resp = null;

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                resp?.Dispose();
                throw;
            }
            catch
            {
                resp?.Dispose();
                if (attempt == maxAttempts) return null;

                var delay = TimeSpan.FromMilliseconds(_retryBaseDelayMs * (1 << (attempt - 1)));
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _remoteRateLimit.Release();
            }
        }

        return null;
    }

    private TimeSpan ComputeBackoffDelay(int attempt, HttpResponseMessage resp)
    {
        if (_retryBaseDelayMs == 0) return TimeSpan.Zero;

        if (resp.Headers.RetryAfter?.Delta is { } retryAfter && retryAfter > TimeSpan.Zero)
        {
            return retryAfter > TimeSpan.FromSeconds(4) ? TimeSpan.FromSeconds(4) : retryAfter;
        }

        return TimeSpan.FromMilliseconds(_retryBaseDelayMs * (1 << (attempt - 1)));
    }

    private async Task PersistMetadataAsync(Game game, ArtworkResult result, CancellationToken cancellationToken)
    {
        game.CoverImagePath = result.CoverImagePath;
        game.CoverKind = result.CoverKind;
        game.BackgroundImagePath = result.BackgroundImagePath;
        game.IconImagePath = result.IconImagePath;
        game.IconPixelWidth = result.IconPixelWidth;
        game.IconPixelHeight = result.IconPixelHeight;
        game.GeneratedCoverSignature = result.GeneratedCoverSignature;
        game.ArtworkLastFailedUtc = result.ArtworkLastFailedUtc;
        if (result.ReleaseYear.HasValue) game.ReleaseYear = result.ReleaseYear;
        bool ambientChanged = !string.Equals(game.AmbientColorHex, result.AmbientColorHex, StringComparison.OrdinalIgnoreCase);
        game.AmbientColorHex = result.AmbientColorHex;

        await _repository.UpdateArtworkMetadataAsync(
            game.Id,
            game.CoverImagePath,
            game.CoverKind,
            game.BackgroundImagePath,
            game.IconImagePath,
            game.IconPixelWidth,
            game.IconPixelHeight,
            game.GeneratedCoverSignature,
            game.ArtworkLastFailedUtc,
            game.ReleaseYear,
            cancellationToken).ConfigureAwait(false);

        if (ambientChanged || !string.IsNullOrWhiteSpace(result.AmbientColorHex))
        {
            await _repository.UpdateAmbientColorAsync(game.Id, result.AmbientColorHex, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsValidRealCoverFile(string filePath)
    {
        var dim = ImageMetadataHelper.InspectImageFile(filePath, checkTransparency: false);
        return dim is not null && dim.IsRealCover;
    }

    private static string? CopyToCache(string sourceFile, string targetDir, string fileBaseName)
    {
        try
        {
            if (!File.Exists(sourceFile)) return null;
            var ext = Path.GetExtension(sourceFile);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
            var dest = Path.Combine(targetDir, $"{fileBaseName}{ext}");
            File.Copy(sourceFile, dest, overwrite: true);
            return dest;
        }
        catch
        {
            return null;
        }
    }

    private static string GuessImageExtension(string url, string? mediaType)
    {
        if (mediaType is not null)
        {
            if (mediaType.Contains("png", StringComparison.OrdinalIgnoreCase)) return ".png";
            if (mediaType.Contains("webp", StringComparison.OrdinalIgnoreCase)) return ".webp";
            if (mediaType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || mediaType.Contains("jpg", StringComparison.OrdinalIgnoreCase)) return ".jpg";
        }

        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        var ext = Path.GetExtension(path);
        return ext.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" ? ext : ".jpg";
    }

    private static bool FileExists(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    private bool IsInsideCacheOrCovers(string? path) =>
        IsInsideDirectory(path, _paths.CacheDirectory) || IsInsideDirectory(path, _paths.CoversCacheDirectory);

    private static bool IsInsideDirectory(string? path, string directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void TryDeleteIfInsideManagedCache(string? path)
    {
        if (!IsInsideCacheOrCovers(path) || IsInsideDirectory(path, _paths.CustomCoversDirectory) || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _artworkProvider.StatusChanged -= OnArtworkProviderStatusChanged;
        if (_ownsArtworkProvider && _artworkProvider is IDisposable disposableProvider)
        {
            disposableProvider.Dispose();
        }
        _remoteRateLimit.Dispose();
        if (_ownsHttpClient) _httpClient.Dispose();
    }
}
