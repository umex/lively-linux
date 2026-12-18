using lively.Core.Settings;
using lively.Core.Tray.DBus;
using lively.Core.Wallpapers;
using lively.Models;
using Tmds.DBus.Protocol;

namespace lively.Core.Tray
{
    /// <summary>
    /// lively-daemon's tray icon: a StatusNotifierItem at <see cref="ItemPath"/> with its com.canonical.dbusmenu menu at
    /// <see cref="MenuPath"/>, on the daemon's connection, shown from <see cref="StartAsync"/> until dispose.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Showing exports both objects, takes a bus name of its own (<see cref="ItemNamePrefix"/>-&lt;pid&gt;-&lt;n&gt;)
    /// and passes that name to <c>RegisterStatusNotifierItem</c> of <see cref="WatcherName"/>. Hiding releases the
    /// name and removes the objects. A watcher forgets an item only when the item's bus name loses its owner; the
    /// daemon's connection and its other name stay, so the item needs a name it can give up. Each show takes a new
    /// name.
    /// </para>
    /// <para>
    /// The watcher's name is followed: whenever it gets a new owner (in Plasma 6, kded6 restarted) the item registers
    /// again. Without a watcher the icon waits for one, and the daemon runs as usual.
    /// </para>
    /// <para>
    /// Phase 6.5: <see cref="SettingsModel.ShowTrayIcon"/> is not used for now, so the icon is always shown. The code
    /// that follows the setting is commented out and can come back with it; see REVIVAL_PLAN.md.
    /// </para>
    /// <para>
    /// Showing, hiding and registering run one at a time. Pause, automatic pause and wallpaper changes (raised with the
    /// wallpaper service's lock held) are only queued; the menu then sends ItemsPropertiesUpdated for the entries that
    /// changed, and the item NewToolTip when its description changed.
    /// </para>
    /// </remarks>
    public sealed class TrayIcon : IAsyncDisposable, ITrayActions
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string ItemPath = "/StatusNotifierItem";
        public const string MenuPath = "/MenuBar";
        public const string WatcherName = "org.kde.StatusNotifierWatcher";
        public const string WatcherPath = "/StatusNotifierWatcher";
        public const string ItemNamePrefix = "org.kde.StatusNotifierItem";
        /// <summary>Bound for a registration, so a hung watcher cannot hold up showing and hiding.</summary>
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);
        private static int itemCount;

        private readonly IWallpaperService wallpapers;
        private readonly ISettingsService settings;
        private readonly IUiLauncher ui;
        private readonly Action quit;
        private readonly string iconThemePath;
        private readonly string watcherName;
        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly CancellationTokenSource disposing = new();
        private readonly object stateLock = new();
        private DBusConnection? connection;
        private NameOwnerWatcher? watcher;
        private Task? watchLoop;
        private int disposed;
        private volatile bool wanted;
        private string? activationToken;

        // Changed with the gate held.
        private string? watcherOwner;
        private volatile string? itemName;

        // Changed with stateLock held; null while hidden.
        private StatusNotifierItemHandler? item;
        private TrayMenuHandler? menu;
        private TrayMenuState? sent;

        /// <param name="ui">Opens the UI (left click, Open Lively).</param>
        /// <param name="quit">Called (on the thread pool) for Quit.</param>
        /// <param name="iconThemePath">Icon theme base directory that holds the icon in the build (IconThemePath).</param>
        public TrayIcon(IWallpaperService wallpapers, ISettingsService settings, IUiLauncher ui, Action quit, string iconThemePath)
            : this(wallpapers, settings, ui, quit, iconThemePath, WatcherName)
        {
        }

        /// <param name="watcherName">The watcher's bus name; tests use a private one.</param>
        internal TrayIcon(IWallpaperService wallpapers, ISettingsService settings, IUiLauncher ui, Action quit, string iconThemePath, string watcherName)
        {
            ArgumentNullException.ThrowIfNull(wallpapers);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(ui);
            ArgumentNullException.ThrowIfNull(quit);
            this.wallpapers = wallpapers;
            this.settings = settings;
            this.ui = ui;
            this.quit = quit;
            this.iconThemePath = iconThemePath;
            this.watcherName = watcherName;
        }

        /// <summary>The item's own bus name while shown, else null.</summary>
        public string? ItemName => itemName;

        public bool IsShown => itemName != null;

        /// <summary>The first show (and registration) after <see cref="StartAsync"/>; it never fails.</summary>
        internal Task InitialUpdate { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// Follows the watcher on <paramref name="connection"/>, which stays owned by the caller, and shows the icon in
        /// the background (<see cref="InitialUpdate"/>). Returns once the watcher's name is followed; only a broken
        /// connection makes it throw.
        /// </summary>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        public async Task StartAsync(DBusConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
            if (Interlocked.CompareExchange(ref this.connection, connection, null) != null)
            {
                throw new InvalidOperationException("The tray icon is already started.");
            }

            watcher = await connection.WatchNameOwnerAsync(watcherName).ConfigureAwait(false);
            var owner = watcher.GetCurrentOwner();
            watcherOwner = owner;
            if (owner == null)
            {
                Logger.Info($"No {watcherName} on the bus: the tray icon registers once a system tray starts.");
            }

            // Phase 6.5: ShowTrayIcon is not used for now; see REVIVAL_PLAN.md.
            // // Subscribed first: a change made meanwhile is then either read here or queued by the handler.
            // settings.SettingsChanged += OnSettingsChanged;
            // wanted = settings.Settings.ShowTrayIcon;
            wanted = true;
            wallpapers.PausedChanged += OnPausedChanged;
            wallpapers.AutoPauseChanged += OnAutoPauseChanged;
            wallpapers.WallpaperChanged += OnWallpaperChanged;
            // if (!wanted)
            // {
            //     Logger.Info("Tray icon off (ShowTrayIcon is false).");
            // }
            // Not awaited: registering may wait for the watcher, which must not hold up the daemon's start.
            InitialUpdate = Task.Run(ReconcileAsync);
            watchLoop = Task.Run(() => WatchAsync(watcher, owner));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }
            // Not subscribed since Phase 6.5; removing it does nothing.
            settings.SettingsChanged -= OnSettingsChanged;
            wallpapers.PausedChanged -= OnPausedChanged;
            wallpapers.AutoPauseChanged -= OnAutoPauseChanged;
            wallpapers.WallpaperChanged -= OnWallpaperChanged;
            disposing.Cancel();
            if (watchLoop != null)
            {
                await watchLoop.ConfigureAwait(false);
            }
            watcher?.Dispose();

            // Waits for a show or hide in progress; their calls are bounded or cancelled.
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (connection != null && itemName != null)
                {
                    await HideAsync(connection).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                Logger.Debug("Removing the tray icon failed: " + e.Message);
            }
            finally
            {
                gate.Release();
            }
        }

        #region ITrayActions

        public TrayMenuState State => new(wallpapers.IsPaused, wallpapers.Wallpapers.Count > 0,
            StatusNotifierItemHandler.AutoPauseText(wallpapers.AutoPauseReasons));

        void ITrayActions.ProvideActivationToken(string token) => Volatile.Write(ref activationToken, token);

        Task ITrayActions.OpenUiAsync()
        {
            var c = connection ?? throw new InvalidOperationException("The tray icon is not started.");
            // A token is good for one activation.
            return ui.OpenAsync(c, Interlocked.Exchange(ref activationToken, null));
        }

        Task ITrayActions.SetPausedAsync(bool paused) => wallpapers.SetPausedAsync(paused);

        Task ITrayActions.CloseAllWallpapersAsync() => wallpapers.CloseAllWallpapersAsync();

        void ITrayActions.Quit() => quit();

        #endregion

        /// <summary>Raised with the settings service's replace lock held: only queues. Not subscribed since Phase 6.5.</summary>
        private void OnSettingsChanged(object? sender, SettingsModel s)
        {
            // Phase 6.5: ShowTrayIcon is not used for now; see REVIVAL_PLAN.md.
            // wanted = s.ShowTrayIcon;
            _ = Task.Run(ReconcileAsync);
        }

        /// <summary>Raised with the wallpaper service's lock held: only queues.</summary>
        private void OnPausedChanged(object? sender, bool paused) => ThreadPool.QueueUserWorkItem(_ => Refresh());

        /// <summary>Raised with the wallpaper service's lock held: only queues.</summary>
        private void OnAutoPauseChanged(object? sender, IReadOnlyList<string> reasons) => ThreadPool.QueueUserWorkItem(_ => Refresh());

        /// <summary>Raised with the wallpaper service's lock held: only queues.</summary>
        private void OnWallpaperChanged(object? sender, WallpaperChangedEventArgs e) => ThreadPool.QueueUserWorkItem(_ => Refresh());

        /// <summary>Shows or hides the icon to match <see cref="wanted"/>.</summary>
        private async Task ReconcileAsync()
        {
            var c = connection;
            if (c == null)
            {
                return;
            }
            try
            {
                await gate.WaitAsync(disposing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                if (Volatile.Read(ref disposed) == 1)
                {
                    return;
                }
                if (wanted && itemName == null)
                {
                    await ShowAsync(c).ConfigureAwait(false);
                }
                else if (!wanted && itemName != null)
                {
                    await HideAsync(c).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (disposing.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Logger.Error("Updating the tray icon failed: " + e);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>With the gate held.</summary>
        private async Task ShowAsync(DBusConnection c)
        {
            var name = $"{ItemNamePrefix}-{Environment.ProcessId}-{Interlocked.Increment(ref itemCount)}";
            var i = new StatusNotifierItemHandler(c, ItemPath, MenuPath, iconThemePath, this);
            var m = new TrayMenuHandler(c, MenuPath, this);
            // The objects must be in place before the host can find them through the name.
            c.AddMethodHandlers([i, m]);
            bool owner;
            try
            {
                owner = await c.TryRequestNameAsync(name, RequestNameOptions.None).ConfigureAwait(false);
            }
            catch
            {
                RemoveObjects(c);
                throw;
            }
            if (!owner)
            {
                RemoveObjects(c);
                Logger.Warn($"Bus name {name} is owned by another connection: no tray icon.");
                return;
            }
            lock (stateLock)
            {
                item = i;
                menu = m;
                sent = State;
            }
            itemName = name;
            Logger.Info($"Tray icon shown as {name}.");
            if (watcherOwner != null)
            {
                await RegisterAsync(c, name).ConfigureAwait(false);
            }
        }

        /// <summary>With the gate held. Releasing the name is what makes the watcher drop the item.</summary>
        private async Task HideAsync(DBusConnection c)
        {
            var name = itemName!;
            itemName = null;
            lock (stateLock)
            {
                item = null;
                menu = null;
                sent = null;
            }
            try
            {
                await c.ReleaseNameAsync(name).ConfigureAwait(false);
            }
            catch (Exception e) when (e is DBusExceptionBase or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug($"Releasing {name} failed: {e.Message}");
            }
            finally
            {
                // Whatever the release did: objects left behind would make every later show fail to export them.
                RemoveObjects(c);
            }
            Logger.Info($"Tray icon hidden (released {name}).");
        }

        private static void RemoveObjects(DBusConnection c)
        {
            c.RemoveMethodHandler(ItemPath);
            c.RemoveMethodHandler(MenuPath);
        }

        /// <summary>With the gate held; a failure is logged, the next watcher owner tries again.</summary>
        private async Task RegisterAsync(DBusConnection c, string name)
        {
            try
            {
                await new StatusNotifierWatcher(c, watcherName, WatcherPath).RegisterStatusNotifierItemAsync(name)
                    .WaitAsync(CallTimeout, disposing.Token).ConfigureAwait(false);
                Logger.Info($"Registered the tray icon {name} with {watcherName}.");
            }
            catch (Exception e) when (e is DBusExceptionBase or TimeoutException)
            {
                Logger.Warn($"Registering the tray icon with {watcherName} failed: {e.Message}");
            }
        }

        /// <summary>Registers the item again whenever the watcher's name gets a new owner.</summary>
        private async Task WatchAsync(NameOwnerWatcher w, string? owner)
        {
            var ct = disposing.Token;
            try
            {
                while (true)
                {
                    if (owner == null)
                    {
                        owner = await w.WaitForOwnerAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        using (var changed = CancellationTokenSource.CreateLinkedTokenSource(ct, w.GetOwnerChangedCancellationToken(owner)))
                        {
                            try
                            {
                                await Task.Delay(Timeout.Infinite, changed.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                            }
                        }
                        ct.ThrowIfCancellationRequested();
                        owner = w.GetCurrentOwner();
                    }
                    await OnWatcherOwnerAsync(owner, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Logger.Warn($"Stopped following {watcherName}: {e.Message}");
            }
        }

        private async Task OnWatcherOwnerAsync(string? owner, CancellationToken ct)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                watcherOwner = owner;
                if (owner == null)
                {
                    Logger.Info($"{watcherName} left the bus: the tray icon registers again when it is back.");
                    return;
                }
                Logger.Info($"{watcherName} is owned by {NameOwnerWatcher.GetOwnerBusName(owner)}.");
                if (itemName is { } name && connection is { } c)
                {
                    await RegisterAsync(c, name).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>Sends the menu and tooltip changes since the last call while the icon is shown.</summary>
        private void Refresh()
        {
            try
            {
                lock (stateLock)
                {
                    if (sent is not { } before || item == null || menu == null)
                    {
                        return;
                    }
                    var after = State;
                    if (after == before)
                    {
                        return;
                    }
                    sent = after;
                    menu.EmitChanges(before, after);
                    if (StatusNotifierItemHandler.ToolTipText(before) != StatusNotifierItemHandler.ToolTipText(after))
                    {
                        item.EmitToolTipChanged();
                    }
                }
            }
            catch (Exception e)
            {
                // A closed connection during shutdown.
                Logger.Debug("Updating the tray menu failed: " + e.Message);
            }
        }
    }
}
