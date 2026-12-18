using lively.Ipc;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// CoreClient on a <see cref="PrivateBus"/> whose activation file for the core's name only leaves a mark and fails.
/// </summary>
public sealed class CoreClientActivationTests : IDisposable
{
    private const string BusName = "io.github.lively_linux.Test.Activatable";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TempDirectory tmp = new();

    public void Dispose() => tmp.Dispose();

    [PrivateBusFact]
    public async Task Quit_WithNoOwner_DoesNotStartTheDaemon()
    {
        var mark = tmp.Combine("activated");
        // It fails, so the bus answers as soon as it exits. One that exits 0 without the name is waited for until the
        // bus's activation timeout (25 s).
        var script = tmp.WriteFile($"touch '{mark}'\nexit 1\n", "activate.sh");
        var sh = MpvWaylandFactAttribute.FindOnPath("sh") ?? "/bin/sh";
        using var bus = PrivateBus.Start([(BusName, $"{sh} {script}")]);
        using var connection = new DBusConnection(bus.Address);
        await connection.ConnectAsync();
        await using var client = new CoreClient(connection, BusName);

        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(client.QuitAsync);

        Assert.Equal(DBusActivation.NameHasNoOwner, e.ErrorName);
        Assert.False(File.Exists(mark));

        // Any other call starts the service: the bus replies once it exited without taking the name.
        var started = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.GetPausedAsync().WaitAsync(Timeout));
        Assert.Equal("org.freedesktop.DBus.Error.Spawn.ChildExited", started.ErrorName);
        Assert.True(File.Exists(mark));
    }
}
