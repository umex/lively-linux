using System.Threading.Channels;
using lively.Ipc;
using Tmds.DBus.Protocol;
using DBusMessageType = Tmds.DBus.Protocol.MessageType;

namespace lively.Core.Power
{
    /// <summary>
    /// <see cref="IPowerMonitor"/> over D-Bus (the system bus in the daemon): UPower's <c>OnBattery</c>, and the
    /// <c>ActiveProfile</c> of power-profiles-daemon or tuned-ppd.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The battery is <c>OnBattery</c> of <see cref="UPowerName"/> at <see cref="UPowerPath"/>. The power profile is
    /// <c>ActiveProfile</c> of <see cref="PowerProfilesName"/> at <see cref="PowerProfilesPath"/>; while that name has
    /// no owner it is the one of <see cref="HadessPowerProfilesName"/> at <see cref="HadessPowerProfilesPath"/>
    /// (power-profiles-daemon before 0.20). A service that is not on the bus counts as false (on mains power, not in
    /// power-saver mode); no service is ever started.
    /// </para>
    /// <para>
    /// Each name is followed through NameOwnerChanged, and its property through PropertiesChanged sent by the name's
    /// owner (signals from other connections are ignored). The property is read with Properties.Get at start and
    /// whenever the name gets a new owner. Every input (signals, finished calls) is queued and handled by one loop, one
    /// at a time, so the state needs no lock. Each name has a generation, increased on every new owner and value: a
    /// call whose result comes after a newer owner or value is dropped.
    /// </para>
    /// </remarks>
    public sealed class DBusPowerMonitor : IPowerMonitor
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string UPowerName = "org.freedesktop.UPower";
        public const string UPowerPath = "/org/freedesktop/UPower";
        public const string PowerProfilesName = "org.freedesktop.UPower.PowerProfiles";
        public const string PowerProfilesPath = "/org/freedesktop/UPower/PowerProfiles";
        public const string HadessPowerProfilesName = "net.hadess.PowerProfiles";
        public const string HadessPowerProfilesPath = "/net/hadess/PowerProfiles";
        /// <summary>The <c>ActiveProfile</c> that means power-saver mode.</summary>
        public const string PowerSaverProfile = "power-saver";
        private const string BusService = "org.freedesktop.DBus";
        private const string BusPath = "/org/freedesktop/DBus";
        private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
        /// <summary>Bound for each bus call, so a hung service cannot hold up the start.</summary>
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

        private readonly DBusConnection bus;
        private readonly Source battery;
        private readonly Source profiles;
        private readonly Source hadessProfiles;
        private readonly Source[] sources;
        private readonly Channel<Event> events = Channel.CreateUnbounded<Event>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource disposing = new();
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<IDisposable> matches = [];
        private Task? loop;
        private int started;
        private int disposed;
        private volatile PowerState state = new(false, false);

        /// <param name="bus">The connection to follow the services on, which stays owned by the caller.</param>
        public DBusPowerMonitor(DBusConnection bus)
        {
            ArgumentNullException.ThrowIfNull(bus);
            this.bus = bus;
            battery = new Source(UPowerName, UPowerPath, UPowerName, "OnBattery", static v => v.GetBool());
            profiles = new Source(PowerProfilesName, PowerProfilesPath, PowerProfilesName, "ActiveProfile", IsPowerSaver);
            hadessProfiles = new Source(HadessPowerProfilesName, HadessPowerProfilesPath, HadessPowerProfilesName, "ActiveProfile", IsPowerSaver);
            sources = [battery, profiles, hadessProfiles];
        }

        public PowerState State => state;

        public event EventHandler<PowerState>? Changed;

        public async Task StartAsync()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
            if (Interlocked.Exchange(ref started, 1) == 1)
            {
                throw new InvalidOperationException("The power monitor is already started.");
            }

