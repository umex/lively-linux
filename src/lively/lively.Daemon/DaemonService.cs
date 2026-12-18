using lively.Common;
using lively.Core.DBus;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.NowPlaying;
using lively.Core.Power;
using lively.Core.Settings;
using lively.Core.Tray;
using lively.Core.Wallpapers;
using lively.Models;
using Microsoft.Extensions.Hosting;
using Tmds.DBus.Protocol;

namespace lively.Daemon
{
    /// <summary>
    /// Connects to the session bus, publishes the core as <see cref="Constants.DBus.DaemonBusName"/>,
    /// starts display watching, the now-playing service, the tray icon and the power rules (on the system bus), and
    /// restores the saved wallpapers. Stopping marks the daemon stopping and sends Quitting, then closes every player.
    /// Keeps the login autostart entry in line with <see cref="SettingsModel.Startup"/>.
    /// </summary>
    public sealed class DaemonService : IHostedService
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly DaemonOptions options;
        private readonly DaemonExitCode exitCode;
        private readonly IHostApplicationLifetime lifetime;
        private readonly IWallpaperService wallpaperService;
        private readonly IDisplayManager displayManager;
        private readonly ISettingsService settingsService;
        private readonly VideoImporter importer;
        private readonly WebImporter webImporter;
        private readonly LibraryActions library;
        private readonly WallpaperPropertiesService propertiesService;
        private readonly NowPlayingService nowPlaying;
        private readonly CancellationTokenSource stopping = new();
        /// <summary>How long the restore waits for the power rules' first state.</summary>
        private static readonly TimeSpan PowerStartWait = TimeSpan.FromSeconds(10);
        private DBusConnection? connection;
        private CoreDBusServer? server;
        private TrayIcon? tray;
        // Set by the power rules' start in the background.
        private volatile DBusConnection? systemBus;
        private volatile DBusPowerMonitor? powerMonitor;
        private volatile PowerPauseRules? powerRules;
        private Task powerTask = Task.CompletedTask;
        private Task? restoreTask;
        // Settings change on D-Bus handler threads; one writer at a time.
        private readonly object autostartLock = new();
        private UserInstaller? installer;

        public DaemonService(DaemonOptions options, DaemonExitCode exitCode, IHostApplicationLifetime lifetime,
            IWallpaperService wallpaperService, IDisplayManager displayManager, ISettingsService settingsService, VideoImporter importer,
            WebImporter webImporter, LibraryActions library, WallpaperPropertiesService propertiesService, NowPlayingService nowPlaying)
        {
            this.options = options;
            this.exitCode = exitCode;
            this.lifetime = lifetime;
            this.wallpaperService = wallpaperService;
            this.displayManager = displayManager;
            this.settingsService = settingsService;
            this.importer = importer;
            this.webImporter = webImporter;
            this.library = library;
            this.propertiesService = propertiesService;
            this.nowPlaying = nowPlaying;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var address = DBusAddress.Session;
            if (string.IsNullOrEmpty(address))
            {
                Fail(DaemonExitCode.NoSessionBus, "No D-Bus session bus (DBUS_SESSION_BUS_ADDRESS is not set).");
                return;
            }

            connection = new DBusConnection(address);
            try
            {
                await connection.ConnectAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException)
            {
                Fail(DaemonExitCode.NoSessionBus, $"Cannot connect to the session bus {address}: {e.Message}");
                return;
            }

            // Work folders written after this belong to this daemon's own imports and deletes.
            var sweepCutoff = DateTime.UtcNow.AddSeconds(-2);
            server = new CoreDBusServer(wallpaperService, displayManager, settingsService, importer, webImporter, library, propertiesService, Quit);
            if (!await server.StartAsync(connection, Constants.DBus.DaemonBusName).ConfigureAwait(false))
            {
                server = null;
                Fail(DaemonExitCode.AlreadyRunning, $"lively-daemon is already running ({Constants.DBus.DaemonBusName} is owned).");
                return;
            }

            // Only now: owning the bus name means no other daemon is working in the library.
            _ = Task.Run(() =>
            {
                try
                {
                    library.SweepWorkFolders(sweepCutoff);
                }
                catch (Exception e)
                {
                    Logger.Error("Sweeping the library's work folders failed: " + e);
                }
            });

            try
            {
                await nowPlaying.StartAsync(connection).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Wallpapers just get no now-playing track.
                Logger.Error("Starting the now-playing service failed: " + e);
            }

            tray = new TrayIcon(wallpaperService, settingsService, new UiLauncher(), QuitFromTray, Path.Combine(AppContext.BaseDirectory, "icons"));
            try
            {
                await tray.StartAsync(connection).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // The daemon works without its icon.
                Logger.Error("Starting the tray icon failed: " + e);
            }

            // In the background: the system bus must not hold up the start. The restore waits for it (see RestoreAsync).
            powerTask = Task.Run(StartPowerRulesAsync);

            settingsService.SettingsChanged += OnSettingsChanged;
            ApplyAutostart(settingsService.Settings.Startup);

            displayManager.Start();
            Logger.Info("Displays: " + string.Join("; ", displayManager.Displays));
            if (options.NoRestore)
            {
                Logger.Info("Not restoring the wallpaper layout (--no-restore).");
            }
            else
            {
                restoreTask = Task.Run(RestoreAsync);
            }
            _ = WatchDisconnectAsync(connection);
            Logger.Info($"lively-daemon {Environment.ProcessId} ready.");
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            stopping.Cancel();
            if (server == null)
            {
                connection?.Dispose();
                return;
            }

            Logger.Info("Stopping.");
            // Before anything closes: an open UI closes with the daemon, and a UI that starts now waits for this daemon
            // to go (GetStopping) before it starts a new one. Core1 Quit and the tray's Quit did this already; SIGTERM
            // does it here. Only queued: it never holds up the stop.
            server.MarkStopping();
            settingsService.SettingsChanged -= OnSettingsChanged;
            // First, so the icon goes away at once and its menu is not used while the wallpapers close.
            if (tray != null)
            {
                await tray.DisposeAsync().ConfigureAwait(false);
            }
            if (restoreTask != null)
            {
                await restoreTask.ConfigureAwait(false);
            }
            await StopPowerRulesAsync().ConfigureAwait(false);
            try
            {
                await wallpaperService.ShutdownAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.Error("Closing the wallpapers failed: " + e);
            }
            try
            {
                await nowPlaying.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.Error("Stopping the now-playing service failed: " + e);
            }
            await server.DisposeAsync().ConfigureAwait(false);
            connection?.Dispose();
            Logger.Info("Stopped.");
        }

