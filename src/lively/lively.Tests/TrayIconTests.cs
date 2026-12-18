using System.Collections.Concurrent;
using lively.Core.Settings;
using lively.Core.Tray;
using lively.Ipc;
using lively.Models;
using lively.Tests.Fakes;
using lively.Tests.Fakes.Tray;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// The tray icon on the session bus against a fake StatusNotifierWatcher under a private name, read by a client the way
/// a system tray reads it. Each test has its own watcher name; the item names hold the test process's id.
/// </summary>
/// <remarks>
/// The tests of the ShowTrayIcon setting are skipped since Phase 6.5, which shows the icon whatever the setting says. They
/// still build, so they can come back with the setting.
/// </remarks>
public sealed class TrayIconTests : IAsyncLifetime
{
    private readonly string watcherName = "io.github.lively_linux.Test.W" + Guid.NewGuid().ToString("N");
    private readonly TempDirectory tmp = new();
    private readonly FakeWallpaperService wallpapers = new();
    private readonly FakeUiLauncher ui = new();
    private readonly List<DBusConnection> connections = [];
    private readonly List<FakeStatusNotifierWatcher> watchers = [];
    private JsonSettingsService settings = null!;
    private DBusConnection daemon = null!;
    private DBusConnection client = null!;
    private TrayIcon tray = null!;
    private int quitCalls;

    public async Task InitializeAsync()
    {
        settings = new JsonSettingsService(tmp.Combine("config", "Settings.json"));
        daemon = await ConnectAsync();
        client = await ConnectAsync();
    }

    public async Task DisposeAsync()
    {
        if (tray != null)
        {
            await tray.DisposeAsync();
        }
        foreach (var w in watchers)
        {
            await w.ReleaseAsync();
        }
        foreach (var c in connections)
        {
            c.Dispose();
        }
        tmp.Dispose();
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        connections.Add(connection);
        await connection.ConnectAsync();
        return connection;
    }

    /// <summary>A watcher on a connection of its own, like kded's.</summary>
    private async Task<FakeStatusNotifierWatcher> StartWatcherAsync()
    {
        var watcher = new FakeStatusNotifierWatcher(await ConnectAsync(), watcherName);
        watchers.Add(watcher);
        await watcher.StartAsync();
        return watcher;
    }

    private async Task StartTrayAsync(bool showTrayIcon = true)
    {
        if (!showTrayIcon)
        {
            settings.Replace(new SettingsModel { ShowTrayIcon = false });
        }
        tray = CreateTray();
        await tray.StartAsync(daemon);
        await tray.InitialUpdate;
    }

    private TrayIcon CreateTray() =>
        new(wallpapers, settings, ui, () => Interlocked.Increment(ref quitCalls), tmp.Combine("icons"), watcherName);

    private StatusNotifierItem Item(string name) => new(client, name, TrayIcon.ItemPath);

    private dbusmenu Menu(string name) => new(client, name, TrayIcon.MenuPath);

    private Task<bool> HasOwnerAsync(string name) => DBusActivation.NameHasOwnerAsync(client, name);

    [DBusFact]
    public async Task Start_RegistersAnOwnNameWithTheWatcher()
    {
        var watcher = await StartWatcherAsync();

        await StartTrayAsync();

        var name = tray.ItemName;
        Assert.NotNull(name);
        Assert.StartsWith($"org.kde.StatusNotifierItem-{Environment.ProcessId}-", name);
        var registration = Assert.Single(watcher.Registrations);
        Assert.Equal((daemon.UniqueName, name), registration);
        Assert.Equal([name + "/StatusNotifierItem"], watcher.Items);
    }

