using System.IO.Compression;
using System.Text.Json;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;

namespace GameShelf.Core.Data;

// Transfers data rows into a fresh schema. Never attach or execute SQL from an archive.
public sealed class LibraryTransfer
{
    public sealed record Summary(int Version, int Games, int Snapshots, string[] Folders, string Origin);
    private static readonly string[] Tables = ["Games","collections","collection_games","play_sessions",
        "game_notes","game_meta","game_wiki","game_wiki_checklists","game_wiki_links","game_wiki_images",
        "game_screenshots","save_snapshots","Settings"];
    private static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
        {"CoverImagePath","BackgroundImagePath","IconImagePath","screenshot_path","file_path","zip_path"};
    private static readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase)
        {"InstallDirectory","ExecutablePath","WorkingDirectory","save_folder_path","theme_audio_path"};
    private static SqliteConnection Open(AppPaths paths)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public static Summary Export(AppPaths paths, string target, bool includeSaves)
    {
        if (File.Exists(target)) throw new IOException("Choose a new file name so an existing backup stays intact.");
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var db = Open(paths);
            using var tx = db.BeginTransaction(deferred: true);
            int games = 0, saves = 0;
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var media = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Summary summary;
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                foreach (string table in Tables)
                {
                    if (table == "save_snapshots" && !includeSaves) continue;
                    using var select = db.CreateCommand();
                    select.Transaction = tx;
                    select.CommandText = "SELECT * FROM " + table + (table == "Settings" ? " WHERE Key='LibraryPreferences'" : "");
                    using var r = select.ExecuteReader();
                    var rows = new List<Dictionary<string, object?>>();
                    while (r.Read())
                    {
                        var row = Enumerable.Range(0, r.FieldCount).ToDictionary(i => r.GetName(i), i => r.IsDBNull(i) ? null : r.GetValue(i));
                        if (table == "Games")
                        {
                            games++;
                            row["launch_ritual_json"] = null;
                            row["run_as_administrator"] = 0;
                            row["CandidateExecutablesJson"] = null;
                            if (row["InstallDirectory"] is string dir && dir.Length > 0) folders.Add(dir);
                        }
                        if (table == "save_snapshots")
                        {
                            var snap = new SaveSnapshot
                            {
                                ZipPath = (string)row["zip_path"]!,
                                FileCount = Convert.ToInt32(row["file_count"]),
                                ContentHash = (string)row["content_hash"]!,
                                SizeBytes = Convert.ToInt64(row["size_bytes"])
                            };
                            if (!SaveVaultService.Verify(snap)) continue;
                            saves++;
                        }
                        foreach (var field in row.Keys.Where(Media.Contains).ToArray())
                        {
                            if (row[field] is not string path || string.IsNullOrWhiteSpace(path)) continue;
                            if (!File.Exists(path))
                            {
                                if (table == "game_wiki_images" || table == "game_notes" || field == "zip_path")
                                    throw new IOException("Missing attached file. " + path);
                                if (table != "game_screenshots") row[field] = null;
                                continue;
                            }
                            if (!media.TryGetValue(path, out var file))
                            {
                                string ext = Path.GetExtension(path).ToLowerInvariant();
                                if (!AllowedExtension(ext)) throw new IOException("Unsupported attachment. " + path);
                                file = "assets/" + Guid.NewGuid().ToString("N") + ext;
                                zip.CreateEntryFromFile(path, file, CompressionLevel.Fastest);
                                media[path] = file;
                            }
                            row[field] = file;
                        }
                        rows.Add(row);
                    }
                    using var stream = zip.CreateEntry(table + ".json").Open();
                    JsonSerializer.Serialize(stream, rows);
                }
                summary = new(1, games, saves, folders.Order().ToArray(), paths.DataDirectory);
                using var info = zip.CreateEntry("summary.json").Open();
                JsonSerializer.Serialize(info, summary);
            }
            File.Move(tmp, target);
            return summary;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static bool AllowedExtension(string ext) =>
        ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".ico" or ".gif" or ".webp" or ".zip" or ".tiff" or ".avif";
    private static T Read<T>(ZipArchiveEntry? entry)
    {
        if (entry == null || entry.Length > 256L * 1024 * 1024) throw new InvalidDataException("Missing or oversized library data.");
        using var s = entry.Open();
        return JsonSerializer.Deserialize<T>(s) ?? throw new InvalidDataException("Empty library data.");
    }
    public static Summary Preview(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        var summary = Read<Summary>(zip.GetEntry("summary.json"));
        if (summary.Version != 1) throw new InvalidDataException("Unsupported transfer version.");
        return summary;
    }
    public static async Task ImportAsync(string file, string newDirectory, IReadOnlyDictionary<string, string> mapping)
    {
        if (Directory.Exists(newDirectory)) throw new IOException("Import requires a new profile name.");
        var temp = newDirectory + ".import-" + Guid.NewGuid().ToString("N");
        var paths = new AppPaths(temp);
        try
        {
            var summary = Preview(file);
            using var zip = ZipFile.OpenRead(file);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync().ConfigureAwait(false);
            using (var db = Open(paths))
            using (var tx = db.BeginTransaction())
            {
                var assets = new Dictionary<string, string>();
                long remaining = 32L * 1024 * 1024 * 1024;
                foreach (var table in Tables)
                {
                    var entry = zip.GetEntry(table + ".json");
                    if (table == "save_snapshots" && entry == null && summary.Snapshots == 0) continue;
                    var rows = Read<List<Dictionary<string, JsonElement>>>(entry);
                    if (table == "Games" && rows.Count != summary.Games || table == "save_snapshots" && rows.Count != summary.Snapshots)
                        throw new InvalidDataException("Transfer counts disagree.");
                    using var schema = db.CreateCommand();
                    schema.Transaction = tx;
                    schema.CommandText = "SELECT * FROM " + table + " LIMIT 0";
                    using var reader = schema.ExecuteReader();
                    var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToHashSet(StringComparer.Ordinal);
                    reader.Close();
                    foreach (var row in rows)
                    {
                        if (row.Keys.Any(k => !columns.Contains(k))) throw new InvalidDataException("Unknown library field.");
                        if (table == "Settings" && row["Key"].GetString() != "LibraryPreferences") continue;
                        var values = new Dictionary<string, object?>();
                        foreach (var (field, value) in row)
                        {
                            object? o = value.ValueKind switch
                            {
                                JsonValueKind.Null => null,
                                JsonValueKind.String => value.GetString(),
                                JsonValueKind.Number when value.TryGetInt64(out var n) => n,
                                JsonValueKind.Number => value.GetDouble(),
                                _ => throw new InvalidDataException("Unexpected database value.")
                            };
                            if (o is string path && Media.Contains(field))
                            {
                                if (!path.StartsWith("assets/"))
                                {
                                    if (table == "game_screenshots") { values[field] = path; continue; }
                                    throw new InvalidDataException("Invalid attachment.");
                                }
                                if (!assets.TryGetValue(path, out var output))
                                {
                                    var asset = zip.GetEntry(path) ?? throw new InvalidDataException("Missing attachment.");
                                    string ext = Path.GetExtension(path).ToLowerInvariant();
                                    if (!AllowedExtension(ext) || (remaining -= asset.Length) < 0 || asset.Length > 2200L * 1024 * 1024)
                                        throw new InvalidDataException("Attachment exceeds transfer limits.");
                                    var relative = Path.Combine(field == "zip_path" ? "save_vault" : "imported", Guid.NewGuid().ToString("N") + ext);
                                    var destination = Path.Combine(temp, relative);
                                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                                    asset.ExtractToFile(destination);
                                    output = Path.Combine(newDirectory, relative);
                                    assets.Add(path, output);
                                }
                                o = output;
                            }
                            else if (o is string p && Paths.Contains(field))
                            {
                                foreach (var (from, to) in mapping.OrderByDescending(m => m.Key.Length))
                                    if (p.StartsWith(from.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                                        || p.Equals(from, StringComparison.OrdinalIgnoreCase))
                                    {
                                        o = to.TrimEnd('\\') + p[from.TrimEnd('\\').Length..];
                                        break;
                                    }
                            }
                            values[field] = o;
                        }
                        if (table == "Games")
                        {
                            values["launch_ritual_json"] = null;
                            values["run_as_administrator"] = 0;
                            values["CandidateExecutablesJson"] = null;
                            values["NormalizedInstallDir"] = Utilities.PathNormalizer.NormalizeKey(values["InstallDirectory"] as string);
                            values["NormalizedExecutablePath"] = Utilities.PathNormalizer.NormalizeKey(values["ExecutablePath"] as string);
                            if (!Directory.Exists(values["InstallDirectory"] as string) && !File.Exists(values["ExecutablePath"] as string))
                            {
                                values["IsInstalled"] = 0;
                                values["NeedsAttention"] = 1;
                                values["AttentionReason"] = "Locate this installation on the new PC.";
                            }
                        }
                        if (table == "save_snapshots")
                        {
                            var snapshot = new SaveSnapshot
                            {
                                ZipPath = Path.Combine(temp, Path.GetRelativePath(newDirectory, (string)values["zip_path"]!)),
                                ContentHash = (string)values["content_hash"]!,
                                SizeBytes = Convert.ToInt64(values["size_bytes"]),
                                FileCount = Convert.ToInt32(values["file_count"])
                            };
                            if (!SaveVaultService.Verify(snapshot)) throw new InvalidDataException("Save verification failed.");
                        }
                        using var insert = db.CreateCommand();
                        insert.Transaction = tx;
                        insert.CommandText = "INSERT INTO " + table + " (" + string.Join(",", values.Keys.Select(k => "[" + k + "]")) + ") VALUES (" +
                            string.Join(",", values.Keys.Select(k => "$" + k)) + ")";
                        foreach (var (key, val) in values) insert.Parameters.AddWithValue("$" + key, val ?? DBNull.Value);
                        insert.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
            SqliteConnection.ClearAllPools();
            Directory.Move(temp, newDirectory);
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(temp, true);
            }
        }
    }
}
