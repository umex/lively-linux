using System.Threading.Channels;
using lively.Core.NowPlaying.Mpris;
using lively.Core.Wallpapers;
using lively.Models;
using lively.Models.Message;
using Tmds.DBus.Protocol;
using DBusMessageType = Tmds.DBus.Protocol.MessageType;

namespace lively.Core.NowPlaying
{
    /// <summary>
    /// Sends the track of the session's MPRIS players to the wallpapers that ask for it (<c>--system-nowplaying</c>
    /// in LivelyInfo.json) as <see cref="LivelySystemNowPlaying"/>.
    /// </summary>
    /// <remarks>
    /// The bus is watched only while at least one running wallpaper wants the track: then two match rules are in
    /// place, NameOwnerChanged for names in the MPRIS namespace and PropertiesChanged of
    /// <c>org.mpris.MediaPlayer2.Player</c>; without such a wallpaper there is no MPRIS traffic at all.
    /// Every input (wallpaper events, signals, finished property reads) is queued and handled by one loop, one at a
    /// time, so the state needs no lock. The track shown is that of the player that most recently started playing,
    /// else that of the most recently changed paused player, else none.
    /// </remarks>
    public sealed class NowPlayingService : IAsyncDisposable
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string DefaultBusNamespace = "org.mpris.MediaPlayer2";
        public const string ObjectPath = "/org/mpris/MediaPlayer2";
        private const string PlayerInterface = "org.mpris.MediaPlayer2.Player";
        private const string BusService = "org.freedesktop.DBus";
        private const string BusPath = "/org/freedesktop/DBus";
        private const string Argument = "system-nowplaying";
        /// <summary>Bound for each bus call, so a hung player cannot stall the loop.</summary>
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

        private readonly IWallpaperService wallpapers;
        private readonly ArtLoader art;
        private readonly string busNamespace;
        private readonly TimeSpan debounce;
        private readonly Channel<Event> events = Channel.CreateUnbounded<Event>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource disposing = new();
        private DBusConnection? connection;
        private Task? loop;
        private int disposed;

        // Loop state, touched only by the loop.
        private readonly Dictionary<string, PlayerState> players = new(StringComparer.Ordinal);
        private readonly List<IDisposable> matches = [];
        private long sequence;
        /// <summary>Increased on each start and stop of watching; events of an older watch are ignored.</summary>
        private int generation;
        private LivelySystemNowPlaying? current;
        private string? currentText;
        private volatile bool watching;

        public NowPlayingService(IWallpaperService wallpapers)
            : this(wallpapers, null)
        {
        }

        /// <param name="art">Loads covers; a default <see cref="ArtLoader"/> when null.</param>
        /// <param name="busNamespace">
        /// A player is a bus name equal to this or starting with it and a dot; tests use a private namespace.
        /// </param>
        /// <param name="debounce">Property changes of one player within this time give one read; 100 ms when null.</param>
        internal NowPlayingService(IWallpaperService wallpapers, ArtLoader? art, string busNamespace = DefaultBusNamespace, TimeSpan? debounce = null)
        {
            ArgumentNullException.ThrowIfNull(wallpapers);
            ArgumentException.ThrowIfNullOrEmpty(busNamespace);
            this.wallpapers = wallpapers;
            this.art = art ?? new ArtLoader();
            this.busNamespace = busNamespace;
            this.debounce = debounce ?? TimeSpan.FromMilliseconds(100);
        }

        /// <summary>True while the MPRIS match rules are in place.</summary>
        public bool IsWatching => watching;

        /// <summary>True when the wallpaper asks for the now-playing track (<c>--system-nowplaying</c>).</summary>
        public static bool Wants(LibraryModel model) => LivelyArguments.Has(model.LivelyInfo?.Arguments, Argument);

