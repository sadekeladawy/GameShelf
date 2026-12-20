using System.Diagnostics;
using System.Runtime;
using System.Windows;
using GameShelf.App.Controls;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.App.Services;

/// <summary>
/// Orchestrates Deep Tray Hibernation whenever GameShelf hides or minimizes to the system tray.
/// Guarantees zero background polling, native audio/GPU bitmap release, SQLite cache shrinkage,
/// LOH-compacting GC after a 300ms non-blocking delay, and Win32 working-set trimming.
/// Seamlessly restores visible viewport images & foreground services on RestoreFromTray().
/// </summary>
public sealed class MemoryHibernationCoordinator : IMemoryHibernationCoordinator
{
    public const int PostHideTrimDelayMs = 300;

    private readonly ImageCacheService? _imageCache;
    private readonly IGameRepository? _repository;
    private readonly object _participantsLock = new();
    private readonly List<IMemoryHibernationParticipant> _participants = new();

    private CancellationTokenSource? _postHideTrimCts;
    private volatile bool _isHibernated;
    private bool _disposed;

    public bool IsHibernated => _isHibernated;

    public MemoryHibernationMetrics LastMetrics { get; private set; } =
        new(false, 0, 0, 0, 0, null);

    public MemoryHibernationCoordinator(
        ImageCacheService? imageCache = null,
        IGameRepository? repository = null)
    {
        _imageCache = imageCache;
        _repository = repository;
    }

    public void RegisterParticipant(IMemoryHibernationParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        lock (_participantsLock)
        {
            if (!_participants.Contains(participant))
            {
                _participants.Add(participant);
            }
        }
    }

    public void UnregisterParticipant(IMemoryHibernationParticipant participant)
    {
        if (participant is null) return;
        lock (_participantsLock)
        {
            _participants.Remove(participant);
        }
    }

    public async Task EnterHibernationAsync(bool runImmediateTrimForTests = false)
    {
        if (_disposed) return;

        CancelPendingPostHideTrim();
        _isHibernated = true;

        long wsBefore = ReadCurrentWorkingSetBytes();

        // 1-3. Notify all registered participants (Audio stop+close, XInput pause, close CouchMode/Lightbox/Roulette, clear transient lists)
        var snapshot = GetParticipantsSnapshot();
        int notified = 0;
        foreach (var p in snapshot)
        {
            try
            {
                p.OnEnterTrayHibernation();
                notified++;
            }
            catch
            {
                // Individual participant failures must never block tray hibernation
            }
        }

        // 4. Detach live LazyImage Image.Source bindings so WPF MIL/Direct3D textures become eligible for GC
        int detachedImages = 0;
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                detachedImages = dispatcher.Invoke(() => LazyImage.SetHibernated(true));
            }
            else
            {
                detachedImages = LazyImage.SetHibernated(true);
            }
        }
        catch { }

        // 5. Clear bounded LRU bitmap cache & shrink SQLite page cache / pools
        try { _imageCache?.Clear(); } catch { }
        if (_repository is not null)
        {
            try { await _repository.ShrinkMemoryAsync().ConfigureAwait(false); } catch { }
        }

        LastMetrics = new MemoryHibernationMetrics(
            IsHibernated: true,
            LiveTrackedImagesDetached: detachedImages,
            ParticipantsHibernated: notified,
            WorkingSetBeforeBytes: wsBefore,
            WorkingSetAfterBytes: ReadCurrentWorkingSetBytes(),
            LastHibernatedUtc: DateTime.UtcNow);

        // 6. Schedule cancellable ~300ms post-hide LOH-compacting GC + working set trim (non-blocking unless immediate for tests)
        if (runImmediateTrimForTests)
        {
            ExecuteDeepMemoryTrim(detachedImages, notified, wsBefore);
            return;
        }

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _postHideTrimCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PostHideTrimDelayMs, cts.Token).ConfigureAwait(false);
                if (cts.Token.IsCancellationRequested || !_isHibernated || _disposed) return;
                ExecuteDeepMemoryTrim(detachedImages, notified, wsBefore);
            }
            catch (OperationCanceledException)
            {
                // Cancelled because user restored window within 300ms
            }
            catch { }
        });
    }

    public void ExitHibernation()
    {
        if (_disposed) return;

        CancelPendingPostHideTrim();
        bool wasHibernated = _isHibernated;
        _isHibernated = false;

        // Re-bind only currently realized visible viewport images
        try
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                dispatcher.Invoke(() => LazyImage.SetHibernated(false));
            }
            else
            {
                LazyImage.SetHibernated(false);
            }
        }
        catch { }

        if (wasHibernated)
        {
            foreach (var p in GetParticipantsSnapshot())
            {
                try
                {
                    p.OnExitTrayHibernation();
                }
                catch { }
            }
        }

        LastMetrics = LastMetrics with { IsHibernated = false };
    }

    private void ExecuteDeepMemoryTrim(int detachedImages, int notifiedParticipants, long wsBefore)
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            TrayIconService.TrimProcessWorkingSet();
        }
        catch { }

        LastMetrics = new MemoryHibernationMetrics(
            IsHibernated: _isHibernated,
            LiveTrackedImagesDetached: detachedImages,
            ParticipantsHibernated: notifiedParticipants,
            WorkingSetBeforeBytes: wsBefore,
            WorkingSetAfterBytes: ReadCurrentWorkingSetBytes(),
            LastHibernatedUtc: DateTime.UtcNow);
    }

    private void CancelPendingPostHideTrim()
    {
        var cts = Interlocked.Exchange(ref _postHideTrimCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private IMemoryHibernationParticipant[] GetParticipantsSnapshot()
    {
        lock (_participantsLock)
        {
            return _participants.ToArray();
        }
    }

    private static long ReadCurrentWorkingSetBytes()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.WorkingSet64;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingPostHideTrim();
        lock (_participantsLock)
        {
            _participants.Clear();
        }
    }
}
