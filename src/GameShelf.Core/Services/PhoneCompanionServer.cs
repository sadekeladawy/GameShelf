using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Ultra-lightweight, zero-admin-privilege LAN Phone Companion HTTP/1.1 micro-server (Workstream 4).
/// - OFF by default (0 bytes RAM, 0 open sockets when disabled).
/// - Pure async TcpListener (NO HttpListener/netsh urlacl admin rights required).
/// - Strictly enforces RFC1918/private LAN client IPs only.
/// - Streams cover/wiki images straight from disk with ETag + Cache-Control (never caches images in RAM).
/// - Integrates with MemoryHibernationCoordinator: stays alive while gaming for Live Second Screen,
///   and pauses cleanly when idle in tray (0 open sockets) if PausePhoneCompanionWhenIdleInTray is enabled.
/// </summary>
public sealed class PhoneCompanionServer : IPhoneCompanionServer
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IGameRepository _repository;
    private readonly IGameWikiService _wikiService;
    private readonly GameNotesService _notesService;
    private readonly object _stateLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptLoopTask;

    private PhoneCompanionHostBridge _bridge = new();
    private readonly ConcurrentDictionary<string, DateTime> _pairedSessions = new(StringComparer.Ordinal);

    private bool _featureEnabled;
    private int _configuredPort = 47821;
    private int _boundPort = 47821;
    private bool _keepActiveWhileGaming = true;
    private bool _pauseWhenIdleInTray = true;
    private bool _isAnyGameRunning;
    private bool _isHibernatedInTray;
    private bool _isPausedInTray;
    private string? _lastError;
    private string _pairingPin;
    private string _pairingToken;
    private string _lanIp = "127.0.0.1";
    private volatile bool _disposed;

    public string ParticipantName => "PhoneCompanionServer";

    public event EventHandler<PhoneCompanionStatus>? StatusChanged;

    public PhoneCompanionStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return BuildStatusLocked();
            }
        }
    }

    public PhoneCompanionServer(
        IGameRepository repository,
        IGameWikiService wikiService,
        GameNotesService notesService)
    {
        _repository = repository;
        _wikiService = wikiService;
        _notesService = notesService;
        _pairingPin = GenerateSixDigitPin();
        _pairingToken = GenerateUrlSafeToken(16);
    }

    public void ConfigureBridge(PhoneCompanionHostBridge bridge)
    {
        _bridge = bridge ?? new PhoneCompanionHostBridge();
    }

    public Task ApplySettingsAsync(
        AppSettings settings,
        bool isAnyGameRunning,
        bool isHibernatedInTray,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.CompletedTask;

        bool shouldRun;
        bool portChanged;
        lock (_stateLock)
        {
            _featureEnabled = settings.EnablePhoneCompanion;
            int requestedPort = settings.PhoneCompanionPort is >= 0 and <= 65535
                ? settings.PhoneCompanionPort
                : 47821;
            portChanged = requestedPort != _configuredPort;
            _configuredPort = requestedPort;
            _keepActiveWhileGaming = settings.KeepPhoneCompanionActiveWhileGaming;
            _pauseWhenIdleInTray = settings.PausePhoneCompanionWhenIdleInTray;
            _isAnyGameRunning = isAnyGameRunning;
            _isHibernatedInTray = isHibernatedInTray;
            shouldRun = ComputeShouldListenLocked();
        }

        if (!shouldRun)
        {
            StopListenerInternal(isPausedInTray: _featureEnabled && _isHibernatedInTray);
        }
        else if (portChanged || _listener is null)
        {
            StopListenerInternal(isPausedInTray: false);
            StartListenerInternal();
        }
        else
        {
            RaiseStatusChanged();
        }

        return Task.CompletedTask;
    }

    public void NotifyRunningGamesChanged(bool isAnyGameRunning)
    {
        if (_disposed) return;
        bool shouldRun;
        bool enabled;
        bool hibernated;
        lock (_stateLock)
        {
            _isAnyGameRunning = isAnyGameRunning;
            enabled = _featureEnabled;
            hibernated = _isHibernatedInTray;
            shouldRun = ComputeShouldListenLocked();
        }

        if (!enabled) return;

        if (shouldRun && _listener is null)
        {
            StartListenerInternal();
        }
        else if (!shouldRun && _listener is not null)
        {
            StopListenerInternal(isPausedInTray: hibernated);
        }
    }

    public void OnEnterTrayHibernation()
    {
        if (_disposed) return;
        bool shouldRun;
        bool enabled;
        lock (_stateLock)
        {
            _isHibernatedInTray = true;
            enabled = _featureEnabled;
            shouldRun = ComputeShouldListenLocked();
        }

        if (!enabled) return;

        if (!shouldRun)
        {
            StopListenerInternal(isPausedInTray: true);
        }
        else
        {
            RaiseStatusChanged();
        }
    }

    public void OnExitTrayHibernation()
    {
        if (_disposed) return;
        bool shouldRun;
        bool enabled;
        lock (_stateLock)
        {
            _isHibernatedInTray = false;
            enabled = _featureEnabled;
            shouldRun = ComputeShouldListenLocked();
        }

        if (enabled && shouldRun && _listener is null)
        {
            StartListenerInternal();
        }
    }

    public string RegeneratePin()
    {
        string pin;
        lock (_stateLock)
        {
            _pairingPin = GenerateSixDigitPin();
            _pairingToken = GenerateUrlSafeToken(16);
            pin = _pairingPin;
        }
        RaiseStatusChanged();
        return pin;
    }

    public void DisconnectAllDevices()
    {
        _pairedSessions.Clear();
        RaiseStatusChanged();
    }

    public Task StopAsync()
    {
        StopListenerInternal(isPausedInTray: false);
        return Task.CompletedTask;
    }

    public static bool IsPrivateLanAddress(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = address.GetAddressBytes();
            if (b[0] == 10) return true;                             // 10.0.0.0/8
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true;             // 192.168.0.0/16
            if (b[0] == 169 && b[1] == 254) return true;             // 169.254.0.0/16 link-local
            if (b[0] == 127) return true;                            // 127.0.0.0/8
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal) return true;
            byte[] b = address.GetAddressBytes();
            // IPv6 Unique Local Address (fc00::/7)
            return (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    public static string DetectPreferredLanIpAddress()
    {
        try
        {
            string? fallbackPrivate = null;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = (ni.Description ?? string.Empty).ToLowerInvariant();
                bool isVirtualAdapter = desc.Contains("virtual") || desc.Contains("vmware") ||
                                        desc.Contains("hyper-v") || desc.Contains("vethernet") ||
                                        desc.Contains("loopback") || desc.Contains("wsl");

                var ipProps = ni.GetIPProperties();
                bool hasGateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                foreach (var ua in ipProps.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    bool isRfc1918 = b[0] == 192 && b[1] == 168 ||
                                     b[0] == 10 ||
                                     (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
                    if (!isRfc1918) continue;

                    if (hasGateway && !isVirtualAdapter)
                    {
                        return ua.Address.ToString();
                    }

                    fallbackPrivate ??= ua.Address.ToString();
                }
            }

            if (!string.IsNullOrWhiteSpace(fallbackPrivate)) return fallbackPrivate;
        }
        catch { }

        return "127.0.0.1";
    }

    private bool ComputeShouldListenLocked()
    {
        if (!_featureEnabled || _disposed) return false;
        if (!_isHibernatedInTray) return true;
        if (_isAnyGameRunning) return _keepActiveWhileGaming;
        return !_pauseWhenIdleInTray;
    }

    private void StartListenerInternal()
    {
        lock (_stateLock)
        {
            if (_disposed || _listener is not null) return;
            _lastError = null;
            _isPausedInTray = false;
            _lanIp = DetectPreferredLanIpAddress();

            try
            {
                var listener = new TcpListener(IPAddress.Any, _configuredPort);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Start(backlog: 32);

                _boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _listener = listener;
                _acceptCts = new CancellationTokenSource();
                var token = _acceptCts.Token;
                _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, token), token);
            }
            catch (Exception ex)
            {
                _lastError = $"Could not start on port {_configuredPort}: {ex.Message}";
                _listener = null;
            }
        }

        RaiseStatusChanged();
    }

    private void StopListenerInternal(bool isPausedInTray)
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            listener = _listener;
            cts = _acceptCts;
            _listener = null;
            _acceptCts = null;
            _acceptLoopTask = null;
            _isPausedInTray = isPausedInTray;
            if (!isPausedInTray) _lastError = null;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }

        RaiseStatusChanged();
    }

    private PhoneCompanionStatus BuildStatusLocked()
    {
        bool running = _listener is not null;
        string? localUrl = running ? $"http://{_lanIp}:{_boundPort}" : null;
        string? pairUrl = running ? $"{localUrl}/?pair={_pairingToken}" : null;
        return new PhoneCompanionStatus(
            IsRunning: running,
            IsPausedInTray: _isPausedInTray,
            LocalUrl: localUrl,
            LanIp: _lanIp,
            Port: running ? _boundPort : _configuredPort,
            PairingPin: _pairingPin,
            PairingUrl: pairUrl,
            ConnectedDeviceCount: _pairedSessions.Count,
            LastError: _lastError);
    }

    private void RaiseStatusChanged()
    {
        StatusChanged?.Invoke(this, Status);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested) break;
                continue;
            }

            if (client is not null)
            {
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 8000;
                client.SendTimeout = 8000;
                using var stream = client.GetStream();

                // Strict RFC1918 / local LAN client IP guard
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (!IsPrivateLanAddress(remoteIp))
                {
                    await WriteJsonAsync(stream, 403, "Forbidden", new { error = "LAN devices only." }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var request = await ReadHttpRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null) return;

                await RouteRequestAsync(stream, request, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Quietly drop malformed or reset mobile sockets
            }
        }
    }

    private async Task RouteRequestAsync(NetworkStream stream, MiniHttpRequest req, CancellationToken ct)
    {
        // 1. Mobile Web App shell (GET / or /index.html)
        if (req.Method == "GET" && (req.Path == "/" || req.Path.Equals("/index.html", StringComparison.OrdinalIgnoreCase)))
        {
            await WriteHtmlAsync(stream, MobileWebAppHtml, ct).ConfigureAwait(false);
            return;
        }

        // 2. Pairing endpoint (POST /api/pair)
        if (req.Method == "POST" && req.Path.Equals("/api/pair", StringComparison.OrdinalIgnoreCase))
        {
            await HandlePairAsync(stream, req, ct).ConfigureAwait(false);
            return;
        }

        // 3. All other /api/* endpoints strictly require a valid paired session token!
        if (!IsAuthorized(req))
        {
            await WriteJsonAsync(stream, 401, "Unauthorized", new { error = "Pairing required." }, ct).ConfigureAwait(false);
            return;
        }

        // 4. GET /api/state
        if (req.Method == "GET" && req.Path.Equals("/api/state", StringComparison.OrdinalIgnoreCase))
        {
            await HandleGetStateAsync(stream, ct).ConfigureAwait(false);
            return;
        }

        // 5. GET /api/games?filter=...&q=...
        if (req.Method == "GET" && req.Path.Equals("/api/games", StringComparison.OrdinalIgnoreCase))
        {
            await HandleGetGamesAsync(stream, req.Query, ct).ConfigureAwait(false);
            return;
        }

        // 6. POST /api/couch/enter
        if (req.Method == "POST" && req.Path.Equals("/api/couch/enter", StringComparison.OrdinalIgnoreCase))
        {
            bool ok = _bridge.EnterCouchModeAsync is not null && await _bridge.EnterCouchModeAsync().ConfigureAwait(false);
            await WriteJsonAsync(stream, 200, "OK", new { ok }, ct).ConfigureAwait(false);
            return;
        }

        // 7. Media streaming endpoints (zero path traversal: resolved ONLY by DB ID!)
        if (req.Method == "GET" && req.Path.StartsWith("/api/media/cover/", StringComparison.OrdinalIgnoreCase))
        {
            var gameId = Uri.UnescapeDataString(req.Path["/api/media/cover/".Length..]);
            var game = await _repository.GetByIdAsync(gameId, ct).ConfigureAwait(false);
            await StreamImageFileAsync(stream, req, game?.CoverImagePath, ct).ConfigureAwait(false);
            return;
        }

        if (req.Method == "GET" && req.Path.StartsWith("/api/media/wiki/", StringComparison.OrdinalIgnoreCase))
        {
            var imgId = Uri.UnescapeDataString(req.Path["/api/media/wiki/".Length..]);
            var wikiImg = await _repository.GetWikiImageByIdAsync(imgId, ct).ConfigureAwait(false);
            await StreamImageFileAsync(stream, req, wikiImg?.FilePath, ct).ConfigureAwait(false);
            return;
        }

        // 8. Per-game POST actions: /api/games/{id}/...
        if (req.Method == "POST" && req.Path.StartsWith("/api/games/", StringComparison.OrdinalIgnoreCase))
        {
            var segments = req.Path["/api/games/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                var gameId = Uri.UnescapeDataString(segments[0]);
                var action = segments[1].ToLowerInvariant();

                if (action == "launch" && segments.Length == 2)
                {
                    bool ok = _bridge.LaunchGameAsync is not null && await _bridge.LaunchGameAsync(gameId).ConfigureAwait(false);
                    await WriteJsonAsync(stream, ok ? 200 : 400, ok ? "OK" : "Bad Request", new { ok }, ct).ConfigureAwait(false);
                    return;
                }

                if (action == "checklists" && segments.Length == 2)
                {
                    await HandleAddChecklistItemAsync(stream, gameId, req.BodyText, ct).ConfigureAwait(false);
                    return;
                }

                if (action == "checklists" && segments.Length == 4 && segments[3].Equals("toggle", StringComparison.OrdinalIgnoreCase))
                {
                    var itemId = Uri.UnescapeDataString(segments[2]);
                    await HandleToggleChecklistAsync(stream, gameId, itemId, req.BodyText, ct).ConfigureAwait(false);
                    return;
                }

                if (action == "notes" && segments.Length == 2)
                {
                    await HandleAddResumeNoteAsync(stream, gameId, req.BodyText, ct).ConfigureAwait(false);
                    return;
                }

                if (action == "snapshot" && segments.Length == 2)
                {
                    if (_bridge.TriggerSaveSnapshotAsync is not null)
                    {
                        var (ok, msg) = await _bridge.TriggerSaveSnapshotAsync(gameId).ConfigureAwait(false);
                        await WriteJsonAsync(stream, 200, "OK", new { ok, message = msg }, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteJsonAsync(stream, 200, "OK", new { ok = false, message = "Save Vault unavailable." }, ct).ConfigureAwait(false);
                    }
                    return;
                }
            }
        }

        await WriteJsonAsync(stream, 404, "Not Found", new { error = "Endpoint not found." }, ct).ConfigureAwait(false);
    }

    private async Task HandlePairAsync(NetworkStream stream, MiniHttpRequest req, CancellationToken ct)
    {
        string? pin = null;
        string? token = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.BodyText) ? "{}" : req.BodyText);
            if (doc.RootElement.TryGetProperty("pin", out var p)) pin = p.GetString()?.Trim();
            if (doc.RootElement.TryGetProperty("token", out var t)) token = t.GetString()?.Trim();
        }
        catch { }

        string expectedPin;
        string expectedToken;
        lock (_stateLock)
        {
            expectedPin = _pairingPin;
            expectedToken = _pairingToken;
        }

        bool valid = (!string.IsNullOrEmpty(pin) && FixedTimeEqualsAscii(pin, expectedPin)) ||
                     (!string.IsNullOrEmpty(token) && FixedTimeEqualsAscii(token, expectedToken));

        if (!valid)
        {
            await WriteJsonAsync(stream, 401, "Unauthorized", new { ok = false, error = "Invalid PIN or pairing link." }, ct).ConfigureAwait(false);
            return;
        }

        var sessionToken = GenerateUrlSafeToken(24);
        _pairedSessions[sessionToken] = DateTime.UtcNow;
        RaiseStatusChanged();

        var extraHeaders = new[] { $"Set-Cookie: gs_session={sessionToken}; Path=/; HttpOnly; SameSite=Lax" };
        await WriteJsonAsync(stream, 200, "OK", new { ok = true, sessionToken }, ct, extraHeaders).ConfigureAwait(false);
    }

    private async Task HandleGetStateAsync(NetworkStream stream, CancellationToken ct)
    {
        PhoneCompanionRunningContext? running = null;
        if (_bridge.GetRunningContextAsync is not null)
        {
            try { running = await _bridge.GetRunningContextAsync().ConfigureAwait(false); } catch { }
        }

        if (running is not null)
        {
            var runningPayload = new
            {
                mode = "second_screen",
                runningGame = new
                {
                    id = running.GameId,
                    title = running.Title,
                    coverUrl = $"/api/media/cover/{Uri.EscapeDataString(running.GameId)}",
                    startedUtc = running.StartedUtc.ToString("O"),
                    elapsedSeconds = running.ElapsedSeconds,
                    latestNote = running.LatestNoteText,
                    ramPulse = running.LiveHealth is { HasSamples: true }
                        ? new
                        {
                            systemPercent = running.LiveHealth.LastSystemRamPercent,
                            gameGb = Math.Round(running.LiveHealth.LastGameRamBytes / (1024d * 1024d * 1024d), 1),
                            highPressure = running.LiveHealth.HadMemoryPressure
                        }
                        : null,
                    wiki = new
                    {
                        markdownNotes = running.Wiki.MarkdownNotes,
                        checklist = running.Wiki.Checklist.Select(c => new { id = c.Id, text = c.Text, isCompleted = c.IsCompleted }),
                        links = running.Wiki.Links.Select(l => new { id = l.Id, label = l.Label, url = l.Url, category = l.Category }),
                        images = running.Wiki.Images.Select(i => new { id = i.Id, label = i.Label, url = $"/api/media/wiki/{Uri.EscapeDataString(i.Id)}" })
                    }
                }
            };
            await WriteJsonAsync(stream, 200, "OK", runningPayload, ct).ConfigureAwait(false);
            return;
        }

        int totalGames = await _repository.GetGameCountAsync(ct).ConfigureAwait(false);
        await WriteJsonAsync(stream, 200, "OK", new
        {
            mode = "remote",
            runningGame = (object?)null,
            libraryCount = totalGames
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleGetGamesAsync(NetworkStream stream, Dictionary<string, string> query, CancellationToken ct)
    {
        query.TryGetValue("filter", out var filter);
        query.TryGetValue("q", out var q);
        int page = query.TryGetValue("page", out var pStr) && int.TryParse(pStr, out var pv) ? Math.Max(1, pv) : 1;
        int pageSize = query.TryGetValue("pageSize", out var psStr) && int.TryParse(psStr, out var psv) ? Math.Clamp(psv, 1, 60) : 36;

        var allGames = await _repository.GetAllGamesAsync(ct).ConfigureAwait(false);
        var latestNotes = await _repository.GetLatestNotesByGameAsync(ct).ConfigureAwait(false);

        IEnumerable<Game> filtered = allGames.Where(static g => g.IsInstalled && !g.IsArchived);

        filtered = (filter ?? "all").ToLowerInvariant() switch
        {
            "playing" or "playingnow" => filtered.Where(BacklogCompassService.IsPlayingNow),
            "upnext" => filtered.Where(static g => g.PlayQueueOrder.HasValue || g.CompletionStatus == CompletionStatus.UpNext)
                .OrderBy(static g => g.PlayQueueOrder ?? int.MaxValue),
            "favorites" => filtered.Where(static g => g.IsFavorite),
            _ => filtered.OrderByDescending(static g => g.LastPlayedUtc.HasValue)
                .ThenByDescending(static g => g.LastPlayedUtc)
                .ThenByDescending(static g => g.IsFavorite)
                .ThenBy(static g => g.Title, StringComparer.OrdinalIgnoreCase)
        };

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            filtered = filtered.Where(g => g.Title.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        var slice = list.Skip((page - 1) * pageSize).Take(pageSize).Select(g =>
        {
            latestNotes.TryGetValue(g.Id, out var note);
            return new
            {
                id = g.Id,
                title = g.Title,
                status = g.CompletionStatus == CompletionStatus.Unset ? "" : BacklogCompassService.FormatStatusLabel(g.CompletionStatus),
                isFavorite = g.IsFavorite,
                playtimeText = PlaytimeStatsService.FormatCompactDuration(g.TotalPlaytimeSeconds),
                latestNote = note?.NoteText,
                coverUrl = !string.IsNullOrWhiteSpace(g.CoverImagePath) ? $"/api/media/cover/{Uri.EscapeDataString(g.Id)}" : null
            };
        }).ToList();

        await WriteJsonAsync(stream, 200, "OK", new { total = list.Count, page, pageSize, games = slice }, ct).ConfigureAwait(false);
    }

    private async Task HandleAddChecklistItemAsync(NetworkStream stream, string gameId, string bodyText, CancellationToken ct)
    {
        string text = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
            if (doc.RootElement.TryGetProperty("text", out var t)) text = t.GetString() ?? string.Empty;
        }
        catch { }

        if (string.IsNullOrWhiteSpace(text))
        {
            await WriteJsonAsync(stream, 400, "Bad Request", new { error = "Checklist text is required." }, ct).ConfigureAwait(false);
            return;
        }

        var item = await _wikiService.AddChecklistItemAsync(gameId, text, ct).ConfigureAwait(false);
        _bridge.OnWikiChanged?.Invoke(gameId);
        await WriteJsonAsync(stream, 200, "OK", new { ok = true, item = new { id = item.Id, text = item.Text, isCompleted = item.IsCompleted } }, ct).ConfigureAwait(false);
    }

    private async Task HandleToggleChecklistAsync(NetworkStream stream, string gameId, string itemId, string bodyText, CancellationToken ct)
    {
        var items = await _repository.GetWikiChecklistAsync(gameId, ct).ConfigureAwait(false);
        var existing = items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "Checklist item not found." }, ct).ConfigureAwait(false);
            return;
        }

        bool nextState = !existing.IsCompleted;
        try
        {
            if (!string.IsNullOrWhiteSpace(bodyText))
            {
                using var doc = JsonDocument.Parse(bodyText);
                if (doc.RootElement.TryGetProperty("isCompleted", out var b) && b.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    nextState = b.GetBoolean();
                }
            }
        }
        catch { }

        await _wikiService.ToggleChecklistItemAsync(itemId, nextState, ct).ConfigureAwait(false);
        _bridge.OnWikiChanged?.Invoke(gameId);
        await WriteJsonAsync(stream, 200, "OK", new { ok = true, id = itemId, isCompleted = nextState }, ct).ConfigureAwait(false);
    }

    private async Task HandleAddResumeNoteAsync(NetworkStream stream, string gameId, string bodyText, CancellationToken ct)
    {
        string text = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
            if (doc.RootElement.TryGetProperty("text", out var t)) text = t.GetString() ?? string.Empty;
        }
        catch { }

        var cleaned = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleaned.Length > 140) cleaned = cleaned[..140].Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            await WriteJsonAsync(stream, 400, "Bad Request", new { error = "Note text is required." }, ct).ConfigureAwait(false);
            return;
        }

        var saved = await _notesService.SaveNoteAsync(gameId, cleaned, cancellationToken: ct).ConfigureAwait(false);
        if (saved is null)
        {
            await WriteJsonAsync(stream, 400, "Bad Request", new { error = "Could not save note." }, ct).ConfigureAwait(false);
            return;
        }
        _bridge.OnNoteAdded?.Invoke(gameId);
        await WriteJsonAsync(stream, 200, "OK", new { ok = true, id = saved.Id, noteText = saved.NoteText }, ct).ConfigureAwait(false);
    }

    private async Task StreamImageFileAsync(NetworkStream stream, MiniHttpRequest req, string? filePath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            await WriteJsonAsync(stream, 404, "Not Found", new { error = "Media not found." }, ct).ConfigureAwait(false);
            return;
        }

        var fi = new FileInfo(filePath);
        string etag = $"W/\"{fi.Length:x}-{fi.LastWriteTimeUtc.Ticks:x}\"";
        if (req.Headers.TryGetValue("if-none-match", out var inm) &&
            string.Equals(inm.Trim(), etag, StringComparison.Ordinal))
        {
            var notMod = $"HTTP/1.1 304 Not Modified\r\nETag: {etag}\r\nCache-Control: public, max-age=3600\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(notMod), ct).ConfigureAwait(false);
            return;
        }

        string mime = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "image/png"
        };

        // Stream directly from disk without caching image arrays in server RAM!
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 8192, useAsync: true);
        var header =
            $"HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {mime}\r\n" +
            $"Content-Length: {fs.Length}\r\n" +
            $"ETag: {etag}\r\n" +
            $"Cache-Control: public, max-age=3600\r\n" +
            $"Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await fs.CopyToAsync(stream, 8192, ct).ConfigureAwait(false);
    }

    private bool IsAuthorized(MiniHttpRequest req)
    {
        if (req.Headers.TryGetValue("authorization", out var auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var tok = auth["Bearer ".Length..].Trim();
            if (!string.IsNullOrEmpty(tok) && _pairedSessions.ContainsKey(tok))
            {
                return true;
            }
        }

        if (req.Headers.TryGetValue("cookie", out var cookieHeader))
        {
            foreach (var part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part[..eq].Trim().Equals("gs_session", StringComparison.Ordinal))
                {
                    var tok = part[(eq + 1)..].Trim();
                    if (!string.IsNullOrEmpty(tok) && _pairedSessions.ContainsKey(tok))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static async Task<MiniHttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var headerMs = new MemoryStream();
        int headerEnd = -1;

        while (headerMs.Length < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (read <= 0) return null;
            headerMs.Write(buffer, 0, read);

            var arr = headerMs.GetBuffer();
            int len = (int)headerMs.Length;
            headerEnd = FindCrlfCrlf(arr, len);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        var rawBuf = headerMs.GetBuffer();
        int totalRead = (int)headerMs.Length;
        string headerBlock = Encoding.UTF8.GetString(rawBuf, 0, headerEnd);
        var lines = headerBlock.Split("\r\n");
        if (lines.Length == 0) return null;

        var reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqLine.Length < 2) return null;

        string method = reqLine[0].ToUpperInvariant();
        string rawTarget = reqLine[1];
        string path = rawTarget;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            var qs = rawTarget[(qIdx + 1)..];
            foreach (var pair in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    var k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                    var v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                    query[k] = v;
                }
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        int contentLength = headers.TryGetValue("content-length", out var clStr) && int.TryParse(clStr, out var cl)
            ? Math.Clamp(cl, 0, MaxBodyBytes)
            : 0;

        string bodyText = string.Empty;
        if (contentLength > 0)
        {
            int bodyStart = headerEnd + 4;
            int already = Math.Max(0, totalRead - bodyStart);
            var bodyBytes = new byte[contentLength];
            int copied = Math.Min(already, contentLength);
            if (copied > 0) Array.Copy(rawBuf, bodyStart, bodyBytes, 0, copied);

            while (copied < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes, copied, contentLength - copied, ct).ConfigureAwait(false);
                if (n <= 0) break;
                copied += n;
            }
            bodyText = Encoding.UTF8.GetString(bodyBytes, 0, copied);
        }

        return new MiniHttpRequest(method, path, query, headers, bodyText);
    }

    private static int FindCrlfCrlf(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task WriteHtmlAsync(NetworkStream stream, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var header =
            $"HTTP/1.1 200 OK\r\n" +
            $"Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            $"Cache-Control: no-cache\r\n" +
            $"Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        object payload,
        CancellationToken ct,
        string[]? extraHeaders = null)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append("Content-Type: application/json; charset=utf-8\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        if (extraHeaders is not null)
        {
            foreach (var h in extraHeaders) sb.Append(h).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static bool FixedTimeEqualsAscii(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static string GenerateSixDigitPin() =>
        RandomNumberGenerator.GetInt32(100000, 1000000).ToString(CultureInfo.InvariantCulture);

    private static string GenerateUrlSafeToken(int numBytes)
    {
        var bytes = RandomNumberGenerator.GetBytes(numBytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopListenerInternal(isPausedInTray: false);
        _pairedSessions.Clear();
    }

    private sealed record MiniHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        string BodyText);

    // Lightweight embedded single-file mobile companion web app (~10 KB, zero CDNs, dark frosted GameShelf aesthetic)
    private const string MobileWebAppHtml = """
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<title>GameShelf Companion</title><style>
:root{--bg:#0d0a12;--card:rgba(255,255,255,.07);--border:rgba(255,255,255,.14);--acc:#ff8a5c;--txt:#f7f2f5;--mut:#b5a9b1;--ok:#63c794}
*{box-sizing:border-box}body{margin:0;background:radial-gradient(circle at top,#24182c,#0d0a12 60%);color:var(--txt);font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif;min-height:100vh;padding:14px 14px 40px}
.card{background:var(--card);border:1px solid var(--border);border-radius:16px;padding:14px;backdrop-filter:blur(14px);margin-bottom:12px}
.row{display:flex;align-items:center;gap:10px}.between{justify-content:space-between}.wrap{flex-wrap:wrap}
h1{font-size:20px;margin:0 0 4px}h2{font-size:15px;margin:0 0 8px;color:var(--acc);text-transform:uppercase;letter-spacing:.06em;font-size:11px}
.btn{border:1px solid var(--border);background:rgba(255,255,255,.1);color:var(--txt);padding:9px 14px;border-radius:12px;font-weight:600;font-size:13px;cursor:pointer}
.btn.pri{background:var(--acc);color:#140e18;border-color:transparent}.btn.sm{padding:6px 10px;font-size:12px}
.pill{padding:6px 12px;border-radius:999px;font-size:12px;border:1px solid var(--border);background:transparent;color:var(--mut);cursor:pointer}
.pill.on{background:var(--acc);color:#140e18;border-color:transparent;font-weight:600}
input,textarea{width:100%;background:rgba(255,255,255,.08);border:1px solid var(--border);color:var(--txt);border-radius:11px;padding:10px 12px;font-size:14px;outline:none}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(136px,1fr));gap:10px}
.gcard{background:var(--card);border:1px solid var(--border);border-radius:13px;overflow:hidden;cursor:pointer}
.gcard img{width:100%;aspect-ratio:2/3;object-fit:cover;display:block;background:#1a1322}
.gcard .t{padding:8px;font-size:12.5px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.chk{display:flex;align-items:center;gap:10px;padding:9px 10px;border-radius:10px;background:rgba(255,255,255,.05);margin-bottom:6px;cursor:pointer}
.chk.done{opacity:.5;text-decoration:line-through}.badge{font-size:11px;padding:3px 8px;border-radius:8px;background:rgba(99,199,148,.2);color:var(--ok);font-weight:600}
.badge.warn{background:rgba(255,138,92,.22);color:var(--acc)}.linkchip{display:inline-block;padding:7px 11px;border-radius:999px;background:rgba(255,255,255,.1);color:var(--txt);text-decoration:none;font-size:12.5px;margin:0 6px 6px 0}
.imgs{display:flex;gap:8px;overflow-x:auto}.imgs img{height:110px;border-radius:10px;cursor:pointer;border:1px solid var(--border)}
#zoom{position:fixed;inset:0;background:rgba(6,5,10,.92);display:none;align-items:center;justify-content:center;padding:16px;z-index:99}
#zoom img{max-width:100%;max-height:100%;border-radius:10px}.hide{display:none!important}
.md code{background:rgba(255,255,255,.12);padding:1px 5px;border-radius:5px;color:var(--acc);font-size:12px}
</style></head><body>
<div id="pairView" class="card hide" style="max-width:380px;margin:40px auto">
<h1>GameShelf Companion</h1><p style="color:var(--mut);font-size:13px;margin:0 0 12px">Enter the 6-digit PIN shown in GameShelf Settings.</p>
<div class="row"><input id="pinIn" inputmode="numeric" maxlength="6" placeholder="123456"><button class="btn pri" onclick="pairPin()">Pair</button></div>
<p id="pairErr" style="color:var(--acc);font-size:12px;margin:8px 0 0"></p></div>

<div id="appView" class="hide">
<div class="row between" style="margin-bottom:10px">
<div class="row"><strong style="font-size:17px">GameShelf</strong><span id="modeBadge" class="badge">Remote</span></div>
<div class="row"><button id="switchModeBtn" class="btn sm hide" onclick="toggleManualRemote()">Library</button><button class="btn sm" onclick="enterCouch()">Couch Mode</button></div></div>

<div id="secondScreen" class="hide">
<div class="card row"><img id="ssCover" style="width:54px;height:80px;border-radius:9px;object-fit:cover;background:#1c1524">
<div style="flex:1;min-width:0"><h1 id="ssTitle" style="white-space:nowrap;overflow:hidden;text-overflow:ellipsis"></h1>
<div class="row wrap"><span id="ssClock" style="font-size:13px;color:var(--mut)">0m</span><span id="ssRam" class="badge hide"></span></div></div></div>

<div class="card"><h2>Interactive Checklist</h2><div id="ssChecklist"></div>
<div class="row" style="margin-top:8px"><input id="newChkIn" placeholder="Add quest or boss item…"><button class="btn pri sm" onclick="addChk()">Add</button></div></div>

<div class="card" id="ssNotesCard"><h2>Cheat Sheet &amp; Notes</h2><div id="ssNotes" class="md" style="font-size:13.5px;line-height:1.5"></div></div>
<div class="card" id="ssLinksCard"><h2>Quick Links</h2><div id="ssLinks"></div></div>
<div class="card" id="ssMapsCard"><h2>Reference Maps &amp; Images</h2><div id="ssMaps" class="imgs"></div></div>

<div class="card"><h2>Where Was I? (Voice-Ready Note)</h2>
<div class="row"><input id="noteIn" placeholder="Dictate or type where you stopped…"><button class="btn pri sm" onclick="saveNote()">Save</button></div>
<div class="row between" style="margin-top:10px"><span id="ssToast" style="font-size:12px;color:var(--ok)"></span><button class="btn sm" onclick="takeSnapshot()">Save Vault Snapshot</button></div></div>
</div>

<div id="remoteView" class="hide">
<div class="row wrap" style="margin-bottom:10px">
<button class="pill on" onclick="setFilter('all',this)">All</button>
<button class="pill" onclick="setFilter('playing',this)">Playing Now</button>
<button class="pill" onclick="setFilter('upnext',this)">Up Next</button>
<button class="pill" onclick="setFilter('favorites',this)">Favorites</button></div>
<input id="qIn" placeholder="Search games…" oninput="loadGames()" style="margin-bottom:10px">
<div id="detailCard" class="card hide"></div>
<div id="gamesGrid" class="grid"></div>
</div></div>

<div id="zoom" onclick="this.style.display='none'"><img id="zoomImg"></div>
<script>
let tok=localStorage.getItem('gs_tok')||'',curFilter='all',running=null,forceRemote=false,secBase=0,secAt=0;
const $=id=>document.getElementById(id);
async function api(u,opt={}){opt.headers=Object.assign({'Content-Type':'application/json'},tok?{'Authorization':'Bearer '+tok}:{},opt.headers||{});
const r=await fetch(u,opt);if(r.status===401){showPair();throw Error('401')}return r.json()}
function showPair(){$('pairView').classList.remove('hide');$('appView').classList.add('hide')}
function showApp(){$('pairView').classList.add('hide');$('appView').classList.remove('hide')}
async function pairToken(t){const r=await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({token:t})});
if(r.ok){const d=await r.json();tok=d.sessionToken;localStorage.setItem('gs_tok',tok);history.replaceState({},'','/');showApp();pollState();loadGames()}else showPair()}
async function pairPin(){$('pairErr').textContent='';const r=await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({pin:$('pinIn').value})});
if(r.ok){const d=await r.json();tok=d.sessionToken;localStorage.setItem('gs_tok',tok);showApp();pollState();loadGames()}else $('pairErr').textContent='Invalid 6-digit PIN'}
function md(s){return (s||'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/^### (.+)$/gm,'<h4>$1</h4>').replace(/^## (.+)$/gm,'<h3>$1</h3>').replace(/^# (.+)$/gm,'<h3 style="color:var(--acc)">$1</h3>').replace(/\*\*(.+?)\*\*/g,'<b>$1</b>').replace(/`(.+?)`/g,'<code>$1</code>').replace(/^- (.+)$/gm,'• $1').replace(/\n/g,'<br>')}
function fmtSec(s){const h=Math.floor(s/3600),m=Math.floor((s%3600)/60),sc=s%60;return h>0?`${h}h ${m}m`:`${m}m ${sc}s`}
async function pollState(){if(document.visibilityState!=='visible')return;try{const st=await api('/api/state');
if(st.mode==='second_screen'&&st.runningGame){running=st.runningGame;secBase=running.elapsedSeconds||0;secAt=Date.now();
$('switchModeBtn').classList.remove('hide');renderSecondScreen();
if(!forceRemote){$('secondScreen').classList.remove('hide');$('remoteView').classList.add('hide');$('modeBadge').textContent='Live Second Screen'}
}else{running=null;forceRemote=false;$('switchModeBtn').classList.add('hide');$('secondScreen').classList.add('hide');$('remoteView').classList.remove('hide');$('modeBadge').textContent='Remote'}}catch{}}
function toggleManualRemote(){forceRemote=!forceRemote;$('switchModeBtn').textContent=forceRemote?'Second Screen':'Library';
$('secondScreen').classList.toggle('hide',forceRemote);$('remoteView').classList.toggle('hide',!forceRemote);if(forceRemote)loadGames()}
function renderSecondScreen(){if(!running)return;$('ssTitle').textContent=running.title;$('ssCover').src=running.coverUrl;
const rp=running.ramPulse;if(rp){$('ssRam').classList.remove('hide');$('ssRam').className='badge'+(rp.highPressure?' warn':'');$('ssRam').textContent=`RAM ${rp.systemPercent}% · ${rp.gameGb} GB`}else $('ssRam').classList.add('hide');
const cl=$('ssChecklist');cl.innerHTML='';(running.wiki.checklist||[]).forEach(i=>{const d=document.createElement('div');d.className='chk'+(i.isCompleted?' done':'');d.innerHTML=`<span>${i.isCompleted?'☑':'☐'}</span><span></span>`;d.children[1].textContent=i.text;d.onclick=async()=>{await api(`/api/games/${encodeURIComponent(running.id)}/checklists/${encodeURIComponent(i.id)}/toggle`,{method:'POST',body:JSON.stringify({isCompleted:!i.isCompleted})});pollState()};cl.appendChild(d)});
const notes=running.wiki.markdownNotes||'';$('ssNotesCard').classList.toggle('hide',!notes.trim());$('ssNotes').innerHTML=md(notes);
const lnks=running.wiki.links||[];$('ssLinksCard').classList.toggle('hide',!lnks.length);$('ssLinks').innerHTML=lnks.map(l=>`<a class="linkchip" target="_blank" rel="noopener" href="${l.url}">↗ ${l.label}</a>`).join('');
const imgs=running.wiki.images||[];$('ssMapsCard').classList.toggle('hide',!imgs.length);$('ssMaps').innerHTML=imgs.map(i=>`<img src="${i.url}" alt="${i.label}" onclick="zoomImg('${i.url}')">`).join('')}
function zoomImg(u){$('zoomImg').src=u;$('zoom').style.display='flex'}
async function addChk(){if(!running||!$('newChkIn').value.trim())return;await api(`/api/games/${encodeURIComponent(running.id)}/checklists`,{method:'POST',body:JSON.stringify({text:$('newChkIn').value})});$('newChkIn').value='';pollState()}
async function saveNote(){if(!running||!$('noteIn').value.trim())return;await api(`/api/games/${encodeURIComponent(running.id)}/notes`,{method:'POST',body:JSON.stringify({text:$('noteIn').value})});$('noteIn').value='';$('ssToast').textContent='Note saved to GameShelf!';setTimeout(()=>$('ssToast').textContent='',3000)}
async function takeSnapshot(){if(!running)return;const r=await api(`/api/games/${encodeURIComponent(running.id)}/snapshot`,{method:'POST'});$('ssToast').textContent=r.message||'Snapshot requested'}
async function enterCouch(){await api('/api/couch/enter',{method:'POST'})}
function setFilter(f,el){curFilter=f;document.querySelectorAll('.pill').forEach(p=>p.classList.remove('on'));el.classList.add('on');loadGames()}
async function loadGames(){try{const d=await api(`/api/games?filter=${curFilter}&q=${encodeURIComponent($('qIn').value||'')}`);
const g=$('gamesGrid');g.innerHTML='';d.games.forEach(x=>{const c=document.createElement('div');c.className='gcard';c.innerHTML=`${x.coverUrl?`<img loading="lazy" src="${x.coverUrl}">`:`<div style="aspect-ratio:2/3;background:#20182a"></div>`}<div class="t"></div>`;c.querySelector('.t').textContent=x.title;c.onclick=()=>openDetail(x);g.appendChild(c)})}catch{}}
function openDetail(x){const d=$('detailCard');d.classList.remove('hide');d.innerHTML=`<div class="row between"><div><strong>${x.title}</strong><div style="font-size:12px;color:var(--mut)">${x.playtimeText}${x.status?' · '+x.status:''}</div>${x.latestNote?`<div style="font-size:12px;font-style:italic;margin-top:4px">"${x.latestNote}"</div>`:''}</div><button class="btn pri" onclick="launchGame('${x.id}')">Launch on PC</button></div>`}
async function launchGame(id){await api(`/api/games/${encodeURIComponent(id)}/launch`,{method:'POST'});$('detailCard').classList.add('hide');setTimeout(pollState,1500)}
setInterval(()=>{if(running){$('ssClock').textContent=fmtSec(secBase+Math.floor((Date.now()-secAt)/1000))}},1000);
setInterval(pollState,4000);document.addEventListener('visibilitychange',()=>{if(document.visibilityState==='visible')pollState()});
const qp=new URLSearchParams(location.search).get('pair');if(qp)pairToken(qp);else if(tok){showApp();pollState();loadGames()}else showPair();
</script></body></html>
""";
}
