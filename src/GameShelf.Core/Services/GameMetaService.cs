using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

/// <summary>
/// Optional background metadata fetcher for smarter "I have time" session estimates from day one.
/// - Source A (no key needed): Steam Store API for Steam games and any game with a Steam AppID.
/// - Source B (optional, only when IGDB credentials or Proxy URL exist): IGDB API (Twitch client credentials)
///   with strict title similarity matching and optional game_time_to_beats hints.
/// - Max 3 concurrent requests, exponential backoff, 30-day cache TTL, 7-day failure cache, 100% offline-safe.
/// - Never logs credentials, tokens, or raw auth error payloads.
/// </summary>
public sealed partial class GameMetaService : IGameMetaService
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromDays(30);
    public static readonly TimeSpan FailureRetryCooldown = TimeSpan.FromDays(7);

    private readonly IGameRepository _repository;
    private readonly SessionLengthEstimator _estimator;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _concurrencyGate = new(3, 3);
    private readonly SemaphoreSlim _igdbTokenLock = new(1, 1);
    private readonly Func<string?> _igdbClientIdResolver;
    private readonly Func<string?> _igdbClientSecretResolver;
    private readonly Func<string?> _proxyBaseUrlResolver;
    private readonly Func<bool> _isProxyModeResolver;
    private readonly int _retryBaseDelayMs;
    private readonly object _stateLock = new();

    private CancellationTokenSource? _bgRefreshCts;
    private string? _cachedIgdbToken;
    private DateTime _cachedIgdbTokenExpiresUtc = DateTime.MinValue;
    private bool _igdbAuthDisabledForSession;
    private bool _steamReachable = true;
    private bool _igdbReachable = true;
    private bool _isRefreshing;
    private GameInfoServiceStatus _status;

    [GeneratedRegex(@"steam://rungameid/(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamRunUriRegex();

    public GameInfoServiceStatus ServiceStatus
    {
        get { lock (_stateLock) return _status; }
    }

    public string ServiceStatusText => ServiceStatus switch
    {
        GameInfoServiceStatus.Connected => "Game info service: Connected",
        GameInfoServiceStatus.PartialSteamOnly => "Game info service: Partial (Steam only)",
        _ => "Game info service: Offline"
    };

    public bool IsRefreshing
    {
        get { lock (_stateLock) return _isRefreshing; }
    }

    public event EventHandler<GameInfoServiceStatus>? ServiceStatusChanged;
    public event EventHandler<GameMeta>? GameMetaUpdated;

    public GameMetaService(
        IGameRepository repository,
        SessionLengthEstimator? estimator = null,
        HttpClient? httpClient = null,
        Func<string?>? igdbClientIdResolver = null,
        Func<string?>? igdbClientSecretResolver = null,
        Func<string?>? proxyBaseUrlResolver = null,
        Func<bool>? isProxyModeResolver = null,
        int retryBaseDelayMs = 400)
    {
        _repository = repository;
        _estimator = estimator ?? new SessionLengthEstimator();
        _retryBaseDelayMs = Math.Max(0, retryBaseDelayMs);

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("GameShelf/1.6");
            _ownsHttpClient = true;
        }

        _isProxyModeResolver = isProxyModeResolver ?? (() =>
            string.Equals(ArtworkSecrets.ArtworkMode, "Proxy", StringComparison.OrdinalIgnoreCase));
        _proxyBaseUrlResolver = proxyBaseUrlResolver ?? ArtworkSecrets.GetProxyBaseUrl;
        _igdbClientIdResolver = igdbClientIdResolver ?? ArtworkSecrets.GetEmbeddedIgdbClientId;
        _igdbClientSecretResolver = igdbClientSecretResolver ?? ArtworkSecrets.GetEmbeddedIgdbClientSecret;

        _status = ComputeCurrentStatus(onlineEnabled: true);
    }

    public bool HasIgdbConfigured()
    {
        if (_igdbAuthDisabledForSession) return false;
        if (_isProxyModeResolver())
        {
            return !string.IsNullOrWhiteSpace(_proxyBaseUrlResolver());
        }
        return !string.IsNullOrWhiteSpace(_igdbClientIdResolver()) &&
               !string.IsNullOrWhiteSpace(_igdbClientSecretResolver());
    }

    public void UpdateOnlinePreference(bool useOnlineGameInfo)
    {
        SetStatus(ComputeCurrentStatus(useOnlineGameInfo));
    }

    public void CancelBackgroundRefresh()
    {
        lock (_stateLock)
        {
            try { _bgRefreshCts?.Cancel(); } catch { }
            _bgRefreshCts?.Dispose();
            _bgRefreshCts = null;
            _isRefreshing = false;
        }
    }

    public async Task RefreshLibraryMetadataAsync(
        IReadOnlyList<Game> games,
        AppSettings settings,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!settings.UseOnlineGameInfo)
        {
            SetStatus(GameInfoServiceStatus.Offline);
            return;
        }

        CancelBackgroundRefresh();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_stateLock)
        {
            _bgRefreshCts = linkedCts;
            _isRefreshing = true;
        }

        try
        {
            if (forceRefresh)
            {
                // Reset transient offline flags on manual user refresh
                lock (_stateLock)
                {
                    _steamReachable = true;
                    _igdbReachable = true;
                }
            }

            var existingMap = await _repository.GetAllGameMetaAsync(linkedCts.Token).ConfigureAwait(false);
            var now = DateTime.UtcNow;

            var candidates = new List<Game>();
            foreach (var game in games)
            {
                if (!game.IsInstalled) continue;
                if (!forceRefresh && existingMap.TryGetValue(game.Id, out var existing) && IsCacheFresh(existing, now))
                {
                    continue;
                }
                candidates.Add(game);
            }

            if (candidates.Count == 0)
            {
                SetStatus(ComputeCurrentStatus(settings.UseOnlineGameInfo));
                return;
            }

            // Process with bounded concurrency (max 3 concurrent requests enforced by _concurrencyGate)
            var tasks = candidates.Select(g => FetchGameMetaInternalAsync(g, settings, forceRefresh, linkedCts.Token));
            await Task.WhenAll(tasks).ConfigureAwait(false);
            SetStatus(ComputeCurrentStatus(settings.UseOnlineGameInfo));
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation during shutdown or new refresh
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_bgRefreshCts, linkedCts))
                {
                    _isRefreshing = false;
                    _bgRefreshCts = null;
                }
            }
            linkedCts.Dispose();
        }
    }

    public async Task<GameMeta?> FetchGameMetaAsync(
        Game game,
        AppSettings settings,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!settings.UseOnlineGameInfo)
        {
            SetStatus(GameInfoServiceStatus.Offline);
            return await _repository.GetGameMetaAsync(game.Id, cancellationToken).ConfigureAwait(false);
        }

        if (!forceRefresh)
        {
            var existing = await _repository.GetGameMetaAsync(game.Id, cancellationToken).ConfigureAwait(false);
            if (existing is not null && IsCacheFresh(existing, DateTime.UtcNow))
            {
                return existing;
            }
        }

        var result = await FetchGameMetaInternalAsync(game, settings, forceRefresh, cancellationToken).ConfigureAwait(false);
        SetStatus(ComputeCurrentStatus(settings.UseOnlineGameInfo));
        return result;
    }

    private async Task<GameMeta?> FetchGameMetaInternalAsync(
        Game game,
        AppSettings settings,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        if (!settings.UseOnlineGameInfo) return null;

        string? steamAppId = TryExtractSteamAppId(game);
        bool igdbConfigured = HasIgdbConfigured();

        // If game is non-Steam and IGDB isn't configured, nothing online to query -> stay silent & use offline table
        if (string.IsNullOrEmpty(steamAppId) && !igdbConfigured)
        {
            return null;
        }

        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? ttbFast = null;
        int? ttbNormal = null;
        int? ttbFull = null;

        bool gotSteam = false;
        bool gotIgdb = false;
        bool networkFailed = false;

        // Source A: Steam Store API (no key needed)
        if (!string.IsNullOrEmpty(steamAppId))
        {
            var steamRes = await FetchSteamStoreMetaAsync(steamAppId, cancellationToken).ConfigureAwait(false);
            if (steamRes.NetworkFailed)
            {
                networkFailed = true;
            }
            else if (steamRes.Found)
            {
                gotSteam = true;
                foreach (var g in steamRes.Genres) genres.Add(g);
                foreach (var t in steamRes.Tags) tags.Add(t);
                foreach (var m in steamRes.Modes) modes.Add(m);
            }
        }

        // Source B: Optional IGDB API (all non-Steam games, plus time-to-beat enrichment when configured)
        if (igdbConfigured)
        {
            var igdbRes = await FetchIgdbMetaAsync(game.Title, cancellationToken).ConfigureAwait(false);
            if (igdbRes.NetworkFailed)
            {
                networkFailed = true;
            }
            else if (igdbRes.Found)
            {
                gotIgdb = true;
                foreach (var g in igdbRes.Genres) genres.Add(g);
                foreach (var t in igdbRes.Tags) tags.Add(t);
                foreach (var m in igdbRes.Modes) modes.Add(m);
                ttbFast ??= igdbRes.TimeToBeatFastSec;
                ttbNormal ??= igdbRes.TimeToBeatNormalSec;
                ttbFull ??= igdbRes.TimeToBeatFullSec;
            }
        }

        if (gotSteam || gotIgdb)
        {
            string sourceTag = (gotSteam, gotIgdb) switch
            {
                (true, true) => "steam+igdb",
                (true, false) => "steam",
                _ => "igdb"
            };

            var meta = new GameMeta
            {
                GameId = game.Id,
                Genres = genres.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                Tags = tags.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                Modes = modes.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                TimeToBeatFastSeconds = ttbFast,
                TimeToBeatNormalSeconds = ttbNormal,
                TimeToBeatFullSeconds = ttbFull,
                MetaSource = sourceTag,
                FetchedAtUtc = DateTime.UtcNow
            };

            var est = _estimator.EstimateFromOnlineMeta(meta, game.Title);
            if (est is not null)
            {
                meta.EstSessionMinMinutes = est.MinMinutes;
                meta.EstSessionMaxMinutes = est.MaxMinutes;
            }
            else
            {
                // Online entry existed, fallback safely to offline estimate bounds while remembering metadata
                var off = _estimator.EstimateOffline(game.Title, configuredFallbackMinutes: settings.FitMyTimeDefaultSessionMinutes);
                meta.EstSessionMinMinutes = off.MinMinutes;
                meta.EstSessionMaxMinutes = off.MaxMinutes;
            }

            await _repository.UpsertGameMetaAsync(meta, cancellationToken).ConfigureAwait(false);
            GameMetaUpdated?.Invoke(this, meta);
            return meta;
        }

        // Remember not-found / failed lookups for 7 days so we don't hammer APIs (but skip caching if offline/transient failure!)
        if (!networkFailed)
        {
            var failedMeta = new GameMeta
            {
                GameId = game.Id,
                MetaSource = "failed",
                FetchedAtUtc = DateTime.UtcNow
            };
            await _repository.UpsertGameMetaAsync(failedMeta, cancellationToken).ConfigureAwait(false);
            return failedMeta;
        }

        return null;
    }

    private async Task<SourceFetchResult> FetchSteamStoreMetaAsync(string steamAppId, CancellationToken cancellationToken)
    {
        var url = $"https://store.steampowered.com/api/appdetails?appids={Uri.EscapeDataString(steamAppId)}&l=english";
        var (doc, networkFailed) = await SendWithRetryAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return req;
            },
            isSteam: true,
            cancellationToken).ConfigureAwait(false);

        if (networkFailed)
        {
            return SourceFetchResult.FailedNetwork;
        }

        if (doc is null)
        {
            return SourceFetchResult.NotFound;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty(steamAppId, out var appEntry) ||
                appEntry.ValueKind != JsonValueKind.Object)
            {
                return SourceFetchResult.NotFound;
            }

            if (!appEntry.TryGetProperty("success", out var successEl) || successEl.ValueKind != JsonValueKind.True)
            {
                return SourceFetchResult.NotFound;
            }

            if (!appEntry.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return SourceFetchResult.NotFound;
            }

            var genres = new List<string>();
            var tags = new List<string>();
            var modes = new List<string>();

            if (data.TryGetProperty("genres", out var genresEl) && genresEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresEl.EnumerateArray())
                {
                    if (g.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
                    {
                        var val = desc.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val)) genres.Add(val);
                    }
                }
            }

            if (data.TryGetProperty("categories", out var catsEl) && catsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in catsEl.EnumerateArray())
                {
                    if (c.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
                    {
                        var val = desc.GetString()?.Trim();
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        if (IsModeCategory(val))
                        {
                            modes.Add(val);
                        }
                        else
                        {
                            tags.Add(val);
                        }
                    }
                }
            }

            if (genres.Count == 0 && modes.Count == 0 && tags.Count == 0)
            {
                return SourceFetchResult.NotFound;
            }

            return new SourceFetchResult(true, false, genres, tags, modes, null, null, null);
        }
    }

    private async Task<SourceFetchResult> FetchIgdbMetaAsync(string gameTitle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gameTitle)) return SourceFetchResult.NotFound;

        if (_isProxyModeResolver())
        {
            var baseUrl = _proxyBaseUrlResolver();
            if (string.IsNullOrWhiteSpace(baseUrl)) return SourceFetchResult.NotFound;

            var url = $"{baseUrl.TrimEnd('/')}/igdb?title={Uri.EscapeDataString(gameTitle.Trim())}";
            var (doc, networkFailed) = await SendWithRetryAsync(
                () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    return req;
                },
                isSteam: false,
                cancellationToken).ConfigureAwait(false);

            if (networkFailed) return SourceFetchResult.FailedNetwork;
            if (doc is null) return SourceFetchResult.NotFound;

            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    return SourceFetchResult.NotFound;
                }

                JsonElement gamesEl = data.TryGetProperty("games", out var gArr) ? gArr : default;
                JsonElement ttbEl = data.TryGetProperty("timeToBeats", out var tArr) ? tArr : default;
                return ParseStrictIgdbMatch(gameTitle, gamesEl, ttbEl);
            }
        }
        else
        {
            var auth = await GetDirectIgdbTokenAsync(cancellationToken).ConfigureAwait(false);
            if (auth is null)
            {
                return _igdbAuthDisabledForSession ? SourceFetchResult.NotFound : SourceFetchResult.FailedNetwork;
            }

            string escaped = EscapeApicalypseString(gameTitle.Trim());
            string body = $"search \"{escaped}\"; fields id,name,genres.name,themes.name,game_modes.name,keywords.name; limit 8;";

            var (gamesDoc, networkFailed) = await SendWithRetryAsync(
                () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, "https://api.igdb.com/v4/games")
                    {
                        Content = new StringContent(body, Encoding.UTF8, "text/plain")
                    };
                    req.Headers.Add("Client-ID", auth.Value.ClientId);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Value.AccessToken);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    return req;
                },
                isSteam: false,
                cancellationToken).ConfigureAwait(false);

            if (networkFailed) return SourceFetchResult.FailedNetwork;
            if (gamesDoc is null) return SourceFetchResult.NotFound;

            using (gamesDoc)
            {
                var matched = FindBestStrictIgdbGame(gameTitle, gamesDoc.RootElement);
                if (matched is null) return SourceFetchResult.NotFound;

                int? ttbFast = null;
                int? ttbNormal = null;
                int? ttbFull = null;

                // Optional follow-up call for game_time_to_beats on the matched game ID
                if (matched.Value.IgdbId > 0)
                {
                    string ttbBody = $"fields game_id,hastily,normally,completely; where game_id = {matched.Value.IgdbId}; limit 1;";
                    var (ttbDoc, _) = await SendWithRetryAsync(
                        () =>
                        {
                            var req = new HttpRequestMessage(HttpMethod.Post, "https://api.igdb.com/v4/game_time_to_beats")
                            {
                                Content = new StringContent(ttbBody, Encoding.UTF8, "text/plain")
                            };
                            req.Headers.Add("Client-ID", auth.Value.ClientId);
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Value.AccessToken);
                            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                            return req;
                        },
                        isSteam: false,
                        cancellationToken).ConfigureAwait(false);

                    if (ttbDoc is not null)
                    {
                        using (ttbDoc)
                        {
                            ExtractTimeToBeat(ttbDoc.RootElement, matched.Value.IgdbId, out ttbFast, out ttbNormal, out ttbFull);
                        }
                    }
                }

                return new SourceFetchResult(
                    Found: true,
                    NetworkFailed: false,
                    Genres: matched.Value.Genres,
                    Tags: matched.Value.Tags,
                    Modes: matched.Value.Modes,
                    TimeToBeatFastSec: ttbFast,
                    TimeToBeatNormalSec: ttbNormal,
                    TimeToBeatFullSec: ttbFull);
            }
        }
    }

    private async Task<(string ClientId, string AccessToken)?> GetDirectIgdbTokenAsync(CancellationToken cancellationToken)
    {
        if (_igdbAuthDisabledForSession) return null;

        string? clientId = _igdbClientIdResolver();
        string? clientSecret = _igdbClientSecretResolver();
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(_cachedIgdbToken) && _cachedIgdbTokenExpiresUtc > DateTime.UtcNow.AddMinutes(2))
        {
            return (clientId, _cachedIgdbToken);
        }

        await _igdbTokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_igdbAuthDisabledForSession) return null;
            if (!string.IsNullOrWhiteSpace(_cachedIgdbToken) && _cachedIgdbTokenExpiresUtc > DateTime.UtcNow.AddMinutes(2))
            {
                return (clientId, _cachedIgdbToken);
            }

            var tokenUrl = $"https://id.twitch.tv/oauth2/token?client_id={Uri.EscapeDataString(clientId)}&client_secret={Uri.EscapeDataString(clientSecret)}&grant_type=client_credentials";
            using var req = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.BadRequest)
            {
                _igdbAuthDisabledForSession = true;
                return null;
            }

            if (!resp.IsSuccessStatusCode)
            {
                lock (_stateLock) _igdbReachable = false;
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("access_token", out var tokEl) || tokEl.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var token = tokEl.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(token)) return null;

            int expiresIn = 3600;
            if (doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out int sec) && sec > 120)
            {
                expiresIn = sec;
            }

            _cachedIgdbToken = token;
            _cachedIgdbTokenExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn);
            lock (_stateLock) _igdbReachable = true;
            return (clientId, token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            lock (_stateLock) _igdbReachable = false;
            return null;
        }
        finally
        {
            _igdbTokenLock.Release();
        }
    }

    private async Task<(JsonDocument? Doc, bool NetworkFailed)> SendWithRetryAsync(
        Func<HttpRequestMessage> requestFactory,
        bool isSteam,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            HttpResponseMessage? resp = null;
            try
            {
                using var req = requestFactory();
                resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);

                if (!isSteam && (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden))
                {
                    _igdbAuthDisabledForSession = true;
                    resp.Dispose();
                    return (null, false);
                }

                if (resp.IsSuccessStatusCode)
                {
                    lock (_stateLock)
                    {
                        if (isSteam) _steamReachable = true;
                        else _igdbReachable = true;
                    }
                    using (resp)
                    {
                        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                        var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                        return (doc, false);
                    }
                }

                if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.BadRequest)
                {
                    lock (_stateLock)
                    {
                        if (isSteam) _steamReachable = true;
                        else _igdbReachable = true;
                    }
                    resp.Dispose();
                    return (null, false);
                }

                bool retryable = resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500;
                var delay = ComputeBackoff(attempt, resp);
                resp.Dispose();
                resp = null;

                if (!retryable || attempt == maxAttempts)
                {
                    lock (_stateLock)
                    {
                        if (isSteam) _steamReachable = false;
                        else _igdbReachable = false;
                    }
                    return (null, true);
                }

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
                if (attempt == maxAttempts)
                {
                    lock (_stateLock)
                    {
                        if (isSteam) _steamReachable = false;
                        else _igdbReachable = false;
                    }
                    return (null, true);
                }

                var delay = TimeSpan.FromMilliseconds(_retryBaseDelayMs * (1 << (attempt - 1)));
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _concurrencyGate.Release();
            }
        }

        return (null, true);
    }

    private TimeSpan ComputeBackoff(int attempt, HttpResponseMessage resp)
    {
        if (_retryBaseDelayMs <= 0) return TimeSpan.Zero;
        if (resp.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero && delta <= TimeSpan.FromSeconds(5))
        {
            return delta;
        }
        return TimeSpan.FromMilliseconds(Math.Min(4000, _retryBaseDelayMs * (1 << (attempt - 1))));
    }

    private static SourceFetchResult ParseStrictIgdbMatch(string queryTitle, JsonElement gamesEl, JsonElement ttbEl)
    {
        var matched = FindBestStrictIgdbGame(queryTitle, gamesEl);
        if (matched is null) return SourceFetchResult.NotFound;

        ExtractTimeToBeat(ttbEl, matched.Value.IgdbId, out int? ttbFast, out int? ttbNormal, out int? ttbFull);
        return new SourceFetchResult(
            Found: true,
            NetworkFailed: false,
            Genres: matched.Value.Genres,
            Tags: matched.Value.Tags,
            Modes: matched.Value.Modes,
            TimeToBeatFastSec: ttbFast,
            TimeToBeatNormalSec: ttbNormal,
            TimeToBeatFullSec: ttbFull);
    }

    private static (int IgdbId, List<string> Genres, List<string> Tags, List<string> Modes)? FindBestStrictIgdbGame(
        string queryTitle,
        JsonElement gamesArr)
    {
        if (gamesArr.ValueKind != JsonValueKind.Array) return null;

        double bestSim = 0.0;
        JsonElement? bestItem = null;
        int bestId = 0;

        foreach (var item in gamesArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;

            var candidateName = nameEl.GetString();
            double sim = TitleSimilarityMatcher.ComputeSimilarity(queryTitle, candidateName);
            if (sim < TitleSimilarityMatcher.AcceptanceThreshold) continue;

            if (sim > bestSim)
            {
                bestSim = sim;
                bestItem = item;
                bestId = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int parsedId) ? parsedId : 0;
            }
        }

        if (bestItem is null) return null;

        var genres = ExtractNamedArray(bestItem.Value, "genres");
        var themes = ExtractNamedArray(bestItem.Value, "themes");
        var keywords = ExtractNamedArray(bestItem.Value, "keywords").Take(12).ToList();
        var modes = ExtractNamedArray(bestItem.Value, "game_modes");

        var tags = new List<string>(themes.Count + keywords.Count);
        tags.AddRange(themes);
        tags.AddRange(keywords);

        return (bestId, genres, tags, modes);
    }

    private static void ExtractTimeToBeat(JsonElement ttbArr, int igdbGameId, out int? fast, out int? normal, out int? full)
    {
        fast = null;
        normal = null;
        full = null;
        if (ttbArr.ValueKind != JsonValueKind.Array) return;

        foreach (var item in ttbArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (igdbGameId > 0 && item.TryGetProperty("game_id", out var gidEl) && gidEl.TryGetInt32(out int gid) && gid != igdbGameId)
            {
                continue;
            }

            if (item.TryGetProperty("hastily", out var f) && f.TryGetInt32(out int fv) && fv > 0) fast = fv;
            if (item.TryGetProperty("normally", out var n) && n.TryGetInt32(out int nv) && nv > 0) normal = nv;
            if (item.TryGetProperty("completely", out var c) && c.TryGetInt32(out int cv) && cv > 0) full = cv;
            break;
        }
    }

    private static List<string> ExtractNamedArray(JsonElement parent, string propertyName)
    {
        var list = new List<string>();
        if (!parent.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Object &&
                el.TryGetProperty("name", out var n) &&
                n.ValueKind == JsonValueKind.String)
            {
                var val = n.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
            }
            else if (el.ValueKind == JsonValueKind.String)
            {
                var val = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
            }
        }
        return list;
    }

    public static string? TryExtractSteamAppId(Game game)
    {
        if (game.Platform == GamePlatform.Steam &&
            !string.IsNullOrWhiteSpace(game.PlatformGameId) &&
            game.PlatformGameId.All(char.IsDigit))
        {
            return game.PlatformGameId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(game.LaunchUri))
        {
            var m = SteamRunUriRegex().Match(game.LaunchUri);
            if (m.Success) return m.Groups[1].Value;
        }

        return null;
    }

    private static bool IsCacheFresh(GameMeta meta, DateTime nowUtc)
    {
        var age = nowUtc - meta.FetchedAtUtc.ToUniversalTime();
        return meta.IsFailureRecord ? age < FailureRetryCooldown : age < CacheTtl;
    }

    private static bool IsModeCategory(string category)
    {
        string lower = category.ToLowerInvariant();
        return lower.Contains("single-player", StringComparison.Ordinal) ||
               lower.Contains("multi-player", StringComparison.Ordinal) ||
               lower.Contains("co-op", StringComparison.Ordinal) ||
               lower.Contains("pvp", StringComparison.Ordinal) ||
               lower.Contains("mmo", StringComparison.Ordinal) ||
               lower.Contains("cross-platform", StringComparison.Ordinal);
    }

    private static string EscapeApicalypseString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private GameInfoServiceStatus ComputeCurrentStatus(bool onlineEnabled)
    {
        if (!onlineEnabled) return GameInfoServiceStatus.Offline;

        bool steamOk;
        bool igdbOk;
        lock (_stateLock)
        {
            steamOk = _steamReachable;
            igdbOk = _igdbReachable;
        }

        bool hasIgdb = HasIgdbConfigured();
        if (!steamOk && (!hasIgdb || !igdbOk))
        {
            return GameInfoServiceStatus.Offline;
        }

        if (hasIgdb && igdbOk)
        {
            return GameInfoServiceStatus.Connected;
        }

        return steamOk ? GameInfoServiceStatus.PartialSteamOnly : GameInfoServiceStatus.Offline;
    }

    private void SetStatus(GameInfoServiceStatus next)
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (_status != next)
            {
                _status = next;
                changed = true;
            }
        }

        if (changed)
        {
            ServiceStatusChanged?.Invoke(this, next);
        }
    }

    public void Dispose()
    {
        CancelBackgroundRefresh();
        _concurrencyGate.Dispose();
        _igdbTokenLock.Dispose();
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private readonly record struct SourceFetchResult(
        bool Found,
        bool NetworkFailed,
        List<string> Genres,
        List<string> Tags,
        List<string> Modes,
        int? TimeToBeatFastSec,
        int? TimeToBeatNormalSec,
        int? TimeToBeatFullSec)
    {
        public static SourceFetchResult NotFound { get; } = new(false, false, [], [], [], null, null, null);
        public static SourceFetchResult FailedNetwork { get; } = new(false, true, [], [], [], null, null, null);
    }
}