        /// <summary>Follows the wallpapers on <paramref name="connection"/>, which stays owned by the caller.</summary>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        /// <exception cref="ObjectDisposedException">Disposed.</exception>
        public Task StartAsync(DBusConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
            if (Interlocked.CompareExchange(ref this.connection, connection, null) != null)
            {
                throw new InvalidOperationException("The now-playing service is already started.");
            }
            wallpapers.WallpaperChanged += OnWallpaperChanged;
            Post(new WallpaperEvent(null));
            loop = Task.Run(RunAsync);
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }
            wallpapers.WallpaperChanged -= OnWallpaperChanged;
            events.Writer.TryComplete();
            disposing.Cancel();
            if (loop != null)
            {
                await loop.ConfigureAwait(false);
            }
            disposing.Dispose();
        }

        /// <summary>Raised with the wallpaper service's lock held: only queues.</summary>
        private void OnWallpaperChanged(object? sender, WallpaperChangedEventArgs e) =>
            Post(new WallpaperEvent(e.FolderPath == null ? null : e.DisplayId));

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
                    await HandleAsync(e).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException && disposing.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"Now playing: handling {e.GetType().Name} failed.");
                }
            }
            StopWatching();
        }

        private Task HandleAsync(Event e) => e switch
        {
            WallpaperEvent w => OnWallpaperAsync(w.NewOnDisplay),
            OwnerChangedEvent o => OnOwnerChangedAsync(o),
            PropertiesChangedEvent p => OnPropertiesChanged(p),
            FetchDueEvent f => OnFetchDue(f),
            FetchedEvent f => OnFetchedAsync(f),
            _ => Task.CompletedTask,
        };

        #region wallpapers

        private async Task OnWallpaperAsync(string? newOnDisplay)
        {
            var needed = wallpapers.Wallpapers.Any(p => !p.IsExited && Wants(p.Model));
            if (needed && !watching)
            {
                // Sends the first value to every wallpaper that wants it, the new one included.
                await StartWatchingAsync().ConfigureAwait(false);
                return;
            }
            if (!needed && watching)
            {
                StopWatching();
                return;
            }
            if (newOnDisplay == null || !watching || current == null)
            {
                return;
            }
            var player = wallpapers.Wallpapers.FirstOrDefault(p => p.Screen.Id == newOnDisplay && !p.IsExited);
            if (player != null && Wants(player.Model))
            {
                Send(player, current);
            }
        }

        private async Task StartWatchingAsync()
        {
            var c = connection!;
            generation++;
            var gen = generation;
            try
            {
                var ownerRule = new MatchRule
                {
                    Type = DBusMessageType.Signal,
                    Sender = BusService,
                    Path = BusPath,
                    Interface = BusService,
                    Member = "NameOwnerChanged",
                    Arg0Namespace = busNamespace,
                };
                matches.Add(await c.AddMatchAsync(ownerRule, ReadOwnerChanged,
                    (Notification<(string Name, string OldOwner, string NewOwner)> n) =>
                    {
                        if (n.HasValue)
                        {
                            Post(new OwnerChangedEvent(gen, n.Value.Name, n.Value.OldOwner, n.Value.NewOwner));
                        }
                    }, emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false));

                // Senders are unique names; they are mapped to players through the owners known from the scan and
                // NameOwnerChanged.
                var propertiesRule = new MatchRule
                {
                    Type = DBusMessageType.Signal,
                    Path = ObjectPath,
                    Interface = "org.freedesktop.DBus.Properties",
                    Member = "PropertiesChanged",
                    Arg0 = PlayerInterface,
                };
                matches.Add(await c.AddMatchAsync(propertiesRule, static (Message m, object? _) => m.SenderAsString ?? "",
                    (Notification<string> n) =>
                    {
                        if (n.HasValue)
                        {
                            Post(new PropertiesChangedEvent(gen, n.Value));
                        }
                    }, emitOnCapturedContext: false, ObserverFlags.None).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn("Now playing: cannot watch the MPRIS players: " + ex.Message);
                StopWatching();
                return;
            }
            watching = true;
            Logger.Debug("Now playing: watching the MPRIS players.");

            // The players already present, read before the first value is sent.
            string[] names;
            try
            {
                names = await c.ListServicesAsync().WaitAsync(CallTimeout, disposing.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn("Now playing: cannot list the bus names: " + ex.Message);
                names = [];
            }
            var reads = new List<Task<FetchedEvent>>();
            foreach (var name in names.Where(IsPlayerName))
            {
                string owner;
                try
                {
                    owner = await GetNameOwnerAsync(c, name).WaitAsync(CallTimeout, disposing.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Debug($"Now playing: {name} has no owner: {ex.Message}");
                    continue;
                }
                if (players.ContainsKey(name))
                {
                    continue;
                }
                var state = new PlayerState(name, owner) { Fetching = true };
                players[name] = state;
                reads.Add(FetchAsync(c, gen, state));
            }
            foreach (var fetched in await Task.WhenAll(reads).ConfigureAwait(false))
            {
                Apply(fetched);
            }
            await RecomputeAsync().ConfigureAwait(false);
        }

        private void StopWatching()
        {
            generation++;
            foreach (var match in matches)
            {
                try
                {
                    match.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Debug("Now playing: removing a match rule failed: " + ex.Message);
                }
            }
            var was = watching;
            matches.Clear();
            players.Clear();
            current = null;
            currentText = null;
            watching = false;
            if (was)
            {
                Logger.Debug("Now playing: stopped watching the MPRIS players.");
            }
        }

        #endregion

        #region players

        private bool IsPlayerName(string name) =>
            name == busNamespace
            || (name.Length > busNamespace.Length && name[busNamespace.Length] == '.' && name.StartsWith(busNamespace, StringComparison.Ordinal));

        private async Task OnOwnerChangedAsync(OwnerChangedEvent e)
        {
            if (e.Generation != generation || !IsPlayerName(e.Name))
            {
                return;
            }
            if (players.TryGetValue(e.Name, out var known) && known.Owner == e.NewOwner)
            {
                // Already found by the initial scan.
                return;
            }
            var changed = false;
            if (players.Remove(e.Name, out var old))
            {
                Logger.Debug($"Now playing: {e.Name} ({old.Owner}) left.");
                changed = true;
            }
            if (!string.IsNullOrEmpty(e.NewOwner))
            {
                var state = new PlayerState(e.Name, e.NewOwner);
                players[e.Name] = state;
                Logger.Debug($"Now playing: {e.Name} ({e.NewOwner}) appeared.");
                ScheduleFetch(state, TimeSpan.Zero);
            }
            if (changed)
            {
                await RecomputeAsync().ConfigureAwait(false);
            }
        }

        private Task OnPropertiesChanged(PropertiesChangedEvent e)
        {
            if (e.Generation != generation)
            {
                return Task.CompletedTask;
            }
            foreach (var state in players.Values.Where(p => p.Owner == e.Sender))
            {
                ScheduleFetch(state, debounce);
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Reads the player's properties after <paramref name="delay"/>; changes until then share that read. A change
        /// during a read gives one more read once it finished.
        /// </summary>
        private void ScheduleFetch(PlayerState state, TimeSpan delay)
        {
            if (state.Fetching)
            {
                state.Dirty = true;
                return;
            }
            if (state.Scheduled)
            {
                return;
            }
            state.Scheduled = true;
            var due = new FetchDueEvent(generation, state.Name, state.Owner);
            if (delay <= TimeSpan.Zero)
            {
                Post(due);
                return;
            }
            _ = Task.Delay(delay, disposing.Token).ContinueWith(t =>
            {
                if (!t.IsCanceled)
                {
                    Post(due);
                }
            }, TaskScheduler.Default);
        }

        private Task OnFetchDue(FetchDueEvent e)
        {
            if (e.Generation != generation || !players.TryGetValue(e.Name, out var state) || state.Owner != e.Owner)
            {
                return Task.CompletedTask;
            }
            state.Scheduled = false;
            state.Fetching = true;
            var c = connection!;
            _ = FetchAsync(c, e.Generation, state).ContinueWith(t => Post(t.Result), TaskScheduler.Default);
            return Task.CompletedTask;
        }

        /// <summary>GetAll of the player's properties; never throws, a failure is in the result.</summary>
        private async Task<FetchedEvent> FetchAsync(DBusConnection c, int gen, PlayerState state)
        {
            try
            {
                var proxy = new Player(c, state.Owner, ObjectPath);
                var properties = await proxy.GetNullablePropertiesAsync().WaitAsync(CallTimeout, disposing.Token).ConfigureAwait(false);
                return new FetchedEvent(gen, state.Name, state.Owner, properties.PlaybackStatus, properties.Metadata, null);
            }
            catch (Exception ex)
            {
                return new FetchedEvent(gen, state.Name, state.Owner, null, null, ex);
            }
        }

        private async Task OnFetchedAsync(FetchedEvent e)
        {
            if (Apply(e))
            {
                await RecomputeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Stores a read; true when the selection may have changed.</summary>
        private bool Apply(FetchedEvent e)
        {
            if (e.Generation != generation || !players.TryGetValue(e.Name, out var state) || state.Owner != e.Owner)
            {
                return false;
            }
            state.Fetching = false;
            if (e.Error != null)
            {
                if (e.Error is OperationCanceledException && disposing.IsCancellationRequested)
                {
                    return false;
                }
                Logger.Debug($"Now playing: reading {e.Name} failed, dropping it: {e.Error.Message}");
                players.Remove(e.Name);
                return true;
            }
            var status = e.PlaybackStatus ?? state.Status;
            var track = e.Metadata != null ? MprisTrack.FromMetadata(e.Metadata) : state.Track;
            var key = TrackKey(track);
            if (status != state.Status || key != state.TrackKey)
            {
                state.ChangedSequence = ++sequence;
                if (status == "Playing" && state.Status != "Playing")
                {
                    state.PlayingSequence = state.ChangedSequence;
                }
                state.Status = status;
                state.Track = track;
                state.TrackKey = key;
            }
            if (state.Dirty)
            {
                state.Dirty = false;
                ScheduleFetch(state, debounce);
            }
            return true;
        }

        private static string? TrackKey(MprisTrack? t) =>
            t == null ? null : string.Join("\u001f", t.TrackId, t.Title, t.Artist, t.Album, t.AlbumArtist, t.TrackNumber, string.Join(",", t.Genres), t.ArtUrl);

        private PlayerState? Select() =>
            players.Values.Where(p => p.Status == "Playing").MaxBy(p => p.PlayingSequence)
            ?? players.Values.Where(p => p.Status == "Paused").MaxBy(p => p.ChangedSequence);

        #endregion

        #region sending

        /// <summary>
        /// Computes the message; when it changed (always after watching started), keeps it and sends it to every
        /// wallpaper that wants it.
        /// </summary>
        private async Task RecomputeAsync()
        {
            var selected = Select();
            NowPlayingInfo? info = null;
            if (selected?.Track is { } track)
            {
                var thumbnail = await art.LoadAsync(track.ArtUrl, disposing.Token).ConfigureAwait(false);
                info = NowPlayingMapper.ToInfo(track, thumbnail);
            }
            else if (selected != null)
            {
                info = NowPlayingMapper.ToInfo(new MprisTrack(), null);
            }
            var message = new LivelySystemNowPlaying { Info = info };
            var text = IpcMessageJson.Serialize(message);
            if (text == currentText)
            {
                return;
            }
            current = message;
            currentText = text;
            Logger.Info(info == null ? "Now playing: nothing" : $"Now playing: {info.Artist} - {info.Title} ({selected!.Name})");
            foreach (var player in wallpapers.Wallpapers.Where(p => !p.IsExited && Wants(p.Model)))
            {
                Send(player, message);
            }
        }

        private static void Send(IWallpaperPlayer player, LivelySystemNowPlaying message)
        {
            try
            {
                player.SendMessage(message);
            }
            catch (Exception ex)
            {
                Logger.Debug($"Now playing: sending to the player of {player.Screen.Id} failed: {ex.Message}");
            }
        }

        #endregion

        #region bus helpers

        private static (string, string, string) ReadOwnerChanged(Message message, object? _)
        {
            var reader = message.GetBodyReader();
            return (reader.ReadString(), reader.ReadString(), reader.ReadString());
        }

        private static Task<string> GetNameOwnerAsync(DBusConnection c, string name)
        {
            var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: BusService,
                path: BusPath,
                @interface: BusService,
                signature: "s",
                member: "GetNameOwner");
            writer.WriteString(name);
            return c.CallMethodAsync(writer.CreateMessage(), static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                return reader.ReadString();
            });
        }

        #endregion

        private sealed class PlayerState(string name, string owner)
        {
            public string Name { get; } = name;
            /// <summary>Unique name of the connection that owns <see cref="Name"/>.</summary>
            public string Owner { get; } = owner;
            public string? Status { get; set; }
            public MprisTrack? Track { get; set; }
            public string? TrackKey { get; set; }
            /// <summary><see cref="sequence"/> when the player last became Playing.</summary>
            public long PlayingSequence { get; set; }
            /// <summary><see cref="sequence"/> when the status or track last changed.</summary>
            public long ChangedSequence { get; set; }
            /// <summary>A read is waiting for its debounce delay.</summary>
            public bool Scheduled { get; set; }
            /// <summary>A read is on the bus.</summary>
            public bool Fetching { get; set; }
            /// <summary>A change arrived during the read.</summary>
            public bool Dirty { get; set; }
        }

        private abstract record Event;

        /// <summary>The wallpapers changed; <see cref="NewOnDisplay"/> is the display that got a new wallpaper, if any.</summary>
        private sealed record WallpaperEvent(string? NewOnDisplay) : Event;

        private sealed record OwnerChangedEvent(int Generation, string Name, string OldOwner, string NewOwner) : Event;

        private sealed record PropertiesChangedEvent(int Generation, string Sender) : Event;

        private sealed record FetchDueEvent(int Generation, string Name, string Owner) : Event;

        private sealed record FetchedEvent(int Generation, string Name, string Owner, string? PlaybackStatus,
            Dictionary<string, VariantValue>? Metadata, Exception? Error) : Event;
    }
}
