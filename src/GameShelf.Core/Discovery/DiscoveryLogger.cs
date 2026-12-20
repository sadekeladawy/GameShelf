using System.Collections.Concurrent;
using System.Text;
using GameShelf.Core.Data;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Discovery;

public sealed class DiscoveryLogger : IDiscoveryLogger
{
    private const long MaxLogSizeBytes = 2 * 1024 * 1024;
    private readonly object _fileLock = new();
    private readonly ConcurrentQueue<DiscoverySkippedItem> _currentRunSkipped = new();

    public string LogFilePath { get; }

    public DiscoveryLogger(AppPaths paths)
    {
        paths.EnsureDirectoriesExist();
        LogFilePath = Path.Combine(paths.LogsDirectory, "discovery.log");
    }

    public void BeginRun(string runLabel)
    {
        while (_currentRunSkipped.TryDequeue(out _)) { }
        RotateIfOversized();
        WriteLine($"==================== {runLabel} ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ====================");
    }

    public void LogInfo(string detector, string message)
    {
        WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [INFO] [{detector}] {message}");
    }

    public void LogFound(string detector, string title, string installPath, string? exePath)
    {
        WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [FOUND] [{detector}] \"{title}\" | Dir: {installPath} | Exe: {exePath ?? "(none)"}");
    }

    public void LogSkipped(string detector, string target, string reason)
    {
        if (_currentRunSkipped.Count < 400)
        {
            _currentRunSkipped.Enqueue(new DiscoverySkippedItem
            {
                Detector = detector,
                Target = target,
                Reason = reason
            });
        }

        WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [SKIP] [{detector}] {target} — {reason}");
    }

    public void LogError(string detector, string message, Exception? ex = null)
    {
        var detail = ex is null ? message : $"{message} ({ex.GetType().Name}: {ex.Message})";
        WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [ERROR] [{detector}] {detail}");
    }

    public IReadOnlyList<DiscoverySkippedItem> GetCurrentRunSkipped() => _currentRunSkipped.ToArray();

    private void RotateIfOversized()
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(LogFilePath) && new FileInfo(LogFilePath).Length > MaxLogSizeBytes)
                {
                    var backup = LogFilePath + ".old";
                    File.Move(LogFilePath, backup, overwrite: true);
                }
            }
            catch
            {
                // Non-fatal
            }
        }
    }

    private void WriteLine(string line)
    {
        lock (_fileLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(LogFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash discovery
            }
        }
    }
}
