using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GameShelf.Core.Interfaces;

namespace GameShelf.Core.Services;

/// <summary>
/// Shared HTTP, concurrency, backoff, 401/403 session-disable, and JSON parsing logic
/// for SteamGridDB Direct and Proxy artwork providers.
/// Never logs keys, authorization headers, or raw error bodies.
/// </summary>
public abstract class ArtworkProviderBase : IArtworkProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _rateLimit;
    private readonly bool _ownsRateLimit;
    private readonly int _retryBaseDelayMs;
    private readonly object _stateLock = new();

    private ArtworkServiceStatus _status;
    private bool _permanentlyUnavailable;
    private bool _authDisabledForSession;
    private DateTime _rateLimitUntilUtc = DateTime.MinValue;

    public abstract string ModeName { get; }

    public ArtworkServiceStatus Status
    {
        get { lock (_stateLock) return _status; }
    }

    public bool IsAvailable
    {
        get
        {
            lock (_stateLock)
            {
                return !_permanentlyUnavailable && !_authDisabledForSession;
            }
        }
    }

    public event EventHandler<ArtworkServiceStatus>? StatusChanged;

    protected ArtworkProviderBase(
        bool initiallyConfigured,
        HttpClient? httpClient = null,
        SemaphoreSlim? sharedRateLimit = null,
        int retryBaseDelayMs = 450)
    {
        _permanentlyUnavailable = !initiallyConfigured;
        _status = initiallyConfigured ? ArtworkServiceStatus.Connected : ArtworkServiceStatus.Unavailable;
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

        if (sharedRateLimit is not null)
        {
            _rateLimit = sharedRateLimit;
            _ownsRateLimit = false;
        }
        else
        {
            _rateLimit = new SemaphoreSlim(3, 3);
            _ownsRateLimit = true;
        }
    }

    public abstract Task<ArtworkSearchCandidate?> FindGameBySteamAppIdAsync(string steamAppId, CancellationToken cancellationToken = default);
    public abstract Task<IReadOnlyList<ArtworkSearchCandidate>> SearchGamesAsync(string term, CancellationToken cancellationToken = default);
    public abstract Task<IReadOnlyList<ArtworkGridCandidate>> GetGridsAsync(int providerGameId, CancellationToken cancellationToken = default);
    public abstract Task<IReadOnlyList<ArtworkHeroCandidate>> GetHeroesAsync(int providerGameId, CancellationToken cancellationToken = default);

    protected async Task<JsonDocument?> SendJsonAsync(
        Func<HttpRequestMessage?> requestFactory,
        CancellationToken cancellationToken)
    {
        if (!IsAvailable) return null;

        // Respect brief server-requested rate-limit cooldown without freezing the UI
        DateTime cooldownUntil;
        lock (_stateLock) cooldownUntil = _rateLimitUntilUtc;
        if (cooldownUntil > DateTime.UtcNow)
        {
            var wait = cooldownUntil - DateTime.UtcNow;
            if (_retryBaseDelayMs == 0)
            {
                wait = TimeSpan.Zero;
            }
            else if (wait > TimeSpan.FromSeconds(6))
            {
                return null;
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        const int maxAttempts = 3;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAvailable) return null;

            await _rateLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
            HttpResponseMessage? resp = null;
            try
            {
                using var req = requestFactory();
                if (req is null)
                {
                    MarkPermanentlyUnavailable();
                    return null;
                }

                resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);

                // 401/403: key invalid or revoked -> disable for the entire session, no retry loop
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    DisableForSessionDueToAuthFailure();
                    resp.Dispose();
                    return null;
                }

                if (resp.IsSuccessStatusCode)
                {
                    SetStatus(ArtworkServiceStatus.Connected);
                    using (resp)
                    {
                        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                }

                if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.BadRequest)
                {
                    // Service is reachable and authenticated, just no result for this query
                    SetStatus(ArtworkServiceStatus.Connected);
                    resp.Dispose();
                    return null;
                }

                bool retryable = resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500;
                if (!retryable)
                {
                    resp.Dispose();
                    return null;
                }

                TimeSpan delay = ComputeBackoffDelay(attempt, resp);
                bool wasRateLimited = resp.StatusCode == HttpStatusCode.TooManyRequests;
                resp.Dispose();
                resp = null;

                if (attempt == maxAttempts)
                {
                    if (wasRateLimited && _retryBaseDelayMs > 0)
                    {
                        lock (_stateLock)
                        {
                            _rateLimitUntilUtc = DateTime.UtcNow + (delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(5));
                        }
                    }
                    return null;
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
                    // Offline or transient failure: show Unavailable while staying usable offline
                    SetStatus(ArtworkServiceStatus.Unavailable);
                    return null;
                }

                var delay = TimeSpan.FromMilliseconds(_retryBaseDelayMs * (1 << (attempt - 1)));
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _rateLimit.Release();
            }
        }

        return null;
    }

    protected static ArtworkSearchCandidate? ParseSingleGame(JsonDocument? doc)
    {
        if (doc is null) return null;
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ParseCandidate(data);
    }

    protected static IReadOnlyList<ArtworkSearchCandidate> ParseSearchCandidates(JsonDocument? doc)
    {
        if (doc is null) return Array.Empty<ArtworkSearchCandidate>();
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ArtworkSearchCandidate>();
        }

        var list = new List<ArtworkSearchCandidate>();
        foreach (var item in arr.EnumerateArray())
        {
            var c = ParseCandidate(item);
            if (c is not null) list.Add(c);
        }

        return list;
    }

    protected static IReadOnlyList<ArtworkGridCandidate> ParseGridCandidates(JsonDocument? doc)
    {
        if (doc is null) return Array.Empty<ArtworkGridCandidate>();
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ArtworkGridCandidate>();
        }

        var list = new List<ArtworkGridCandidate>();
        foreach (var item in arr.EnumerateArray())
        {
            var url = GetStringProp(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;

            list.Add(new ArtworkGridCandidate(
                Url: url,
                Width: GetIntProp(item, "width"),
                Height: GetIntProp(item, "height"),
                Mime: GetStringProp(item, "mime"),
                Score: GetIntProp(item, "score"),
                Upvotes: GetIntProp(item, "upvotes"),
                Downvotes: GetIntProp(item, "downvotes"),
                IsNsfw: GetBoolProp(item, "nsfw"),
                IsHumor: GetBoolProp(item, "humor"),
                IsEpilepsy: GetBoolProp(item, "epilepsy")));
        }

        return list;
    }

    protected static IReadOnlyList<ArtworkHeroCandidate> ParseHeroCandidates(JsonDocument? doc)
    {
        if (doc is null) return Array.Empty<ArtworkHeroCandidate>();
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ArtworkHeroCandidate>();
        }

        var list = new List<ArtworkHeroCandidate>();
        foreach (var item in arr.EnumerateArray())
        {
            var url = GetStringProp(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;

            list.Add(new ArtworkHeroCandidate(
                Url: url,
                Score: GetIntProp(item, "score"),
                Upvotes: GetIntProp(item, "upvotes"),
                IsNsfw: GetBoolProp(item, "nsfw"),
                IsHumor: GetBoolProp(item, "humor"),
                IsEpilepsy: GetBoolProp(item, "epilepsy")));
        }

        return list;
    }

    private static ArtworkSearchCandidate? ParseCandidate(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Object) return null;
        if (!elem.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out int id)) return null;

        var name = GetStringProp(elem, "name") ?? string.Empty;
        int? releaseYear = null;
        if (elem.TryGetProperty("release_date", out var relProp) && relProp.TryGetInt64(out long unixSeconds) && unixSeconds > 0)
        {
            try
            {
                var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                if (dt.Year >= 1970 && dt.Year <= 2100) releaseYear = dt.Year;
            }
            catch { }
        }

        return new ArtworkSearchCandidate(id, name, releaseYear);
    }

    private void MarkPermanentlyUnavailable()
    {
        bool changed;
        lock (_stateLock)
        {
            _permanentlyUnavailable = true;
            changed = _status != ArtworkServiceStatus.Unavailable;
            _status = ArtworkServiceStatus.Unavailable;
        }

        if (changed) StatusChanged?.Invoke(this, ArtworkServiceStatus.Unavailable);
    }

    private void DisableForSessionDueToAuthFailure()
    {
        bool changed;
        lock (_stateLock)
        {
            _authDisabledForSession = true;
            changed = _status != ArtworkServiceStatus.Unavailable;
            _status = ArtworkServiceStatus.Unavailable;
        }

        if (changed) StatusChanged?.Invoke(this, ArtworkServiceStatus.Unavailable);
    }

    private void SetStatus(ArtworkServiceStatus next)
    {
        bool changed;
        lock (_stateLock)
        {
            if ((_permanentlyUnavailable || _authDisabledForSession) && next == ArtworkServiceStatus.Connected)
            {
                return;
            }

            changed = _status != next;
            _status = next;
        }

        if (changed) StatusChanged?.Invoke(this, next);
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

    private static bool GetBoolProp(JsonElement elem, string name) =>
        elem.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int GetIntProp(JsonElement elem, string name) =>
        elem.TryGetProperty(name, out var p) && p.TryGetInt32(out int val) ? val : 0;

    private static string? GetStringProp(JsonElement elem, string name) =>
        elem.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    public void Dispose()
    {
        if (_ownsRateLimit) _rateLimit.Dispose();
        if (_ownsHttpClient) _httpClient.Dispose();
    }
}