            // The rules first, so that no change is missed between the first reads and the signals.
            foreach (var source in sources)
            {
                Keep(await WatchOwnerAsync(source).ConfigureAwait(false));
                Keep(await WatchPropertiesAsync(source).ConfigureAwait(false));
            }
            // Started before the loop runs, which then owns the sources.
            foreach (var source in sources)
            {
                var gen = ++source.Generation;
                _ = LookUpOwnerAsync(source, gen).ContinueWith(t => Post(t.Result), TaskScheduler.Default);
            }
            loop = Task.Run(RunAsync);
            await ready.Task.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }
            events.Writer.TryComplete();
            disposing.Cancel();
            ready.TrySetCanceled();
            if (loop != null)
            {
                await loop.ConfigureAwait(false);
            }
            IDisposable[] all;
            lock (matches)
            {
                all = matches.ToArray();
                matches.Clear();
            }
            foreach (var match in all)
            {
                try
                {
                    match.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Debug("Power: removing a match rule failed: " + ex.Message);
                }
            }
            disposing.Dispose();
        }

        /// <summary>Keeps a match rule for <see cref="DisposeAsync"/>; removes it again when that already ran.</summary>
        /// <exception cref="ObjectDisposedException">Disposed during the start.</exception>
        private void Keep(IDisposable match)
        {
            lock (matches)
            {
                if (Volatile.Read(ref disposed) == 0)
                {
                    matches.Add(match);
                    return;
                }
            }
            match.Dispose();
            throw new ObjectDisposedException(GetType().FullName);
        }

        private static bool IsPowerSaver(VariantValue value) => value.GetString() == PowerSaverProfile;

        private static string Describe(PowerState s) =>
            (s.OnBattery ? "on battery" : "not on battery") + ", " + (s.PowerSaver ? "power-saver mode" : "not in power-saver mode") + ".";

        private void Post(Event e) => events.Writer.TryWrite(e);

        private async Task RunAsync()
        {
            await foreach (var e in events.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (disposing.IsCancellationRequested)
                {
                    // Draining after DisposeAsync.
                    continue;
                }
                try
                {
                    Handle(e);
                    Update();
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"Power: handling {e.GetType().Name} failed.");
                }
            }
        }

        private void Handle(Event e)
        {
            switch (e)
            {
                case OwnerLookedUpEvent o:
                    OnOwnerLookedUp(o);
                    break;
                case OwnerChangedEvent o:
                    OnOwnerChanged(o);
                    break;
                case PropertiesChangedEvent p:
                    OnPropertiesChanged(p);
                    break;
                case ReadEvent r:
                    OnRead(r);
                    break;
            }
        }

        #region events

        private void OnOwnerLookedUp(OwnerLookedUpEvent e)
        {
            var source = e.Source;
            if (e.Generation != source.Generation)
            {
                // A NameOwnerChanged came after the lookup started; it is the newer news.
                return;
            }
            if (e.Error != null)
            {
                Logger.Warn($"Power: cannot look up the owner of {source.Name}: {e.Error.Message}");
            }
            SetOwner(source, e.Owner);
        }

        private void OnOwnerChanged(OwnerChangedEvent e)
        {
            var source = e.Source;
            var owner = string.IsNullOrEmpty(e.NewOwner) ? null : e.NewOwner;
            if (owner == source.Owner)
            {
                // Already known from the lookup.
                return;
            }
            if (source.Seen)
            {
                Logger.Info(owner == null ? $"Power: {source.Name} left the bus." : $"Power: {source.Name} is owned by {owner}.");
            }
            SetOwner(source, owner);
        }

        /// <summary>Takes a new owner (or none) and reads the property from it; false until the read is done.</summary>
        private void SetOwner(Source source, string? owner)
        {
            source.Owner = owner;
            source.Value = false;
            if (owner == null)
            {
                source.Generation++;
                source.Pending = false;
                return;
            }
            Read(source, owner);
        }

        /// <summary>Reads the property from <paramref name="owner"/>; results of earlier reads are dropped from now on.</summary>
        private void Read(Source source, string owner)
        {
            var gen = ++source.Generation;
            source.Pending = true;
            _ = ReadAsync(source, owner, gen).ContinueWith(t => Post(t.Result), TaskScheduler.Default);
        }

        private void OnPropertiesChanged(PropertiesChangedEvent e)
        {
            var source = e.Source;
            if (source.Owner == null || e.Sender != source.Owner)
            {
                return;
            }
            if (e.Changed.TryGetValue(source.Property, out var value))
            {
                source.Generation++;
                source.Pending = false;
                source.Value = Convert(source, value);
            }
            else if (e.Invalidated.Contains(source.Property))
            {
                // Changed without the new value: read it, keeping the old one meanwhile.
                Read(source, source.Owner);
            }
        }

        private void OnRead(ReadEvent e)
        {
            var source = e.Source;
            if (e.Generation != source.Generation)
            {
                return;
            }
            source.Pending = false;
            if (e.Error != null)
            {
                Logger.Warn($"Power: reading {source.Property} of {source.Name} failed, taking false: {e.Error.Message}");
                source.Value = false;
                return;
            }
            source.Value = Convert(source, e.Value);
        }

        private static bool Convert(Source source, VariantValue value)
        {
            try
            {
                return source.Convert(value);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidCastException)
            {
                Logger.Warn($"Power: {source.Property} of {source.Name} has an unexpected type, taking false: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Computes the state once no read is on its way: a new owner's value, or a value that was invalidated, is not
        /// known before its read, and the state does not change on a guess. The first time completes the start; after
        /// that raises <see cref="Changed"/> on a change.
        /// </summary>
        private void Update()
        {
            if (sources.Any(s => s.Pending))
            {
                return;
            }
            var next = new PowerState(
                battery.Owner != null && battery.Value,
                profiles.Owner != null ? profiles.Value : hadessProfiles.Owner != null && hadessProfiles.Value);
            if (!ready.Task.IsCompleted)
            {
                foreach (var source in sources)
                {
                    source.Seen = true;
                }
                if (battery.Owner == null)
                {
                    Logger.Info($"Power: no {UPowerName} on the bus; the battery counts as not in use.");
                }
                if (profiles.Owner == null && hadessProfiles.Owner == null)
                {
                    Logger.Info($"Power: neither {PowerProfilesName} nor {HadessPowerProfilesName} is on the bus; " +
                        "power-saver mode counts as off.");
                }
                state = next;
                Logger.Info("Power: " + Describe(next));
                ready.TrySetResult();
                return;
            }
            if (next == state)
            {
                return;
            }
            state = next;
            Logger.Info("Power: " + Describe(next));
            try
            {
                Changed?.Invoke(this, next);
            }
            catch (Exception ex)
            {
                Logger.Error("Power: Changed handler failed: " + ex);
            }
        }

        #endregion

        #region bus

        private ValueTask<IDisposable> WatchOwnerAsync(Source source)
        {
            var rule = new MatchRule
            {
                Type = DBusMessageType.Signal,
                Sender = BusService,
                Path = BusPath,
                Interface = BusService,
                Member = "NameOwnerChanged",
                Arg0 = source.Name,
            };
            return bus.AddMatchAsync(rule, static (Message m, object? _) =>
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadString(), reader.ReadString(), reader.ReadString());
                },
                (Notification<(string Name, string OldOwner, string NewOwner)> n) =>
                {
                    if (n.HasValue)
                    {
                        Post(new OwnerChangedEvent(source, n.Value.NewOwner));
                    }
                }, emitOnCapturedContext: false, ObserverFlags.None);
        }

        /// <remarks>
        /// The rule names no sender: a well-known name as sender would need the client to follow its owner. The
        /// sender's unique name is compared with the owner in the loop instead.
        /// </remarks>
        private ValueTask<IDisposable> WatchPropertiesAsync(Source source)
        {
            var rule = new MatchRule
            {
                Type = DBusMessageType.Signal,
                Path = source.Path,
                Interface = PropertiesInterface,
                Member = "PropertiesChanged",
                Arg0 = source.Interface,
            };
            return bus.AddMatchAsync(rule, static (Message m, object? _) =>
                {
                    var reader = m.GetBodyReader();
                    reader.ReadString();
                    return (m.SenderAsString ?? string.Empty, reader.ReadDictionaryOfStringToVariantValue(), reader.ReadArrayOfString());
                },
                (Notification<(string Sender, Dictionary<string, VariantValue> Changed, string[] Invalidated)> n) =>
                {
                    if (n.HasValue)
                    {
                        Post(new PropertiesChangedEvent(source, n.Value.Sender, n.Value.Changed, n.Value.Invalidated));
                    }
                }, emitOnCapturedContext: false, ObserverFlags.None);
        }

        /// <summary>GetNameOwner; never throws, a failure is in the result.</summary>
        private async Task<OwnerLookedUpEvent> LookUpOwnerAsync(Source source, int gen)
        {
            try
            {
                var owner = await DBusActivation.GetNameOwnerAsync(bus, source.Name).WaitAsync(CallTimeout, disposing.Token).ConfigureAwait(false);
                return new OwnerLookedUpEvent(source, gen, owner, null);
            }
            catch (Exception ex)
            {
                return new OwnerLookedUpEvent(source, gen, null, ex);
            }
        }

        /// <summary>Properties.Get of the source's property from <paramref name="owner"/>; never throws.</summary>
        private async Task<ReadEvent> ReadAsync(Source source, string owner, int gen)
        {
            try
            {
                var value = await GetPropertyAsync(owner, source).WaitAsync(CallTimeout, disposing.Token).ConfigureAwait(false);
                return new ReadEvent(source, gen, value, null);
            }
            catch (Exception ex)
            {
                return new ReadEvent(source, gen, default, ex);
            }
        }

        private Task<VariantValue> GetPropertyAsync(string destination, Source source)
        {
            var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: destination,
                path: source.Path,
                @interface: PropertiesInterface,
                signature: "ss",
                member: "Get");
            writer.WriteString(source.Interface);
            writer.WriteString(source.Property);
            return bus.CallMethodAsync(writer.CreateMessage(), static (Message m, object? _) => m.GetBodyReader().ReadVariantValue());
        }

        #endregion

        /// <summary>One followed property of one bus name; touched only by the loop once it runs.</summary>
        private sealed class Source(string name, string path, string @interface, string property, Func<VariantValue, bool> convert)
        {
            public string Name { get; } = name;
            public string Path { get; } = path;
            public string Interface { get; } = @interface;
            public string Property { get; } = property;
            /// <summary>Makes the property's value the source's bool; throws for a value of another type.</summary>
            public Func<VariantValue, bool> Convert { get; } = convert;
            /// <summary>Unique name of the connection that owns <see cref="Name"/>; null when none does.</summary>
            public string? Owner { get; set; }
            public bool Value { get; set; }
            public int Generation { get; set; }
            /// <summary>A lookup or read is on the bus whose result the state waits for.</summary>
            public bool Pending { get; set; } = true;
            /// <summary>The first state was taken: owner changes are logged from now on.</summary>
            public bool Seen { get; set; }
        }

        private abstract record Event;

        private sealed record OwnerLookedUpEvent(Source Source, int Generation, string? Owner, Exception? Error) : Event;

        private sealed record OwnerChangedEvent(Source Source, string NewOwner) : Event;

        private sealed record PropertiesChangedEvent(Source Source, string Sender, Dictionary<string, VariantValue> Changed, string[] Invalidated) : Event;

        private sealed record ReadEvent(Source Source, int Generation, VariantValue Value, Exception? Error) : Event;
    }
}
