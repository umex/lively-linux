using lively.Core.Tray;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>The tray menu's entries and dbusmenu layout, and the menu handler's events, without a bus.</summary>
public sealed class TrayMenuTests : IDisposable
{
    private static readonly TrayMenuState Playing = new(Paused: false, HasWallpapers: true);

    // Never connected: the handler's methods are called directly.
    private readonly DBusConnection connection = new("unix:path=/nonexistent/lively-tests");
    private readonly FakeTrayActions actions = new() { State = Playing };
    private readonly TrayMenuHandler handler;

    public TrayMenuTests()
    {
        handler = new TrayMenuHandler(connection, "/MenuBar", actions);
    }

    public void Dispose() => connection.Dispose();

    /// <summary>A layout child: the variant of a <c>(ia{sv}av)</c> node.</summary>
    internal static (int Id, Dictionary<string, VariantValue> Properties, VariantValue[] Children) Node(VariantValue node)
    {
        Assert.Equal(VariantValueType.Struct, node.Type);
        return (node.GetItem(0).GetInt32(), node.GetItem(1).GetDictionary<string, VariantValue>(), node.GetItem(2).GetArray<VariantValue>());
    }

    internal static string? Label(Dictionary<string, VariantValue> properties) =>
        properties.TryGetValue("label", out var v) ? v.GetString() : null;

    [Fact]
    public void Items_AreOpenPauseCloseAllSeparatorQuit()
    {
        var items = TrayMenu.Items(Playing);

        Assert.Equal([1, 2, 3, 4, 5], items.Select(i => i.Id));
        Assert.Equal(["Open Lively", "Pause wallpapers", "Close all wallpapers", "", "Quit"], items.Select(i => i.Label));
        Assert.Equal([false, false, false, true, false], items.Select(i => i.IsSeparator));
        Assert.All(items, i => Assert.True(i.Enabled));
    }

    [Fact]
    public void Items_Paused_OfferResume()
    {
        var pause = TrayMenu.Items(Playing with { Paused = true }).Single(i => i.Id == TrayMenu.PauseId);

        Assert.Equal("Resume wallpapers", pause.Label);
        Assert.Equal("media-playback-start", pause.IconName);
        Assert.Equal("media-playback-pause", TrayMenu.Items(Playing).Single(i => i.Id == TrayMenu.PauseId).IconName);
    }

    [Fact]
    public void Items_WithoutWallpapers_DisableCloseAllOnly()
    {
        var items = TrayMenu.Items(new TrayMenuState(Paused: false, HasWallpapers: false));

        Assert.Equal([TrayMenu.CloseAllId], items.Where(i => !i.Enabled).Select(i => i.Id));
    }

    [Fact]
    public void Properties_OfEntriesAndSeparator()
    {
        var items = TrayMenu.Items(Playing with { HasWallpapers = false });

        var open = items[0].Properties();
        Assert.Equal(["enabled", "label"], open.Keys.Order());
        Assert.Equal("Open Lively", open["label"].GetString());
        Assert.True(open["enabled"].GetBool());

        var closeAll = items[2].Properties();
        Assert.False(closeAll["enabled"].GetBool());
        Assert.Equal("window-close", closeAll["icon-name"].GetString());

        var separator = items[3].Properties();
        Assert.Equal(["type"], separator.Keys);
        Assert.Equal("separator", separator["type"].GetString());
    }

    [Fact]
    public void Layout_WholeTree()
    {
        var (id, properties, children) = TrayMenu.Layout(Playing, TrayMenu.RootId, -1, []);

        Assert.Equal(0, id);
        Assert.Equal("submenu", properties["children-display"].GetString());
        var nodes = children.Select(Node).ToList();
        Assert.Equal([1, 2, 3, 4, 5], nodes.Select(n => n.Id));
        Assert.Equal(["Open Lively", "Pause wallpapers", "Close all wallpapers", null, "Quit"], nodes.Select(n => Label(n.Properties)));
        Assert.All(nodes, n => Assert.Empty(n.Children));
        Assert.Equal("separator", nodes[3].Properties["type"].GetString());
    }

