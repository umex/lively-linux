using System.Collections.Concurrent;
using lively.Core.Power;
using lively.Tests.Fakes;
using lively.Tests.Fakes.Power;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// <see cref="DBusPowerMonitor"/> on the session bus against fake UPower and power-profiles services that take the real
/// names, as on the system bus. The tests of this class run one after another, so the names are free for each.
/// </summary>
public sealed class PowerMonitorTests : IAsyncLifetime
{
    private readonly List<DBusConnection> connections = [];
    private readonly List<FakeBusService> services = [];
    private readonly ConcurrentQueue<PowerState> changes = new();
    private DBusPowerMonitor? monitor;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (monitor != null)
        {
            await monitor.DisposeAsync();
        }
        foreach (var s in services)
        {
            await s.ReleaseAsync();
        }
        foreach (var c in connections)
        {
            c.Dispose();
        }
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        connections.Add(connection);
        await connection.ConnectAsync();
        return connection;
    }

    /// <summary>Starts a service on a connection of its own, like a daemon of its own.</summary>
    private async Task<T> StartServiceAsync<T>(Func<DBusConnection, T> create) where T : FakeBusService
    {
        var service = create(await ConnectAsync());
        services.Add(service);
        await service.StartAsync();
        return service;
    }

    private async Task StartMonitorAsync()
    {
        monitor = new DBusPowerMonitor(await ConnectAsync());
        monitor.Changed += (_, s) => changes.Enqueue(s);
        await monitor.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private Task WaitForAsync(PowerState expected, string because) =>
        Wait.UntilAsync(() => monitor!.State == expected, because + $" (state {monitor!.State})");

    /// <summary>The monitor sets its state before it raises Changed: a wait for the state can end before the last one.</summary>
    private Task WaitForChangesAsync(int count) =>
        Wait.UntilAsync(() => changes.Count >= count, $"{count} Changed");

    [DBusFact]
    public async Task Start_ReadsTheServices()
    {
        await StartServiceAsync(c => new FakeUPower(c, onBattery: true));
        await StartServiceAsync(c => new FakePowerProfiles(c, "power-saver"));

        await StartMonitorAsync();

        Assert.Equal(new PowerState(true, true), monitor!.State);
        Assert.Empty(changes);
    }

    [DBusFact]
    public async Task NoService_IsNeitherOnBatteryNorPowerSaver()
    {
        await StartMonitorAsync();

        Assert.Equal(new PowerState(false, false), monitor!.State);
    }

    [DBusFact]
    public async Task PropertiesChanged_ChangesTheStateAndRaisesChanged()
    {
        var upower = await StartServiceAsync(c => new FakeUPower(c));
        var profiles = await StartServiceAsync(c => new FakePowerProfiles(c));
        await StartMonitorAsync();
        Assert.Equal(new PowerState(false, false), monitor!.State);

        upower.SetOnBattery(true);
        await WaitForAsync(new PowerState(true, false), "on battery");
        profiles.SetActiveProfile("power-saver");
        await WaitForAsync(new PowerState(true, true), "power saver");
        profiles.SetActiveProfile("performance");
        await WaitForAsync(new PowerState(true, false), "out of power saver");
        upower.SetOnBattery(false);
        await WaitForAsync(new PowerState(false, false), "on mains power");

        await WaitForChangesAsync(4);
        Assert.Equal([new(true, false), new(true, true), new(true, false), new(false, false)], changes);
    }

    [DBusFact]
    public async Task InvalidatedProperty_IsReadAgain()
    {
        var upower = await StartServiceAsync(c => new FakeUPower(c));
        await StartMonitorAsync();

        upower.InvalidateOnBattery(true);
        await WaitForAsync(new PowerState(true, false), "OnBattery read after it was invalidated");
        upower.InvalidateOnBattery(false);
        await WaitForAsync(new PowerState(false, false), "OnBattery read again");

        await WaitForChangesAsync(2);
        Assert.Equal([new(true, false), new(false, false)], changes);
    }

    [DBusFact]
    public async Task ServiceStartingLater_IsRead()
    {
        await StartMonitorAsync();

        await StartServiceAsync(c => new FakeUPower(c, onBattery: true));
        await WaitForAsync(new PowerState(true, false), "UPower started on battery");
        await StartServiceAsync(c => new FakePowerProfiles(c, "power-saver"));
        await WaitForAsync(new PowerState(true, true), "the profiles service started in power saver");
    }

    [DBusFact]
    public async Task RestartedService_IsReadAgain()
    {
        var first = await StartServiceAsync(c => new FakeUPower(c, onBattery: true));
        await StartMonitorAsync();
        Assert.True(monitor!.State.OnBattery);

        // A service that is gone counts as false.
        await first.ReleaseAsync();
        await WaitForAsync(new PowerState(false, false), "UPower gone");

        var second = await StartServiceAsync(c => new FakeUPower(c, onBattery: true));
        await WaitForAsync(new PowerState(true, false), "UPower back on battery");
        second.SetOnBattery(false);
        await WaitForAsync(new PowerState(false, false), "the new UPower's change");
    }

    [DBusFact]
    public async Task HadessName_IsUsedWhileTheNewNameHasNoOwner()
    {
        var hadess = await StartServiceAsync(c => new FakeHadessPowerProfiles(c, "power-saver"));
        await StartMonitorAsync();
        Assert.Equal(new PowerState(false, true), monitor!.State);

        hadess.SetActiveProfile("balanced");
        await WaitForAsync(new PowerState(false, false), "net.hadess left power saver");
        hadess.SetActiveProfile("power-saver");
        await WaitForAsync(new PowerState(false, true), "net.hadess back in power saver");

        // The new name wins once it has an owner.
        var profiles = await StartServiceAsync(c => new FakePowerProfiles(c, "balanced"));
        await WaitForAsync(new PowerState(false, false), "org.freedesktop.UPower.PowerProfiles in balanced");
        await profiles.ReleaseAsync();
        await WaitForAsync(new PowerState(false, true), "back to net.hadess");
    }

    [DBusFact]
    public async Task PropertiesChanged_FromAnotherConnection_IsIgnored()
    {
        await StartServiceAsync(c => new FakeUPower(c));
        var profiles = await StartServiceAsync(c => new FakePowerProfiles(c));
        await StartMonitorAsync();
        var other = await ConnectAsync();

        // Anyone on a bus can send a signal; only the owner of the name counts.
        other.EmitUPowerPropertiesChanged(DBusPowerMonitor.UPowerPath, onBattery: true);
        profiles.SetActiveProfile("power-saver");

        await WaitForAsync(new PowerState(false, true), "the real change after the forged one");
        await Task.Delay(200);
        Assert.False(monitor!.State.OnBattery);
    }

    [DBusFact]
    public async Task Dispose_EndsAStartThatWaits()
    {
        monitor = new DBusPowerMonitor(await ConnectAsync());
        var start = monitor.StartAsync();

        await monitor.DisposeAsync();

        // Either it had already read the (missing) services, or it ends cancelled or disposed.
        try
        {
            await start.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(() => monitor.StartAsync());
    }
}
