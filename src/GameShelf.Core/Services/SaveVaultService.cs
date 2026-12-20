using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GameShelf.Core.Data;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;
using GameShelf.Core.Utilities;

namespace GameShelf.Core.Services;

/// <summary>
/// Save Vault ("Time Machine"):
/// - Read-only smart auto-detection across Steam userdata, %APPDATA%, %LOCALAPPDATA%, LocalLow,
///   Documents\My Games, and Saved Games (never modifies files during discovery).
/// - Streams ZIP backups directly via FileStream -> ZipArchive (zero MemoryStream buffering).
/// - Skips unchanged snapshots using a deterministic SHA-256 file manifest hash.
/// - Retention keeps last N unpinned auto-snapshots; pinned/bookmarked snapshots are never pruned.
/// - Backs up existing files before replacing them and journals pending changes for recovery.
/// </summary>
public sealed class SaveVaultService : ISaveVaultService
{
    private const int StreamBufferSize = 81920; // 80 KB streaming buffer
    private const long MaxSingleSnapshotBytes = 2L * 1024 * 1024 * 1024; // 2 GB safety guard

    private readonly AppPaths _paths;
    private readonly IGameRepository _repository;
    private readonly Func<DateTime> _utcNow;

    public SaveVaultService(
        AppPaths paths,
        IGameRepository repository,
        Func<DateTime>? utcNowProvider = null)
    {
        _paths = paths;
        _repository = repository;
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public IReadOnlyList<SaveFolderSuggestion> DetectSaveFolders(Game game, IEnumerable<string>? overrideSteamRoots = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        var results = new List<SaveFolderSuggestion>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string dir, string sourceLabel)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            string full;
            try { full = Path.GetFullPath(dir).TrimEnd('\\', '/'); }
            catch { return; }
            if (!seen.Add(full)) return;

            var (count, lastMod) = ProbeFolderSummaryReadOnly(full);
            results.Add(new SaveFolderSuggestion(full, sourceLabel, count, lastMod));
        }

        // 1. Steam userdata/<uid>/<appid>/remote
        if (game.Platform == GamePlatform.Steam && !string.IsNullOrWhiteSpace(game.PlatformGameId))
        {
            var steamRoots = overrideSteamRoots ?? SteamDiscoveryProvider.DetectSteamRoots();
            foreach (var root in steamRoots)
            {
                var userdata = Path.Combine(root, "userdata");
                if (!Directory.Exists(userdata)) continue;
                try
                {
                    foreach (var userDir in Directory.EnumerateDirectories(userdata))
                    {
                        var remote = Path.Combine(userDir, game.PlatformGameId.Trim(), "remote");
                        TryAdd(remote, "Steam Cloud local cache");
                    }
                }
                catch { }
            }
        }

        // 2. Match normalized title tokens inside common Windows save roots (read-only top 2 levels)
        var titleTokens = ExtractMatchTokens(game.Title);
        if (titleTokens.Count > 0)
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var localLow = string.IsNullOrWhiteSpace(userProfile) ? string.Empty : Path.Combine(userProfile, "AppData", "LocalLow");
            var myGames = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games");
            var savedGames = string.IsNullOrWhiteSpace(userProfile) ? string.Empty : Path.Combine(userProfile, "Saved Games");

            var roots = new (string Path, string Label)[]
            {
                (myGames, "Documents\\My Games"),
                (savedGames, "Saved Games"),
                (appData, "AppData\\Roaming"),
                (localAppData, "AppData\\Local"),
                (localLow, "AppData\\LocalLow")
            };

