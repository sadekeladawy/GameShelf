using System.Globalization;
using System.Text.Json;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services.PlaytimeImport;

public sealed record SteamAppPlaytimeRecord(
    string AppId,
    long PlaytimeSeconds,
    DateTime? LastPlayedUtc,
    string SourceLabel);

/// <summary>
/// Read-only Steam playtime importer:
/// 1. Reads &lt;Steam&gt;\config\loginusers.vdf to enumerate Steam accounts (default: MostRecent=1).
/// 2. Copies &lt;Steam&gt;\userdata\&lt;userid&gt;\config\localconfig.vdf to a temp file before parsing.
/// 3. Parses UserLocalConfigStore &gt; Software &gt; Valve &gt; Steam &gt; apps (and casing variants) for Playtime (minutes) and LastPlayed (unix time).
/// 4. Optional fallback: Steam Web API IPlayerService/GetOwnedGames (ONLY if user provides API key + SteamID in Settings &gt; Advanced; never logged).
/// </summary>
public sealed class SteamPlaytimeImporter
{
    private const long SteamId64Base = 76561197960265728L;

    private readonly IReadOnlyList<string>? _overrideSteamRoots;
    private readonly HttpClient? _httpClient;
    private readonly IDiscoveryLogger? _logger;

    public SteamPlaytimeImporter(
        IEnumerable<string>? overrideSteamRoots = null,
        HttpClient? httpClient = null,
        IDiscoveryLogger? logger = null)
    {
        _overrideSteamRoots = overrideSteamRoots?.ToList();
        _httpClient = httpClient;
        _logger = logger;
    }

    public IReadOnlyList<SteamAccountOption> DetectAccounts()
    {
        var steamRoots = _overrideSteamRoots ?? SteamDiscoveryProvider.DetectSteamRoots();
        var accounts = new List<SteamAccountOption>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in steamRoots)
        {
            var loginMeta = ParseLoginUsers(root);
            var userDataDir = Path.Combine(root, "userdata");
            if (!Directory.Exists(userDataDir)) continue;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(userDataDir))
                {
                    var folderName = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(folderName) ||
                        folderName == "0" ||
                        !long.TryParse(folderName, NumberStyles.Integer, CultureInfo.InvariantCulture, out long accountId3Num) ||
                        accountId3Num <= 0)
                    {
                        continue;
                    }

                    if (!seenIds.Add(folderName)) continue;

                    var localConfigPath = Path.Combine(dir, "config", "localconfig.vdf");
                    loginMeta.TryGetValue(folderName, out var meta);

