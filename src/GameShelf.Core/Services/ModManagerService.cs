using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameShelf.Core.Data;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

[JsonConverter(typeof(JsonStringEnumConverter<ModState>))]
public enum ModState { Disabled, Enabling, Enabled, Disabling }

/// <summary>One file a mod put in the game folder, and what was there before it.</summary>
public sealed class ModFileRecord
{
    public string GamePath { get; set; } = "";
    public string StorePath { get; set; } = "";
    public string ModHash { get; set; } = "";
    public string? OriginalHash { get; set; }
}

public sealed class InstalledMod
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Folder inside the game folder. Empty means the game folder itself.</summary>
    public string TargetFolder { get; set; } = "";
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public long SizeBytes { get; set; }
    public ModState State { get; set; }
    public List<string> Files { get; set; } = [];
    public List<ModFileRecord> Deployed { get; set; } = [];
    public List<string> CreatedFolders { get; set; } = [];
    public string? BackupSet { get; set; }
}

public sealed record ModResult(bool Success, string Message);
public sealed record ExistingMod(string Name, string Folder);

public interface IModManagerService
{
    Task<IReadOnlyList<InstalledMod>> GetModsAsync(Game game);
    /// <summary>Copies a .zip or folder into GameShelf's store. The game folder is not touched until the mod is turned on.</summary>
    Task<ModResult> AddAsync(Game game, string sourcePath, string? targetFolder = null, CancellationToken cancellationToken = default);
    Task<ModResult> EnableAsync(Game game, string modId);
    Task<ModResult> DisableAsync(Game game, string modId);
    Task<ModResult> RemoveAsync(Game game, string modId);
    IReadOnlyList<string> GetTargetFolders(Game game);
    IReadOnlyList<ExistingMod> FindExistingMods(Game game);
}

/// <summary>
/// Keeps mods in GameShelf's own store and copies them into a game folder only while they are on.
/// The plan is written to mods.json before the first game file changes, so an interrupted switch can always be
/// undone. Originals are copied and checksum-verified first, and a file somebody else changed is never overwritten.
/// </summary>
public sealed class ModManagerService : IModManagerService
{
    private const int MaxFiles = 100_000;
    private const long MaxBytes = 60L * 1024 * 1024 * 1024;
    private const string TempSuffix = ".gameshelf-tmp";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static readonly string[] KnownModFolders =
        ["Mods", "BepInEx/plugins", "GameData", "addons", "archive/pc/mod", "reframework/plugins", "Plugins", "Data"];

    // Files and folders that mod loaders expect next to the game executable.
    private static readonly HashSet<string> RootMarkers = new(PathComparer)
    {
        "BepInEx", "MelonLoader", "reframework", "doorstop_config.ini", "winhttp.dll", "dinput8.dll", "dxgi.dll",
        "d3d9.dll", "d3d11.dll", "version.dll", "winmm.dll", "dwmapi.dll"
    };

    private static readonly HashSet<string> Junk = new(PathComparer) { "__MACOSX", ".DS_Store", "Thumbs.db", "desktop.ini" };
    private static readonly HashSet<string> ReservedNames = new(PathComparer)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly string _storeRoot;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Test hook: runs before each file is placed in the game folder.</summary>
    internal Action<string>? BeforeDeploy { get; set; }

    public ModManagerService(AppPaths paths) => _storeRoot = paths.ModsDirectory;

    // ---------------------------------------------------------------- public API

    public Task<IReadOnlyList<InstalledMod>> GetModsAsync(Game game) =>
        Locked<IReadOnlyList<InstalledMod>>(() => TryRoot(game, out var root, out _) ? Load(root).Mods : []);

