namespace GameShelf.Core.Data;

public sealed class AppPaths
{
    public string DataDirectory { get; }
    public string DatabasePath { get; }
    public string CacheDirectory { get; }
    public string CoversCacheDirectory { get; }
    public string GeneratedCoversDirectory { get; }
    public string CustomCoversDirectory { get; }
    public string BackgroundsCacheDirectory { get; }
    public string IconsCacheDirectory { get; }
    public string NotesDirectory { get; }
    public string SaveVaultDirectory { get; }
    public string WikiImagesDirectory { get; }
    public string LogsDirectory { get; }
    /// <summary>Shared by every profile, because profiles share the installed games that mods change.</summary>
    public string ModsDirectory { get; }

    public AppPaths(string? overrideDataDirectory = null)
    {
        DataDirectory = string.IsNullOrWhiteSpace(overrideDataDirectory)
            ? LocalProfiles.CurrentPath
            : overrideDataDirectory;

        DatabasePath = Path.Combine(DataDirectory, "gameshelf.db");
        CacheDirectory = Path.Combine(DataDirectory, "cache");
        // v1.3.0 canonical cover cache under %LOCALAPPDATA%\GameShelf\covers\ (+ generated\ and custom\)
        CoversCacheDirectory = Path.Combine(DataDirectory, "covers");
        GeneratedCoversDirectory = Path.Combine(CoversCacheDirectory, "generated");
        CustomCoversDirectory = Path.Combine(CoversCacheDirectory, "custom");
        BackgroundsCacheDirectory = Path.Combine(CacheDirectory, "backgrounds");
        IconsCacheDirectory = Path.Combine(CacheDirectory, "icons");
        // v1.5.0 user note screenshots (permanent user data, never wiped on artwork cache clear)
        NotesDirectory = Path.Combine(DataDirectory, "notes");
        // v2.0.0 Save Vault default directory (permanent user data, never wiped on cache clear)
        SaveVaultDirectory = Path.Combine(DataDirectory, "save_vault");
        // v2.1.0 Personal Game Wiki pinned images/maps (permanent user data, never wiped on cache clear)
        WikiImagesDirectory = Path.Combine(DataDirectory, "wiki");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        ModsDirectory = Path.Combine(string.IsNullOrWhiteSpace(overrideDataDirectory) ? LocalProfiles.Root : DataDirectory, "mods");
    }

    public string ResolveSaveVaultRoot(string? customRootPath) =>
        !string.IsNullOrWhiteSpace(customRootPath) ? customRootPath.Trim() : SaveVaultDirectory;

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(CoversCacheDirectory);
        Directory.CreateDirectory(GeneratedCoversDirectory);
        Directory.CreateDirectory(CustomCoversDirectory);
        Directory.CreateDirectory(BackgroundsCacheDirectory);
        Directory.CreateDirectory(IconsCacheDirectory);
        Directory.CreateDirectory(NotesDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    public long CalculateCacheSizeBytes()
    {
        long total = 0;
        foreach (var root in new[] { CacheDirectory, CoversCacheDirectory })
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch
                    {
                        // Ignore transient or locked files
                    }
                }
            }
            catch
            {
                // Ignore IO errors
            }
        }

        return total;
    }
}
