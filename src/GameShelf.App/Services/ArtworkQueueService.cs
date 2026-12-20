using System.Collections.Concurrent;
using System.IO;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Services;

namespace GameShelf.App.Services;

/// <summary>
/// Non-blocking bounded background queue (max 3 concurrent) that fetches real covers,
/// extracts high-res icons, and pre-renders 600x900 generated covers with progress reporting
/// and cancellation so 500+ game libraries never freeze the UI.
/// </summary>
public sealed class ArtworkQueueService : IDisposable
{
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromDays(7);

    private readonly IArtworkService _artworkService;
    private readonly ISettingsService _settingsService;
    private readonly SemaphoreSlim _concurrency = new(3, 3);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _batchLock = new();

    private CancellationTokenSource _batchCts = new();
    private bool _disposed;
    private int _batchTotal;
    private int _batchCompleted;
    private string _batchActionLabel = "Preparing covers";
    private long _lastProgressTickMs;

    public event EventHandler<ArtworkUpdatedEventArgs>? ArtworkUpdated;
    public event EventHandler<ArtworkProgressEventArgs>? ProgressChanged;

    public bool IsBusy => !_inFlight.IsEmpty;

    public ArtworkQueueService(IArtworkService artworkService, ISettingsService settingsService)
    {
        _artworkService = artworkService;
        _settingsService = settingsService;
    }

    public void Enqueue(IEnumerable<Game> games, bool forceRefresh = false, string? actionLabel = null)
    {
        var list = games.ToList();
        if (list.Count == 0) return;

        if (!string.IsNullOrWhiteSpace(actionLabel))
        {
            lock (_batchLock)
            {
                if (_inFlight.IsEmpty) _batchActionLabel = actionLabel;
            }
        }

        foreach (var game in list)
        {
            Enqueue(game, forceRefresh);
        }
    }

    public void Enqueue(Game game, bool forceRefresh = false)
    {
        if (_disposed) return;

        var settings = _settingsService.Current;
        if (!forceRefresh && IsArtworkAlreadyUpToDate(game, settings, _artworkService.IsArtworkProviderAvailable))
        {
            return;
        }

        EnqueueCore(game, regenerateOnly: false, forceRefresh: forceRefresh);
    }

    public void EnqueueRegenerate(IEnumerable<Game> games, bool forceRegenerate = true)
    {
        if (_disposed) return;

        lock (_batchLock)
        {
            if (_inFlight.IsEmpty) _batchActionLabel = "Regenerating covers";
        }

        foreach (var game in games)
        {
            if ((game.UserCustomizedCover || game.CoverKind == CoverKind.CustomCover) && FileExists(game.CoverImagePath))
            {
                continue;
            }

            if (game.CoverKind == CoverKind.RealCover && FileExists(game.CoverImagePath))
            {
                continue;
            }

            EnqueueCore(game, regenerateOnly: true, forceRefresh: forceRegenerate);
        }
    }

    public void CancelPending()
    {
        lock (_batchLock)
        {
            try { _batchCts.Cancel(); } catch { }
            _batchCts.Dispose();
            _batchCts = new CancellationTokenSource();
            _batchTotal = 0;
            _batchCompleted = 0;
        }

        _inFlight.Clear();
        ProgressChanged?.Invoke(this, new ArtworkProgressEventArgs(0, 0, IsBusy: false, string.Empty));
    }

