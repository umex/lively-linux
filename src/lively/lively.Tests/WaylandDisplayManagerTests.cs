using System.Net.Sockets;
using lively.Core.Display;
using lively.Core.Display.Wayland;
using lively.Models;
using Xunit.Abstractions;

namespace lively.Tests;

public class WaylandDisplayManagerTests(ITestOutputHelper output)
{
    [WaylandFact]
    public void Enumerate_ListsTheCompositorsOutputs()
    {
        var displays = WaylandOutputEnumerator.Enumerate();
        foreach (var d in displays)
        {
            output.WriteLine($"{d} [{d.Description}] {d.RefreshMilliHz} mHz transform {d.Transform}");
        }

        Assert.NotEmpty(displays);
        Assert.All(displays, d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Id));
            Assert.True(d.Width > 0 && d.Height > 0);
            Assert.True(d.Scale >= 1);
        });
        Assert.Equal(displays.Count, displays.Select(x => x.Id).Distinct().Count());
        Assert.Single(displays, x => x.IsPrimary);
    }

    [WaylandFact]
    public void Snapshot_ListsGlobalsAndPrimary()
    {
        var snapshot = WaylandOutputEnumerator.Snapshot();
        output.WriteLine("Globals: " + string.Join(", ", snapshot.Globals.Order(StringComparer.Ordinal)));
        output.WriteLine("Primary output name: " + (snapshot.PrimaryOutputName ?? "(none)"));
        foreach (var d in snapshot.Displays)
        {
            output.WriteLine($"{d}{(d.IsPrimary ? " [primary]" : "")}");
        }

        Assert.Contains("wl_compositor", snapshot.Globals);
        Assert.Contains("wl_output", snapshot.Globals);
        var primary = Assert.Single(snapshot.Displays, x => x.IsPrimary);
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty;
        if (desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase))
        {
            Assert.NotNull(snapshot.PrimaryOutputName);
            Assert.Equal(snapshot.PrimaryOutputName, primary.Id);
        }
    }

    [WaylandFact]
    public void Enumerate_RepeatedCallsGiveTheSameResult()
    {
        var first = WaylandOutputEnumerator.Enumerate();
        var second = WaylandOutputEnumerator.Enumerate();

        Assert.Equal(first.Count, second.Count);
        Assert.All(first.Zip(second), p => Assert.True(p.First.IsIdenticalTo(p.Second)));
    }

    [WaylandFact]
    public void Manager_LoadsDisplaysAndRefreshDoesNotRaiseWithoutChange()
    {
        using var manager = new WaylandDisplayManager(TimeSpan.FromSeconds(5));
        var raised = 0;
        manager.DisplaysChanged += (_, _) => raised++;

        manager.Refresh();

        Assert.NotEmpty(manager.Displays);
        Assert.NotNull(manager.PrimaryDisplay);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Manager_RaisesWhenTheEnumerationChanges()
    {
        var current = FakeDisplayManager.Parse("DP-1:1920x1080@0,0");
        using var manager = new WaylandDisplayManager(TimeSpan.FromMilliseconds(20), () => current);
        using var changed = new SemaphoreSlim(0);
        manager.DisplaysChanged += (_, _) => changed.Release();
        manager.Start();

        current = FakeDisplayManager.Parse("DP-1:1920x1080@0,0;DP-2:1280x720@1920,0");

        Assert.True(changed.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(["DP-1", "DP-2"], manager.Displays.Select(x => x.Id));
    }

    [Fact]
    public void Manager_KeepsPreviousListWhenEnumerationFails()
    {
        var fail = false;
        IReadOnlyList<DisplayMonitor> Enumerate() => fail ? throw new WaylandUnavailableException("gone") : FakeDisplayManager.Parse("DP-1:1920x1080@0,0");
        using var manager = new WaylandDisplayManager(TimeSpan.FromSeconds(5), Enumerate);

        fail = true;
        manager.Refresh();

        Assert.Equal(["DP-1"], manager.Displays.Select(x => x.Id));
    }

    [Fact]
    public void Manager_AfterAFailedEnumeration_RaisesWithTheSameDisplays_AndANewGeneration()
    {
        var fail = false;
        IReadOnlyList<DisplayMonitor> Enumerate() => fail ? throw new WaylandUnavailableException("gone") : FakeDisplayManager.Parse("DP-1:1920x1080@0,0");
        using var manager = new WaylandDisplayManager(TimeSpan.FromHours(1), Enumerate);
        var raised = 0;
        manager.DisplaysChanged += (_, _) => raised++;
        Assert.Equal(0, manager.CompositorGeneration);

        fail = true;
        manager.Refresh();
        manager.Refresh();
        Assert.Equal((0, 0L), (raised, manager.CompositorGeneration));

        fail = false;
        manager.Refresh();
        Assert.Equal((1, 1L), (raised, manager.CompositorGeneration));
        Assert.Equal(["DP-1"], manager.Displays.Select(x => x.Id));

        manager.Refresh();
        Assert.Equal((1, 1L), (raised, manager.CompositorGeneration));
    }

    [Fact]
    public void Manager_RaisesWhenTheWatchConnectedAgain_ThoughEveryEnumerationWorked()
    {
        var watch = new Watch();
        using var manager = new WaylandDisplayManager(TimeSpan.FromHours(1), () => FakeDisplayManager.Parse("DP-1:1920x1080@0,0"), watch);
        var raised = 0;
        manager.DisplaysChanged += (_, _) => raised++;
        // The first connection is the start.
        Assert.Equal((1, 0L), (watch.Checks, manager.CompositorGeneration));

        manager.Refresh();
        Assert.Equal((0, 0L), (raised, manager.CompositorGeneration));

        watch.Connections = 2;
        manager.Refresh();
        Assert.Equal((1, 1L), (raised, manager.CompositorGeneration));
        manager.Refresh();
        Assert.Equal((1, 1L), (raised, manager.CompositorGeneration));

        // Unreachable: no change, the list is kept; back: raised once.
        watch.Gone = true;
        manager.Refresh();
        Assert.Equal((1, 1L), (raised, manager.CompositorGeneration));
        Assert.Equal(["DP-1"], manager.Displays.Select(x => x.Id));
        watch.Gone = false;
        watch.Connections = 3;
        manager.Refresh();
        Assert.Equal((2, 2L), (raised, manager.CompositorGeneration));
    }

    [Fact]
    public void Manager_DisposesItsWatch()
    {
        var watch = new Watch();
        var manager = new WaylandDisplayManager(TimeSpan.FromHours(1), () => FakeDisplayManager.Parse("DP-1:1920x1080@0,0"), watch);

        manager.Dispose();
        manager.Refresh();

        Assert.True(watch.Disposed);
        Assert.Equal(1, watch.Checks);
    }

    [WaylandFact]
    public void Watch_OnTheDesktop_StaysOnItsFirstConnection()
    {
        using var watch = new WaylandCompositorWatch();

        Assert.Equal(1, watch.Check());
        Thread.Sleep(100);
        Assert.Equal(1, watch.Check());
        Assert.Equal(1, watch.Check());
    }

    [WaylandLibFact]
    public void Watch_NoticesAClosedConnection_AndConnectsAgain()
    {
        using var tmp = new TempDirectory();
        var socketPath = tmp.Combine("wayland-test");
        var listener = Listen(socketPath);
        var accepted = new List<Socket>();
        try
        {
            using var watch = new WaylandCompositorWatch(socketPath);

            Assert.Equal(1, watch.Check());
            accepted.Add(listener.Accept());
            Assert.Equal(1, watch.Check());

            // The compositor exits, and another one is listening already (KWin's wrapper keeps the socket).
            accepted[0].Close();
            Assert.Equal(2, watch.Check());
            accepted.Add(listener.Accept());
            Assert.Equal(2, watch.Check());

            // Gone, socket and all.
            listener.Close();
            File.Delete(socketPath);
            accepted[1].Close();
            Assert.Throws<WaylandUnavailableException>(() => watch.Check());
            Assert.Throws<WaylandUnavailableException>(() => watch.Check());

            listener = Listen(socketPath);
            Assert.Equal(3, watch.Check());
        }
        finally
        {
            listener.Dispose();
            accepted.ForEach(s => s.Dispose());
        }
    }

    private static Socket Listen(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        socket.Listen(4);
        return socket;
    }

    private sealed class Watch : ICompositorWatch
    {
        public long Connections { get; set; } = 1;

        public bool Gone { get; set; }

        public int Checks { get; private set; }

        public bool Disposed { get; private set; }

        public long Check()
        {
            Checks++;
            return Gone ? throw new WaylandUnavailableException("gone") : Connections;
        }

        public void Dispose() => Disposed = true;
    }
}
