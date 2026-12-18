using System.Collections.Concurrent;
using lively.Tests.Fakes.FreeDesktop;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>A notification server (org.freedesktop.Notifications) under a private bus name; records Notify.</summary>
internal sealed class FakeNotifications : DBusHandler, INotificationsHandler
{
    private int lastId;

    public FakeNotifications(DBusConnection connection, string busName)
        : base(connection, "/org/freedesktop/Notifications", handlesChildPaths: false, synchronizationContext: null)
    {
        BusName = busName;
    }

    public string BusName { get; }

    public ConcurrentQueue<(string AppName, string AppIcon, string Summary, string Body, Dictionary<string, VariantValue> Hints)> Notified { get; } = new();

    public async Task StartAsync()
    {
        Connection.AddMethodHandler(this);
        Assert.True(await Connection.TryRequestNameAsync(BusName, RequestNameOptions.None), $"{BusName} is owned by another connection.");
    }

    public ValueTask<uint> NotifyAsync(string appName, uint replacesId, string appIcon, string summary, string body, string[] actions,
        Dictionary<string, VariantValue> hints, int expireTimeout)
    {
        Notified.Enqueue((appName, appIcon, summary, body, hints));
        return ValueTask.FromResult((uint)Interlocked.Increment(ref lastId));
    }
}