            foreach (var (rootPath, label) in roots)
            {
                if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) continue;
                ScanRootForMatchingSubfoldersReadOnly(rootPath, label, game.Title, titleTokens, TryAdd, maxDepth: 2);
            }
        }

        return results
            .OrderByDescending(static r => r.SourceLabel.StartsWith("Steam", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static r => r.FileCount > 0)
            .ThenByDescending(static r => r.LastModifiedUtc ?? DateTime.MinValue)
            .Take(8)
            .ToList();
    }

    private static readonly SemaphoreSlim Operations = new(1);
    public async Task<SaveSnapshotResult> CreateSnapshotAsync(Game game, AppSettings settings,
        string? sessionId = null, string? label = null, bool isPinned = false, bool forceEvenIfUnchanged = false,
        CancellationToken cancellationToken = default)
    {
        await Operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SnapshotCoreAsync(game, settings, sessionId, label, isPinned, forceEvenIfUnchanged, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, false, null, "Backup failed. Check the save files and retry. " + ex.Message);
        }
        finally { Operations.Release(); }
    }

    private async Task<SaveSnapshotResult> SnapshotCoreAsync(
        Game game,
        AppSettings settings,
        string? sessionId = null,
        string? label = null,
        bool isPinned = false,
        bool forceEvenIfUnchanged = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(game.SaveFolderPath) || !Directory.Exists(game.SaveFolderPath))
        {
            return new SaveSnapshotResult(false, false, null, "No valid save folder configured for this game.");
        }

        string saveRoot = Path.GetFullPath(game.SaveFolderPath);

        CheckRoots(saveRoot, _paths.ResolveSaveVaultRoot(settings.SaveVaultCustomRootPath));
        // Compute deterministic manifest hash without loading file contents into RAM
        var manifest = await Task.Run(() => InspectSaveFolder(saveRoot, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        if (manifest.Files.Count == 0)
        {
            return new SaveSnapshotResult(false, false, null, "Save folder is empty.");
        }

        if (manifest.TotalBytes > MaxSingleSnapshotBytes)
        {
            return new SaveSnapshotResult(false, false, null, "Save folder exceeds the 2 GB safety limit. Check that you selected the save folder, not the game install folder.");
        }

        var existingSnapshots = await _repository.GetSaveSnapshotsForGameAsync(game.Id, cancellationToken).ConfigureAwait(false);
        if (!forceEvenIfUnchanged)
        {
            var latestAuto = existingSnapshots
                .Where(static s => !s.IsPreRestoreBackup)
                .OrderByDescending(static s => s.CreatedAtUtc)
                .FirstOrDefault();

            if (latestAuto is not null &&
                string.Equals(latestAuto.ContentHash, manifest.Hash, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(latestAuto.ZipPath) && await Task.Run(() => Verify(latestAuto, cancellationToken), cancellationToken).ConfigureAwait(false))
            {
                return new SaveSnapshotResult(false, SkippedUnchanged: true, latestAuto, "Saves unchanged since last snapshot.");
            }
        }

        string vaultRoot = _paths.ResolveSaveVaultRoot(settings.SaveVaultCustomRootPath);
        string gameVaultDir = Path.Combine(vaultRoot, SanitizeSegment(game.Id));
        Directory.CreateDirectory(gameVaultDir);

        var createdUtc = _utcNow();
        string fileName = $"snapshot_{createdUtc:yyyyMMdd_HHmmssfff}_{Guid.NewGuid():N}.zip";
        string finalZipPath = Path.Combine(gameVaultDir, fileName);

        var (zipSize, fileCount) = await Task.Run(
            () => CreateStreamingZip(saveRoot, manifest.Files, manifest.Hash, finalZipPath, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var snapshot = new SaveSnapshot
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = game.Id,
            SessionId = sessionId,
            ZipPath = finalZipPath,
            CreatedAtUtc = createdUtc,
            SizeBytes = zipSize,
            FileCount = fileCount,
            ContentHash = manifest.Hash,
            IsPinned = isPinned,
            Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
            IsPreRestoreBackup = false
        };

        await _repository.UpsertSaveSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        await PruneOldSnapshotsAsync(game.Id, settings.SaveVaultMaxAutoSnapshotsPerGame, cancellationToken).ConfigureAwait(false);

        return new SaveSnapshotResult(true, false, snapshot, "Save snapshot created.");
    }

    public async Task<SaveRestoreResult> RestoreSnapshotAsync(Game game, SaveSnapshot snapshot,
        AppSettings settings, CancellationToken cancellationToken = default)
    {
        await Operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (snapshot.GameId != game.Id) return new(false, null, 0, "This snapshot belongs to another game.");
            return await RestoreCoreAsync(game, snapshot, settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, null, 0, "Restore stopped. " + ex.Message);
        }
        finally { Operations.Release(); }
    }

    private async Task<SaveRestoreResult> RestoreCoreAsync(
        Game game,
        SaveSnapshot snapshot,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(game.SaveFolderPath))
        {
            return new SaveRestoreResult(false, null, 0, "Configure a save folder first.");
        }

        if (string.IsNullOrWhiteSpace(snapshot.ZipPath) || !File.Exists(snapshot.ZipPath))
        {
            return new SaveRestoreResult(false, null, 0, "Snapshot archive file is missing on disk.");
        }

        string saveRoot = Path.GetFullPath(game.SaveFolderPath);
        CheckRoots(saveRoot, _paths.ResolveSaveVaultRoot(settings.SaveVaultCustomRootPath));
        Directory.CreateDirectory(saveRoot);
        using var staging = new RestoreTransaction(saveRoot, _paths.DataDirectory);
        int count = await Task.Run(() => Unpack(snapshot, staging.Stage, cancellationToken), cancellationToken).ConfigureAwait(false);

        // 1. MANDATORY pre-restore safety backup before touching any live save file
        string? safetyBackupPath = null;
        var currentManifest = await Task.Run(() => InspectSaveFolder(saveRoot, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        if (currentManifest.Files.Count > 0)
        {
            string vaultRoot = _paths.ResolveSaveVaultRoot(settings.SaveVaultCustomRootPath);
            string gameVaultDir = Path.Combine(vaultRoot, SanitizeSegment(game.Id));
            Directory.CreateDirectory(gameVaultDir);

            var backupTime = _utcNow();
            safetyBackupPath = Path.Combine(gameVaultDir, $"pre_restore_{backupTime:yyyyMMdd_HHmmssfff}_{Guid.NewGuid():N}.zip");

            var (backupSize, backupCount) = await Task.Run(
                () => CreateStreamingZip(saveRoot, currentManifest.Files, currentManifest.Hash, safetyBackupPath, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            await _repository.UpsertSaveSnapshotAsync(new SaveSnapshot
            {
                Id = Guid.NewGuid().ToString("N"),
                GameId = game.Id,
                ZipPath = safetyBackupPath,
                CreatedAtUtc = backupTime,
                SizeBytes = backupSize,
                FileCount = backupCount,
                ContentHash = currentManifest.Hash,
                IsPinned = false,
                Label = "Pre-restore safety backup",
                IsPreRestoreBackup = true
            }, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await Task.Run(() => staging.Commit(saveRoot, currentManifest.Hash, cancellationToken), cancellationToken).ConfigureAwait(false);
            return new(true, safetyBackupPath, count);
        }
        catch (Exception ex)
        {
            return new(false, safetyBackupPath, 0, "Restore stopped. " + ex.Message);
        }
    }

    public async Task DeleteSnapshotAsync(SaveSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await _repository.DeleteSaveSnapshotAsync(snapshot.Id, cancellationToken).ConfigureAwait(false);
        TryDeleteFileSafe(snapshot.ZipPath);
    }

    private async Task PruneOldSnapshotsAsync(string gameId, int maxAutoSnapshots, CancellationToken cancellationToken)
    {
        int limit = Math.Clamp(maxAutoSnapshots <= 0 ? 5 : maxAutoSnapshots, 1, 50);
        var all = await _repository.GetSaveSnapshotsForGameAsync(gameId, cancellationToken).ConfigureAwait(false);

        // Pinned snapshots and pre-restore safety backups are protected from auto-pruning
        var autoSnapshots = all
            .Where(static s => !s.IsPinned && !s.IsPreRestoreBackup)
            .OrderByDescending(static s => s.CreatedAtUtc)
            .ToList();

        if (autoSnapshots.Count <= limit) return;

        foreach (var stale in autoSnapshots.Skip(limit))
        {
            await _repository.DeleteSaveSnapshotAsync(stale.Id, cancellationToken).ConfigureAwait(false);
            TryDeleteFileSafe(stale.ZipPath);
        }
    }

    private static void CheckRoots(string root, string vault)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var dest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(vault));
        if (Path.GetPathRoot(path) == path || (dest + "\\").StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)
            || (path + "\\").StartsWith(dest + "\\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose separate save and vault folders, away from the drive root.");
        RejectLinks(path);
        RejectLinks(dest);
    }

    private static void RejectLinks(string path)
    {
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Linked folders cannot be restored. " + d.FullName);
    }

    private static void AddHash(IncrementalHash sha, string name, Stream source, Stream? dest, CancellationToken token)
    {
        using var file = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[StreamBufferSize];
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            file.AppendData(buffer, 0, read);
            dest?.Write(buffer, 0, read);
        }
        sha.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
        sha.AppendData(file.GetHashAndReset());
    }

    private static (List<(string FullPath, string RelativePath)> Files, long TotalBytes, string Hash) InspectSaveFolder(
        string saveRoot, CancellationToken token)
    {
        var files = new List<(string FullPath, string RelativePath)>();
        long total = 0;
        void Scan(DirectoryInfo folder)
        {
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Linked save entry. " + item.FullName);
                if (item is DirectoryInfo d) Scan(d);
                else
                {
                    total += ((FileInfo)item).Length;
                    if (total > MaxSingleSnapshotBytes) throw new IOException("Save folder exceeds 2 GB.");
                    files.Add((item.FullName, Path.GetRelativePath(saveRoot, item.FullName).Replace('\\', '/')));
                }
            }
        }
        Scan(new DirectoryInfo(saveRoot));
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, name) in files)
        {
            using var src = File.OpenRead(path);
            AddHash(sha, name, src, null, token);
        }
        return (files, total, "sha256:" + Convert.ToHexString(sha.GetHashAndReset()));
    }

    private static (long ZipSizeBytes, int FileCount) CreateStreamingZip(string saveRoot,
        List<(string FullPath, string RelativePath)> files, string hash, string finalZipPath, CancellationToken token)
    {
        string tmp = finalZipPath + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(tmp, ZipArchiveMode.Create))
                foreach (var (path, name) in files)
                {
                    token.ThrowIfCancellationRequested();
                    using var source = File.OpenRead(path);
                    using var output = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                    source.CopyToAsync(output, StreamBufferSize, token).GetAwaiter().GetResult();
                }
            var size = new FileInfo(tmp).Length;
            Unpack(new SaveSnapshot { ZipPath = tmp, ContentHash = hash, FileCount = files.Count, SizeBytes = size }, null, token);
            if (InspectSaveFolder(saveRoot, token).Hash != hash)
                throw new IOException("Save changed during backup. Close the game and retry.");
            token.ThrowIfCancellationRequested();
            File.Move(tmp, finalZipPath);
            return (size, files.Count);
        }
        finally { TryDeleteFileSafe(tmp); }
    }

    public static bool Verify(SaveSnapshot snapshot, CancellationToken token = default)
    {
        try { return snapshot.ContentHash.StartsWith("sha256:") && Unpack(snapshot, null, token) > 0; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    private static string SafePath(string root, string name)
    {
        if (Path.IsPathRooted(name) || name.Contains('\\') ||
            name.Split('/').Any(s => s.Length == 0 || s.EndsWith('.') || s.EndsWith(' ') ||
                s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("Invalid snapshot path. " + name);
        string full = Path.GetFullPath(Path.Combine(root, name));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(root) + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Snapshot entry outside save folder.");
        return full;
    }

    private static int Unpack(SaveSnapshot snapshot, string? stage, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(snapshot.ZipPath);
        if (snapshot.FileCount <= 0 || zip.Entries.Count != snapshot.FileCount ||
            new FileInfo(snapshot.ZipPath).Length != snapshot.SizeBytes)
            throw new InvalidDataException("Incomplete snapshot. No saves were changed.");
        bool legacy = !snapshot.ContentHash.StartsWith("sha256:");
        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in zip.Entries.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (!names.Add(name) || (legacy && entry.Length == 0) || entry.Length > MaxSingleSnapshotBytes - total)
                throw new InvalidDataException("Duplicate, oversized or unverified empty file. " + name);
            total += entry.Length;
            var target = SafePath(stage ?? Path.GetDirectoryName(snapshot.ZipPath)!, name);
            if (stage != null) Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = entry.Open();
            using var dest = stage == null ? null : File.Open(target, FileMode.CreateNew, FileAccess.Write);
            AddHash(sha, name, source, dest, token);
            if (dest != null && dest.Length != entry.Length) throw new IOException("Incomplete extraction. " + name);
        }
        if (!legacy && snapshot.ContentHash != "sha256:" + Convert.ToHexString(sha.GetHashAndReset()))
            throw new InvalidDataException("Snapshot integrity check failed.");
        return names.Count;
    }

    // A durable journal survives termination between the first replacement and commit.
    // Only files from the staged archive are touched. Extra live files are preserved.
    private sealed class RestoreTransaction : IDisposable
    {
        private readonly string _workspace;
        private readonly string _journal;
        public string Stage => Path.Combine(_workspace, "stage");
        public RestoreTransaction(string root, string data)
        {
            _journal = Path.Combine(data, "pending-restore.json");
            if (File.Exists(_journal)) throw new IOException("A restore is pending recovery. Restart GameShelf.");
            _workspace = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root))!,
                ".gameshelf-restore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Stage);
        }
        public void Commit(string root, string expected, CancellationToken token)
        {
            var entries = Directory.EnumerateFiles(Stage, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Stage, p).Replace('\\', '/')).ToArray();
            var plan = new Recovery(root, _workspace, entries.Where(n => File.Exists(SafePath(root, n))).ToArray(), entries);
            if (InspectSaveFolder(root, token).Hash != expected) throw new IOException("Current saves changed. Retry after closing the game.");
            using (var f = File.Open(_journal + ".tmp", FileMode.Create, FileAccess.Write))
            {
                System.Text.Json.JsonSerializer.Serialize(f, plan);
                f.Flush(true);
            }
            File.Move(_journal + ".tmp", _journal);
            try
            {
                foreach (var name in entries)
                {
                    token.ThrowIfCancellationRequested();
                    string live = SafePath(root, name), copy = SafePath(Stage, name);
                    string backup = SafePath(Path.Combine(_workspace, "old"), name);
                    RejectLinks(Path.GetDirectoryName(live)!);
                    Directory.CreateDirectory(Path.GetDirectoryName(live)!);
                    if (plan.Original.Contains(name))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        File.Replace(copy, live, backup);
                    }
                    else File.Move(copy, live);
                }
                File.Delete(_journal);
            }
            catch
            {
                Rollback(plan, _journal);
                throw;
            }
        }
        public void Dispose()
        {
            if (!File.Exists(_journal)) Clean(_workspace);
        }
    }
    private sealed record Recovery(string Root, string Workspace, string[] Original, string[] Entries);
    private static void Clean(string workspace)
    {
        try { Directory.Delete(workspace, true); }
        catch (IOException) { /* Leftover staging files are harmless after commit. */ }
        catch (UnauthorizedAccessException) { }
    }

    private static void Rollback(Recovery plan, string journal)
    {
        foreach (var name in plan.Entries.Reverse())
        {
            var live = SafePath(plan.Root, name);
            var old = SafePath(Path.Combine(plan.Workspace, "old"), name);
            var stage = SafePath(Path.Combine(plan.Workspace, "stage"), name);
            RejectLinks(Path.GetDirectoryName(live)!);
            if (File.Exists(old)) File.Move(old, live, true);
            else if (!plan.Original.Contains(name) && !File.Exists(stage) && File.Exists(live))
                File.Move(live, stage);
        }
        File.Delete(journal);
    }

    public static void RecoverPendingRestore(AppPaths paths, IEnumerable<Game> games)
    {
        string journal = Path.Combine(paths.DataDirectory, "pending-restore.json");
        if (!File.Exists(journal)) return;
        var plan = System.Text.Json.JsonSerializer.Deserialize<Recovery>(File.ReadAllText(journal))!;
        if (!games.Any(g => !string.IsNullOrEmpty(g.SaveFolderPath) && Path.GetFullPath(g.SaveFolderPath) == plan.Root)
           || Path.GetDirectoryName(plan.Workspace) != Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(plan.Root))
           || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(plan.Workspace), @"^\.gameshelf-restore-[a-f0-9]{32}$")
           || !Directory.Exists(Path.Combine(plan.Workspace, "stage")))
            throw new IOException("Restore recovery requires manual review. " + journal);
        RejectLinks(plan.Workspace);
        Rollback(plan, journal);
        Clean(plan.Workspace);
    }

    private static (int Count, DateTime? LastModUtc) ProbeFolderSummaryReadOnly(string dir)
    {
        int count = 0;
        DateTime? latest = null;
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*", opts))
            {
                count++;
                var wt = fi.LastWriteTimeUtc;
                if (!latest.HasValue || wt > latest.Value) latest = wt;
                if (count >= 500) break; // Cap probe work for instant responsiveness
            }
        }
        catch { }
        return (count, latest);
    }

    private static void ScanRootForMatchingSubfoldersReadOnly(
        string rootPath,
        string label,
        string gameTitle,
        List<string> titleTokens,
        Action<string, string> addMatch,
        int maxDepth)
    {
        void Recurse(string current, int depth)
        {
            if (depth > maxDepth) return;
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current); }
            catch { return; }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrWhiteSpace(name)) continue;

                if (IsFolderNameMatch(name, gameTitle, titleTokens))
                {
                    addMatch(sub, label);
                }
                else if (depth < maxDepth)
                {
                    Recurse(sub, depth + 1);
                }
            }
        }

        Recurse(rootPath, 1);
    }

    private static bool IsFolderNameMatch(string folderName, string gameTitle, List<string> titleTokens)
    {
        string normFolder = NormalizeAlnum(folderName);
        string normTitle = NormalizeAlnum(gameTitle);
        if (normFolder.Length < 3 || normTitle.Length < 3) return false;

        if (string.Equals(normFolder, normTitle, StringComparison.OrdinalIgnoreCase)) return true;
        if (normFolder.Length >= 5 && normTitle.Contains(normFolder, StringComparison.OrdinalIgnoreCase)) return true;
        if (normTitle.Length >= 5 && normFolder.Contains(normTitle, StringComparison.OrdinalIgnoreCase)) return true;

        int hits = titleTokens.Count(t => t.Length >= 4 && normFolder.Contains(t, StringComparison.OrdinalIgnoreCase));
        return titleTokens.Count >= 2 ? hits >= 2 : hits >= 1 && normFolder.Length <= normTitle.Length + 8;
    }

    private static List<string> ExtractMatchTokens(string title)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "the", "and", "of", "for", "edition", "remastered", "definitive", "game" };
        return (title ?? string.Empty)
            .Split([' ', '-', ':', '_', '.', '!', '?', '/', '\\', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeAlnum)
            .Where(t => t.Length >= 3 && !stop.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string NormalizeAlnum(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string SanitizeSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "game";
    }

    private static void TryDeleteFileSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
