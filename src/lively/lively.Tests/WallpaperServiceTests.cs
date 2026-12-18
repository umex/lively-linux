using System.Collections.Concurrent;
using lively.Core;
using lively.Core.Desktop;
using lively.Core.Display;
using lively.Core.Display.Wayland;
using lively.Core.Library;
using lively.Core.Settings;
using lively.Core.Wallpapers;
using lively.Models;
using lively.Models.Message;
using lively.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using WallpaperType = lively.Common.WallpaperType;

namespace lively.Tests;

public sealed class WallpaperServiceTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0;DP-2:1920x1080@1920,0");
    private readonly FakeWallpaperPlayerFactory factory = new();
    private readonly ConcurrentQueue<(string Display, string? Folder)> changed = new();
    private readonly ConcurrentQueue<(string Display, Exception Error)> errors = new();
    private readonly string rain;
    private readonly string waves;

    public WallpaperServiceTests()
    {
        rain = WallpaperFixture.Create(tmp, "rain", "Rain");
        waves = WallpaperFixture.Create(tmp, "waves", "Waves");
    }

    public void Dispose()
    {
        displays.Dispose();
        tmp.Dispose();
    }

    private WallpaperService CreateService(MemoryLayoutStore store, ISettingsService? settings = null, IDisplayManager? displayManager = null)
    {
        var service = new WallpaperService(displayManager ?? displays, factory, store, settings);
        service.WallpaperChanged += (_, e) => changed.Enqueue((e.DisplayId, e.FolderPath));
        service.WallpaperError += (_, e) => errors.Enqueue((e.DisplayId, e.Error));
        return service;
    }

    private static LibraryModel Model(string folder) => LibraryScanner.ScanFolder(folder)!;

    private DisplayMonitor Display(string id) => displays.FindById(id)!;

    private static IEnumerable<(string, string?)> Running(WallpaperService s) =>
        s.Wallpapers.Select(p => (p.Screen.Id, (string?)p.Model.LivelyInfoFolderPath)).OrderBy(x => x.Item1);

    [Fact]
    public async Task Set_StartsPlayerSavesLayoutAndRaises()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);

        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));

        var player = Assert.Single(factory.Created);
        Assert.True(player.IsLoaded);
        Assert.Equal([("DP-1", rain)], Running(service));
        Assert.Equal([("DP-1", rain)], store.Stored);
        Assert.Equal([("DP-1", (string?)rain)], changed);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Set_ReplacesTheWallpaperOnTheSameDisplay()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(rain), Display("DP-2"));

        await service.SetWallpaperAsync(Model(waves), Display("DP-1"));

        var old = factory.Created[0];
        Assert.Equal(1, old.CloseCalls);
        Assert.True(old.IsDisposed);
        Assert.Equal([("DP-1", waves), ("DP-2", rain)], Running(service));
        Assert.Equal([("DP-1", waves), ("DP-2", rain)], store.Stored.OrderBy(x => x.DisplayId));
        Assert.Equal([("DP-1", (string?)rain), ("DP-2", rain), ("DP-1", waves)], changed);
    }

    [Fact]
    public async Task Set_Failure_RaisesErrorRethrowsAndKeepsLayout()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        factory.Configure = p => p.OnShow = _ => throw new WallpaperPlayerException("boom");

        await Assert.ThrowsAsync<WallpaperPlayerException>(() => service.SetWallpaperAsync(Model(waves), Display("DP-1")));

        Assert.Empty(service.Wallpapers);
        Assert.True(factory.Created[1].IsDisposed);
        Assert.Equal([("DP-1", rain)], store.Stored);
        Assert.Equal([("DP-1", (string?)rain), ("DP-1", null)], changed);
        var error = Assert.Single(errors);
        Assert.Equal("DP-1", error.Display);
        Assert.Equal("boom", error.Error.Message);
    }

    [Fact]
    public async Task Set_FactoryError_IsReported()
    {
        var service = CreateService(new MemoryLayoutStore());
        factory.CreateError = new WallpaperPlayerException("no player");

        await Assert.ThrowsAsync<WallpaperPlayerException>(() => service.SetWallpaperAsync(Model(rain), Display("DP-1")));

        Assert.Single(errors);
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Set_UnknownDisplay_Throws()
    {
        var service = CreateService(new MemoryLayoutStore());

        await Assert.ThrowsAsync<ArgumentException>(() => service.SetWallpaperAsync(Model(rain), new DisplayMonitor { Id = "HDMI-A-9" }));

        Assert.Empty(factory.Created);
    }

    [Fact]
    public async Task Set_FolderDeletedAfterTheModelWasRead_ThrowsNotFoundAndChangesNothing()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(waves), Display("DP-1"));
        var model = Model(rain);
        Directory.Delete(rain, recursive: true);

        var e = await Assert.ThrowsAsync<WallpaperNotFoundException>(() => service.SetWallpaperAsync(model, Display("DP-1")));

        Assert.Contains("has no LivelyInfo.json any more", e.Message);
        Assert.Equal([("DP-1", (string?)waves)], Running(service));
        Assert.Equal([("DP-1", waves)], store.Stored);
        Assert.Single(factory.Created);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Set_Cancelled_DoesNotReportAnError()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        factory.Configure = p => p.OnShow = ct => Task.Delay(Timeout.Infinite, ct);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SetWallpaperAsync(Model(rain), Display("DP-1"), cts.Token));

        Assert.Empty(service.Wallpapers);
        Assert.Empty(errors);
        Assert.Empty(store.Stored);
    }

    [Fact]
    public async Task ConcurrentSets_OnOneDisplay_LeaveOnePlayer()
    {
        var service = CreateService(new MemoryLayoutStore());
        factory.Configure = p => p.OnShow = _ => Task.Delay(50);

        await Task.WhenAll(
            service.SetWallpaperAsync(Model(rain), Display("DP-1")),
            service.SetWallpaperAsync(Model(waves), Display("DP-1")),
            service.SetWallpaperAsync(Model(rain), Display("DP-1")));

        Assert.Single(service.Wallpapers);
        Assert.Equal(3, factory.Created.Count);
        Assert.Equal(2, factory.Created.Count(p => p.IsDisposed));
    }

    [Fact]
    public async Task Close_RemovesLayoutEntryAndRaisesNull()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        await service.CloseWallpaperAsync("DP-1");
        await service.CloseWallpaperAsync("DP-9"); // nothing there: no-op

        Assert.Equal([("DP-2", waves)], Running(service));
        Assert.Equal([("DP-2", waves)], store.Stored);
        Assert.Equal(("DP-1", (string?)null), changed.Last());
        Assert.True(factory.Created[0].IsDisposed);
    }

    [Fact]
    public async Task CloseAll_ClearsLayout()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        await service.CloseAllWallpapersAsync();

        Assert.Empty(service.Wallpapers);
        Assert.Empty(store.Stored);
        Assert.Equal([("DP-1", (string?)null), ("DP-2", null)], changed.Skip(2).OrderBy(x => x.Display));
        Assert.All(factory.Created, p => Assert.Equal(1, p.CloseCalls));
    }

    [Fact]
    public async Task Restore_StartsPresentDisplaysAndKeepsTheRest()
    {
        var store = new MemoryLayoutStore(
            new WallpaperLayoutModel("DP-1", rain),
            new WallpaperLayoutModel("DP-2", tmp.Combine("deleted-wallpaper")),
            new WallpaperLayoutModel("HDMI-A-1", waves));
        var service = CreateService(store);

        await service.RestoreWallpaperAsync();
        await service.RestoreWallpaperAsync(); // already running: nothing new

        Assert.Equal([("DP-1", rain)], Running(service));
        Assert.Single(factory.Created);
        Assert.Equal(0, store.SaveCount);
        Assert.Equal(3, service.Layout.Count);
    }

    [Fact]
    public async Task Restore_FailedPlayer_KeepsLayoutEntry()
    {
        var store = new MemoryLayoutStore(new WallpaperLayoutModel("DP-1", rain), new WallpaperLayoutModel("DP-2", waves));
        var service = CreateService(store);
        factory.Configure = p => { if (p.Screen.Id == "DP-1") p.OnShow = _ => throw new WallpaperPlayerException("boom"); };

        await service.RestoreWallpaperAsync();

        Assert.Equal([("DP-2", waves)], Running(service));
        Assert.Equal("DP-1", Assert.Single(errors).Display);
        Assert.Equal([("DP-1", rain), ("DP-2", waves)], store.Stored);
    }

    [Fact]
    public async Task UnexpectedExit_RemovesPlayerKeepsLayoutAndReports()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));

        factory.Created[0].SimulateExit();

        await Wait.UntilAsync(() => service.Wallpapers.Count == 0 && !errors.IsEmpty, "exit handled");
        Assert.Equal([("DP-1", (string?)rain), ("DP-1", null)], changed);
        Assert.IsType<WallpaperPlayerException>(Assert.Single(errors).Error);
        Assert.Equal([("DP-1", rain)], store.Stored);
        Assert.True(factory.Created[0].IsDisposed);
    }

    [Fact]
    public async Task DisplayRemovedAndBack_ClosesThenRestores()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        displays.SetDisplays(FakeDisplayManager.Parse("DP-1:1920x1080@0,0"));
        await Wait.UntilAsync(() => service.Wallpapers.Count == 1, "DP-2 wallpaper closed");

        Assert.Equal([("DP-1", rain)], Running(service));
        Assert.Equal([("DP-1", rain), ("DP-2", waves)], store.Stored.OrderBy(x => x.DisplayId));
        Assert.Equal(("DP-2", (string?)null), changed.Last());
        Assert.Empty(errors);

        displays.SetDisplays(FakeDisplayManager.Parse("DP-1:1920x1080@0,0;DP-2:1920x1080@1920,0"));
        await Wait.UntilAsync(() => service.Wallpapers.Count == 2, "DP-2 wallpaper restored");

        Assert.Equal([("DP-1", rain), ("DP-2", waves)], Running(service));
        Assert.Equal(3, factory.Created.Count);
    }

    [Fact]
    public async Task SetSpan_ClosesPerDisplayWallpapersAndForgetsThem()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        // Only the id counts: the service spans the displays connected now.
        await service.SetWallpaperAsync(Model(web), new DisplayMonitor { Id = DisplayMonitor.SpanId });

        var player = Assert.Single(service.Wallpapers);
        var span = Assert.IsType<SpanDisplay>(player.Screen);
        Assert.Equal((DisplayMonitor.SpanId, 0, 0, 3840, 1080), (span.Id, span.X, span.Y, span.Width, span.Height));
        Assert.Equal(["DP-1", "DP-2"], span.Displays.Select(x => x.Id));
        Assert.Equal([(DisplayMonitor.SpanId, web)], Running(service));
        Assert.Equal([(DisplayMonitor.SpanId, web)], store.Stored);
        Assert.Equal([("DP-1", (string?)rain), ("DP-2", waves), ("DP-1", null), ("DP-2", null), (DisplayMonitor.SpanId, web)], changed);
        Assert.All(factory.Created.Take(2), p => Assert.Equal((1, true), (p.CloseCalls, p.IsDisposed)));
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SetSpan_ReplacesTheSpanWallpaper()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        var url = WallpaperFixture.Create(tmp, "url", "Url", WallpaperType.url);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));

        await service.SetWallpaperAsync(Model(url), SpanDisplay.From(displays.Displays));

        Assert.Equal([(DisplayMonitor.SpanId, url)], Running(service));
        Assert.Equal([(DisplayMonitor.SpanId, url)], store.Stored);
        Assert.Equal([(DisplayMonitor.SpanId, (string?)web), (DisplayMonitor.SpanId, url)], changed);
        Assert.True(factory.Created[0].IsDisposed);
    }

    [Fact]
    public async Task SetPerDisplay_ClosesSpan()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));

        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));

        Assert.Equal([("DP-1", rain)], Running(service));
        Assert.Equal([("DP-1", rain)], store.Stored);
        Assert.Equal([(DisplayMonitor.SpanId, (string?)web), (DisplayMonitor.SpanId, null), ("DP-1", rain)], changed);
        Assert.True(factory.Created[0].IsDisposed);
    }

    [Fact]
    public async Task SetSpan_Failure_ForgetsThePerDisplayWallpapersAndReports()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        factory.Configure = p => p.OnShow = _ => throw new WallpaperPlayerException("boom");

        await Assert.ThrowsAsync<WallpaperPlayerException>(() => service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays)));

        Assert.Empty(service.Wallpapers);
        Assert.Empty(store.Stored);
        Assert.Equal([("DP-1", (string?)rain), ("DP-1", null)], changed);
        Assert.Equal(DisplayMonitor.SpanId, Assert.Single(errors).Display);
    }

    [Fact]
    public async Task SetSpan_NonWeb_IsRefusedBeforeClosingAnything()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        var saves = store.SaveCount;

        var e = await Assert.ThrowsAsync<WallpaperNotSupportedException>(
            () => service.SetWallpaperAsync(Model(rain), SpanDisplay.From(displays.Displays)));

        Assert.Equal(WallpaperPlayerFactory.CannotSpanMessage(Model(rain)), e.Message);
        var player = Assert.Single(factory.Created);
        Assert.Equal((0, false), (player.CloseCalls, player.IsDisposed));
        Assert.Equal([("DP-1", rain)], Running(service));
        Assert.Equal([("DP-1", rain)], store.Stored);
        Assert.Equal(saves, store.SaveCount);
        Assert.Equal([("DP-1", (string?)rain)], changed);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SetSpan_NoDisplays_Throws()
    {
        var service = CreateService(new MemoryLayoutStore());
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        displays.SetDisplays([]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.SetWallpaperAsync(Model(web), new DisplayMonitor { Id = DisplayMonitor.SpanId }));

        Assert.Empty(factory.Created);
    }

    [Fact]
    public async Task CloseSpan_RemovesEntryAndRaisesNull()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));

        await service.CloseWallpaperAsync(DisplayMonitor.SpanId);

        Assert.Empty(service.Wallpapers);
        Assert.Empty(store.Stored);
        Assert.Equal((DisplayMonitor.SpanId, (string?)null), changed.Last());
        Assert.True(factory.Created[0].IsDisposed);
    }

    [Fact]
    public async Task Restore_SpanEntry_StartsOnTheUnion()
    {
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        var store = new MemoryLayoutStore(new WallpaperLayoutModel(DisplayMonitor.SpanId, web));
        var service = CreateService(store);

        await service.RestoreWallpaperAsync();
        await service.RestoreWallpaperAsync(); // already running: nothing new

        var player = Assert.Single(factory.Created);
        var span = Assert.IsType<SpanDisplay>(player.Screen);
        Assert.Equal((3840, 1080), (span.Width, span.Height));
        Assert.Equal([(DisplayMonitor.SpanId, web)], Running(service));
        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public async Task Restore_SpanEntry_NoDisplays_IsKeptForLater()
    {
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        var store = new MemoryLayoutStore(new WallpaperLayoutModel(DisplayMonitor.SpanId, web));
        var service = CreateService(store);
        displays.SetDisplays([]);

        await service.RestoreWallpaperAsync();

        Assert.Empty(factory.Created);
        Assert.Equal([(DisplayMonitor.SpanId, web)], store.Stored);
        Assert.Single(service.Layout);
    }

    [Fact]
    public async Task DisplaysChanged_RestartsSpan()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));

        displays.SetDisplays(FakeDisplayManager.Parse("DP-1:1920x1080@0,0"));
        await Wait.UntilAsync(() => changed.Count == 3, "span wallpaper restarted");

        Assert.Equal((1, true), (factory.Created[0].CloseCalls, factory.Created[0].IsDisposed));
        var span = Assert.IsType<SpanDisplay>(Assert.Single(service.Wallpapers).Screen);
        Assert.Equal((1920, 1080), (span.Width, span.Height));
        Assert.Equal([(DisplayMonitor.SpanId, (string?)web), (DisplayMonitor.SpanId, null), (DisplayMonitor.SpanId, web)], changed);
        Assert.Equal([(DisplayMonitor.SpanId, web)], store.Stored);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task DisplaysChanged_AllGone_ClosesSpanAndKeepsLayout()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));

        displays.SetDisplays([]);
        await Wait.UntilAsync(() => changed.Count == 2, "span wallpaper closed");

        Assert.Empty(service.Wallpapers);
        Assert.Single(factory.Created);
        Assert.Equal([(DisplayMonitor.SpanId, web)], store.Stored);
        Assert.Equal((DisplayMonitor.SpanId, (string?)null), changed.Last());

        displays.SetDisplays(FakeDisplayManager.Parse("DP-2:2560x1440@0,0"));
        await Wait.UntilAsync(() => changed.Count == 3, "span wallpaper restored");

        var screen = Assert.Single(service.Wallpapers).Screen;
        Assert.Equal((2560, 1440), (screen.Width, screen.Height));
    }

    [Fact]
    public async Task DisplaysChanged_SpanUnchanged_KeepsThePlayer()
    {
        using var manager = new NotifyingDisplayManager(displays);
        var store = new MemoryLayoutStore();
        var service = new WallpaperService(manager, factory, store);
        service.WallpaperChanged += (_, e) => changed.Enqueue((e.DisplayId, e.FolderPath));
        var web = WallpaperFixture.Create(tmp, "web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));

        manager.RaiseDisplaysChanged();
        // The change is handled on the thread pool under the service's lock; a call through that lock after a
        // pause runs once it has been handled.
        await Task.Delay(200);
        await service.RestoreWallpaperAsync();

        var player = Assert.Single(factory.Created);
        Assert.Equal(0, player.CloseCalls);
        Assert.Equal([(DisplayMonitor.SpanId, (string?)web)], changed);
    }

    [Fact]
    public async Task Shutdown_ClosesPlayersAndKeepsLayout()
    {
        var store = new MemoryLayoutStore();
        var service = CreateService(store);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));
        var saves = store.SaveCount;

        await service.ShutdownAsync();
        await service.ShutdownAsync();

        Assert.Empty(service.Wallpapers);
        Assert.All(factory.Created, p => Assert.True(p.IsDisposed));
        Assert.Equal(saves, store.SaveCount);
        Assert.Equal(2, store.Stored.Count);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.SetWallpaperAsync(Model(rain), Display("DP-1")));
    }

    [Fact]
    public async Task SetPaused_PausesAllPlayersAndRaisesOnce()
    {
        var service = CreateService(new MemoryLayoutStore());
        var raised = new ConcurrentQueue<bool>();
        service.PausedChanged += (_, paused) => raised.Enqueue(paused);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        await service.SetPausedAsync(true);
        await service.SetPausedAsync(true); // no change: nothing sent or raised

        Assert.True(service.IsPaused);
        Assert.Equal(2, factory.Created.Count);
        Assert.All(factory.Created, p => Assert.IsType<LivelySuspendCmd>(Assert.Single(p.Sent)));
        Assert.Equal([true], raised);

        await service.SetPausedAsync(false);

        Assert.False(service.IsPaused);
        Assert.All(factory.Created, p => Assert.IsType<LivelyResumeCmd>(p.Sent.Last()));
        Assert.Equal([true, false], raised);
    }

    [Fact]
    public async Task SetWallpaper_WhilePaused_NewPlayerIsPaused()
    {
        var service = CreateService(new MemoryLayoutStore());
        await service.SetPausedAsync(true);

        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));

        var player = Assert.Single(factory.Created);
        Assert.Equal(new PlaybackState(0, true), player.State);
        Assert.IsType<LivelySuspendCmd>(Assert.Single(player.Sent));
    }

    [Fact]
    public async Task AutoPauseReason_PausesThePlayers_WithoutTheUsersPause()
    {
        var service = CreateService(new MemoryLayoutStore());
        var paused = new ConcurrentQueue<bool>();
        service.PausedChanged += (_, p) => paused.Enqueue(p);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        await service.SetAutoPauseReasonsAsync(["battery"]);

        Assert.All(factory.Created, p => Assert.IsType<LivelySuspendCmd>(Assert.Single(p.Sent)));
        Assert.Equal(["battery"], service.AutoPauseReasons);
        Assert.False(service.IsPaused);
        Assert.Empty(paused);

        await service.SetAutoPauseReasonsAsync([]);

        Assert.All(factory.Created, p => Assert.IsType<LivelyResumeCmd>(p.Sent.Last()));
        Assert.Empty(service.AutoPauseReasons);
        Assert.Empty(paused);
    }

    [Fact]
    public async Task UserAndAutoPause_ResumeOnlyWhenBothAreOver()
    {
        var service = CreateService(new MemoryLayoutStore());
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        var player = factory.Created[0];

        await service.SetAutoPauseReasonsAsync(["power-saver"]);
        await service.SetPausedAsync(true);
        await service.SetAutoPauseReasonsAsync(["battery", "power-saver"]);
        await service.SetAutoPauseReasonsAsync([]);

        // Suspended once; the user's pause still holds.
        Assert.IsType<LivelySuspendCmd>(Assert.Single(player.SentSnapshot()));
        Assert.True(service.IsPaused);

        await service.SetPausedAsync(false);

        Assert.Equal([typeof(LivelySuspendCmd), typeof(LivelyResumeCmd)], player.SentSnapshot().Select(m => m.GetType()));

        // The other way round: the reason outlives the user's pause.
        await service.SetPausedAsync(true);
        await service.SetAutoPauseReasonsAsync(["battery"]);
        await service.SetPausedAsync(false);
        Assert.IsType<LivelySuspendCmd>(player.SentSnapshot().Last());
        Assert.Equal(3, player.SentSnapshot().Length);

        await service.SetAutoPauseReasonsAsync([]);
        Assert.IsType<LivelyResumeCmd>(player.SentSnapshot().Last());
        Assert.Equal(4, player.SentSnapshot().Length);
    }

    [Fact]
    public async Task SetWallpaper_WhileAutoPaused_NewPlayerIsPaused()
    {
        var service = CreateService(new MemoryLayoutStore());
        await service.SetAutoPauseReasonsAsync(["battery"]);

        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));

        var player = Assert.Single(factory.Created);
        Assert.Equal(new PlaybackState(0, true), player.State);
        Assert.IsType<LivelySuspendCmd>(Assert.Single(player.Sent));
    }

    [Fact]
    public async Task AutoPauseChanged_IsRaisedOnlyOnAChange_Sorted()
    {
        var service = CreateService(new MemoryLayoutStore());
        var raised = new ConcurrentQueue<string[]>();
        service.AutoPauseChanged += (_, reasons) => raised.Enqueue(reasons.ToArray());

        await service.SetAutoPauseReasonsAsync(["power-saver", "battery"]);
        await service.SetAutoPauseReasonsAsync(["battery", "power-saver", "battery"]); // the same set
        await service.SetAutoPauseReasonsAsync(["battery"]);
        await service.SetAutoPauseReasonsAsync([]);
        await service.SetAutoPauseReasonsAsync([]);

        Assert.Equal([["battery", "power-saver"], ["battery"], []], raised);
    }

    [Fact]
    public async Task SetVolume_AppliesToRunningAndNewPlayers()
    {
        var service = CreateService(new MemoryLayoutStore());
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        Assert.Equal(new PlaybackState(0, false), factory.LastState);

        await service.SetVolumeAsync(30);
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));

        Assert.Equal(30, service.Volume);
        Assert.Equal(30, Assert.IsType<LivelyVolumeCmd>(Assert.Single(factory.Created[0].Sent)).Volume);
        Assert.Equal(new PlaybackState(30, false), factory.Created[1].State);
        Assert.Empty(factory.Created[1].Sent);

        await service.SetVolumeAsync(150);

        Assert.Equal(100, service.Volume);
        Assert.All(factory.Created, p => Assert.Equal(100, Assert.IsType<LivelyVolumeCmd>(p.Sent.Last()).Volume));
    }

    [Fact]
    public async Task SettingsChange_UpdatesVolume()
    {
        var settings = new JsonSettingsService(tmp.Combine("config", "Settings.json"));
        settings.Replace(new SettingsModel { WallpaperVolume = 25 });
        var service = CreateService(new MemoryLayoutStore(), settings);
        Assert.Equal(25, service.Volume);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        var player = Assert.Single(factory.Created);
        Assert.Equal(new PlaybackState(25, false), player.State);

        settings.Replace(new SettingsModel { WallpaperVolume = 40 });

        await Wait.UntilAsync(() => service.Volume == 40, "volume from the settings");
        Assert.Equal(40, Assert.IsType<LivelyVolumeCmd>(Assert.Single(player.Sent)).Volume);

        await service.ShutdownAsync();
        settings.Replace(new SettingsModel { WallpaperVolume = 50 }); // unsubscribed: no effect, no error
        Assert.Equal(40, service.Volume);
    }

    [Fact]
    public async Task SettingsChanges_WhileAWallpaperLoads_EndAtTheLastVolume()
    {
        var settings = new JsonSettingsService(tmp.Combine("config", "Settings.json"));
        settings.Replace(new SettingsModel { WallpaperVolume = 50 });
        var service = CreateService(new MemoryLayoutStore(), settings);
        var release = new TaskCompletionSource();
        factory.Configure = p => p.OnShow = _ => release.Task;
        var loading = service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await Wait.UntilAsync(() => factory.Created.Count == 1, "player created");

        // The gate is held by the loading wallpaper: 30 waits, then 50 comes back while 30 is still waiting.
        settings.Replace(new SettingsModel { WallpaperVolume = 30 });
        settings.Replace(new SettingsModel { WallpaperVolume = 50 });
        release.SetResult();
        await loading;

        // Every queued change has run once a later call got the gate.
        await service.SetPausedAsync(false);
        Assert.Equal(50, service.Volume);
        Assert.DoesNotContain(factory.Created[0].SentSnapshot(), m => m is LivelyVolumeCmd { Volume: 30 });
    }

    [Fact]
    public async Task SetPausedAndVolume_AfterShutdown_Throw()
    {
        var service = CreateService(new MemoryLayoutStore());
        await service.ShutdownAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.SetPausedAsync(true));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.SetAutoPauseReasonsAsync(["battery"]));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.SetVolumeAsync(10));
    }

    [Fact]
    public async Task AddLivelyCore_WithFakeDisplays_ResolvesEverything()
    {
        // Async disposal: NowPlayingService is only IAsyncDisposable.
        await using var provider = new ServiceCollection()
            .AddLivelyCore(o =>
            {
                o.SettingsPath = tmp.Combine("config", "Settings.json");
                o.LayoutPath = tmp.Combine("config", "WallpaperLayout.json");
                o.PlayerLogDirectory = tmp.Combine("logs");
                o.WallpapersDirectory = tmp.Combine("library", "wallpapers");
                o.WallpaperDataDirectory = tmp.Combine("library", "saveData", "wpdata");
                o.FakeDisplays = "A:1280x720@0,0;B:1280x720@1280,0";
            })
            .BuildServiceProvider();

        var displayManager = provider.GetRequiredService<IDisplayManager>();
        Assert.IsType<FakeDisplayManager>(displayManager);
        Assert.Equal(["A", "B"], displayManager.Displays.Select(x => x.Id));
        Assert.IsType<WallpaperService>(provider.GetRequiredService<IWallpaperService>());
        Assert.IsType<WallpaperPlayerFactory>(provider.GetRequiredService<IWallpaperPlayerFactory>());
        Assert.Equal(tmp.Combine("library", "wallpapers"), provider.GetRequiredService<Core.Library.WebImporter>().WallpapersDirectory);
        Assert.Same(provider.GetRequiredService<WallpaperPropertiesService>(), provider.GetRequiredService<WallpaperPropertiesService>());
        var nowPlaying = provider.GetRequiredService<Core.NowPlaying.NowPlayingService>();
        Assert.Same(nowPlaying, provider.GetRequiredService<Core.NowPlaying.NowPlayingService>());
        Assert.False(nowPlaying.IsWatching);
        // Fake displays never use a real backend, whatever the session.
        var backend = Assert.IsType<NullDesktopBackend>(provider.GetRequiredService<IDesktopBackend>());
        Assert.False(backend.CanPlaceWallpapers);
        Assert.True(provider.GetRequiredService<ISettingsService>().Settings.IsFirstRun);
        Assert.Same(provider.GetRequiredService<CoreOptions>(), provider.GetRequiredService<CoreOptions>());

        // The service follows the registered settings.
        provider.GetRequiredService<ISettingsService>().Replace(new SettingsModel { WallpaperVolume = 70 });
        await Wait.UntilAsync(() => provider.GetRequiredService<IWallpaperService>().Volume == 70, "volume from the settings");
    }

    [Fact]
    public async Task EndToEnd_DummyPlayerThroughTheService()
    {
        var layoutPath = tmp.Combine("config", "WallpaperLayout.json");
        await using var provider = new ServiceCollection()
            .AddLivelyCore(o =>
            {
                o.SettingsPath = tmp.Combine("config", "Settings.json");
                o.LayoutPath = layoutPath;
                o.PlayerLogDirectory = tmp.Combine("logs");
                o.FakeDisplays = "DP-1:1920x1080@0,0";
            })
            .BuildServiceProvider();
        var service = provider.GetRequiredService<IWallpaperService>();

        await service.SetWallpaperAsync(Model(rain), provider.GetRequiredService<IDisplayManager>().PrimaryDisplay!);

        var player = Assert.Single(service.Wallpapers);
        Assert.True(player.IsLoaded);
        Assert.NotNull(player.Pid);
        var stored = Assert.Single(new JsonWallpaperLayoutStore(layoutPath).Load());
        Assert.Equal(("DP-1", rain), (stored.DisplayId, stored.LivelyInfoPath));

        await service.ShutdownAsync();

        Assert.True(player.IsExited);
        Assert.Single(new JsonWallpaperLayoutStore(layoutPath).Load());
        Assert.Contains("exiting: cmd_close", File.ReadAllText(tmp.Combine("logs", "player-dummy-DP-1.log")));
    }

    [Fact]
    public async Task UnexpectedExit_UnderTheSameCompositor_StaysStopped()
    {
        using var manager = new NotifyingDisplayManager(displays) { CompositorGeneration = 1 };
        var store = new MemoryLayoutStore();
        var service = CreateService(store, displayManager: manager);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));

        factory.Created[0].SimulateExit();

        await Wait.UntilAsync(() => service.ExitsHandled == 1, "exit handled");
        // The display manager was asked, as a gone compositor would only be noticed at its next poll.
        Assert.Equal(1, manager.Refreshes);
        Assert.Empty(service.Wallpapers);
        Assert.Single(factory.Created);
        Assert.Equal([("DP-1", rain)], store.Stored);
    }

    [Fact]
    public async Task UnexpectedExit_AfterTheCompositorRestarted_RestoresTheWallpapers()
    {
        using var manager = new NotifyingDisplayManager(displays) { CompositorGeneration = 1 };
        var service = CreateService(new MemoryLayoutStore(), displayManager: manager);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetWallpaperAsync(Model(waves), Display("DP-2"));
        // The refresh after the exit notices the restart. DisplaysChanged is not raised here: as when the display
        // manager raised it before these exits were handled, while the players were still listed.
        manager.OnRefresh = () => manager.CompositorGeneration = 2;

        factory.Created[0].SimulateExit();
        factory.Created[1].SimulateExit();

        await Wait.UntilAsync(() => service.ExitsHandled == 2, "exits handled");
        Assert.Equal([("DP-1", rain), ("DP-2", waves)], Running(service));
        Assert.Equal(4, factory.Created.Count);
        Assert.All(factory.Created.Skip(2), p => Assert.False(p.IsExited));
        Assert.Equal(2, errors.Count);

        // The new players started under the new compositor: a crash of theirs stays stopped. The two exits are handled
        // in either order, and so the new players are created: DP-1's is found by its display.
        factory.Created.Skip(2).Single(p => p.Screen.Id == "DP-1").SimulateExit();
        await Wait.UntilAsync(() => service.ExitsHandled == 3, "third exit handled");
        Assert.Equal([("DP-2", waves)], Running(service));
        Assert.Equal(4, factory.Created.Count);
    }

    [Fact]
    public async Task UnexpectedExit_AfterTheCompositorRestarted_RestoresPaused_WhileAutoPaused()
    {
        using var manager = new NotifyingDisplayManager(displays) { CompositorGeneration = 1 };
        var service = CreateService(new MemoryLayoutStore(), displayManager: manager);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        await service.SetAutoPauseReasonsAsync(["battery"]);
        manager.OnRefresh = () => manager.CompositorGeneration = 2;

        factory.Created[0].SimulateExit();

        await Wait.UntilAsync(() => service.ExitsHandled == 1, "exit handled");
        Assert.Equal(new PlaybackState(0, true), factory.Created[1].State);
    }

    [Fact]
    public async Task UnexpectedExit_WhileTheCompositorIsGone_IsRestoredWhenItIsBack()
    {
        var gone = false;
        var watch = new FakeCompositorWatch();
        using var manager = new WaylandDisplayManager(TimeSpan.FromHours(1),
            () => gone ? throw new WaylandUnavailableException("gone") : FakeDisplayManager.Parse("DP-1:1920x1080@0,0"), watch);
        var service = CreateService(new MemoryLayoutStore(), displayManager: manager);
        await service.SetWallpaperAsync(Model(rain), manager.FindById("DP-1")!);
        gone = true;
        watch.Gone = true;

        factory.Created[0].SimulateExit();

        await Wait.UntilAsync(() => service.ExitsHandled == 1, "exit handled");
        Assert.Empty(service.Wallpapers);
        Assert.Single(factory.Created);

        // Back, with the same displays: the next poll raises DisplaysChanged all the same.
        gone = false;
        watch.Gone = false;
        watch.Connections = 2;
        manager.Refresh();

        await Wait.UntilAsync(() => service.Wallpapers.Count == 1, "restored");
        Assert.Equal([("DP-1", rain)], Running(service));
        Assert.Equal(2, factory.Created.Count);
    }

    [Fact]
    public async Task CompositorRestart_NoticedByTheWatch_RestartsTheWallpapers_EvenWhenTheExitsComeLast()
    {
        var watch = new FakeCompositorWatch();
        using var manager = new WaylandDisplayManager(TimeSpan.FromHours(1),
            () => FakeDisplayManager.Parse("DP-1:1920x1080@0,0;DP-2:1920x1080@1920,0"), watch);
        var service = CreateService(new MemoryLayoutStore(), displayManager: manager);
        await service.SetWallpaperAsync(Model(rain), manager.FindById("DP-1")!);
        await service.SetWallpaperAsync(Model(waves), manager.FindById("DP-2")!);

        // KWin restarted between two polls: the watch's connection was closed and is made again. The old players exit only
        // afterwards, so the restore that DisplaysChanged queued most likely finds them still listed (a gated call after
        // it waits for it); the exits then restore them.
        watch.Connections = 2;
        manager.Refresh();
        Assert.Equal(1, manager.CompositorGeneration);
        await service.SetVolumeAsync(10);
        factory.Created[0].SimulateExit();
        factory.Created[1].SimulateExit();

        await Wait.UntilAsync(() => service.ExitsHandled == 2 && service.Wallpapers.Count == 2, "restored");
        Assert.Equal([("DP-1", rain), ("DP-2", waves)], Running(service));
        Assert.Equal(4, factory.Created.Count);
    }

    [Fact]
    public async Task UnexpectedExit_DuringShutdown_RestoresNothing()
    {
        using var manager = new NotifyingDisplayManager(displays) { CompositorGeneration = 1 };
        var service = CreateService(new MemoryLayoutStore(), displayManager: manager);
        await service.SetWallpaperAsync(Model(rain), Display("DP-1"));
        var shutdown = Task.CompletedTask;
        manager.OnRefresh = () =>
        {
            manager.CompositorGeneration = 2;
            shutdown = service.ShutdownAsync();
        };

        factory.Created[0].SimulateExit();

        await Wait.UntilAsync(() => service.ExitsHandled == 1, "exit handled");
        await shutdown;
        Assert.Empty(service.Wallpapers);
        Assert.Single(factory.Created);
    }

    /// <summary>A compositor watch whose connection count and reachability the test sets.</summary>
    private sealed class FakeCompositorWatch : ICompositorWatch
    {
        public volatile bool Gone;
        private long connections = 1;

        public long Connections
        {
            get => Interlocked.Read(ref connections);
            set => Interlocked.Exchange(ref connections, value);
        }

        public long Check() => Gone ? throw new WaylandUnavailableException("gone") : Connections;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Displays of another manager that can raise <see cref="IDisplayManager.DisplaysChanged"/> without a change, with a
    /// compositor generation the test sets (Refresh runs <see cref="OnRefresh"/>).
    /// </summary>
    private sealed class NotifyingDisplayManager(IDisplayManager inner) : IDisplayManager
    {
        private long generation;
        private int refreshes;

        public IReadOnlyList<DisplayMonitor> Displays => inner.Displays;

        public DisplayMonitor? PrimaryDisplay => inner.PrimaryDisplay;

        public long CompositorGeneration
        {
            get => Interlocked.Read(ref generation);
            set => Interlocked.Exchange(ref generation, value);
        }

        public Action? OnRefresh { get; set; }

        public int Refreshes => Volatile.Read(ref refreshes);

        public event EventHandler? DisplaysChanged;

        public DisplayMonitor? FindById(string id) => inner.FindById(id);

        public void Refresh()
        {
            Interlocked.Increment(ref refreshes);
            OnRefresh?.Invoke();
        }

        public void Start()
        {
        }

        public void RaiseDisplaysChanged() => DisplaysChanged?.Invoke(this, EventArgs.Empty);

        public void Dispose()
        {
        }
    }
}
