using System.Collections.Concurrent;
using lively.Common;
using lively.Tests.Fakes.FreeDesktop;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>A running UI: org.freedesktop.Application at the UI's object path under a private bus name; records Activate.</summary>
internal sealed class FakeApplication : DBusHandler, IApplicationHandler
{
    public FakeApplication(DBusConnection connection, string busName)
        : base(connection, Constants.DBus.UiObjectPath, handlesChildPaths: false, synchronizationContext: null)
    {
        BusName = busName;
    }

    public string BusName { get; }

    /// <summary>The platform data of every Activate call.</summary>
    public ConcurrentQueue<Dictionary<string, VariantValue>> Activations { get; } = new();

    public async Task StartAsync()
    {
        Connection.AddMethodHandler(this);
        Assert.True(await Connection.TryRequestNameAsync(BusName, RequestNameOptions.None), $"{BusName} is owned by another connection.");
    }

    public ValueTask ActivateAsync(Dictionary<string, VariantValue> platformData)
    {
        Activations.Enqueue(platformData);
        return ValueTask.CompletedTask;
    }

    public ValueTask OpenAsync(string[] uris, Dictionary<string, VariantValue> platformData) => ValueTask.CompletedTask;

    public ValueTask ActivateActionAsync(string actionName, VariantValue[] parameter, Dictionary<string, VariantValue> platformData) => ValueTask.CompletedTask;
}