    public async Task<ModResult> AddAsync(Game game, string sourcePath, string? targetFolder = null, CancellationToken cancellationToken = default) =>
        await Guarded(() =>
        {
            if (!TryRoot(game, out var root, out var problem)) return new(false, problem);
            bool isFolder = Directory.Exists(sourcePath);
            if (!isFolder && !sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return new(false, "GameShelf can add .zip files and folders. Extract this archive first, then use Add folder.");
            if (isFolder && (IsSameOrInside(root, sourcePath) || IsSameOrInside(StoreFor(root), sourcePath)))
                return new(false, "Choose the mod's own folder, not the folder that holds the game.");

            var library = Load(root);
            using var zip = isFolder ? null : ZipFile.OpenRead(sourcePath);
            var sources = zip is null ? FolderFiles(sourcePath) : ArchiveFiles(zip);
            if (sources.Count == 0) return new(false, "There are no files to add in " + Path.GetFileName(sourcePath) + ".");
            if (sources.Count > MaxFiles) return new(false, $"This mod has more than {MaxFiles:N0} files.");
            long total = sources.Sum(static s => s.Length);
            if (total > MaxBytes) return new(false, "This mod is larger than 60 GB.");
            Directory.CreateDirectory(StoreFor(root));
            if (new DriveInfo(Path.GetPathRoot(StoreFor(root))!).AvailableFreeSpace < total + 200L * 1024 * 1024)
                return new(false, "There is not enough free disk space to add this mod.");

            var (target, strip) = targetFolder is null
                ? SuggestTarget(root, sources.Select(static s => s.Path).ToList())
                : (NormalizeTarget(root, targetFolder), "");

            var mod = new InstalledMod
            {
                Name = UniqueName(library, isFolder ? new DirectoryInfo(sourcePath).Name : Path.GetFileNameWithoutExtension(sourcePath)),
                TargetFolder = target,
                SizeBytes = total
            };
            var folder = ModFolder(root, mod);
            try
            {
                var files = Path.Combine(folder, "files");
                Directory.CreateDirectory(files);
                var seen = new HashSet<string>(PathComparer);
                long written = 0;
                foreach (var source in sources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = source.Path[strip.Length..];
                    if (!seen.Add(relative)) throw new InvalidDataException("The mod contains the same file twice: " + relative);
                    var destination = Inside(files, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var input = source.Open();
                    using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
                    // Count real bytes: an archive can declare a size smaller than what it unpacks to.
                    var buffer = new byte[128 * 1024];
                    for (int read; (read = input.Read(buffer)) > 0;)
                    {
                        if ((written += read) > total) throw new InvalidDataException("The archive is damaged: it unpacks to more than it says.");
                        output.Write(buffer, 0, read);
                    }
                    mod.Files.Add(relative);
                }
                library.Mods.Add(mod);
                Save(root, library);
            }
            catch
            {
                TryDeleteFolder(folder);
                throw;
            }
            return new(true, $"Added {mod.Name}. Turn it on to install it in {Describe(target)}.");
        }).ConfigureAwait(false);

    public Task<ModResult> EnableAsync(Game game, string modId) => Guarded(() =>
    {
        if (!TryRoot(game, out var root, out var problem)) return new(false, problem);
        var library = Load(root);
        if (library.Mods.FirstOrDefault(m => m.Id == modId) is not { } mod) return new(false, "That mod is no longer in the list.");
        if (mod.State == ModState.Enabled) return new(true, mod.Name + " is already on.");
        if (mod.State != ModState.Disabled) return new(false, mod.Name + " was interrupted. Turn it off first to restore the game files.");

        var owners = new Dictionary<string, string>(PathComparer);
        foreach (var other in library.Mods.Where(static m => m.State != ModState.Disabled))
            foreach (var file in other.Deployed) owners[file.GamePath] = other.Name;

        // Plan everything and back up originals before touching the game.
        var store = Path.Combine(ModFolder(root, mod), "files");
        var backupSet = Guid.NewGuid().ToString("N");
        var backups = BackupFolder(root, mod, backupSet);
        var records = new List<ModFileRecord>();
        var newFolders = new List<string>();
        foreach (var file in mod.Files)
        {
            var gamePath = mod.TargetFolder.Length == 0 ? file : mod.TargetFolder + "/" + file;
            if (owners.TryGetValue(gamePath, out var owner))
                return new(false, $"{mod.Name} and {owner} both change {gamePath}. Turn {owner} off first.");
            var destination = SafeGamePath(root, gamePath);
            if (Directory.Exists(destination)) return new(false, $"{gamePath} is a folder in this game, so the mod cannot be installed there.");
            var source = Inside(store, file);
            if (!File.Exists(source)) return new(false, $"{mod.Name} is missing {file}. Remove it and add it again.");

            var record = new ModFileRecord { GamePath = gamePath, StorePath = file, ModHash = Hash(source) };
            if (File.Exists(destination))
            {
                if (File.GetAttributes(destination).HasFlag(FileAttributes.ReadOnly))
                    return new(false, $"{gamePath} is read-only, so it was left alone.");
                record.OriginalHash = CopyVerified(destination, Inside(backups, gamePath));
            }
            else
            {
                for (var parent = Path.GetDirectoryName(destination)!; !Directory.Exists(parent); parent = Path.GetDirectoryName(parent)!)
                {
                    var relative = Relative(root, parent);
                    if (!newFolders.Contains(relative, PathComparer)) newFolders.Add(relative);
                }
            }
            records.Add(record);
        }

        mod.State = ModState.Enabling;
        mod.BackupSet = backupSet;
        mod.Deployed = records;
        mod.CreatedFolders = newFolders;
        Save(root, library);
        try
        {
            foreach (var record in records)
            {
                BeforeDeploy?.Invoke(record.GamePath);
                Place(Inside(store, record.StorePath), SafeGamePath(root, record.GamePath), record.ModHash);
            }
            mod.State = ModState.Enabled;
            Save(root, library);
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            try { Revert(root, library, mod); }
            catch (Exception undo) when (IsFileProblem(undo))
            {
                return new(false, $"{mod.Name} could not be installed, and some files are still in place. Close anything using the game, then turn the mod off. {undo.Message}");
            }
            return new(false, $"{mod.Name} could not be installed. The game files were put back. {ex.Message}");
        }
        int replaced = records.Count(static r => r.OriginalHash is not null);
        return new(true, replaced == 0 ? mod.Name + " is on." : $"{mod.Name} is on. {Count(replaced, "original file")} backed up.");
    });

    public Task<ModResult> DisableAsync(Game game, string modId) => Guarded(() =>
    {
        if (!TryRoot(game, out var root, out var problem)) return new(false, problem);
        var library = Load(root);
        if (library.Mods.FirstOrDefault(m => m.Id == modId) is not { } mod) return new(false, "That mod is no longer in the list.");
        if (mod.State == ModState.Disabled) return new(true, mod.Name + " is already off.");
        int kept = Revert(root, library, mod);
        return new(true, kept == 0
            ? mod.Name + " is off. The original files are back."
            : $"{mod.Name} is off. {Count(kept, "file")} changed since it was turned on, probably by a game update, so GameShelf left {(kept == 1 ? "it" : "them")} alone.");
    });

    public Task<ModResult> RemoveAsync(Game game, string modId) => Guarded(() =>
    {
        if (!TryRoot(game, out var root, out var problem)) return new(false, problem);
        var library = Load(root);
        if (library.Mods.FirstOrDefault(m => m.Id == modId) is not { } mod) return new(false, "That mod is no longer in the list.");
        if (mod.State != ModState.Disabled) Revert(root, library, mod);
        library.Mods.Remove(mod);
        Save(root, library);
        // Backups of files that were left alone stay in the store. Only the mod's own copy goes.
        TryDeleteFolder(Path.Combine(ModFolder(root, mod), "files"));
        bool backupsLeft = Directory.Exists(Path.Combine(ModFolder(root, mod), "originals"));
        if (!backupsLeft) TryDeleteFolder(ModFolder(root, mod));
        return new(true, backupsLeft ? $"Removed {mod.Name}. Its backed-up originals are still in {ModFolder(root, mod)}." : $"Removed {mod.Name}.");
    });

    public IReadOnlyList<string> GetTargetFolders(Game game)
    {
        if (!TryRoot(game, out var root, out _)) return [];
        var found = new List<string> { "" };
        found.AddRange(KnownModFolders.Where(f => Directory.Exists(Path.Combine(root, f))));
        if (PakFolder(root) is { } paks) found.Add(paks);
        return found;
    }

    public IReadOnlyList<ExistingMod> FindExistingMods(Game game)
    {
        if (!TryRoot(game, out var root, out _)) return [];
        try
        {
            var managed = Load(root).Mods.Where(static m => m.State != ModState.Disabled)
                .SelectMany(static m => m.Deployed).Select(static d => d.GamePath).ToList();
            var result = new List<ExistingMod>();
            // "Data" and "Plugins" usually hold the game's own files, so only list folders meant for mods.
            foreach (var folder in GetTargetFolders(game).Where(static f => f is not ("" or "Data" or "Plugins" or "GameData")))
            {
                var full = Path.Combine(root, folder);
                if (!Directory.Exists(full)) continue;
                foreach (var entry in Directory.EnumerateFileSystemEntries(full).Take(200))
                {
                    var relative = Relative(root, entry);
                    if (!managed.Any(m => PathComparer.Equals(m, relative) || m.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase)))
                        result.Add(new(Path.GetFileName(entry), folder));
                }
            }
            return result;
        }
        catch (Exception ex) when (IsFileProblem(ex)) { return []; }
    }

    // ---------------------------------------------------------------- switching off and recovery

    /// <summary>Safe to repeat: each file is judged by its checksum, so an interrupted run picks up where it stopped.</summary>
    private int Revert(string root, Library library, InstalledMod mod)
    {
        mod.State = ModState.Disabling;
        Save(root, library);
        var store = Path.Combine(ModFolder(root, mod), "files");
        int kept = 0;
        foreach (var record in mod.Deployed)
        {
            var path = SafeGamePath(root, record.GamePath);
            File.Delete(path + TempSuffix);
            var current = File.Exists(path) ? Hash(path) : null;
            bool ours = current == record.ModHash;
            if (record.OriginalHash is { } original)
            {
                if (current == original) continue;
                if (current is null || ours) Place(Inside(BackupFolder(root, mod, mod.BackupSet!), record.GamePath), path, original);
                else kept++;
            }
            else if (current is not null)
            {
                // The mod's own file, perhaps a config edited while playing: keep those edits for next time.
                if (!ours) Place(path, Inside(store, record.StorePath), current);
                File.Delete(path);
            }
        }
        foreach (var folder in mod.CreatedFolders.OrderByDescending(static f => f.Length))
        {
            var full = SafeGamePath(root, folder);
            if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any()) Directory.Delete(full);
        }
        var backupSet = mod.BackupSet;
        mod.State = ModState.Disabled;
        mod.Deployed = [];
        mod.CreatedFolders = [];
        mod.BackupSet = null;
        Save(root, library);
        if (kept == 0 && backupSet is not null)
        {
            TryDeleteFolder(BackupFolder(root, mod, backupSet));
            var originals = Path.Combine(ModFolder(root, mod), "originals");
            if (Directory.Exists(originals) && !Directory.EnumerateFileSystemEntries(originals).Any()) TryDeleteFolder(originals);
        }
        return kept;
    }