/// <summary>
/// Direct SteamGridDB API v2 provider.
/// Resolves key priority:
/// 1) Hidden advanced override environment variable GAMESHELF_SGDB_KEY
/// 2) Build-time obfuscated key in ArtworkSecrets (decoded only in memory)
/// Sends the Bearer token ONLY to https://www.steamgriddb.com/api/v2/ requests.
/// </summary>
public sealed class DirectSteamGridDbArtworkProvider : ArtworkProviderBase
{
    public const string KeyOverrideEnvVar = "GAMESHELF_SGDB_KEY";
    private const string SteamGridDbHost = "www.steamgriddb.com";
    private const string SteamGridDbBaseUrl = "https://www.steamgriddb.com/api/v2";

    private readonly Func<string?> _keyResolver;

    public override string ModeName => "Direct";

    public DirectSteamGridDbArtworkProvider(
        Func<string?>? keyResolver = null,
        HttpClient? httpClient = null,
        SemaphoreSlim? sharedRateLimit = null,
        int retryBaseDelayMs = 450)
        : base(
            initiallyConfigured: !string.IsNullOrWhiteSpace(SanitizeKey((keyResolver ?? ResolveDefaultKey)())),
            httpClient: httpClient,
            sharedRateLimit: sharedRateLimit,
            retryBaseDelayMs: retryBaseDelayMs)
    {
        _keyResolver = keyResolver ?? ResolveDefaultKey;
    }

