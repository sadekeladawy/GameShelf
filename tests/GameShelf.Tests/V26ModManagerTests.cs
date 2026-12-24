using System.IO;
using System.IO.Compression;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Xunit;

namespace GameShelf.Tests;

public sealed class V26ModManagerTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "GameShelf_mods_" + Guid.NewGuid().ToString("N"));
    private readonly string _gameDir;
    private readonly Game _game;
    private readonly AppPaths _paths;
    private ModManagerService _mods;

    public V26ModManagerTests()
    {
        _gameDir = Path.Combine(_temp, "Game");
        Directory.CreateDirectory(_gameDir);
        _game = new Game { Id = "g", Title = "Test", InstallDirectory = _gameDir };
        _paths = new AppPaths(Path.Combine(_temp, "AppData"));
        _mods = new ModManagerService(_paths);
        Put("data/original.txt", "original");
    }

    public void Dispose() { try { Directory.Delete(_temp, true); } catch (IOException) { } }

    [Fact]
    public async Task TurningOnBacksUpOriginals_AndTurningOffRestoresEverything()
    {
        var before = Snapshot();
        var id = await Add("Pack", ("data/original.txt", "modded"), ("data/new/extra.txt", "extra"));
        Assert.Equal(before, Snapshot()); // Adding alone never touches the game.

        Ok(await _mods.EnableAsync(_game, id));
        Assert.Equal("modded", Get("data/original.txt"));
        Assert.Equal("extra", Get("data/new/extra.txt"));
        Assert.Contains(Directory.GetFiles(_paths.ModsDirectory, "original.txt", SearchOption.AllDirectories), f => File.ReadAllText(f) == "original");

        Ok(await _mods.DisableAsync(_game, id));
        Assert.Equal(before, Snapshot());
        Assert.False(Directory.Exists(Path.Combine(_gameDir, "data", "new")));

        Ok(await _mods.EnableAsync(_game, id));
        Ok(await _mods.RemoveAsync(_game, id));
        Assert.Equal(before, Snapshot());
        Assert.Empty(await _mods.GetModsAsync(_game));
    }

    [Fact]
    public async Task FailureHalfWay_PutsEveryFileBack()
    {
        Put("data/second.txt", "second");
        var before = Snapshot();
        var id = await Add("Pack", ("data/original.txt", "x"), ("data/second.txt", "y"));
        int calls = 0;
        _mods.BeforeDeploy = _ => { if (++calls == 2) throw new IOException("disk problem"); };

        var result = await _mods.EnableAsync(_game, id);

        Assert.False(result.Success);
        Assert.Contains("put back", result.Message);
        Assert.Equal(before, Snapshot());
        Assert.Equal(ModState.Disabled, (await _mods.GetModsAsync(_game)).Single().State);
    }

    [Fact]
    public async Task CrashHalfWay_IsUndoneAfterRestart()
    {
        Put("data/second.txt", "second");
        var before = Snapshot();
        var id = await Add("Pack", ("data/original.txt", "x"), ("data/second.txt", "y"));
        int calls = 0;
        // An exception type the service does not handle stands in for the process dying mid-copy.
        _mods.BeforeDeploy = _ => { if (++calls == 2) throw new InvalidOperationException("crash"); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => _mods.EnableAsync(_game, id));
        Assert.Equal("x", Get("data/original.txt"));

        _mods = new ModManagerService(_paths);
        Assert.Equal(ModState.Enabling, (await _mods.GetModsAsync(_game)).Single().State);
        Assert.False((await _mods.EnableAsync(_game, id)).Success);
        Ok(await _mods.DisableAsync(_game, id));
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public async Task ModsThatChangeTheSameFile_CannotBothBeOn()
    {
        var first = await Add("First", ("data/original.txt", "1"));
        var second = await Add("Second", ("DATA/ORIGINAL.TXT", "2"));
        Ok(await _mods.EnableAsync(_game, first));
        var result = await _mods.EnableAsync(_game, second);
        Assert.False(result.Success);
        Assert.Contains("First", result.Message);
        Assert.Equal("1", Get("data/original.txt"));
    }

    [Fact]
    public async Task FileChangedByAGameUpdate_IsLeftAlone_AndBackupKept()
    {
        var id = await Add("Pack", ("data/original.txt", "modded"));
        Ok(await _mods.EnableAsync(_game, id));
        Put("data/original.txt", "patched by update");
        var result = await _mods.DisableAsync(_game, id);
        Ok(result);
        Assert.Contains("1 file changed", result.Message);
        Assert.Equal("patched by update", Get("data/original.txt"));
        Ok(await _mods.RemoveAsync(_game, id));
        Assert.Contains(Directory.GetFiles(_paths.ModsDirectory, "original.txt", SearchOption.AllDirectories), f => File.ReadAllText(f) == "original");
    }

    [Fact]
    public async Task EditedModConfig_KeepsItsEditsForNextTime()
    {
        var id = await Add("Pack", ("data/mod.cfg", "default"));
        Ok(await _mods.EnableAsync(_game, id));
        Put("data/mod.cfg", "my settings");
        Ok(await _mods.DisableAsync(_game, id));
        Assert.False(File.Exists(Path.Combine(_gameDir, "data", "mod.cfg")));
        Ok(await _mods.EnableAsync(_game, id));
        Assert.Equal("my settings", Get("data/mod.cfg"));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("data/../../evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("data\\..\\..\\evil.txt")]
    [InlineData("data/file.txt:stream")]
    [InlineData("data/NUL.txt")]
    public async Task ArchivePathsThatEscape_AreRefused(string path)
    {
        var before = Snapshot();
        var result = await _mods.AddAsync(_game, Zip("evil", ("data/ok.txt", "ok"), (path, "evil")));
        Assert.False(result.Success);
        Assert.Empty(await _mods.GetModsAsync(_game));
        Assert.Equal(before, Snapshot());
        Assert.Empty(Directory.GetFiles(_temp, "evil.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task LinkedFolderInsideTheGame_IsNeverWrittenThrough()
    {
        var outside = Path.Combine(_temp, "Outside");
        Directory.CreateDirectory(outside);
        // A junction needs no administrator rights, unlike a symbolic link.
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(_gameDir, "linked")}\" \"{outside}\"") { CreateNoWindow = true })!)
            await p.WaitForExitAsync();
        Assert.True(Directory.Exists(Path.Combine(_gameDir, "linked")));
        var id = await Add("Pack", ("linked/file.txt", "x"));
        Assert.False((await _mods.EnableAsync(_game, id)).Success);
        Assert.Empty(Directory.GetFiles(outside));
        Directory.Delete(Path.Combine(_gameDir, "linked"));
    }

    [Fact]
    public async Task SharedOrMissingInstallFolders_AreRefused()
    {
        var zip = Zip("m", ("a.txt", "a"));
        foreach (var folder in new[] { @"C:\", Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Combine(_temp, "missing"), "" })
            Assert.False((await _mods.AddAsync(new Game { Id = "x", InstallDirectory = folder }, zip)).Success, folder);
        Assert.False((await _mods.AddAsync(_game, Path.Combine(_temp, "mod.7z"))).Success);
        Assert.False((await _mods.AddAsync(_game, _gameDir)).Success);
        Assert.False((await _mods.AddAsync(_game, zip, _temp)).Success); // Target outside the game.
    }

    [Fact]
    public async Task FoldersCanBeAdded_AndSourceIsLeftAlone()
    {
        var source = Path.Combine(_temp, "My Mod");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "plugin.dll"), "dll");
        Directory.CreateDirectory(Path.Combine(_gameDir, "Mods"));
        Ok(await _mods.AddAsync(_game, source));
        var mod = (await _mods.GetModsAsync(_game)).Single();
        Assert.Equal(("My Mod", "Mods"), (mod.Name, mod.TargetFolder));
        Ok(await _mods.EnableAsync(_game, mod.Id));
        Assert.Equal("dll", Get("Mods/plugin.dll"));
        Assert.Empty(_mods.FindExistingMods(_game)); // Managed files are not listed twice.
        Put("Mods/by-hand.dll", "x");
        Assert.Equal("by-hand.dll", Assert.Single(_mods.FindExistingMods(_game)).Name);
        Assert.True(File.Exists(Path.Combine(source, "plugin.dll")));
    }

    [Fact]
    public void TargetIsWorkedOutFromTheModsLayout()
    {
        Assert.Equal(("", ""), ModManagerService.SuggestTarget(_gameDir, ["data/a.txt"]));
        Assert.Equal(("", "Cool Mod 1.2/"), ModManagerService.SuggestTarget(_gameDir, ["Cool Mod 1.2/data/a.txt", "Cool Mod 1.2/readme.txt"]));
        Assert.Equal(("", ""), ModManagerService.SuggestTarget(_gameDir, ["BepInEx/core/x.dll", "winhttp.dll"]));
        Directory.CreateDirectory(Path.Combine(_gameDir, "Shooter", "Content", "Paks"));
        Assert.Equal(("Shooter/Content/Paks/~mods", ""), ModManagerService.SuggestTarget(_gameDir, ["skin_P.pak"]));
        Directory.CreateDirectory(Path.Combine(_gameDir, "BepInEx", "plugins"));
        Assert.Equal(("BepInEx/plugins", ""), ModManagerService.SuggestTarget(_gameDir, ["Plugin.dll"]));
    }

    [Fact]
    public async Task DamagedModList_StopsInsteadOfBeingOverwritten()
    {
        await Add("Pack", ("data/original.txt", "x"));
        var manifest = Directory.GetFiles(_paths.ModsDirectory, "mods.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(manifest, "{ broken");
        await Assert.ThrowsAsync<InvalidDataException>(() => _mods.GetModsAsync(_game));
        Assert.False((await _mods.AddAsync(_game, Zip("b", ("a.txt", "a")))).Success);
        Assert.Equal("{ broken", File.ReadAllText(manifest));
    }

    private static void Ok(ModResult result) => Assert.True(result.Success, result.Message);

    private async Task<string> Add(string name, params (string, string)[] files)
    {
        Ok(await _mods.AddAsync(_game, Zip(name, files), ""));
        return (await _mods.GetModsAsync(_game)).Single(m => m.Name == name).Id;
    }

    private string Zip(string name, params (string Path, string Text)[] files)
    {
        var path = Path.Combine(_temp, name + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(file.Path).Open());
            writer.Write(file.Text);
        }
        return path;
    }

    private void Put(string path, string text)
    {
        var full = Path.Combine(_gameDir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Get(string path) => File.ReadAllText(Path.Combine(_gameDir, path));

    private string Snapshot() => string.Join("\n", Directory.GetFiles(_gameDir, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(f => f + "=" + File.ReadAllText(f)));
}
