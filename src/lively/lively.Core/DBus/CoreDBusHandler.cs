using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Settings;
using lively.Core.Wallpapers;
using lively.Ipc;
using lively.Models;
using Tmds.DBus.Protocol;

namespace lively.Core.DBus
{
    /// <summary>
    /// Serves io.github.lively_linux.Core1 on top of the core services and turns their events into signals.
    /// </summary>
    /// <remarks>
    /// Methods run on the thread pool (not on the connection's receive loop), because SetWallpaper waits
    /// for the player's handshake. Service events are raised while the service holds its lock, so their
    /// handlers only emit signals and never call back into the service.
    /// </remarks>
    internal sealed class CoreDBusHandler : DBusHandler, ICore1Handler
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
        private bool attached;
        // 1 from the first MarkStopping on; read by GetStopping on any thread.
        private int stopping;

        public CoreDBusHandler(DBusConnection connection, string path, IWallpaperService wallpaperService,
            IDisplayManager displayManager, ISettingsService settingsService, VideoImporter importer,
            WebImporter webImporter, LibraryActions library, WallpaperPropertiesService propertiesService, Action quit)
            : base(connection, path, handlesChildPaths: false, synchronizationContext: new SynchronizationContext())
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

        /// <summary>Starts forwarding service events as signals.</summary>
        public void Attach()
        {
            if (attached)
            {
                return;
            }
            attached = true;
            wallpaperService.WallpaperChanged += OnWallpaperChanged;
            wallpaperService.WallpaperError += OnWallpaperError;
            wallpaperService.PausedChanged += OnPausedChanged;
            wallpaperService.AutoPauseChanged += OnAutoPauseChanged;
            wallpaperService.WallpaperUpdated += OnWallpaperUpdated;
            propertiesService.Changed += OnPropertiesChanged;
            displayManager.DisplaysChanged += OnDisplaysChanged;
            library.Deleter.Deleted += OnWallpaperDeleted;
            settingsService.SettingsChanged += OnSettingsChanged;
        }

        public void Detach()
        {
            if (!attached)
            {
                return;
            }
            attached = false;
            wallpaperService.WallpaperChanged -= OnWallpaperChanged;
            wallpaperService.WallpaperError -= OnWallpaperError;
            wallpaperService.PausedChanged -= OnPausedChanged;
            wallpaperService.AutoPauseChanged -= OnAutoPauseChanged;
            wallpaperService.WallpaperUpdated -= OnWallpaperUpdated;
            propertiesService.Changed -= OnPropertiesChanged;
            displayManager.DisplaysChanged -= OnDisplaysChanged;
            library.Deleter.Deleted -= OnWallpaperDeleted;
            settingsService.SettingsChanged -= OnSettingsChanged;
        }

        #region methods

        public ValueTask<(string, string, (int, int, int, int), double, bool)[]> GetDisplaysAsync()
        {
            var primary = displayManager.PrimaryDisplay;
            var result = displayManager.Displays
                .Select(d => DisplayMonitorWire.ToWire(d, d.Equals(primary)))
                .ToArray();
            return ValueTask.FromResult(result);
        }

        public ValueTask<(string, string)[]> GetWallpapersAsync()
        {
            var result = wallpaperService.Wallpapers
                .Select(p => (p.Screen.Id, p.Model.LivelyInfoFolderPath))
                .OrderBy(x => x.Id, StringComparer.Ordinal)
                .ToArray();
            return ValueTask.FromResult(result);
        }

        public async ValueTask SetWallpaperAsync(string folder, string display)
        {
            var model = ResolveWallpaper(folder);
            var monitor = ResolveDisplay(display);
            Logger.Info($"D-Bus SetWallpaper {model.LivelyInfoFolderPath} on {monitor.Id}.");
            try
            {
                await wallpaperService.SetWallpaperAsync(model, monitor).ConfigureAwait(false);
            }
            catch (ArgumentException e)
            {
                throw new DBusErrorReplyException(CoreErrors.DisplayNotFound, e.Message);
            }
            catch (WallpaperNotFoundException e)
            {
                throw new DBusErrorReplyException(CoreErrors.WallpaperNotFound, e.Message);
            }
            catch (WallpaperPlayerException e)
            {
                throw new DBusErrorReplyException(CoreErrors.PlayerFailed, e.Message);
            }
            catch (WallpaperNotSupportedException e)
            {
                throw new DBusErrorReplyException(CoreErrors.NotSupported, e.Message);
            }
        }

        public async ValueTask CloseWallpaperAsync(string display)
        {
            // Unknown ids are passed on: the layout may hold an entry for a display that is unplugged.
            var id = display.Length == 0 ? ResolveDisplay(display).Id : display;
            Logger.Info($"D-Bus CloseWallpaper {id}.");
            await wallpaperService.CloseWallpaperAsync(id).ConfigureAwait(false);
        }

