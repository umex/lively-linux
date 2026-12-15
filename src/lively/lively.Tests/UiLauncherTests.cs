using System.Collections.Concurrent;
using lively.Common;
using lively.Core.Tray;
using lively.Core.Wallpapers;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>Open Lively from the tray: activating a running UI (a fake under a private name) or starting it.</summary>
public sealed class UiLauncherTests : IAsyncLifetime
{
    private static readonly PlayerLaunchInfo Ui = new("/opt/lively/lively", []);

    private readonly string uiName = "io.github.lively_linux.Test.U" + Guid.NewGuid().ToString("N");
    private readonly List<DBusConnection> connections = [];
    private readonly ConcurrentQueue<(PlayerLaunchInfo Launch, string? Token)> started = new();
    private DBusConnection daemon = null!;

    public async Task InitializeAsync() => daemon = await ConnectAsync();

    public Task DisposeAsync()
    {
        foreach (var c in connections)
        {
            c.Dispose();
        }
        return Task.CompletedTask;
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        connections.Add(connection);
        await connection.ConnectAsync();
        return connection;
    }

    private UiLauncher Create(Func<PlayerLaunchInfo>? resolve = null) =>
        new(uiName, Constants.DBus.UiObjectPath, resolve ?? (() => Ui), (launch, token) => started.Enqueue((launch, token)));

    [DBusFact]
    public async Task Running_IsActivatedWithTheToken_AndNotStarted()
    {
        var app = new FakeApplication(await ConnectAsync(), uiName);
        await app.StartAsync();

        await Create().OpenAsync(daemon, "token-1");

        var platformData = Assert.Single(app.Activations);
        Assert.Equal("token-1", platformData["activation-token"].GetString());
        Assert.Empty(started);
    }

    [DBusFact]
    public async Task Running_WithoutToken_SendsNoToken()
    {
        var app = new FakeApplication(await ConnectAsync(), uiName);
        await app.StartAsync();

        await Create().OpenAsync(daemon, null);

        Assert.Empty(Assert.Single(app.Activations));
    }

    [DBusFact]
    public async Task NotRunning_IsStartedWithTheToken()
    {
        await Create().OpenAsync(daemon, "token-2");
        await Create().OpenAsync(daemon, "");

        Assert.Equal([(Ui, "token-2"), (Ui, (string?)null)], started);
    }

    [DBusFact]
    public async Task NotRunning_WithoutTheExecutable_StartsNothing()
    {
        var launcher = Create(() => throw new FileNotFoundException("Executable \"lively\" was not found in /opt/lively."));

        await launcher.OpenAsync(daemon, null);

        Assert.Empty(started);
    }
}
