using System.Collections.Concurrent;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Discovery;

/// <summary>
/// Lightweight, zero-polling targeted FileSystemWatcher service.
/// Watches only known launcher manifest folders and game library roots (never whole drives),
/// debouncing burst events by 3.5 seconds before signaling the relevant detector.
/// </summary>
public sealed class LibraryWatcherService : ILibraryWatcherService
{
    private readonly IGameDiscoveryOrchestrator _orchestrator;
    private readonly IDiscoveryLogger? _logger;
    private readonly TimeSpan _debounceDelay;
    private readonly object _sync = new();

    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly List<string> _watchedPaths = new();
    private readonly ConcurrentDictionary<string, DebounceSlot> _debounceSlots = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event EventHandler<WatchedChangeEventArgs>? ChangeDetected;

    public bool IsWatching { get; private set; }

    public IReadOnlyList<string> WatchedPaths
    {
        get
        {
            lock (_sync)
            {
                return _watchedPaths.ToArray();
            }
        }
    }

    public LibraryWatcherService(
        IGameDiscoveryOrchestrator orchestrator,
        IDiscoveryLogger? logger = null,
        TimeSpan? debounceDelay = null)
    {
        _orchestrator = orchestrator;
        _logger = logger;
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(3.5);
    }

    public void Start(AppSettings settings)
    {
        if (_disposed) return;
        if (!settings.EnableAutomaticScanning)
        {
            Stop();
            return;
        }

        RefreshTargets(settings);
    }

    public void RefreshTargets(AppSettings settings)
    {
        if (_disposed) return;

        Stop();
        if (!settings.EnableAutomaticScanning)
        {
            return;
        }

        var targets = _orchestrator.CollectWatchTargets(settings);
        lock (_sync)
        {
            foreach (var target in targets)
            {
                if (!Directory.Exists(target.DirectoryPath)) continue;

                try
                {
                    var watcher = new FileSystemWatcher(target.DirectoryPath)
                    {
                        Filter = string.IsNullOrWhiteSpace(target.Filter) ? "*" : target.Filter,
                        IncludeSubdirectories = false,
                        NotifyFilter = target.WatchDirectoriesOnly
                            ? NotifyFilters.DirectoryName | NotifyFilters.FileName
                            : NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                    };

                    watcher.Created += (_, e) => ScheduleDebounced(target.ProviderName, e.FullPath);
                    watcher.Deleted += (_, e) => ScheduleDebounced(target.ProviderName, e.FullPath);
                    watcher.Renamed += (_, e) => ScheduleDebounced(target.ProviderName, e.FullPath);
                    if (!target.WatchDirectoriesOnly)
                    {
                        watcher.Changed += (_, e) => ScheduleDebounced(target.ProviderName, e.FullPath);
                    }

                    watcher.Error += (_, e) => _logger?.LogError("Watcher", $"Watcher error on {target.DirectoryPath}", e.GetException());
                    watcher.EnableRaisingEvents = true;

                    _watchers.Add(watcher);
                    _watchedPaths.Add($"{target.DirectoryPath} ({target.Filter} -> {target.ProviderName})");
                }
                catch (Exception ex)
                {
                    _logger?.LogError("Watcher", $"Could not watch {target.DirectoryPath}", ex);
                }
            }

            IsWatching = _watchers.Count > 0;
        }

        _logger?.LogInfo("Watcher", $"Started {_watchers.Count} targeted FileSystemWatcher(s).");
    }

    public void Stop()
    {
        lock (_sync)
        {
            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch { }
            }

            _watchers.Clear();
            _watchedPaths.Clear();
            IsWatching = false;
        }

        foreach (var kv in _debounceSlots)
        {
            kv.Value.Dispose();
        }
        _debounceSlots.Clear();
    }

    private void ScheduleDebounced(string providerName, string fullPath)
    {
        if (_disposed) return;

        var slot = _debounceSlots.GetOrAdd(providerName, key => new DebounceSlot(key, _debounceDelay, OnDebounceElapsed));
        slot.Trigger(fullPath);
    }

    private void OnDebounceElapsed(string providerName, string lastPath)
    {
        if (_disposed) return;
        _logger?.LogInfo("Watcher", $"Debounced file change for '{providerName}': {lastPath}");
        ChangeDetected?.Invoke(this, new WatchedChangeEventArgs
        {
            ProviderName = providerName,
            ChangedPath = lastPath
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private sealed class DebounceSlot : IDisposable
    {
        private readonly string _providerName;
        private readonly TimeSpan _delay;
        private readonly Action<string, string> _callback;
        private readonly Timer _timer;
        private volatile string _lastPath = string.Empty;

        public DebounceSlot(string providerName, TimeSpan delay, Action<string, string> callback)
        {
            _providerName = providerName;
            _delay = delay;
            _callback = callback;
            _timer = new Timer(_ => _callback(_providerName, _lastPath), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Trigger(string path)
        {
            _lastPath = path;
            try
            {
                _timer.Change(_delay, Timeout.InfiniteTimeSpan);
            }
            catch { }
        }

        public void Dispose()
        {
            try { _timer.Dispose(); } catch { }
        }
    }
}
