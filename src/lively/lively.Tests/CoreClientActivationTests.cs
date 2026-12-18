using lively.Ipc;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>CoreClient on a <see cref="PrivateBus"/> whose activation file for the core's name only leaves a mark.</summary>
public sealed class CoreClientActivationTests : IDisposable
{
    private const string BusName = "io.github.lively_linux.Test.Activatable";

    private readonly TempDirectory tmp = new();

    public void Dispose() => tmp.Dispose();

    [PrivateBusFact]
    public async Task Quit_WithNoOwner_DoesNotStartTheDaemon()
    {
        var mark = tmp.Combine("activated");
        var touch = MpvWaylandFactAttribute.FindOnPath("touch") ?? "/usr/bin/touch";
        using var bus = PrivateBus.Start([(BusName, $"{touch} {mark}")]);
        using var connection = new DBusConnection(bus.Address);
        await connection.ConnectAsync();
        await using var client = new CoreClient(connection, BusName);

        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(client.QuitAsync);

        Assert.Equal(DBusActivation.NameHasNoOwner, e.ErrorName);
        Assert.False(File.Exists(mark));

        // Any other call starts the service: the bus replies after it exited without taking the name.
        await Assert.ThrowsAsync<DBusErrorReplyException>(client.GetPausedAsync);
        Assert.True(File.Exists(mark));
    }
}