    private void EnqueueCore(Game game, bool regenerateOnly, bool forceRefresh)
    {
        if (_disposed) return;
        if (!_inFlight.TryAdd(game.Id, 0)) return;

        CancellationToken token;
        lock (_batchLock)
        {
            token = _batchCts.Token;
            if (_batchTotal == 0)
            {
                _batchCompleted = 0;
            }
            _batchTotal++;
        }

        ReportProgress(force: true);

        var snapshot = game.Clone();
        _ = Task.Run(async () =>
        {
            try
            {
                await _concurrency.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (token.IsCancellationRequested) return;

                    var result = regenerateOnly
                        ? await _artworkService.RegenerateGeneratedCoverAsync(
                            snapshot,
                            _settingsService.Current,
                            forceRefresh,
                            token).ConfigureAwait(false)
                        : await _artworkService.FetchArtworkAsync(
                            snapshot,
                            _settingsService.Current,
                            forceRefresh,
                            token).ConfigureAwait(false);

                    if (result.AnyUpdated && !token.IsCancellationRequested)
                    {
                        ArtworkUpdated?.Invoke(this, new ArtworkUpdatedEventArgs
                        {
                            GameId = snapshot.Id,
                            CoverImagePath = result.CoverImagePath,
                            CoverKind = result.CoverKind,
                            BackgroundImagePath = result.BackgroundImagePath,
                            IconImagePath = result.IconImagePath,
                            IconPixelWidth = result.IconPixelWidth,
                            IconPixelHeight = result.IconPixelHeight,
                            GeneratedCoverSignature = result.GeneratedCoverSignature,
                            ArtworkLastFailedUtc = result.ArtworkLastFailedUtc,
                            ReleaseYear = result.ReleaseYear,
                            AmbientColorHex = result.AmbientColorHex,
                            CoverChanged = result.CoverChanged
                        });
                    }
                }
                finally
                {
                    _concurrency.Release();
                }
            }
            catch
            {
                // Ignore background cancellation or transient offline errors
            }
            finally
            {
                _inFlight.TryRemove(snapshot.Id, out _);

                bool finished;
                lock (_batchLock)
                {
                    _batchCompleted++;
                    finished = _inFlight.IsEmpty;
                    if (finished)
                    {
                        _batchTotal = 0;
                        _batchCompleted = 0;
                        _batchActionLabel = "Preparing covers";
                    }
                }

                ReportProgress(force: finished);
            }
        });
    }

    private void ReportProgress(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && (now - _lastProgressTickMs) < 90)
        {
            return;
        }
        _lastProgressTickMs = now;

        int completed;
        int total;
        bool busy;
        string label;

        lock (_batchLock)
        {
            completed = Math.Min(_batchCompleted, _batchTotal);
            total = _batchTotal;
            busy = !_inFlight.IsEmpty && total > 0;
            label = _batchActionLabel;
        }

        string statusText = busy
            ? $"{label}… {completed} / {total}"
            : string.Empty;

        ProgressChanged?.Invoke(this, new ArtworkProgressEventArgs(completed, total, busy, statusText));
    }

    public static bool IsArtworkAlreadyUpToDate(Game game, AppSettings settings, bool artworkProviderAvailable = true)
    {
        // Custom cover always wins
        if (game.UserCustomizedCover && FileExists(game.CoverImagePath))
        {
            return true;
        }

        // Valid real poster already cached
        if (game.CoverKind == CoverKind.RealCover && FileExists(game.CoverImagePath))
        {
            return true;
        }

        // Up-to-date generated cover whose title/icon/accent signature still matches
        if (game.CoverKind == CoverKind.GeneratedCover && FileExists(game.CoverImagePath))
        {
            var expectedSig = ArtworkService.ComputeGeneratedCoverSignature(
                game.Title,
                settings.ShowGameSourceLabels ? game.EffectiveSource : string.Empty,
                game.IconImagePath,
                game.IconPixelWidth,
                game.IconPixelHeight,
                settings.AccentPreset);

            if (!string.Equals(game.GeneratedCoverSignature, expectedSig, StringComparison.Ordinal))
            {
                return false;
            }

            // If remote art is available (Steam or built-in/proxy artwork provider) and game is NOT in 7-day failure cooldown, let remote run once
            bool canFetchRemote = settings.AutoFetchArtwork &&
                                  ((game.Platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(game.PlatformGameId)) ||
                                   artworkProviderAvailable);

            bool inCooldown = game.ArtworkLastFailedUtc.HasValue &&
                              (DateTime.UtcNow - game.ArtworkLastFailedUtc.Value) < FailureCooldown;

            return !canFetchRemote || inCooldown;
        }

        return false;
    }

    private static bool FileExists(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_batchLock)
        {
            try { _batchCts.Cancel(); } catch { }
            _batchCts.Dispose();
        }
        _concurrency.Dispose();
    }
}

public sealed class ArtworkUpdatedEventArgs : EventArgs
{
    public required string GameId { get; init; }
    public string? CoverImagePath { get; init; }
    public CoverKind CoverKind { get; init; }
    public string? BackgroundImagePath { get; init; }
    public string? IconImagePath { get; init; }
    public int IconPixelWidth { get; init; }
    public int IconPixelHeight { get; init; }
    public string? GeneratedCoverSignature { get; init; }
    public DateTime? ArtworkLastFailedUtc { get; init; }
    public int? ReleaseYear { get; init; }
    public string? AmbientColorHex { get; init; }
    public bool CoverChanged { get; init; }
}

public sealed record ArtworkProgressEventArgs(
    int CompletedCount,
    int TotalCount,
    bool IsBusy,
    string StatusText)
{
    public double PercentComplete => TotalCount <= 0 ? 0 : Math.Clamp((double)CompletedCount / TotalCount * 100.0, 0, 100);
}