    [Fact]
    public void Layout_DepthZero_HasNoChildren_DepthOne_HasTheEntries()
    {
        Assert.Empty(TrayMenu.Layout(Playing, TrayMenu.RootId, 0, []).Children);
        Assert.Equal(5, TrayMenu.Layout(Playing, TrayMenu.RootId, 1, []).Children.Length);
    }

    [Fact]
    public void Layout_PropertyNames_FilterEveryNode()
    {
        var (_, properties, children) = TrayMenu.Layout(Playing, TrayMenu.RootId, -1, ["label"]);

        Assert.Empty(properties);
        var nodes = children.Select(Node).ToList();
        Assert.All(nodes.Where(n => n.Id != TrayMenu.SeparatorId), n => Assert.Equal(["label"], n.Properties.Keys));
        Assert.Empty(nodes.Single(n => n.Id == TrayMenu.SeparatorId).Properties);
    }

    [Fact]
    public void Layout_OfAnEntry_IsThatEntry()
    {
        var (id, properties, children) = TrayMenu.Layout(Playing with { Paused = true }, TrayMenu.PauseId, -1, []);

        Assert.Equal(TrayMenu.PauseId, id);
        Assert.Equal("Resume wallpapers", Label(properties));
        Assert.Empty(children);
    }

    [Fact]
    public void Layout_UnknownId_Throws()
    {
        Assert.Throws<ArgumentException>(() => TrayMenu.Layout(Playing, 6, -1, []));
        Assert.Throws<ArgumentException>(() => TrayMenu.Layout(Playing, -1, -1, []));
    }

    [Fact]
    public void Changes_OnlyTheEntriesThatDiffer()
    {
        Assert.Empty(TrayMenu.Changes(Playing, Playing));

        var paused = TrayMenu.Changes(Playing, Playing with { Paused = true });
        Assert.Equal([TrayMenu.PauseId], paused.Select(c => c.Id));
        Assert.Equal("Resume wallpapers", Label(paused[0].Properties));
        Assert.True(paused[0].Properties.ContainsKey("icon-name"));

        var closed = TrayMenu.Changes(Playing, Playing with { HasWallpapers = false });
        Assert.Equal([TrayMenu.CloseAllId], closed.Select(c => c.Id));
        Assert.False(closed[0].Properties["enabled"].GetBool());
    }

    [Fact]
    public void ToolTip_SaysWhetherTheWallpapersPlay()
    {
        Assert.Equal("Wallpapers playing", StatusNotifierItemHandler.ToolTipText(Playing));
        Assert.Equal("Wallpapers paused", StatusNotifierItemHandler.ToolTipText(Playing with { Paused = true }));
        Assert.Equal("No wallpaper set", StatusNotifierItemHandler.ToolTipText(new TrayMenuState(false, false)));
    }

    [Fact]
    public void ToolTip_SaysWhyTheWallpapersArePausedAutomatically_UnlessTheUserPausedThem()
    {
        Assert.Null(StatusNotifierItemHandler.AutoPauseText([]));
        Assert.Equal("on battery", StatusNotifierItemHandler.AutoPauseText(["battery"]));
        Assert.Equal("power saver", StatusNotifierItemHandler.AutoPauseText(["power-saver"]));
        var both = StatusNotifierItemHandler.AutoPauseText(["battery", "power-saver"]);
        Assert.Equal("on battery, power saver", both);
        Assert.Equal("on battery, fullscreen", StatusNotifierItemHandler.AutoPauseText(["battery", "fullscreen"]));

        Assert.Equal("Paused: on battery, power saver", StatusNotifierItemHandler.ToolTipText(Playing with { AutoPaused = both }));
        Assert.Equal("Wallpapers paused", StatusNotifierItemHandler.ToolTipText(Playing with { Paused = true, AutoPaused = both }));
        // The menu's pause entry stays the user's.
        Assert.Empty(TrayMenu.Changes(Playing, Playing with { AutoPaused = both }));
    }

