using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using GameShelf.Core.Utilities;

namespace GameShelf.App.Services;

public sealed record LoadedImageEntry(BitmapSource Bitmap, int NativePixelWidth, int NativePixelHeight);

/// <summary>
/// Thread-safe bounded LRU bitmap cache with in-flight load coalescing. Decodes images off the UI thread
/// at DPI-appropriate pixel widths clamped to never exceed 1x native pixel size, using non-locking memory
/// streams so large libraries stay low-RAM and cache files are never locked on disk.
/// </summary>
public sealed class ImageCacheService
{
    private const int MaxEntries = 96;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<CacheItem>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheItem> _lru = new();
    private readonly ConcurrentDictionary<string, Task<LoadedImageEntry?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public LoadedImageEntry? TryGetCachedEntry(string path, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var key = BuildKey(path, decodePixelWidth);
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Entry;
            }
        }

        return null;
    }

    public BitmapSource? TryGetCached(string path, int decodePixelWidth) =>
        TryGetCachedEntry(path, decodePixelWidth)?.Bitmap;

    public async Task<BitmapSource?> LoadAsync(string? path, int decodePixelWidth, CancellationToken cancellationToken = default)
    {
        var entry = await LoadEntryAsync(path, decodePixelWidth, cancellationToken).ConfigureAwait(false);
        return entry?.Bitmap;
    }

    public async Task<LoadedImageEntry?> LoadEntryAsync(string? path, int decodePixelWidth, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var cached = TryGetCachedEntry(path, decodePixelWidth);
        if (cached is not null)
        {
            return cached;
        }

        var key = BuildKey(path, decodePixelWidth);
        var sharedTask = _inFlight.GetOrAdd(key, _ => DecodeAndCacheAsync(path, decodePixelWidth, key));
        try
        {
            return await sharedTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (sharedTask.IsCompleted)
            {
                _inFlight.TryRemove(key, out _);
            }
        }
    }

    private Task<LoadedImageEntry?> DecodeAndCacheAsync(string path, int decodePixelWidth, string key)
    {
        return Task.Run(() =>
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                // Inspect native dimensions first so WIC NEVER upscales past 1x native pixel width
                var nativeInfo = ImageMetadataHelper.InspectImageFile(path, checkTransparency: false);
                int nativeW = nativeInfo?.Width ?? 0;
                int nativeH = nativeInfo?.Height ?? 0;

                int clampedDecodeWidth = decodePixelWidth > 0 && nativeW > 0
                    ? Math.Min(decodePixelWidth, nativeW)
                    : decodePixelWidth;

                byte[] bytes;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bytes = new byte[fs.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = fs.Read(bytes, offset, bytes.Length - offset);
                        if (read == 0) break;
                        offset += read;
                    }
                }

                if (bytes.Length == 0)
                {
                    return null;
                }

                using var ms = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (clampedDecodeWidth > 0)
                {
                    bitmap.DecodePixelWidth = clampedDecodeWidth;
                }

                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();

                int recordedW = nativeW > 0 ? nativeW : bitmap.PixelWidth;
                int recordedH = nativeH > 0 ? nativeH : bitmap.PixelHeight;
                var entry = new LoadedImageEntry(bitmap, recordedW, recordedH);

                Put(key, entry);
                return entry;
            }
            catch
            {
                return null;
            }
            finally
            {
                _inFlight.TryRemove(key, out _);
            }
        });
    }

    public void Invalidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        lock (_lock)
        {
            var keysToRemove = _map.Keys
                .Where(k => k.StartsWith(path + "|", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var key in keysToRemove)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _lru.Remove(node);
                    _map.Remove(key);
                }
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _map.Count;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
        }
        _inFlight.Clear();
    }

    private void Put(string key, LoadedImageEntry entry)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(key);
            }

            var node = new LinkedListNode<CacheItem>(new CacheItem(key, entry));
            _lru.AddFirst(node);
            _map[key] = node;

            while (_lru.Count > MaxEntries)
            {
                var tail = _lru.Last;
                if (tail is null) break;
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
            }
        }
    }

    private static string BuildKey(string path, int width) => $"{path}|{width}";

    private sealed record CacheItem(string Key, LoadedImageEntry Entry);
}