    // ---------------------------------------------------------------- where a mod belongs

    internal static (string Target, string Strip) SuggestTarget(string root, IReadOnlyList<string> files)
    {
        bool BelongsInRoot(IEnumerable<string> paths) => paths.Any(p =>
        {
            int slash = p.IndexOf('/');
            var top = slash < 0 ? p : p[..slash];
            return RootMarkers.Contains(top) || (slash > 0 && Directory.Exists(Path.Combine(root, top)));
        });

        if (BelongsInRoot(files)) return ("", "");
        int first = files[0].IndexOf('/');
        if (first > 0)
        {
            // Many archives wrap everything in one "Mod name 1.2" folder. Look inside it.
            var wrapper = files[0][..(first + 1)];
            if (files.All(f => f.StartsWith(wrapper, StringComparison.OrdinalIgnoreCase)) &&
                BelongsInRoot(files.Select(f => f[wrapper.Length..]))) return ("", wrapper);
        }
        if (files.Any(static f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)) && PakFolder(root) is { } paks) return (paks, "");
        foreach (var folder in KnownModFolders.Where(static f => f is not ("Data" or "Plugins")))
            if (Directory.Exists(Path.Combine(root, folder))) return (folder, "");
        return ("", "");
    }

    /// <summary>Unreal Engine games load extra .pak files from Content/Paks/~mods.</summary>
    private static string? PakFolder(string root)
    {
        try
        {
            foreach (var project in Directory.EnumerateDirectories(root))
                if (Directory.Exists(Path.Combine(project, "Content", "Paks"))) return Path.GetFileName(project) + "/Content/Paks/~mods";
        }
        catch (Exception ex) when (IsFileProblem(ex)) { }
        return null;
    }

    private static string NormalizeTarget(string root, string target)
    {
        if (Path.IsPathRooted(target))
        {
            if (!IsSameOrInside(target, root)) throw new InvalidDataException("Choose a folder inside the game folder.");
            target = Relative(root, target);
        }
        target = target.Replace('\\', '/').Trim('/');
        if (target is "" or ".") return "";
        SafeGamePath(root, target);
        return target;
    }

    // ---------------------------------------------------------------- reading the source

    private sealed record SourceFile(string Path, long Length, Func<Stream> Open);

    private static List<SourceFile> FolderFiles(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        return Directory.EnumerateFiles(folder, "*", options).Take(MaxFiles + 1)
            .Select(f => new SourceFile(Relative(folder, f), new FileInfo(f).Length, () => File.OpenRead(f)))
            .Where(static f => !IsJunk(f.Path)).ToList();
    }

    private static List<SourceFile> ArchiveFiles(ZipArchive zip) => zip.Entries
        .Where(static e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\'))
        .Select(static e => new SourceFile(e.FullName.Replace('\\', '/'), e.Length, e.Open))
        .Where(static f => !IsJunk(f.Path)).ToList();

    private static bool IsJunk(string path) => path.Split('/').Any(Junk.Contains);

    // ---------------------------------------------------------------- path safety

    private static bool TryRoot(Game game, out string root, out string problem)
    {
        root = "";
        problem = "GameShelf does not know where this game is installed. Check its install path under Launch.";
        if (string.IsNullOrWhiteSpace(game.InstallDirectory) || !Path.IsPathFullyQualified(game.InstallDirectory)) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.InstallDirectory));
        if (!Directory.Exists(full)) return false;

        // A shortcut added by hand can point at a shared folder. Mods must never be unpacked into one of those.
        problem = "This game's install path is a shared Windows folder, so mods are turned off for it.";
        if (Path.GetDirectoryName(full) is null) return false;
        if (IsSameOrInside(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return false;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] shared =
        [
            profile, Path.Combine(profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        ];
        if (shared.Any(s => s.Length > 0 && IsSameOrInside(s, full))) return false;
        root = full;
        problem = "";
        return true;
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        if (string.IsNullOrEmpty(folder)) return false;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return PathComparer.Equals(path, folder) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Joins an untrusted relative path to a folder, refusing anything that could land outside it.</summary>
    internal static string Inside(string folder, string relative)
    {
        foreach (var part in relative.Split('/', '\\'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || ReservedNames.Contains(part.Split('.')[0]))
                throw new InvalidDataException("The mod contains an unsafe file path: " + relative);
        }
        var full = Path.GetFullPath(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsSameOrInside(full, folder)) throw new InvalidDataException("The mod contains an unsafe file path: " + relative);
        return full;
    }

    /// <summary>Same as <see cref="Inside"/>, and also refuses links that lead out of the game folder.</summary>
    private static string SafeGamePath(string root, string relative)
    {
        var full = Inside(root, relative);
        for (var path = full; !PathComparer.Equals(path, root); path = Path.GetDirectoryName(path)!)
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.Exists && info.LinkTarget is not null)
                throw new InvalidDataException($"{Relative(root, path)} is a link to another place, so GameShelf will not change it.");
        }
        return full;
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    // ---------------------------------------------------------------- files

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string CopyVerified(string source, string destination)
    {
        var hash = Hash(source);
        Place(source, destination, hash);
        return hash;
    }

    /// <summary>Copies next to the destination, checks the copy, then swaps it in as one step.</summary>
    private static void Place(string source, string destination, string expectedHash)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + TempSuffix;
        try
        {
            File.Copy(source, temp, overwrite: true);
            File.SetAttributes(temp, FileAttributes.Normal);
            if (Hash(temp) != expectedHash) throw new IOException($"{Path.GetFileName(destination)} did not copy correctly.");
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception ex) when (IsFileProblem(ex)) { }
            throw;
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (IsFileProblem(ex)) { }
    }

    // ---------------------------------------------------------------- store

    private sealed class Library
    {
        public string GameFolder { get; set; } = "";
        public List<InstalledMod> Mods { get; set; } = [];
    }

    // Keyed by install folder, so two library entries or profiles for one installation share a single list.
    private string StoreFor(string root) =>
        Path.Combine(_storeRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..20]);
    private string ModFolder(string root, InstalledMod mod) => Path.Combine(StoreFor(root), mod.Id);
    private string BackupFolder(string root, InstalledMod mod, string set) => Path.Combine(ModFolder(root, mod), "originals", set);
    private string ManifestPath(string root) => Path.Combine(StoreFor(root), "mods.json");

    private Library Load(string root)
    {
        var path = ManifestPath(root);
        if (!File.Exists(path)) return new Library { GameFolder = root };
        try
        {
            return JsonSerializer.Deserialize<Library>(File.ReadAllText(path), Json) ?? throw new JsonException("Empty file.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The mod list could not be read, so nothing was changed. File: " + path, ex);
        }
    }

    private void Save(string root, Library library)
    {
        var path = ManifestPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(stream, library, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static string UniqueName(Library library, string name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "Mod" : name.Trim();
        var result = name;
        for (int i = 2; library.Mods.Any(m => PathComparer.Equals(m.Name, result)); i++) result = $"{name} ({i})";
        return result;
    }

    public static string Describe(string target) => target.Length == 0 ? "the game folder" : target;
    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    private static bool IsFileProblem(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or System.Security.SecurityException;

    private async Task<T> Locked<T>(Func<T> work)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(work).ConfigureAwait(false); }
        finally { _lock.Release(); }
    }

    private async Task<ModResult> Guarded(Func<ModResult> work)
    {
        try { return await Locked(work).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(false, "Cancelled."); }
        catch (UnauthorizedAccessException ex) { return new(false, "Windows did not allow GameShelf to change a file. " + ex.Message); }
        catch (Exception ex) when (IsFileProblem(ex)) { return new(false, ex.Message); }
    }
}
