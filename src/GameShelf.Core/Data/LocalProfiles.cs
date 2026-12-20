namespace GameShelf.Core.Data;

public static class LocalProfiles
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameShelf");
    private static string Marker => Path.Combine(Root, "active-profile.txt");
    public static string CurrentName => File.Exists(Marker) ? File.ReadAllText(Marker).Trim() : "Default";
    public static string CurrentPath => PathFor(CurrentName);
    public static string PathFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 42 || name.Trim() != name ||
            name.Any(c => !char.IsLetterOrDigit(c) && c != ' ' && c != '-' && c != '_'))
            throw new ArgumentException("Use up to 42 letters, numbers, spaces, hyphens or underscores.");
        return name.Equals("Default", StringComparison.OrdinalIgnoreCase) ? Root : Path.Combine(Root, "profiles", name);
    }
    public static IEnumerable<string> List()
    {
        yield return "Default";
        string parent = Path.Combine(Root, "profiles");
        if (Directory.Exists(parent))
            foreach (var dir in Directory.EnumerateDirectories(parent).OrderBy(p => p))
            {
                string name = Path.GetFileName(dir);
                if (!name.Contains('.')) yield return name;
            }
    }
    public static void Select(string name)
    {
        Directory.CreateDirectory(PathFor(name));
        File.WriteAllText(Marker + ".tmp", name);
        File.Move(Marker + ".tmp", Marker, true);
    }
}