        /// <summary>
        /// Connects to the system bus and starts the power monitor and rules; never throws. Without a system bus the
        /// daemon runs without power rules.
        /// </summary>
        private async Task StartPowerRulesAsync()
        {
            var address = DBusAddress.System;
            if (string.IsNullOrEmpty(address))
            {
                Logger.Warn("No D-Bus system bus address: no power rules (pause on battery, pause in power-saver mode).");
                return;
            }
            // Set first, so that stopping can end a connect or call that hangs.
            var bus = systemBus = new DBusConnection(address);
            try
            {
                await bus.ConnectAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException && !stopping.IsCancellationRequested)
            {
                Logger.Warn($"Cannot connect to the system bus {address}: {e.Message}. No power rules (pause on battery, pause in power-saver mode).");
                return;
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            var monitor = new DBusPowerMonitor(bus);
            var rules = new PowerPauseRules(wallpaperService, settingsService, monitor);
            powerMonitor = monitor;
            powerRules = rules;
            try
            {
                await monitor.StartAsync().ConfigureAwait(false);
                await rules.StartAsync().ConfigureAwait(false);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Logger.Error("Starting the power rules failed: " + e);
            }
        }

        /// <summary>Stops the power rules before the wallpapers close, so that they do not pause or resume them.</summary>
        private async Task StopPowerRulesAsync()
        {
            try
            {
                // Ends a start that still waits: the monitor's first state, or a connect or call on a hung bus.
                if (powerMonitor is { } waiting)
                {
                    await waiting.DisposeAsync().ConfigureAwait(false);
                }
                systemBus?.Dispose();
                await powerTask.ConfigureAwait(false);
                if (powerRules is { } rules)
                {
                    await rules.DisposeAsync().ConfigureAwait(false);
                }
                if (powerMonitor is { } monitor)
                {
                    await monitor.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                Logger.Error("Stopping the power rules failed: " + e);
            }
        }

        private async Task RestoreAsync()
        {
            // The first power state, so that wallpapers start paused when a power rule applies. Bounded: a hung system
            // bus must not keep the wallpapers away (they are then paused when the rules apply).
            await Task.WhenAny(powerTask, Task.Delay(PowerStartWait, stopping.Token)).ConfigureAwait(false);
            try
            {
                await wallpaperService.RestoreWallpaperAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
                Logger.Error("Restoring the wallpapers failed: " + e);
            }
        }

        private void OnSettingsChanged(object? sender, SettingsModel settings) => ApplyAutostart(settings.Startup);

        /// <summary>Writes or removes the autostart entry; a failure is logged, never fatal.</summary>
        private void ApplyAutostart(bool enabled)
        {
            lock (autostartLock)
            {
                try
                {
                    installer ??= new UserInstaller(Constants.CommonPaths.XdgDataHome, Constants.CommonPaths.XdgConfigHome,
                        Path.Combine(AppContext.BaseDirectory, "data"), PlayerExecutableResolver.Resolve("lively-daemon", []), ui: null);
                    installer.SetAutostart(enabled);
                }
                catch (Exception e)
                {
                    Logger.Error($"Cannot {(enabled ? "write" : "remove")} the autostart entry: {e.Message}");
                }
            }
        }

        private async Task WatchDisconnectAsync(DBusConnection c)
        {
            var reason = await c.DisconnectedAsync().ConfigureAwait(false);
            if (stopping.IsCancellationRequested)
            {
                return;
            }
            Logger.Error("Lost the session bus connection: " + reason?.Message);
            exitCode.Value = DaemonExitCode.Failure;
            lifetime.StopApplication();
        }

        /// <summary>Core1 Quit, after its reply: Core1 marked the daemon stopping before the reply.</summary>
        private void Quit()
        {
            Logger.Info("Quit requested over D-Bus.");
            lifetime.StopApplication();
        }

        /// <summary>
        /// The tray's Quit. As for Core1 Quit, the daemon is stopping (and Quitting sent) from the request on, not only
        /// once the host calls StopAsync.
        /// </summary>
        private void QuitFromTray()
        {
            Logger.Info("Quit requested from the tray icon.");
            server?.MarkStopping();
            lifetime.StopApplication();
        }

        private void Fail(int code, string message)
        {
            Logger.Error(message);
            exitCode.Value = code;
            lifetime.StopApplication();
        }
    }
}
