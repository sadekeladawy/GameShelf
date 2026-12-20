using System.IO;
using GameShelf.App.Controls;
using GameShelf.App.ViewModels;
using GameShelf.Core.Data;
using GameShelf.Core.Models;
using GameShelf.Core.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameShelf.Tests;

public sealed class V21WikiAndWelcomeBackTests
{
    [Fact]
    public async Task GameWikiService_FullCrud_UrlValidation_ImageCleanup_AndWelcomeBackLogic()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "GameShelf_V21_Wiki_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var paths = new AppPaths(tempDir);
            var repo = new SqliteGameRepository(paths);
            await repo.InitializeAsync();

            var game = new Game
            {
                Id = "g-witcher",
                Title = "The Witcher 3",
                Platform = GamePlatform.Steam,
                InstallDirectory = tempDir,
                ExecutablePath = Path.Combine(tempDir, "witcher3.exe"),
                LastPlayedUtc = new DateTime(2026, 11, 1, 18, 0, 0, DateTimeKind.Utc)
            };
            await repo.UpsertGameAsync(game);

            var wikiService = new GameWikiService(repo, paths);

            // 1. Notes CRUD
            await wikiService.SaveNotesAsync(game.Id, "# Alchemy\n- **Swallow** heals over time\n- Press `Alt` to dodge");
            var bundle = await wikiService.LoadWikiAsync(game.Id);
            Assert.True(bundle.HasMarkdownNotes);
            Assert.Contains("Swallow", bundle.MarkdownNotes);

            // 2. Checklist Add, Reorder, Toggle, Delete
            var c1 = await wikiService.AddChecklistItemAsync(game.Id, "Craft Mastercrafted Ursine Armor");
            var c2 = await wikiService.AddChecklistItemAsync(game.Id, "Finish Gwent: High Stakes");
            await wikiService.MoveChecklistItemAsync(game.Id, c2.Id, -1);
            await wikiService.ToggleChecklistItemAsync(c1.Id, true);

            bundle = await wikiService.LoadWikiAsync(game.Id);
            Assert.Equal(2, bundle.TotalChecklistCount);
            Assert.Equal(1, bundle.CompletedChecklistCount);
            Assert.Equal(c2.Id, bundle.Checklist[0].Id); // Reordered to top!
            Assert.True(bundle.Checklist[1].IsCompleted);

            // 3. URL Safety Validation (rejects file://, javascript:, local paths; accepts http/https & bare domain)
            Assert.False(wikiService.TryValidateWebUrl("file:///C:/Windows/System32/calc.exe", out _, out _));
            Assert.False(wikiService.TryValidateWebUrl("javascript:alert(1)", out _, out _));
            Assert.False(wikiService.TryValidateWebUrl(@"C:\Games\readme.txt", out _, out _));
            Assert.True(wikiService.TryValidateWebUrl("https://witcher3map.com/v/", out var safeHttps, out _));
            Assert.Equal("https://witcher3map.com/v/", safeHttps);
            Assert.True(wikiService.TryValidateWebUrl("witcher.fandom.com/wiki/Gwent", out var autoHttps, out _));
            Assert.StartsWith("https://", autoHttps);

            var link = await wikiService.AddLinkAsync(game.Id, "Velen Map", "https://witcher3map.com/v/", "Map");
            Assert.Equal("Map", link.Category);

            // 4. Reference Image Import (file & clipboard PNG bytes) + Disk Cleanup on Delete
            var srcPng = Path.Combine(tempDir, "src_map.png");
            await File.WriteAllBytesAsync(srcPng, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
            var img1 = await wikiService.ImportImageFromFileAsync(game.Id, srcPng, "Velen Fast Travel");
            var img2 = await wikiService.ImportImageFromPngBytesAsync(game.Id, new byte[] { 0x89, 0x50, 0x4E, 0x47 }, "Controls");

            Assert.True(File.Exists(img1.FilePath));
            Assert.True(File.Exists(img2.FilePath));
            Assert.StartsWith(paths.WikiImagesDirectory, img1.FilePath, StringComparison.OrdinalIgnoreCase);

            await wikiService.DeleteImageAsync(img1.Id);
            Assert.False(File.Exists(img1.FilePath));
            Assert.True(File.Exists(srcPng)); // Original external source file untouched!

            // 5. Welcome Back threshold & content rules
            var settings = new AppSettings { EnableWelcomeBackCard = true, WelcomeBackDaysThreshold = 14 };
            var note = new GameNote { GameId = game.Id, NoteText = "About to sail to Skellige" };
            var uncheckedItems = bundle.Checklist.Where(i => !i.IsCompleted).ToList();

            // 10 days later -> below threshold (14) -> null
            var tooSoon = wikiService.BuildWelcomeBackSummary(
                game, note, uncheckedItems, true, settings,
                nowUtc: new DateTime(2026, 11, 11, 18, 0, 0, DateTimeKind.Utc));
            Assert.Null(tooSoon);

            // 20 days later -> triggers with warm headline, note & unchecked items
            var welcome = wikiService.BuildWelcomeBackSummary(
                game, note, uncheckedItems, true, settings,
                nowUtc: new DateTime(2026, 11, 21, 18, 0, 0, DateTimeKind.Utc));
            Assert.NotNull(welcome);
            Assert.Equal("Welcome back after 20 days", welcome!.Headline);
            Assert.Equal("About to sail to Skellige", welcome.LatestNoteText);
            Assert.Single(welcome.TopUncheckedItems);

            // Disabled in settings -> null
            settings.EnableWelcomeBackCard = false;
            Assert.Null(wikiService.BuildWelcomeBackSummary(
                game, note, uncheckedItems, true, settings,
                nowUtc: new DateTime(2026, 11, 21, 18, 0, 0, DateTimeKind.Utc)));

            // 6. Lightweight Markdown Tokenizer handles bold, italic, and `code` keybinds
            var tokens = SimpleMarkdownHelper.ParseInlineTokens("Press `Alt` to **dodge** *fast*");
            Assert.Contains(tokens, t => t.Kind == "code" && t.Text == "Alt");
            Assert.Contains(tokens, t => t.Kind == "bold" && t.Text == "dodge");
            Assert.Contains(tokens, t => t.Kind == "italic" && t.Text == "fast");

            // 7. Reusable GameWikiPanelViewModel loads and clears cleanly for Deep Tray Hibernation
            var panelVm = new GameWikiPanelViewModel(wikiService);
            await panelVm.LoadForGameAsync(game.Id, game.Title);
            Assert.Equal(2, panelVm.Checklist.Count);
            Assert.Single(panelVm.Links);
            Assert.Single(panelVm.Images);
            Assert.Equal("1 / 2 done", panelVm.ChecklistProgressBadge);

            panelVm.Clear();
            Assert.Empty(panelVm.Checklist);
            Assert.Empty(panelVm.Links);
            Assert.Empty(panelVm.Images);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
