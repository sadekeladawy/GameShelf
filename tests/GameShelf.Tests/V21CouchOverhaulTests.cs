using GameShelf.App.ViewModels;
using GameShelf.Core.Models;
using Xunit;

namespace GameShelf.Tests;

public sealed class V21CouchOverhaulTests
{
    [Fact]
    public async Task CouchModeViewModel_SupportsXQuickActions_EmbeddedWiki_YTimeRoulette_AndUpDownNav()
    {
        var g1 = new GameCardViewModel(new Game
        {
            Id = "g1",
            Title = "Hollow Knight",
            ReleaseYear = 2017,
            IsInstalled = true,
            IsFavorite = false,
            TotalPlaytimeSeconds = 72000,
            CompletionStatus = CompletionStatus.PlayingNow
        });
        g1.UpdateStoryProgress(new GameMeta { GameId = "g1", Genres = ["Metroidvania", "Action", "Indie"] });

        var g2 = new GameCardViewModel(new Game
        {
            Id = "g2",
            Title = "Balatro",
            ReleaseYear = 2024,
            IsInstalled = true,
            IsFavorite = true,
            CompletionStatus = CompletionStatus.UpNext,
            PlayQueueOrder = 1
        });

        Assert.Contains("2017", g1.CouchMetadataLine);
        Assert.Contains("Metroidvania, Action", g1.CouchMetadataLine);

        bool wikiToggledInDb = false;
        CompletionStatus? savedStatus = null;
        var callbacks = new CouchModeHostCallbacks
        {
            LoadWikiAsync = _ => Task.FromResult<GameWikiBundle?>(new GameWikiBundle
            {
                GameId = "g1",
                MarkdownNotes = "# Charms\n- Unbreakable Strength",
                Checklist =
                [
                    new GameWikiChecklistItem { Id = "chk1", GameId = "g1", Text = "Defeat Radiance", IsCompleted = false }
                ]
            }),
            ToggleWikiChecklistAsync = (_, id, done) =>
            {
                if (id == "chk1" && done) wikiToggledInDb = true;
                return Task.CompletedTask;
            },
            TakeSaveSnapshotAsync = _ => Task.FromResult("Save Vault snapshot created!"),
            SetCompletionStatusAsync = (_, st) =>
            {
                savedStatus = st;
                return Task.CompletedTask;
            },
            SpinRoulette = (_, _, list) => list.First(g => g.Id == "g2")
        };

        var vm = new CouchModeViewModel();
        vm.Load([g1, g2], new ControllerBatteryInfo(true, 0, ControllerBatteryLevel.Medium, "65%"), callbacks);

        // 1. Default prompts include Play, Actions (X), Pick for Me (Y), Category (LB/RB), Exit (B)
        Assert.Contains(vm.ActivePrompts, p => p.Glyph == "X" && p.Label == "Actions");
        Assert.Contains(vm.ActivePrompts, p => p.Glyph == "Y" && p.Label == "Pick for Me");
        Assert.Equal(0.65, vm.BatteryFraction, 2);

        // 2. D-Pad Up moves focus to Top Bar; Right switches tab; Down returns to rail
        vm.HandleGamepadAction(GamepadAction.Up);
        Assert.True(vm.IsTopBarFocused);
        vm.HandleGamepadAction(GamepadAction.Right);
        Assert.Equal(CouchCategoryTab.PlayingNow, vm.ActiveTab);
        vm.HandleGamepadAction(GamepadAction.Down);
        Assert.False(vm.IsTopBarFocused);

        // Switch back to All so both games are visible, and focus Hollow Knight (g1)
        vm.HandleGamepadAction(GamepadAction.PrevTabLB);
        Assert.Equal(CouchCategoryTab.All, vm.ActiveTab);
        Assert.True(vm.FocusGameById("g1"));
        Assert.Equal("g1", vm.SelectedGame?.Id);

        // 3. X opens Quick Actions Drawer, adapts bottom prompts, navigates Up/Down
        vm.HandleGamepadAction(GamepadAction.DetailsOrFavoriteX);
        Assert.True(vm.IsQuickActionsOpen);
        Assert.Equal(5, vm.QuickActions.Count);
        Assert.DoesNotContain(vm.ActivePrompts, p => p.Glyph == "Y");

        // Move down to Cycle Completion Status (index 4) and execute
        await vm.ExecuteQuickActionAsync(vm.QuickActions.First(a => a.Id == CouchQuickActionId.CycleCompletionStatus));
        Assert.Equal(CompletionStatus.UpNext, savedStatus);

        // Execute Take Save Vault Snapshot
        await vm.ExecuteQuickActionAsync(vm.QuickActions.First(a => a.Id == CouchQuickActionId.TakeSaveSnapshot));
        Assert.Contains("snapshot created", vm.DrawerFeedbackText, StringComparison.OrdinalIgnoreCase);

        // 4. Open Embedded Wiki & Checklist Drawer, toggle checklist item with gamepad ConfirmA
        await vm.OpenWikiDrawerForSelectedAsync();
        Assert.True(vm.IsWikiDrawerOpen);
        Assert.Single(vm.WikiChecklistItems);
        Assert.Equal("0 / 1 done", vm.WikiChecklistSummaryText);

        await vm.ToggleWikiChecklistItemAsync(null);
        Assert.True(wikiToggledInDb);
        Assert.Equal("1 / 1 done", vm.WikiChecklistSummaryText);

        // Back B steps back from Wiki to Quick Actions, second B closes drawer
        vm.HandleGamepadAction(GamepadAction.BackB);
        Assert.True(vm.IsQuickActionsOpen);
        vm.HandleGamepadAction(GamepadAction.BackB);
        Assert.Equal(CouchOverlayMode.None, vm.OverlayMode);

        // 5. Y opens Couch "I Have Time" & Roulette Overlay, Spin focuses Balatro (g2)
        vm.HandleGamepadAction(GamepadAction.SearchOrFitY);
        Assert.True(vm.IsTimePickerOpen);
        Assert.True(vm.HasTimeSuggestions);

        vm.SpinCouchRoulette();
        Assert.Equal(CouchOverlayMode.None, vm.OverlayMode);
        Assert.Equal("g2", vm.SelectedGame?.Id);

        // 6. Clear tears down every reference cleanly
        vm.Clear();
        Assert.Empty(vm.Games);
        Assert.Empty(vm.QuickActions);
        Assert.Empty(vm.WikiChecklistItems);
        Assert.Empty(vm.TimeSuggestions);
    }
}
