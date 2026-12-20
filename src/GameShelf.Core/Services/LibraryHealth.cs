using GameShelf.Core.Models;
using GameShelf.Core.Discovery;
using GameShelf.Core.Interfaces;

namespace GameShelf.Core.Services;

public record LibraryIssue(string GameId, string Title, string Category, string Detail, int Tab);
public static class LibraryHealth
{
    public static string SteamUpdate(Game game)
    {
        if (game.Platform != GamePlatform.Steam || string.IsNullOrEmpty(game.PlatformGameId) || !game.PlatformGameId.All(char.IsAsciiDigit)) return "";
        try
        {
            var folder = Directory.GetParent(game.InstallDirectory)?.Parent;
            if (folder == null) return "";
            var manifest = Path.Combine(folder.FullName, $"appmanifest_{game.PlatformGameId}.acf");
            if (!File.Exists(manifest)) return "";
            var state = VdfParser.ParseFile(manifest)["AppState"];
            if (state == null) return "";
            long.TryParse(state.GetString("BytesToDownload"), out var total);
            long.TryParse(state.GetString("BytesDownloaded"), out var done);
            if (total > 0 && done >= 0 && done < total)
                return $"Steam download · {done / (double)total:P0}";
            if (long.TryParse(state.GetString("StateFlags"), out var flags) && (flags & 2) != 0) return "Steam update required";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException) { return "Steam status unavailable"; }
        return "";
    }
    public static async Task<List<LibraryIssue>> CheckAsync(IEnumerable<Game> games, IGameRepository repo)
    {
        var result = new List<LibraryIssue>();
        foreach (var group in games.GroupBy(g => g.Title.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            foreach (var g in group)
            {
                void Add(string category, string detail, int tab = 0) => result.Add(new(g.Id, g.Title, category, detail, tab));
                if (group.Count() > 1) Add("Multiple copies", g.EffectiveSource + " · " + g.InstallDirectory, 3);
                if (!g.IsInstalled || g.NeedsAttention || (!File.Exists(g.ExecutablePath) && string.IsNullOrWhiteSpace(g.LaunchUri)))
                    Add("Check installation", g.AttentionReason ?? g.InstallDirectory, 3);
                if (!File.Exists(g.CoverImagePath)) Add("Missing cover", "Choose or refresh artwork");
                var update = SteamUpdate(g);
                if (update.Length > 0) Add("Steam", update, 3);
                if (string.IsNullOrEmpty(g.SaveFolderPath)) continue;
                var last = (await repo.GetSaveSnapshotsForGameAsync(g.Id)).OrderByDescending(s => s.CreatedAtUtc).FirstOrDefault();
                if (!Directory.Exists(g.SaveFolderPath)) Add("Save folder missing", g.SaveFolderPath, 2);
                else if (last == null || !SaveVaultService.Verify(last)) Add("Backup needs verification", "Create a fresh snapshot", 2);
                else if (last.CreatedAtUtc < DateTime.UtcNow.AddDays(-30) || g.LastPlayedUtc > last.CreatedAtUtc)
                    Add("Older backup", last.CreatedAtUtc.ToLocalTime().ToString("g"), 2);
            }
        }
        return result;
    }
}