                    accounts.Add(new SteamAccountOption(
                        AccountId3: folderName,
                        SteamId64: meta?.SteamId64 ?? (SteamId64Base + accountId3Num).ToString(CultureInfo.InvariantCulture),
                        PersonaName: meta?.PersonaName ?? string.Empty,
                        AccountName: meta?.AccountName ?? string.Empty,
                        IsMostRecent: meta?.IsMostRecent ?? false,
                        LocalConfigPath: localConfigPath));
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError("PlaytimeImport.Steam", $"Failed enumerating Steam userdata under {userDataDir}", ex);
            }
        }

        // Sort: MostRecent=1 first, then accounts with an existing localconfig.vdf sorted by most recently modified
        return accounts
            .OrderByDescending(static a => a.IsMostRecent)
            .ThenByDescending(static a => File.Exists(a.LocalConfigPath))
            .ThenByDescending(static a => GetSafeLastWriteUtc(a.LocalConfigPath))
            .ThenBy(static a => a.AccountId3, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<PlaytimeSourceProbeResult> ProbeAsync(
        IReadOnlyList<Game> libraryGames,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var steamRoots = _overrideSteamRoots ?? SteamDiscoveryProvider.DetectSteamRoots();
            var accounts = DetectAccounts();
            bool hasWebApiCredentials = !string.IsNullOrWhiteSpace(settings.SteamWebApiKey) &&
                                        !string.IsNullOrWhiteSpace(settings.SteamWebApiSteamId);

            if (steamRoots.Count == 0 && !hasWebApiCredentials)
            {
                return new PlaytimeSourceProbeResult
                {
                    SourceKind = PlaytimeImportSourceKind.Steam,
                    DisplayName = "Steam",
                    IsFound = false,
                    StatusText = "Not found",
                    DetailMessage = "No Steam installation detected."
                };
            }

            SteamAccountOption? selectedAccount = SelectAccount(accounts, settings.ImportSteamAccountId);
            var recordsByAppId = new Dictionary<string, SteamAppPlaytimeRecord>(StringComparer.OrdinalIgnoreCase);
            string? warningMessage = null;
            bool canRetryLater = false;
            bool localConfigReadOk = false;

            if (selectedAccount is not null)
            {
                if (!File.Exists(selectedAccount.LocalConfigPath))
                {
                    warningMessage = "Steam localconfig.vdf not found for this account.";
                    _logger?.LogInfo("PlaytimeImport.Steam", $"localconfig.vdf missing at {selectedAccount.LocalConfigPath}");
                }
                else
                {
                    if (PlaytimeImportFileHelper.TryCopyToTempReadOnly(
                            selectedAccount.LocalConfigPath,
                            "steam_localconfig",
                            copySqliteSidecars: false,
                            out var tempCopy,
                            out bool isLocked,
                            out var copyEx))
                    {
                        try
                        {
                            var parsed = ParseLocalConfigFile(tempCopy!);
                            foreach (var rec in parsed)
                            {
                                recordsByAppId[rec.AppId] = rec;
                            }
                            localConfigReadOk = true;
                            _logger?.LogInfo("PlaytimeImport.Steam", $"Parsed {parsed.Count} Steam app entries from account {selectedAccount.AccountId3}.");
                        }
                        catch (Exception parseEx)
                        {
                            warningMessage = $"Couldn't parse Steam localconfig.vdf: {parseEx.Message}";
                            _logger?.LogError("PlaytimeImport.Steam", "Failed parsing localconfig.vdf", parseEx);
                        }
                        finally
                        {
                            PlaytimeImportFileHelper.TryDeleteTempFile(tempCopy);
                        }
                    }
                    else if (isLocked)
                    {
                        warningMessage = "Steam has localconfig.vdf open. Close Steam and try again, or retry in 5 seconds.";
                        canRetryLater = true;
                        _logger?.LogInfo("PlaytimeImport.Steam", "localconfig.vdf is locked by Steam (sharing violation).");
                    }
                    else
                    {
                        warningMessage = $"Couldn't read Steam localconfig.vdf: {copyEx?.Message ?? "unreadable file"}";
                        _logger?.LogError("PlaytimeImport.Steam", "Failed copying localconfig.vdf", copyEx);
                    }
                }
            }
            else if (steamRoots.Count > 0)
            {
                warningMessage = "No Steam user account folder found under userdata.";
            }

            // Optional Steam Web API fallback (ONLY when user entered BOTH key and SteamID in Settings > Advanced)
            if (hasWebApiCredentials)
            {
                var webRecords = await TryFetchSteamWebApiAsync(
                    settings.SteamWebApiKey!.Trim(),
                    settings.SteamWebApiSteamId!.Trim(),
                    cancellationToken).ConfigureAwait(false);

                if (webRecords is not null)
                {
                    foreach (var rec in webRecords)
                    {
                        if (!recordsByAppId.TryGetValue(rec.AppId, out var existing) ||
                            rec.PlaytimeSeconds > existing.PlaytimeSeconds)
                        {
                            recordsByAppId[rec.AppId] = rec;
                        }
                    }

                    if (!localConfigReadOk && webRecords.Count > 0)
                    {
                        warningMessage = null;
                        canRetryLater = false;
                    }
                }
            }

            // Match Steam library games by Steam AppID
            var matches = new List<PlaytimeImportMatch>();
            foreach (var game in libraryGames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (game.Platform != GamePlatform.Steam || string.IsNullOrWhiteSpace(game.PlatformGameId))
                {
                    continue;
                }

                var appId = game.PlatformGameId.Trim();
                if (!recordsByAppId.TryGetValue(appId, out var rec))
                {
                    continue;
                }

                // Skip 0-minute entries (no playtime recorded yet) cleanly
                if (rec.PlaytimeSeconds <= 0)
                {
                    continue;
                }

                matches.Add(new PlaytimeImportMatch(
                    GameId: game.Id,
                    SourceKind: PlaytimeImportSourceKind.Steam,
                    SourceLabel: rec.SourceLabel,
                    SourcePlaytimeSeconds: rec.PlaytimeSeconds,
                    SourceLastPlayedUtc: rec.LastPlayedUtc,
                    IsEstimate: false,
                    MatchReason: $"Steam AppID {appId}"));
            }

            bool isFound = steamRoots.Count > 0 && (accounts.Count > 0 || hasWebApiCredentials);
            string statusText = isFound
                ? (canRetryLater ? "Busy (Steam open)" : "Found")
                : (hasWebApiCredentials ? "Web API" : "Not found");

            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.Steam,
                DisplayName = "Steam",
                IsFound = isFound || hasWebApiCredentials,
                StatusText = statusText,
                DetailMessage = warningMessage,
                ErrorMessage = canRetryLater || (!localConfigReadOk && matches.Count == 0 && !string.IsNullOrWhiteSpace(warningMessage))
                    ? warningMessage
                    : null,
                CanRetryLater = canRetryLater,
                IsEstimate = false,
                SteamAccounts = accounts,
                SelectedSteamAccountId = selectedAccount?.AccountId3,
                Matches = matches
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError("PlaytimeImport.Steam", "Steam playtime probe failed", ex);
            return new PlaytimeSourceProbeResult
            {
                SourceKind = PlaytimeImportSourceKind.Steam,
                DisplayName = "Steam",
                IsFound = false,
                StatusText = "Error",
                ErrorMessage = $"Couldn't read Steam playtime: {ex.Message}"
            };
        }
    }

    public static IReadOnlyList<SteamAppPlaytimeRecord> ParseLocalConfigFile(string filePath)
    {
        var root = VdfParser.ParseFile(filePath);
        return ParseLocalConfigNode(root);
    }

    public static IReadOnlyList<SteamAppPlaytimeRecord> ParseLocalConfigText(string vdfContent)
    {
        var root = VdfParser.Parse(vdfContent);
        return ParseLocalConfigNode(root);
    }

    public static IReadOnlyList<SteamAppPlaytimeRecord> ParseLocalConfigNode(VdfNode root)
    {
        var results = new List<SteamAppPlaytimeRecord>();
        var appsNode = LocateAppsNode(root);
        if (appsNode is null)
        {
            return results;
        }

        foreach (var (appIdKey, appNode) in appsNode.Children)
        {
            if (!appNode.IsObject) continue;
            var appId = appIdKey.Trim();
            if (string.IsNullOrWhiteSpace(appId) || !long.TryParse(appId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            long minutes = 0;
            var playtimeRaw = appNode.GetString("Playtime")
                ?? appNode.GetString("playtime")
                ?? appNode.GetString("PlaytimeForever");
            if (!string.IsNullOrWhiteSpace(playtimeRaw) &&
                long.TryParse(playtimeRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedMin) &&
                parsedMin > 0)
            {
                minutes = parsedMin;
            }

            DateTime? lastPlayedUtc = null;
            var lastPlayedRaw = appNode.GetString("LastPlayed") ?? appNode.GetString("lastplayed");
            if (!string.IsNullOrWhiteSpace(lastPlayedRaw) &&
                long.TryParse(lastPlayedRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSec) &&
                unixSec > 0 && unixSec < 4102444800L) // sanity upper bound: year 2100
            {
                try
                {
                    lastPlayedUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime;
                }
                catch { }
            }

            results.Add(new SteamAppPlaytimeRecord(
                AppId: appId,
                PlaytimeSeconds: minutes * 60L,
                LastPlayedUtc: lastPlayedUtc,
                SourceLabel: "Steam"));
        }

        return results;
    }

    private static VdfNode? LocateAppsNode(VdfNode root)
    {
        var store = root["UserLocalConfigStore"] ?? root;

        // Standard nested path: UserLocalConfigStore > Software > Valve > Steam > apps (VdfNode is OrdinalIgnoreCase)
        var nested = store["Software"]?["Valve"]?["Steam"]?["apps"];
        if (nested is not null) return nested;

        // Flattened path variant: "Software\Valve\Steam\apps" or "Software\valve\steam\apps"
        var flat = store[@"Software\Valve\Steam\apps"] ?? store["Software/Valve/Steam/apps"];
        if (flat is not null) return flat;

        // Intermediate flattened key e.g. Software > "Valve\Steam" > apps
        var software = store["Software"];
        if (software is not null)
        {
            var viaSlash = software[@"Valve\Steam"]?["apps"] ?? software["Valve/Steam"]?["apps"];
            if (viaSlash is not null) return viaSlash;
        }

        return null;
    }

    private static SteamAccountOption? SelectAccount(IReadOnlyList<SteamAccountOption> accounts, string? preferredAccountId)
    {
        if (accounts.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(preferredAccountId))
        {
            var chosen = accounts.FirstOrDefault(a =>
                string.Equals(a.AccountId3, preferredAccountId.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.SteamId64, preferredAccountId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (chosen is not null) return chosen;
        }

        return accounts.FirstOrDefault(static a => a.IsMostRecent) ?? accounts[0];
    }

    private Dictionary<string, LoginUserMeta> ParseLoginUsers(string steamRoot)
    {
        var map = new Dictionary<string, LoginUserMeta>(StringComparer.OrdinalIgnoreCase);
        var loginUsersPath = Path.Combine(steamRoot, "config", "loginusers.vdf");
        if (!File.Exists(loginUsersPath)) return map;

        if (!PlaytimeImportFileHelper.TryCopyToTempReadOnly(
                loginUsersPath,
                "steam_loginusers",
                copySqliteSidecars: false,
                out var tempCopy,
                out _,
                out _))
        {
            return map;
        }

        try
        {
            var root = VdfParser.ParseFile(tempCopy!);
            var usersNode = root["users"] ?? root;
            foreach (var (steamId64Key, userNode) in usersNode.Children)
            {
                if (!userNode.IsObject) continue;
                if (!long.TryParse(steamId64Key.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id64) ||
                    id64 <= SteamId64Base)
                {
                    continue;
                }

                string accountId3 = (id64 - SteamId64Base).ToString(CultureInfo.InvariantCulture);
                string persona = userNode.GetString("PersonaName")?.Trim() ?? string.Empty;
                string acct = userNode.GetString("AccountName")?.Trim() ?? string.Empty;
                bool mostRecent = string.Equals(userNode.GetString("MostRecent")?.Trim(), "1", StringComparison.Ordinal);

                map[accountId3] = new LoginUserMeta(steamId64Key.Trim(), persona, acct, mostRecent);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError("PlaytimeImport.Steam", "Failed parsing loginusers.vdf", ex);
        }
        finally
        {
            PlaytimeImportFileHelper.TryDeleteTempFile(tempCopy);
        }

        return map;
    }

    private async Task<IReadOnlyList<SteamAppPlaytimeRecord>?> TryFetchSteamWebApiAsync(
        string apiKey,
        string steamId,
        CancellationToken cancellationToken)
    {
        try
        {
            bool disposeClient = _httpClient is null;
            var client = _httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            try
            {
                var url = $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v0001/?key={Uri.EscapeDataString(apiKey)}&steamid={Uri.EscapeDataString(steamId)}&include_played_free_games=1&format=json";
                using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    // Never log API key or query string
                    _logger?.LogInfo("PlaytimeImport.Steam", $"Steam Web API returned HTTP {(int)response.StatusCode}.");
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

                if (!doc.RootElement.TryGetProperty("response", out var respEl) ||
                    !respEl.TryGetProperty("games", out var gamesEl) ||
                    gamesEl.ValueKind != JsonValueKind.Array)
                {
                    _logger?.LogInfo("PlaytimeImport.Steam", "Steam Web API returned no games (profile game details may be private).");
                    return Array.Empty<SteamAppPlaytimeRecord>();
                }

                var list = new List<SteamAppPlaytimeRecord>();
                foreach (var item in gamesEl.EnumerateArray())
                {
                    if (!item.TryGetProperty("appid", out var appIdEl)) continue;
                    string appId = appIdEl.ValueKind == JsonValueKind.Number
                        ? appIdEl.GetInt64().ToString(CultureInfo.InvariantCulture)
                        : appIdEl.GetString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(appId)) continue;

                    long minutes = 0;
                    if (item.TryGetProperty("playtime_forever", out var ptEl) && ptEl.ValueKind == JsonValueKind.Number)
                    {
                        minutes = Math.Max(0, ptEl.GetInt64());
                    }

                    DateTime? lastPlayedUtc = null;
                    if (item.TryGetProperty("rtime_last_played", out var lpEl) && lpEl.ValueKind == JsonValueKind.Number)
                    {
                        long unixSec = lpEl.GetInt64();
                        if (unixSec > 0 && unixSec < 4102444800L)
                        {
                            try { lastPlayedUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec).UtcDateTime; } catch { }
                        }
                    }

                    list.Add(new SteamAppPlaytimeRecord(appId, minutes * 60L, lastPlayedUtc, "Steam"));
                }

                _logger?.LogInfo("PlaytimeImport.Steam", $"Steam Web API returned {list.Count} owned game record(s).");
                return list;
            }
            finally
            {
                if (disposeClient) client.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never log exception text if it could contain URL with API key
            _logger?.LogInfo("PlaytimeImport.Steam", $"Steam Web API lookup failed ({ex.GetType().Name}).");
            return null;
        }
    }

    private static DateTime GetSafeLastWriteUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private sealed record LoginUserMeta(string SteamId64, string PersonaName, string AccountName, bool IsMostRecent);
}
