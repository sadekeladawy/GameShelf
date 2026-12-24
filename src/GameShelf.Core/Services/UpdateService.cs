using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameShelf.Core.Interfaces;

namespace GameShelf.Core.Services;

public sealed record ReleaseInfo(string Version, string PageUrl, bool IsPreview);

public sealed record UpdateCheckResult(bool Succeeded, ReleaseInfo? Update, string Message);

public interface IUpdateService
{
    /// <summary>Asks GitHub for a newer release. Never downloads or runs anything.</summary>
    Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default);

    /// <summary>Background check: at most once a day, and silent about a version the user skipped.</summary>
    Task<ReleaseInfo?> CheckIfDueAsync(string currentVersion, CancellationToken cancellationToken = default);

    Task SkipAsync(string version);
}

public sealed partial class UpdateService : IUpdateService, IDisposable
{
    public const string RepositoryUrl = "https://github.com/sadekeladawy/GameShelf/";
    private const string ReleasesApi = "https://api.github.com/repos/sadekeladawy/GameShelf/releases?per_page=20";
    private const string StateKey = "UpdateState";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private sealed record State(DateTime LastCheckedUtc, string? SkippedVersion);

    private readonly IGameRepository _repository;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<DateTime> _utcNow;

    public UpdateService(IGameRepository repository, HttpClient? httpClient = null, Func<DateTime>? utcNow = null)
    {
        _repository = repository;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
            // GitHub requires a User-Agent. It names the app only: no version, account or machine details.
            request.Headers.UserAgent.ParseAdd("GameShelf");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new(false, null, $"GitHub did not answer the update check ({(int)response.StatusCode}). Try again later.");

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var state = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            await SaveStateAsync(state with { LastCheckedUtc = _utcNow() }).ConfigureAwait(false);

            var update = FindNewest(json, currentVersion);
            return update is null
                ? new(true, null, "You have the latest version")
                : new(true, update, $"GameShelf {update.Version} is available");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return new(false, null, "Could not reach GitHub. Check your connection and try again.");
        }
        catch (JsonException)
        {
            return new(false, null, "GitHub sent an answer GameShelf could not read.");
        }
    }

    public async Task<ReleaseInfo?> CheckIfDueAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        var state = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        var elapsed = _utcNow() - state.LastCheckedUtc;
        // A negative value means the clock moved back: check again instead of waiting for it to catch up.
        if (elapsed >= TimeSpan.Zero && elapsed < CheckInterval) return null;
        var result = await CheckAsync(currentVersion, cancellationToken).ConfigureAwait(false);
        return result.Update is { } update && update.Version != state.SkippedVersion ? update : null;
    }

    public async Task SkipAsync(string version)
    {
        var state = await LoadStateAsync(CancellationToken.None).ConfigureAwait(false);
        await SaveStateAsync(state with { SkippedVersion = version }).ConfigureAwait(false);
    }

    /// <summary>Only this project's own GitHub pages may be opened from an update notice.</summary>
    public static bool IsTrustedReleasePage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.AbsoluteUri.StartsWith(RepositoryUrl, StringComparison.OrdinalIgnoreCase);

    public static ReleaseInfo? FindNewest(string releasesJson, string currentVersion)
    {
        using var doc = JsonDocument.Parse(releasesJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a list of releases.");

        ReleaseInfo? best = null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var tag = Text(item, "tag_name");
            var url = Text(item, "html_url");
            if (tag is null || !TryParse(tag, out _) || !IsTrustedReleasePage(url)) continue;

            var version = tag.TrimStart('v', 'V');
            if (Compare(version, best?.Version ?? currentVersion) <= 0) continue;
            best = new(version, url!, item.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True);
        }
        return best;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Semantic version order: 2.6.0-preview.2 &lt; 2.6.0-preview.10 &lt; 2.6.0.</summary>
    public static int Compare(string left, string right)
    {
        if (!TryParse(left, out var a) || !TryParse(right, out var b)) return 0;
        int core = a.Core.CompareTo(b.Core);
        if (core != 0) return core;
        if (a.Preview.Length == 0 || b.Preview.Length == 0) return b.Preview.Length.CompareTo(a.Preview.Length);
        for (int i = 0; i < Math.Min(a.Preview.Length, b.Preview.Length); i++)
        {
            bool leftNumber = int.TryParse(a.Preview[i], out int x), rightNumber = int.TryParse(b.Preview[i], out int y);
            int part = leftNumber && rightNumber ? x.CompareTo(y)
                : leftNumber != rightNumber ? (leftNumber ? -1 : 1)
                : string.CompareOrdinal(a.Preview[i], b.Preview[i]);
            if (part != 0) return part;
        }
        return a.Preview.Length.CompareTo(b.Preview.Length);
    }

    private static bool TryParse(string text, out (Version Core, string[] Preview) parsed)
    {
        parsed = default;
        var match = VersionPattern().Match(text.Trim());
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out int major) ||
            !int.TryParse(match.Groups[2].Value, out int minor)) return false;
        int patch = 0;
        if (match.Groups[3].Success && !int.TryParse(match.Groups[3].Value, out patch)) return false;
        parsed = (new Version(major, minor, patch), match.Groups[4].Success ? match.Groups[4].Value.Split('.') : []);
        return true;
    }

    [GeneratedRegex(@"^v?(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();

    private async Task<State> LoadStateAsync(CancellationToken token)
    {
        try
        {
            return await _repository.GetSettingAsync(StateKey, token).ConfigureAwait(false) is { Length: > 0 } json
                ? JsonSerializer.Deserialize<State>(json) ?? new(DateTime.MinValue, null)
                : new(DateTime.MinValue, null);
        }
        catch (JsonException) { return new(DateTime.MinValue, null); }
    }

    private Task SaveStateAsync(State state) => _repository.SetSettingAsync(StateKey, JsonSerializer.Serialize(state));

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