        public async ValueTask CloseAllWallpapersAsync()
        {
            Logger.Info("D-Bus CloseAllWallpapers.");
            await wallpaperService.CloseAllWallpapersAsync().ConfigureAwait(false);
        }

        public ValueTask<string> GetSettingsAsync()
        {
            return ValueTask.FromResult(settingsService.ToJson());
        }

        public ValueTask SetSettingsAsync(string settings)
        {
            Logger.Info("D-Bus SetSettings.");
            try
            {
                settingsService.ApplyJson(settings);
            }
            catch (ArgumentException e)
            {
                throw new DBusErrorReplyException(CoreErrors.InvalidSettings, e.Message);
            }
            return ValueTask.CompletedTask;
        }

        public async ValueTask SetPausedAsync(bool paused)
        {
            Logger.Info($"D-Bus SetPaused {paused}.");
            await wallpaperService.SetPausedAsync(paused).ConfigureAwait(false);
        }

        public ValueTask<bool> GetPausedAsync()
        {
            return ValueTask.FromResult(wallpaperService.IsPaused);
        }

        public ValueTask<string[]> GetAutoPauseAsync()
        {
            return ValueTask.FromResult(wallpaperService.AutoPauseReasons.Order(StringComparer.Ordinal).ToArray());
        }

        public async ValueTask<string> ImportVideoAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path))
            {
                throw new DBusErrorReplyException(CoreErrors.ImportFailed, $"\"{path}\" is not an absolute file path.");
            }
            if (!File.Exists(path))
            {
                throw new DBusErrorReplyException(CoreErrors.ImportFailed, $"\"{path}\" does not exist.");
            }
            Logger.Info($"D-Bus ImportVideo {path}.");
            return await RunImportAsync(() => importer.ImportAsync(path)).ConfigureAwait(false);
        }

        public async ValueTask<string> ImportWebAsync(string path)
        {
            Logger.Info($"D-Bus ImportWeb {path}.");
            return await RunImportAsync(() => webImporter.ImportAsync(path)).ConfigureAwait(false);
        }

        public async ValueTask<string> AddUrlAsync(string url)
        {
            // Not the address: it may hold a password, which WebImporter refuses without logging it.
            Logger.Info("D-Bus AddUrl.");
            return await RunImportAsync(() => Task.FromResult(webImporter.AddUrl(url))).ConfigureAwait(false);
        }

        public async ValueTask<string> ImportPackageAsync(string path)
        {
            Logger.Info($"D-Bus ImportPackage {path}.");
            return await RunImportAsync(() => library.Importer.ImportAsync(path)).ConfigureAwait(false);
        }

        public async ValueTask ExportWallpaperAsync(string folder, string path)
        {
            var model = ResolveWallpaper(folder);
            Logger.Info($"D-Bus ExportWallpaper {model.LivelyInfoFolderPath} to {path}.");
            try
            {
                await library.Exporter.ExportAsync(model, path).ConfigureAwait(false);
            }
            catch (PackageExportException e)
            {
                throw new DBusErrorReplyException(CoreErrors.Failed, e.Message);
            }
        }

        public async ValueTask DeleteWallpaperAsync(string folder)
        {
            Logger.Info($"D-Bus DeleteWallpaper {folder}.");
            try
            {
                await library.Deleter.DeleteAsync(folder).ConfigureAwait(false);
            }
            catch (WallpaperDeleteException e)
            {
                var name = e.Kind == WallpaperDeleteError.NotFound ? CoreErrors.WallpaperNotFound : CoreErrors.Failed;
                throw new DBusErrorReplyException(name, e.Message);
            }
        }

        public async ValueTask<string> GetWallpaperPropertiesAsync(string display)
        {
            var id = ResolveDisplay(display).Id;
            return await RunPropertiesAsync(() => propertiesService.GetAsync(id)).ConfigureAwait(false);
        }

        public async ValueTask SetWallpaperPropertyAsync(string display, string name, string value)
        {
            var id = ResolveDisplay(display).Id;
            // Not the value: a textbox may hold anything.
            Logger.Info($"D-Bus SetWallpaperProperty {name} on {id}.");
            await RunPropertiesAsync(async () =>
            {
                await propertiesService.SetAsync(id, name, value).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }

        public async ValueTask ResetWallpaperPropertiesAsync(string display)
        {
            var id = ResolveDisplay(display).Id;
            Logger.Info($"D-Bus ResetWallpaperProperties on {id}.");
            await RunPropertiesAsync(async () =>
            {
                await propertiesService.ResetAsync(id).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }

        public ValueTask QuitAsync()
        {
            Logger.Info("D-Bus Quit.");
            // Before the reply: a client that has it finds the daemon stopping, and got Quitting first.
            MarkStopping();
            // After the reply has been sent.
            ThreadPool.QueueUserWorkItem(_ => quit());
            return ValueTask.CompletedTask;
        }

        /// <summary>Reads only the flag: it answers until the name goes, while the services close.</summary>
        public ValueTask<bool> GetStoppingAsync()
        {
            return ValueTask.FromResult(Volatile.Read(ref stopping) != 0);
        }

        protected override void HandleException(MethodContext context, Exception ex)
        {
            if (ex is not DBusErrorReplyException)
            {
                if (ex is ObjectDisposedException)
                {
                    Logger.Warn($"D-Bus {context.Request.MemberAsString} after shutdown: {ex.Message}");
                }
                else
                {
                    Logger.Error($"D-Bus {context.Request.MemberAsString} failed: {ex}");
                }
                ex = new DBusErrorReplyException(CoreErrors.Failed, ex.Message);
            }
            base.HandleException(context, ex);
        }

        /// <summary>Runs an import; its <see cref="ImportException"/> becomes an ImportFailed error reply.</summary>
        private static async Task<string> RunImportAsync(Func<Task<string>> import)
        {
            try
            {
                return await import().ConfigureAwait(false);
            }
            catch (ImportException e)
            {
                throw new DBusErrorReplyException(CoreErrors.ImportFailed, e.Message);
            }
        }

        /// <summary>Runs a properties call; its <see cref="WallpaperPropertiesException"/> becomes a NoProperties or InvalidProperty error reply.</summary>
        private static async Task<T> RunPropertiesAsync<T>(Func<Task<T>> call)
        {
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (WallpaperPropertiesException e)
            {
                var name = e.Kind == WallpaperPropertiesError.InvalidProperty ? CoreErrors.InvalidProperty : CoreErrors.NoProperties;
                throw new DBusErrorReplyException(name, e.Message);
            }
        }

        private static LibraryModel ResolveWallpaper(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !System.IO.Path.IsPathRooted(folder))
            {
                throw new DBusErrorReplyException(CoreErrors.WallpaperNotFound, $"\"{folder}\" is not an absolute folder path.");
            }
            var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
            return LibraryScanner.ScanFolder(full)
                ?? throw new DBusErrorReplyException(CoreErrors.WallpaperNotFound, $"\"{full}\" has no readable {LibraryScanner.LivelyInfoFileName}.");
        }

        private DisplayMonitor ResolveDisplay(string display)
        {
            if (display.Length == 0)
            {
                return displayManager.PrimaryDisplay
                    ?? throw new DBusErrorReplyException(CoreErrors.DisplayNotFound, "No display is connected.");
            }
            if (display == DisplayMonitor.SpanId)
            {
                var all = displayManager.Displays;
                return all.Count > 0
                    ? SpanDisplay.From(all)
                    : throw new DBusErrorReplyException(CoreErrors.DisplayNotFound, "No display is connected to span.");
            }
            return displayManager.FindById(display)
                ?? throw new DBusErrorReplyException(CoreErrors.DisplayNotFound, $"Display \"{display}\" is not connected.");
        }

        #endregion

        /// <summary>
        /// The first call makes GetStopping return true, then sends Quitting; later calls do nothing. Sending only queues
        /// the message; a failure (a closed connection) is logged.
        /// </summary>
        public void MarkStopping()
        {
            if (Interlocked.Exchange(ref stopping, 1) != 0)
            {
                return;
            }
            try
            {
                Connection.EmitQuitting(Path);
                Logger.Info("Sent Quitting.");
            }
            catch (Exception e)
            {
                Logger.Warn("Sending Quitting failed: " + e.Message);
            }
        }

        #region signals (raised with the service lock held: emit only)

        private void OnWallpaperChanged(object? sender, WallpaperChangedEventArgs e)
        {
            Connection.EmitWallpaperChanged(Path, e.DisplayId, e.FolderPath ?? string.Empty);
        }

        private void OnWallpaperError(object? sender, WallpaperErrorEventArgs e)
        {
            Connection.EmitError(Path, e.DisplayId, e.Error.Message);
        }

        private void OnDisplaysChanged(object? sender, EventArgs e)
        {
            Connection.EmitDisplaysChanged(Path);
        }

        private void OnPausedChanged(object? sender, bool paused)
        {
            Connection.EmitPausedChanged(Path, paused);
        }

        private void OnAutoPauseChanged(object? sender, IReadOnlyList<string> reasons)
        {
            Connection.EmitAutoPauseChanged(Path, reasons.ToArray());
        }

        private void OnWallpaperUpdated(object? sender, WallpaperUpdatedEventArgs e)
        {
            Connection.EmitWallpaperUpdated(Path, e.FolderPath);
        }

        private void OnPropertiesChanged(object? sender, string display)
        {
            Connection.EmitWallpaperPropertiesChanged(Path, display);
        }

        private void OnWallpaperDeleted(object? sender, string folder)
        {
            Connection.EmitWallpaperDeleted(Path, folder);
        }

        private void OnSettingsChanged(object? sender, SettingsModel settings)
        {
            Connection.EmitSettingsChanged(Path, JsonSettingsService.Serialize(settings));
        }

        #endregion
    }
}