    [DBusFact]
    public async Task Start_DoesNotWaitForTheRegistration()
    {
        var watcher = await StartWatcherAsync();
        var hold = new TaskCompletionSource();
        watcher.Hold = hold.Task;
        tray = CreateTray();

        // A hung watcher would hold the registration for 5 s; the daemon's start goes on meanwhile.
        await tray.StartAsync(daemon).WaitAsync(TimeSpan.FromSeconds(2));

        await Wait.UntilAsync(() => watcher.Registrations.Count == 1, "registration sent");
        Assert.False(tray.InitialUpdate.IsCompleted);
        hold.SetResult();
        await tray.InitialUpdate;
        Assert.Equal([tray.ItemName + "/StatusNotifierItem"], watcher.Items);
    }

    [DBusFact]
    public async Task Item_HasThePropertiesATrayReads()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        wallpapers.Run("DP-1");
        var item = Item(tray.ItemName!);

        var p = await item.GetPropertiesAsync();

        Assert.Equal("ApplicationStatus", p.Category);
        Assert.Equal("io.github.lively_linux.Lively", p.Id);
        Assert.Equal("Lively Wallpaper", p.Title);
        Assert.Equal("Active", p.Status);
        Assert.Equal("io.github.lively_linux.Lively", p.IconName);
        Assert.Equal(tmp.Combine("icons"), p.IconThemePath);
        Assert.Equal("/MenuBar", p.Menu.ToString());
        Assert.False(p.ItemIsMenu);
        Assert.Empty(p.IconPixmap);
        Assert.Equal(("Lively Wallpaper", "Wallpapers playing"), (p.ToolTip.Item3, p.ToolTip.Item4));
    }

    [DBusFact]
    public async Task Menu_LayoutOverTheBus()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        var menu = Menu(tray.ItemName!);

        var (revision, (id, properties, children)) = await menu.GetLayoutAsync(0, -1, []);

        Assert.Equal(TrayMenuHandler.LayoutRevision, revision);
        Assert.Equal(0, id);
        Assert.Equal("submenu", properties["children-display"].GetString());
        var nodes = children.Select(TrayMenuTests.Node).ToList();
        Assert.Equal([1, 2, 3, 4, 5], nodes.Select(n => n.Id));
        Assert.Equal(["Open Lively", "Pause wallpapers", "Close all wallpapers", null, "Quit"], nodes.Select(n => TrayMenuTests.Label(n.Properties)));
        Assert.Equal("separator", nodes[3].Properties["type"].GetString());
        // No wallpaper runs.
        Assert.False(nodes[2].Properties["enabled"].GetBool());
        Assert.Equal(3u, await menu.GetVersionAsync());

        var (_, (_, _, labelsOnly)) = await menu.GetLayoutAsync(0, 1, ["label"]);
        Assert.All(labelsOnly.Select(TrayMenuTests.Node), n => Assert.DoesNotContain("enabled", n.Properties.Keys));
    }

    [DBusFact]
    public async Task WatcherStartingLater_GetsTheItem()
    {
        await StartTrayAsync();
        Assert.True(tray.IsShown);

        var watcher = await StartWatcherAsync();

        await Wait.UntilAsync(() => watcher.Items.Length == 1, "registration with the new watcher");
        Assert.Equal(tray.ItemName, Assert.Single(watcher.Registrations).Service);
    }

    [DBusFact]
    public async Task NewWatcherOwner_RegistersAgain()
    {
        var first = await StartWatcherAsync();
        await StartTrayAsync();
        Assert.Single(first.Registrations);

        // kded6 (the watcher's home in Plasma 6) restarted: the name goes and comes back on another connection.
        await first.ReleaseAsync();
        var second = await StartWatcherAsync();

        await Wait.UntilAsync(() => second.Items.Length == 1, "registration with the restarted watcher");
        Assert.Equal((daemon.UniqueName, tray.ItemName!), Assert.Single(second.Registrations));
        Assert.Single(first.Registrations);
    }

    [DBusFact]
    public async Task ShowTrayIconOff_StillShowsTheItem()
    {
        var watcher = await StartWatcherAsync();

        // Phase 6.5: the icon is shown whenever the daemon runs, whatever ShowTrayIcon says.
        await StartTrayAsync(showTrayIcon: false);

        Assert.True(tray.IsShown);
        Assert.Equal([tray.ItemName + "/StatusNotifierItem"], watcher.Items);
        Assert.Equal("Lively Wallpaper", await Item(tray.ItemName!).GetTitleAsync());
    }

    [DBusFact]
    public async Task SettingsChanged_DoesNotHideTheItem()
    {
        var watcher = await StartWatcherAsync();
        await StartTrayAsync();
        var shownAs = tray.ItemName!;

        settings.Replace(new SettingsModel { ShowTrayIcon = false });
        settings.Replace(new SettingsModel { ShowTrayIcon = true });

        // Nothing to wait for: a hide or a new show would be under way within this time.
        await Task.Delay(300);
        Assert.Equal(shownAs, tray.ItemName);
        Assert.True(await HasOwnerAsync(shownAs));
        Assert.Equal([shownAs + "/StatusNotifierItem"], watcher.Items);
        Assert.Equal([shownAs], watcher.Registrations.Select(r => r.Service));
    }

    [DBusFact(Skip = "ShowTrayIcon is not used since Phase 6.5")]
    public async Task Setting_HidesAndShowsTheItem()
    {
        var watcher = await StartWatcherAsync();
        await StartTrayAsync();
        var shownAs = tray.ItemName!;

        settings.Replace(new SettingsModel { ShowTrayIcon = false });

        await Wait.UntilAsync(() => !tray.IsShown, "hidden");
        Assert.False(await HasOwnerAsync(shownAs));
        // The watcher drops the item once its name has no owner, which is all a tray goes by.
        await Wait.UntilAsync(() => watcher.Items.Length == 0, "the watcher dropping the item");
        await Assert.ThrowsAnyAsync<DBusErrorReplyException>(() => Item(daemon.UniqueName!).GetIdAsync());

        settings.Replace(new SettingsModel { ShowTrayIcon = true });

        await Wait.UntilAsync(() => watcher.Items.Length == 1, "shown again");
        var again = tray.ItemName!;
        Assert.NotEqual(shownAs, again);
        Assert.Equal([shownAs, again], watcher.Registrations.Select(r => r.Service));
        Assert.Equal("Lively Wallpaper", await Item(again).GetTitleAsync());
    }

    [DBusFact(Skip = "ShowTrayIcon is not used since Phase 6.5")]
    public async Task HiddenAtStart_RegistersNothing_UntilTheSettingIsOn()
    {
        var watcher = await StartWatcherAsync();

        await StartTrayAsync(showTrayIcon: false);

        Assert.False(tray.IsShown);
        Assert.Null(tray.ItemName);
        Assert.Empty(watcher.Registrations);

        settings.Replace(new SettingsModel { ShowTrayIcon = true });
        await Wait.UntilAsync(() => watcher.Items.Length == 1, "shown once the setting is on");
    }

    [DBusFact]
    public async Task PausedChanged_RelabelsThePauseEntryAndTheToolTip()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        var menu = Menu(tray.ItemName!);
        var item = Item(tray.ItemName!);
        var updates = new ConcurrentQueue<(int Id, Dictionary<string, VariantValue> Properties)>();
        var toolTips = 0;
        using var a = await menu.WatchItemsPropertiesUpdatedAsync(u =>
        {
            foreach (var p in u.UpdatedProps)
            {
                updates.Enqueue(p);
            }
        }, emitOnCapturedContext: false);
        using var b = await item.WatchNewToolTipAsync(() => Interlocked.Increment(ref toolTips), emitOnCapturedContext: false);

        wallpapers.SetPaused(true);

        await Wait.UntilAsync(() => !updates.IsEmpty && Volatile.Read(ref toolTips) == 1, "ItemsPropertiesUpdated and NewToolTip");
        var (id, properties) = Assert.Single(updates);
        Assert.Equal(TrayMenu.PauseId, id);
        Assert.Equal("Resume wallpapers", TrayMenuTests.Label(properties));
        Assert.Equal("Resume wallpapers", (await menu.GetPropertyAsync(TrayMenu.PauseId, "label")).GetString());
        Assert.Equal("Wallpapers paused", (await item.GetToolTipAsync()).Item4);

        wallpapers.SetPaused(false);

        await Wait.UntilAsync(() => updates.Count == 2, "ItemsPropertiesUpdated after resuming");
        Assert.Equal("Pause wallpapers", TrayMenuTests.Label(updates.Last().Properties));
    }

    [DBusFact]
    public async Task AutoPauseChanged_UpdatesTheToolTip_TheUsersPauseComesFirst()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        var menu = Menu(tray.ItemName!);
        var item = Item(tray.ItemName!);
        var toolTips = 0;
        var updates = new ConcurrentQueue<(int Id, string? Label)>();
        using var a = await item.WatchNewToolTipAsync(() => Interlocked.Increment(ref toolTips), emitOnCapturedContext: false);
        using var b = await menu.WatchItemsPropertiesUpdatedAsync(u =>
        {
            foreach (var (id, properties) in u.UpdatedProps)
            {
                updates.Enqueue((id, TrayMenuTests.Label(properties)));
            }
        }, emitOnCapturedContext: false);
        // Each change is only queued, and a refresh sends what differs from what was sent last. Subscribed before the
        // wallpaper runs, so its refresh is seen and over before the steps under test.
        wallpapers.Run("DP-1");
        await WaitForToolTipAsync(1, "Wallpapers playing");
        await Wait.UntilAsync(() => updates.Contains((TrayMenu.CloseAllId, "Close all wallpapers")), "Close all enabled");

        await wallpapers.SetAutoPauseReasonsAsync(["battery", "power-saver"]);

        await WaitForToolTipAsync(2, "Paused: on battery, power saver");
        // The menu still offers the user's pause.
        Assert.Equal("Pause wallpapers", (await menu.GetPropertyAsync(TrayMenu.PauseId, "label")).GetString());

        wallpapers.SetPaused(true);
        await WaitForToolTipAsync(3, "Wallpapers paused");
        // The pause's refresh is over before the resume; else both could be read at once, with nothing to send.
        await Wait.UntilAsync(() => updates.Contains((TrayMenu.PauseId, "Resume wallpapers")), "the pause entry relabelled");

        // A reason that ends while the user's pause holds leaves the tooltip as it is.
        await wallpapers.SetAutoPauseReasonsAsync(["power-saver"]);
        wallpapers.SetPaused(false);
        await WaitForToolTipAsync(4, "Paused: power saver");
        await Wait.UntilAsync(() => updates.Contains((TrayMenu.PauseId, "Pause wallpapers")), "the pause entry relabelled back");

        await wallpapers.SetAutoPauseReasonsAsync([]);
        await WaitForToolTipAsync(5, "Wallpapers playing");
        // Only the running wallpaper, then the user's pause and resume changed the menu. Each refresh sends its menu
        // changes before its NewToolTip, so the last one's would be in by now.
        Assert.Equal(
            [(TrayMenu.CloseAllId, "Close all wallpapers"), (TrayMenu.PauseId, "Resume wallpapers"), (TrayMenu.PauseId, "Pause wallpapers")],
            updates);

        async Task WaitForToolTipAsync(int count, string text)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            string? last = null;
            while (Volatile.Read(ref toolTips) < count || (last = (await item.GetToolTipAsync()).Item4) != text)
            {
                if (DateTime.UtcNow > deadline)
                {
                    Assert.Fail($"Timed out: NewToolTip {count} with \"{text}\" ({Volatile.Read(ref toolTips)} sent, tooltip \"{last}\")");
                }
                await Task.Delay(20);
            }
        }
    }

    [DBusFact]
    public async Task WallpaperChanged_EnablesCloseAll()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        var menu = Menu(tray.ItemName!);
        var updates = new ConcurrentQueue<int>();
        using var _ = await menu.WatchItemsPropertiesUpdatedAsync(u =>
        {
            foreach (var p in u.UpdatedProps)
            {
                updates.Enqueue(p.Item1);
            }
        }, emitOnCapturedContext: false);

        wallpapers.Run("DP-1");

        await Wait.UntilAsync(() => updates.Contains(TrayMenu.CloseAllId), "Close all enabled");
        Assert.True((await menu.GetPropertyAsync(TrayMenu.CloseAllId, "enabled")).GetBool());
        Assert.DoesNotContain(TrayMenu.PauseId, updates);
    }

    [DBusFact]
    public async Task MenuClicks_OverTheBus_PauseCloseAllAndQuit()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        wallpapers.Run("DP-1");
        var menu = Menu(tray.ItemName!);

        await menu.EventAsync(TrayMenu.PauseId, "clicked", VariantValue.Int32(0), 0);
        await Wait.UntilAsync(() => wallpapers.IsPaused, "paused from the menu");
        await menu.EventAsync(TrayMenu.CloseAllId, "clicked", VariantValue.Int32(0), 0);
        await Wait.UntilAsync(() => wallpapers.CloseAllCalls == 1, "closed from the menu");
        await menu.EventAsync(TrayMenu.QuitId, "clicked", VariantValue.Int32(0), 0);
        await Wait.UntilAsync(() => Volatile.Read(ref quitCalls) == 1, "quit from the menu");

        Assert.Equal([true], wallpapers.SetPausedCalls);
        Assert.Empty(wallpapers.Wallpapers);
    }

    [DBusFact]
    public async Task Activate_OpensTheUi_WithTheTokenOnce()
    {
        await StartWatcherAsync();
        await StartTrayAsync();
        var item = Item(tray.ItemName!);

        await item.ProvideXdgActivationTokenAsync("token-1");
        await item.ActivateAsync(10, 20);
        await Wait.UntilAsync(() => ui.Opened.Count == 1, "Activate");
        await Menu(tray.ItemName!).EventAsync(TrayMenu.OpenId, "clicked", VariantValue.Int32(0), 0);
        await Wait.UntilAsync(() => ui.Opened.Count == 2, "Open Lively");

        Assert.Equal(["token-1", null], ui.Opened);
    }

    [DBusFact]
    public async Task TokenAndActivate_SentBackToBack_ActivateFindsTheToken()
    {
        // The item handler alone, with actions that are slow to store the token: run out of order, Activate would
        // find none.
        var actions = new FakeTrayActions { TokenDelay = TimeSpan.FromMilliseconds(100) };
        var handler = new StatusNotifierItemHandler(daemon, TrayIcon.ItemPath, TrayIcon.MenuPath, tmp.Path, actions);
        daemon.AddMethodHandler(handler);
        var item = Item(daemon.UniqueName!);

        // As Plasma does: the token, then Activate, without waiting for the first reply.
        var token = item.ProvideXdgActivationTokenAsync("token-1");
        var activate = item.ActivateAsync(0, 0);
        await Task.WhenAll(token, activate);

        await Wait.UntilAsync(() => actions.OpenedWithToken.Count == 1, "Activate");
        Assert.Equal(["token-1"], actions.OpenedWithToken);
    }

    [DBusFact]
    public async Task Dispose_ReleasesTheNameAndTheObjects()
    {
        var watcher = await StartWatcherAsync();
        await StartTrayAsync();
        var name = tray.ItemName!;

        await tray.DisposeAsync();

        Assert.False(await HasOwnerAsync(name));
        await Wait.UntilAsync(() => watcher.Items.Length == 0, "the watcher dropping the item");
        await Assert.ThrowsAnyAsync<DBusErrorReplyException>(() => Menu(daemon.UniqueName!).GetVersionAsync());
    }
}
