using lively.Core.Power;
using lively.Tests.Fakes.Power;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>
/// A service of the system bus served on the test bus under its real name: registers its object, takes the name and
/// gives both up again, as a service that starts and quits.
/// </summary>
internal abstract class FakeBusService : DBusHandler
{
    private bool started;

    protected FakeBusService(DBusConnection connection, string path, string busName)
        : base(connection, path, handlesChildPaths: false, synchronizationContext: null)
    {
        BusName = busName;
    }

    public string BusName { get; }

    /// <summary>Registers the object and takes <see cref="BusName"/>; fails the test when the name is taken.</summary>
    public async Task StartAsync()
    {
        Connection.AddMethodHandler(this);
        started = true;
        Assert.True(await Connection.TryRequestNameAsync(BusName, RequestNameOptions.None), $"{BusName} is owned by another connection.");
    }

    /// <summary>Gives up the name and removes the object, as a service that quits.</summary>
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
    }
}

/// <summary>upowerd's org.freedesktop.UPower with OnBattery; the setter emits PropertiesChanged like upowerd.</summary>
internal sealed class FakeUPower : FakeBusService, IUPowerHandler, IUPowerProperties
{
    private volatile bool onBattery;

    public FakeUPower(DBusConnection connection, bool onBattery = false)
        : base(connection, DBusPowerMonitor.UPowerPath, DBusPowerMonitor.UPowerName)
    {
        this.onBattery = onBattery;
    }

    bool IUPowerProperties.OnBattery => onBattery;

    public void SetOnBattery(bool value)
    {
        onBattery = value;
        Connection.EmitUPowerPropertiesChanged(Path, onBattery: value);
    }

    /// <summary>Changes OnBattery and sends PropertiesChanged that only names it as invalidated, without the value.</summary>
    public void InvalidateOnBattery(bool value)
    {
        onBattery = value;
        var writer = Connection.GetMessageWriter();
        writer.WriteSignalHeader(
            path: Path,
            @interface: "org.freedesktop.DBus.Properties",
            signature: "sa{sv}as",
            member: "PropertiesChanged");
        writer.WriteString(DBusPowerMonitor.UPowerName);
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        writer.WriteArray(new[] { "OnBattery" });
        Connection.TrySendMessage(writer.CreateMessage());
    }

    ValueTask IUPowerHandler.HandleGetPropertyAsync(IUPowerHandler.GetPropertyContext context) => context.Handle(this);

    ValueTask IUPowerHandler.HandleGetAllPropertiesAsync(IUPowerHandler.GetAllPropertiesContext context) => context.Handle(this);
}

/// <summary>
/// power-profiles-daemon's org.freedesktop.UPower.PowerProfiles with ActiveProfile; the setter emits PropertiesChanged.
/// </summary>
internal sealed class FakePowerProfiles : FakeBusService, IPowerProfilesHandler, IPowerProfilesProperties
{
    private volatile string activeProfile;

    public FakePowerProfiles(DBusConnection connection, string activeProfile = "balanced")
        : base(connection, DBusPowerMonitor.PowerProfilesPath, DBusPowerMonitor.PowerProfilesName)
    {
        this.activeProfile = activeProfile;
    }

    string IPowerProfilesProperties.ActiveProfile => activeProfile;

    public void SetActiveProfile(string value)
    {
        activeProfile = value;
        Connection.EmitPowerProfilesPropertiesChanged(Path, activeProfile: value);
    }

    ValueTask IPowerProfilesHandler.HandleGetPropertyAsync(IPowerProfilesHandler.GetPropertyContext context) => context.Handle(this);

    ValueTask IPowerProfilesHandler.HandleGetAllPropertiesAsync(IPowerProfilesHandler.GetAllPropertiesContext context) => context.Handle(this);
}
