using lively.Common;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Settings;
using lively.Core.Wallpapers;
using Tmds.DBus.Protocol;

namespace lively.Core.DBus
{
    /// <summary>
    /// Publishes the core on a D-Bus connection: the Core1 object at <see cref="Constants.DBus.CoreObjectPath"/>
    /// and a well-known bus name, whose ownership is also the single-instance lock.
    /// </summary>
    public sealed class CoreDBusServer : IAsyncDisposable
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly IWallpaperService wallpaperService;
        private readonly IDisplayManager displayManager;
        private readonly ISettingsService settingsService;
        private readonly VideoImporter importer;
        private readonly WebImporter webImporter;
        private readonly LibraryActions library;
        private readonly WallpaperPropertiesService propertiesService;
        private readonly Action quit;
        private CoreDBusHandler? handler;
        private string? busName;

        /// <param name="quit">Called (on the thread pool) when a client calls Quit.</param>
        /// <param name="importer">Serves ImportVideo.</param>
        /// <param name="webImporter">Serves ImportWeb and AddUrl.</param>
        /// <param name="library">Serves ImportPackage, ExportWallpaper and DeleteWallpaper.</param>
        /// <param name="propertiesService">Serves Get/SetWallpaperProperty(ies) and ResetWallpaperProperties.</param>
        public CoreDBusServer(IWallpaperService wallpaperService, IDisplayManager displayManager, ISettingsService settingsService,
            VideoImporter importer, WebImporter webImporter, LibraryActions library, WallpaperPropertiesService propertiesService, Action quit)
        {
            this.wallpaperService = wallpaperService;
            this.displayManager = displayManager;
            this.settingsService = settingsService;
            this.importer = importer;
            this.webImporter = webImporter;
            this.library = library;
            this.propertiesService = propertiesService;
            this.quit = quit;
        }

        /// <summary>
        /// Registers the object and requests <paramref name="name"/>.
        /// </summary>
        /// <returns>False when another connection already owns the name; nothing stays registered then.</returns>
        public async Task<bool> StartAsync(DBusConnection connection, string name = Constants.DBus.DaemonBusName)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (handler != null)
            {
                throw new InvalidOperationException("The server is already started.");
            }

            var h = new CoreDBusHandler(connection, Constants.DBus.CoreObjectPath, wallpaperService, displayManager, settingsService, importer, webImporter,
                library, propertiesService, quit);
            // The handler must be in place before the name is visible to clients.
            connection.AddMethodHandler(h);
            h.Attach();
            bool owner;
            try
            {
                owner = await connection.TryRequestNameAsync(name, RequestNameOptions.None).ConfigureAwait(false);
            }
            catch
            {
                h.Detach();
                connection.RemoveMethodHandler(h.Path);
                throw;
            }
            if (!owner)
            {
                h.Detach();
                connection.RemoveMethodHandler(h.Path);
                Logger.Info($"Bus name {name} is owned by another process.");
                return false;
            }

            handler = h;
            busName = name;
            Logger.Info($"Serving {Constants.DBus.CoreInterface} at {Constants.DBus.CoreObjectPath} as {name}.");
            return true;
        }

        /// <summary>
        /// Marks the daemon as stopping, so that GetStopping returns true until the name goes, then sends the Quitting
        /// signal, which tells clients that the daemon stops and releases its name next. It only queues the message; a
        /// failure (a closed connection) is logged. Does nothing before a successful start or after dispose.
        /// </summary>
        public void MarkStopping()
        {
            var h = handler;
            if (h == null)
            {
                return;
            }
            // First: a client that gets Quitting and starts a new daemon at once finds this one stopping.
            h.MarkStopping();
            try
            {
                h.EmitQuitting();
                Logger.Info("Sent Quitting.");
            }
            catch (Exception e)
            {
                Logger.Warn("Sending Quitting failed: " + e.Message);
            }
        }

        public async ValueTask DisposeAsync()
        {
            var h = handler;
            if (h == null)
            {
                return;
            }
            handler = null;
            h.Detach();
            // The name first: until it goes, GetStopping still answers (a missing object would look like a daemon from
            // before GetStopping, which is not stopping).
            try
            {
                if (busName != null)
                {
                    await h.Connection.ReleaseNameAsync(busName).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is DBusExceptionBase or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug("Releasing the bus name failed: " + e.Message);
            }
            try
            {
                h.Connection.RemoveMethodHandler(h.Path);
            }
            catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug("Removing the Core1 object failed: " + e.Message);
            }
        }
    }
}
