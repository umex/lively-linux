using lively.Common;
using lively.Core;
using lively.Core.DBus;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Settings;
using lively.Core.Wallpapers;
using lively.Ipc.DBus;
using lively.Services;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// The UI's start of lively-daemon against Core1 servers under a test bus name, which is not activatable: the
/// launcher then calls the test's spawn instead of starting a daemon.
/// </summary>
public sealed class DaemonLauncherTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string busName = "io.github.lively_linux.Test.L" + Guid.NewGuid().ToString("N");
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0");
    private readonly List<IAsyncDisposable> disposables = [];
    private readonly List<DBusConnection> connections = [];
    private readonly List<string?> ownersAtSpawn = [];
    private WallpaperService service = null!;
    private DBusConnection ui = null!;

    public async Task InitializeAsync()
    {
        service = new WallpaperService(displays, new FakeWallpaperPlayerFactory(), new MemoryLayoutStore());
        ui = await ConnectAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var d in Enumerable.Reverse(disposables))
        {
            await d.DisposeAsync();
        }
        await service.ShutdownAsync();
        foreach (var c in connections)
        {
            c.Dispose();
        }
        displays.Dispose();
        tmp.Dispose();
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        connections.Add(connection);
        await connection.ConnectAsync();
        return connection;
    }

    private async Task<CoreDBusServer> StartServerAsync()
    {
        var options = new CoreOptions { WallpapersDirectory = tmp.Combine("wallpapers"), WallpaperDataDirectory = tmp.Combine("wpdata") };
        var server = new CoreDBusServer(service, displays, new JsonSettingsService(tmp.Combine("Settings.json")),
            new VideoImporter(tmp.Combine("wallpapers")), new WebImporter(tmp.Combine("wallpapers")),
            new LibraryActions(service, options), new WallpaperPropertiesService(service, options), () => { });
        disposables.Add(server);
        Assert.True(await server.StartAsync(await ConnectAsync(), busName));
        return server;
    }

    /// <summary>Records the owner of the name, then starts a new server, as the real spawn starts lively-daemon.</summary>
    private async Task<bool> SpawnAsync(NameOwnerWatcher watcher, TimeSpan timeout)
    {
        ownersAtSpawn.Add(watcher.GetCurrentOwner());
        await StartServerAsync();
        return true;
    }

    private Task<bool> EnsureRunningAsync(TimeSpan? stopTimeout = null) =>
        DaemonLauncher.EnsureRunningAsync(ui, Timeout, busName, stopTimeout ?? Timeout, SpawnAsync);

    private async Task<bool> GetStoppingAsync() =>
        await new Core1(ui, busName, Constants.DBus.CoreObjectPath).GetStoppingAsync();

    [DBusFact]
    public async Task Running_IsReported_AndNothingIsStarted()
    {
        await StartServerAsync();

        Assert.True(await EnsureRunningAsync());

        Assert.Empty(ownersAtSpawn);
    }

    [DBusFact]
    public async Task NotRunning_IsStarted()
    {
        Assert.True(await EnsureRunningAsync());

        Assert.Equal([(string?)null], ownersAtSpawn);
        Assert.False(await GetStoppingAsync());
    }

    [DBusFact]
    public async Task Stopping_IsWaitedFor_ThenANewDaemonIsStarted()
    {
        var old = await StartServerAsync();
        old.MarkStopping();

        var launch = EnsureRunningAsync();

        // The old daemon keeps its name until its stop is over: nothing can be started meanwhile.
        await Task.Delay(300);
        Assert.False(launch.IsCompleted);
        Assert.Empty(ownersAtSpawn);
        await old.DisposeAsync();

        Assert.True(await launch.WaitAsync(Timeout));
        Assert.Equal([(string?)null], ownersAtSpawn);
        Assert.False(await GetStoppingAsync());
    }

    [DBusFact]
    public async Task Stopping_ThatKeepsItsName_IsAFailure()
    {
        var old = await StartServerAsync();
        old.MarkStopping();

        Assert.False(await EnsureRunningAsync(TimeSpan.FromMilliseconds(300)));

        Assert.Empty(ownersAtSpawn);
        Assert.True(await GetStoppingAsync());
    }

    [DBusFact]
    public async Task OwnerWithoutGetStopping_IsRunning()
    {
        // As a daemon from before GetStopping: the call fails with UnknownMethod.
        var older = await ConnectAsync();
        Assert.True(await older.TryRequestNameAsync(busName, RequestNameOptions.None));

        Assert.True(await EnsureRunningAsync().WaitAsync(Timeout));

        Assert.Empty(ownersAtSpawn);
    }
}