    [Fact]
    public async Task Handler_GetLayout_FollowsTheState()
    {
        var (revision, layout) = await handler.GetLayoutAsync(TrayMenu.RootId, -1, []);
        Assert.Equal(TrayMenuHandler.LayoutRevision, revision);
        Assert.Equal("Pause wallpapers", Label(Node(layout.Item3[1]).Properties));

        actions.State = Playing with { Paused = true };
        (_, layout) = await handler.GetLayoutAsync(TrayMenu.RootId, -1, []);
        Assert.Equal("Resume wallpapers", Label(Node(layout.Item3[1]).Properties));
    }

    [Theory]
    [InlineData(TrayMenu.OpenId, false, "open")]
    [InlineData(TrayMenu.PauseId, false, "pause")]
    [InlineData(TrayMenu.PauseId, true, "resume")]
    [InlineData(TrayMenu.CloseAllId, false, "close-all")]
    public async Task Handler_Clicked_RunsTheEntrysAction(int id, bool paused, string expected)
    {
        actions.State = Playing with { Paused = paused };

        await handler.EventAsync(id, "clicked", VariantValue.Int32(0), 0);

        Assert.Equal([expected], actions.Calls);
    }

    [Fact]
    public async Task Handler_ClickedQuit_ReturnsWithoutWaitingForTheQuit()
    {
        // A quit that does not finish: run inside the call, it would hold the reply back.
        using var quitGate = new ManualResetEventSlim(false);
        actions.QuitGate = quitGate;

        await handler.EventAsync(TrayMenu.QuitId, "clicked", VariantValue.Int32(0), 0).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Wait.UntilAsync(() => actions.Calls.Contains("quit"), "quit");
        quitGate.Set();
        Assert.Equal(["quit"], actions.Calls);
    }

    [Fact]
    public async Task Handler_OtherEventsAndTheSeparator_DoNothing()
    {
        await handler.EventAsync(TrayMenu.OpenId, "hovered", VariantValue.Int32(0), 0);
        await handler.EventAsync(TrayMenu.RootId, "opened", VariantValue.Int32(0), 0);
        await handler.EventAsync(TrayMenu.SeparatorId, "clicked", VariantValue.Int32(0), 0);

        Assert.Empty(actions.Calls);
    }

    [Fact]
    public async Task Handler_UnknownIds_AreErrors()
    {
        await Assert.ThrowsAsync<ArgumentException>(async () => await handler.EventAsync(9, "clicked", VariantValue.Int32(0), 0));
        await Assert.ThrowsAsync<ArgumentException>(async () => await handler.AboutToShowAsync(9));
        await Assert.ThrowsAsync<ArgumentException>(async () => await handler.GetPropertyAsync(9, "label"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await handler.GetPropertyAsync(TrayMenu.SeparatorId, "label"));

        var errors = await handler.EventGroupAsync([(TrayMenu.CloseAllId, "clicked", VariantValue.Int32(0), 0u), (9, "clicked", VariantValue.Int32(0), 0u)]);
        Assert.Equal([9], errors);
        Assert.Equal(["close-all"], actions.Calls);

        var (updates, idErrors) = await handler.AboutToShowGroupAsync([TrayMenu.RootId, 7]);
        Assert.Empty(updates);
        Assert.Equal([7], idErrors);
    }

    [Fact]
    public async Task Handler_Properties()
    {
        Assert.Equal("Quit", (await handler.GetPropertyAsync(TrayMenu.QuitId, "label")).GetString());
        Assert.False(await handler.AboutToShowAsync(TrayMenu.RootId));

        var group = await handler.GetGroupPropertiesAsync([TrayMenu.OpenId, 42, TrayMenu.SeparatorId], ["label", "type"]);
        Assert.Equal([TrayMenu.OpenId, TrayMenu.SeparatorId], group.Select(g => g.Item1));
        Assert.Equal(["label"], group[0].Item2.Keys);
        Assert.Equal(["type"], group[1].Item2.Keys);

        var all = await handler.GetGroupPropertiesAsync([], ["label"]);
        Assert.Equal([0, 1, 2, 3, 4, 5], all.Select(g => g.Item1));
        Assert.Equal("Quit", all[5].Item2["label"].GetString());

        Assert.Equal(3u, handler.Version);
        Assert.Equal("ltr", handler.TextDirection);
        Assert.Equal("normal", handler.Status);
    }
}
