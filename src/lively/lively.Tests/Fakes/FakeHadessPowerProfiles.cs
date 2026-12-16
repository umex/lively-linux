using lively.Core.Power;
using lively.Tests.Fakes.Power.Hadess;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>
/// net.hadess.PowerProfiles (power-profiles-daemon before 0.20) with ActiveProfile; the setter emits PropertiesChanged.
/// In a file of its own: its generated names are those of <see cref="FakePowerProfiles"/>'s interface.
/// </summary>
internal sealed class FakeHadessPowerProfiles : FakeBusService, IPowerProfilesHandler, IPowerProfilesProperties
{
    private volatile string activeProfile;

    public FakeHadessPowerProfiles(DBusConnection connection, string activeProfile = "balanced")
        : base(connection, DBusPowerMonitor.HadessPowerProfilesPath, DBusPowerMonitor.HadessPowerProfilesName)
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
