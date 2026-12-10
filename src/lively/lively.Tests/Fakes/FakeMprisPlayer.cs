using lively.Tests.Fakes.Mpris;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>
/// An MPRIS player on the session bus: org.mpris.MediaPlayer2.Player at /org/mpris/MediaPlayer2 with
/// PlaybackStatus and Metadata, served by the generated handler. Setters emit PropertiesChanged like a real player.
/// </summary>
internal sealed class FakeMprisPlayer : DBusHandler, IPlayerHandler, IPlayerProperties
{
    public const string MprisPath = "/org/mpris/MediaPlayer2";

    private readonly object gate = new();
    private string status = "Stopped";
    private Dictionary<string, VariantValue> metadata = [];
    private int trackNumber;
    private bool started;

    /// <param name="busName">Well-known name to own, e.g. "&lt;namespace&gt;.player1".</param>
    public FakeMprisPlayer(DBusConnection connection, string busName)
        : base(connection, MprisPath, handlesChildPaths: false, synchronizationContext: null)
    {
        BusName = busName;
    }

    public string BusName { get; }

    public string Status
    {
        get
        {
            lock (gate)
            {
                return status;
            }
        }
    }

    string IPlayerProperties.PlaybackStatus => Status;

    Dictionary<string, VariantValue> IPlayerProperties.Metadata
    {
        get
        {
            lock (gate)
            {
                return metadata;
            }
        }
    }

    /// <summary>Registers the object and takes <see cref="BusName"/>; fails the test when the name is taken.</summary>
    public async Task StartAsync()
    {
        Connection.AddMethodHandler(this);
        started = true;
        Assert.True(await Connection.TryRequestNameAsync(BusName, RequestNameOptions.None), $"{BusName} is owned by another connection.");
    }

    public Task SetStatusAsync(string status)
    {
        lock (gate)
        {
            this.status = status;
        }
        Connection.EmitPlayerPropertiesChanged(MprisPath, playbackStatus: status);
        return Task.CompletedTask;
    }

    public Task SetTrackAsync(string title, string artist, string? artUrl = null)
    {
        var track = new Dictionary<string, VariantValue>
        {
            ["mpris:trackid"] = VariantValue.ObjectPath(new ObjectPath($"/org/lively/track/{Interlocked.Increment(ref trackNumber)}")),
            ["xesam:title"] = VariantValue.String(title),
            ["xesam:artist"] = new Array<string>([artist]).AsVariantValue(),
        };
        if (artUrl != null)
        {
            track["mpris:artUrl"] = VariantValue.String(artUrl);
        }
        lock (gate)
        {
            metadata = track;
        }
        Connection.EmitPlayerPropertiesChanged(MprisPath, metadata: track);
        return Task.CompletedTask;
    }

    /// <summary>Gives up the name and removes the object, as a player that quits.</summary>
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

    ValueTask IPlayerHandler.HandleGetPropertyAsync(IPlayerHandler.GetPropertyContext context) => context.Handle(this);

    ValueTask IPlayerHandler.HandleGetAllPropertiesAsync(IPlayerHandler.GetAllPropertiesContext context) => context.Handle(this);
}