    public static string? ResolveDefaultKey()
    {
        var envKey = SanitizeKey(Environment.GetEnvironmentVariable(KeyOverrideEnvVar));
        if (envKey is not null)
        {
            return envKey;
        }

        return SanitizeKey(ArtworkSecrets.GetEmbeddedSteamGridDbKey());
    }

    internal static string? SanitizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "PASTE_KEY_HERE", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return trimmed;
    }

    public override async Task<ArtworkSearchCandidate?> FindGameBySteamAppIdAsync(string steamAppId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(steamAppId) || !IsAvailable) return null;

        var url = $"{SteamGridDbBaseUrl}/games/steam/{Uri.EscapeDataString(steamAppId.Trim())}";
        using var doc = await SendJsonAsync(() => CreateAuthorizedRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseSingleGame(doc);
    }

    public override async Task<IReadOnlyList<ArtworkSearchCandidate>> SearchGamesAsync(string term, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(term) || !IsAvailable) return Array.Empty<ArtworkSearchCandidate>();

        var url = $"{SteamGridDbBaseUrl}/search/autocomplete/{Uri.EscapeDataString(term.Trim())}";
        using var doc = await SendJsonAsync(() => CreateAuthorizedRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseSearchCandidates(doc);
    }

    public override async Task<IReadOnlyList<ArtworkGridCandidate>> GetGridsAsync(int providerGameId, CancellationToken cancellationToken = default)
    {
        if (providerGameId <= 0 || !IsAvailable) return Array.Empty<ArtworkGridCandidate>();

        var url = $"{SteamGridDbBaseUrl}/grids/game/{providerGameId}?dimensions=600x900,342x482&types=static&nsfw=false&humor=false";
        using var doc = await SendJsonAsync(() => CreateAuthorizedRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseGridCandidates(doc);
    }

    public override async Task<IReadOnlyList<ArtworkHeroCandidate>> GetHeroesAsync(int providerGameId, CancellationToken cancellationToken = default)
    {
        if (providerGameId <= 0 || !IsAvailable) return Array.Empty<ArtworkHeroCandidate>();

        var url = $"{SteamGridDbBaseUrl}/heroes/game/{providerGameId}?types=static&nsfw=false&humor=false";
        using var doc = await SendJsonAsync(() => CreateAuthorizedRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseHeroCandidates(doc);
    }

    private HttpRequestMessage? CreateAuthorizedRequest(string url)
    {
        var key = SanitizeKey(_keyResolver());
        if (key is null) return null;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        // Strictly guard the Authorization header so it can ONLY ever be sent to SteamGridDB API v2
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, SteamGridDbHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith("/api/v2/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }
}

/// <summary>
/// Proxy mode artwork provider for public distribution: calls the operator's own
/// Cloudflare Worker endpoint where the SteamGridDB key lives exclusively as a server secret.
/// Contains and transmits NO API key.
/// </summary>
public sealed class ProxyArtworkProvider : ArtworkProviderBase
{
    public const string ProxyUrlOverrideEnvVar = "GAMESHELF_ARTWORK_PROXY_URL";

    private readonly string? _proxyBaseUrl;

    public override string ModeName => "Proxy";

    public ProxyArtworkProvider(
        string? proxyBaseUrl = null,
        HttpClient? httpClient = null,
        SemaphoreSlim? sharedRateLimit = null,
        int retryBaseDelayMs = 450)
        : base(
            initiallyConfigured: NormalizeValidProxyUrl(proxyBaseUrl ?? ResolveDefaultProxyUrl()) is not null,
            httpClient: httpClient,
            sharedRateLimit: sharedRateLimit,
            retryBaseDelayMs: retryBaseDelayMs)
    {
        _proxyBaseUrl = NormalizeValidProxyUrl(proxyBaseUrl ?? ResolveDefaultProxyUrl());
    }

    public static string? ResolveDefaultProxyUrl()
    {
        var envUrl = Environment.GetEnvironmentVariable(ProxyUrlOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            return envUrl.Trim();
        }

        return ArtworkSecrets.GetProxyBaseUrl();
    }

    private static string? NormalizeValidProxyUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;

        // Allow HTTPS in production and HTTP on loopback (127.0.0.1 / localhost) for local wrangler dev testing
        bool allowedScheme = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                             (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback);

        return allowedScheme ? trimmed : null;
    }

    public override Task<ArtworkSearchCandidate?> FindGameBySteamAppIdAsync(string steamAppId, CancellationToken cancellationToken = default)
    {
        // Proxy allowlist exposes /search?term=..., /grids/game/{id}?dimensions=600x900,342x482, /heroes/game/{id}
        return Task.FromResult<ArtworkSearchCandidate?>(null);
    }

    public override async Task<IReadOnlyList<ArtworkSearchCandidate>> SearchGamesAsync(string term, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(term) || !IsAvailable || _proxyBaseUrl is null)
        {
            return Array.Empty<ArtworkSearchCandidate>();
        }

        var url = $"{_proxyBaseUrl}/search?term={Uri.EscapeDataString(term.Trim())}";
        using var doc = await SendJsonAsync(() => CreateProxyRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseSearchCandidates(doc);
    }

    public override async Task<IReadOnlyList<ArtworkGridCandidate>> GetGridsAsync(int providerGameId, CancellationToken cancellationToken = default)
    {
        if (providerGameId <= 0 || !IsAvailable || _proxyBaseUrl is null)
        {
            return Array.Empty<ArtworkGridCandidate>();
        }

        var url = $"{_proxyBaseUrl}/grids/game/{providerGameId}?dimensions=600x900,342x482";
        using var doc = await SendJsonAsync(() => CreateProxyRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseGridCandidates(doc);
    }

    public override async Task<IReadOnlyList<ArtworkHeroCandidate>> GetHeroesAsync(int providerGameId, CancellationToken cancellationToken = default)
    {
        if (providerGameId <= 0 || !IsAvailable || _proxyBaseUrl is null)
        {
            return Array.Empty<ArtworkHeroCandidate>();
        }

        var url = $"{_proxyBaseUrl}/heroes/game/{providerGameId}";
        using var doc = await SendJsonAsync(() => CreateProxyRequest(url), cancellationToken).ConfigureAwait(false);
        return ParseHeroCandidates(doc);
    }

    private static HttpRequestMessage? CreateProxyRequest(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }
}

/// <summary>
/// Selects the active IArtworkProvider implementation according to ArtworkMode ("Direct" or "Proxy").
/// </summary>
public static class ArtworkProviderFactory
{
    public const string ModeOverrideEnvVar = "GAMESHELF_ARTWORK_MODE";

    public static IArtworkProvider CreateDefault(
        HttpClient? httpClient = null,
        SemaphoreSlim? sharedRateLimit = null,
        int retryBaseDelayMs = 450)
    {
        var envMode = Environment.GetEnvironmentVariable(ModeOverrideEnvVar);
        var mode = !string.IsNullOrWhiteSpace(envMode) ? envMode.Trim() : ArtworkSecrets.ArtworkMode;

        // Hidden advanced override: if GAMESHELF_SGDB_KEY is explicitly set and mode wasn't forced to Proxy via env var, use Direct
        if (!string.Equals(envMode, "Proxy", StringComparison.OrdinalIgnoreCase) &&
            DirectSteamGridDbArtworkProvider.SanitizeKey(Environment.GetEnvironmentVariable(DirectSteamGridDbArtworkProvider.KeyOverrideEnvVar)) is not null)
        {
            return new DirectSteamGridDbArtworkProvider(
                keyResolver: null,
                httpClient: httpClient,
                sharedRateLimit: sharedRateLimit,
                retryBaseDelayMs: retryBaseDelayMs);
        }

        if (string.Equals(mode, "Proxy", StringComparison.OrdinalIgnoreCase))
        {
            return new ProxyArtworkProvider(
                proxyBaseUrl: null,
                httpClient: httpClient,
                sharedRateLimit: sharedRateLimit,
                retryBaseDelayMs: retryBaseDelayMs);
        }

        return new DirectSteamGridDbArtworkProvider(
            keyResolver: null,
            httpClient: httpClient,
            sharedRateLimit: sharedRateLimit,
            retryBaseDelayMs: retryBaseDelayMs);
    }
}
