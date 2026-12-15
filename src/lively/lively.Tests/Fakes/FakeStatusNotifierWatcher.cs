using System.Collections.Concurrent;
using lively.Tests.Fakes.Tray;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>
/// A system tray's org.kde.StatusNotifierWatcher at /StatusNotifierWatcher under a private bus name, behaving like
/// Plasma's (kded's statusnotifierwatcher): RegisterStatusNotifierItem takes a bus name (the item is then at
/// /StatusNotifierItem) or an object path on the caller's connection, ignores a service without an owner and a
/// registration it already has, and forgets an item when its bus name loses its owner. Every call is recorded.
/// </summary>
internal sealed class FakeStatusNotifierWatcher : DBusHandler, IStatusNotifierWatcherHandler, IStatusNotifierWatcherProperties
{
    public const string WatcherPath = "/StatusNotifierWatcher";

    private static readonly AsyncLocal<string?> Sender = new();

    private readonly object gate = new();
    private readonly List<string> items = [];
    private readonly List<NameOwnerWatcher> owners = [];
    private bool started;

    public FakeStatusNotifierWatcher(DBusConnection connection, string busName)
        // Not on the receive loop: a registration asks the bus about the item's name.
        : base(connection, WatcherPath, handlesChildPaths: false, synchronizationContext: new SynchronizationContext())
    {
        BusName = busName;
    }

    public string BusName { get; }

    /// <summary>Every RegisterStatusNotifierItem call: the caller's unique name and the argument.</summary>
    public ConcurrentQueue<(string Sender, string Service)> Registrations { get; } = new();

    /// <summary>When set, a registration is recorded and then waits for it before replying, as a hung watcher.</summary>
    public Task? Hold { get; set; }

    /// <summary>The registered items as "&lt;bus name&gt;/&lt;path&gt;", as Plasma's watcher keeps them.</summary>
    public string[] Items
    {
        get
        {
            lock (gate)
            {
                return items.ToArray();
            }
        }
    }

    string[] IStatusNotifierWatcherProperties.RegisteredStatusNotifierItems => Items;

    bool IStatusNotifierWatcherProperties.IsStatusNotifierHostRegistered => true;

    int IStatusNotifierWatcherProperties.ProtocolVersion => 0;

    /// <summary>Registers the object and takes <see cref="BusName"/>; fails the test when the name is taken.</summary>
    public async Task StartAsync()
    {
        Connection.AddMethodHandler(this);
        started = true;
        Assert.True(await Connection.TryRequestNameAsync(BusName, RequestNameOptions.None), $"{BusName} is owned by another connection.");
    }

    /// <summary>Gives up the name and removes the object, as a watcher that quits.</summary>
    public async Task ReleaseAsync()
    {
        if (!started)
        {
            return;
        }
        started = false;
        try
        {
            await Connection.ReleaseNameAsync(BusName);
        }
        catch (Exception e) when (e is DBusExceptionBase or ObjectDisposedException)
        {
        }
        Connection.RemoveMethodHandler(Path);
        lock (gate)
        {
            foreach (var w in owners)
            {
                w.Dispose();
            }
            owners.Clear();
        }
    }

    protected override async ValueTask InvokeAsync(DBusMethod method, MethodContext context)
    {
        Sender.Value = context.Request.SenderAsString;
        await base.InvokeAsync(method, context);
    }

    public async ValueTask RegisterStatusNotifierItemAsync(string serviceOrPath)
    {
        var sender = Sender.Value ?? string.Empty;
        Registrations.Enqueue((sender, serviceOrPath));
        if (Hold is { } hold)
        {
            await hold;
        }
        var (service, path) = serviceOrPath.StartsWith('/') ? (sender, serviceOrPath) : (serviceOrPath, "/StatusNotifierItem");
        var id = service + path;
        var watcher = await Connection.WatchNameOwnerAsync(service);
        var owner = watcher.GetCurrentOwner();
        lock (gate)
        {
            if (owner == null || items.Contains(id))
            {
                watcher.Dispose();
                return;
            }
            items.Add(id);
            owners.Add(watcher);
        }
        watcher.GetOwnerChangedCancellationToken(owner).Register(() =>
        {
            lock (gate)
            {
                items.Remove(id);
            }
        });
    }

    ValueTask IStatusNotifierWatcherHandler.HandleGetPropertyAsync(IStatusNotifierWatcherHandler.GetPropertyContext context) => context.Handle(this);

    ValueTask IStatusNotifierWatcherHandler.HandleGetAllPropertiesAsync(IStatusNotifierWatcherHandler.GetAllPropertiesContext context) => context.Handle(this);
}
