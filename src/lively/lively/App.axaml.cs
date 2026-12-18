using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using lively.Common;
using lively.Core.Library;
using lively.Helpers;
using lively.Ipc;
using lively.Services;
using Microsoft.Extensions.DependencyInjection;
using Tmds.DBus.Protocol;

namespace lively
{
    public class App : Application
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>Time lively-daemon has to take its bus name after it was started.</summary>
        private static readonly TimeSpan DaemonStartTimeout = TimeSpan.FromSeconds(10);

        /// <summary>Bound for the calls to lively-daemon while the UI exits.</summary>
        private static readonly TimeSpan ExitCallTimeout = TimeSpan.FromSeconds(2);

        /// <summary>How long the UI's exit waits for settings writes that are still pending.</summary>
        private static readonly TimeSpan ExitWriteTimeout = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Application services, available once framework initialization has completed.
        /// </summary>
        public static IServiceProvider Services { get; private set; } = null!;

        private ApplicationActivationHandler? activationHandler;
        // Set by the main window's Closing event, read on exit (see CloseBehavior). UI thread only.
        private WindowCloseReason? closeReason;
        private bool exiting;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            Directory.CreateDirectory(Path.Combine(Constants.CommonPaths.LibraryDir, "wallpapers"));
            var connection = Program.Instance?.Connection;
            Services = ConfigureServices(connection);

            IReadOnlyList<string> startupFiles = [];
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.MainWindow = Services.GetRequiredService<MainWindow>();
                PassStartupToken(desktop.MainWindow);
                desktop.MainWindow.Closing += OnMainWindowClosing;
                if (Services.GetService<ICoreClient>() is { } core)
                {
                    // Raised off the UI thread, once the library has connected the client.
                    core.Quitting += (_, _) => Dispatcher.UIThread.Post(() => OnDaemonQuitting(desktop));
                }
                if (connection != null)
                {
                    // Created here, on the UI thread, so Activate and Open run on Avalonia's dispatcher.
                    var library = Services.GetRequiredService<LibraryViewModel>();
                    activationHandler = new ApplicationActivationHandler(connection, () => desktop.MainWindow,
                        targets => library.ImportFilesAsync(targets));
                    connection.AddMethodHandler(activationHandler);
                }
                desktop.Exit += (_, _) => OnExit();
                startupFiles = FileUris.CommandLineTargets(desktop.Args ?? []);
            }

            base.OnFrameworkInitializationCompleted();
            _ = InitializeCoreAsync(connection, startupFiles);
        }

        /// <summary>
        /// The activation token this process was started with (by the tray, a launcher or a terminal) goes to the first
        /// window: its startup id before it is mapped, and the end of the startup sequence once it is open.
        /// </summary>
        private static void PassStartupToken(Window window)
        {
            if (X11StartupNotification.TakeTokenFromEnvironment() is not { } token)
            {
                return;
            }
            X11StartupNotification.SetStartupId(window, token);
            window.Opened += OnOpened;

            void OnOpened(object? sender, EventArgs e)
            {
                window.Opened -= OnOpened;
                X11StartupNotification.Complete(window, token);
            }
        }

        private static IServiceProvider ConfigureServices(DBusConnection? connection)
        {
            var services = new ServiceCollection();
            if (connection != null)
            {
                services.AddSingleton(connection);
                services.AddSingleton<ICoreClient>(_ => new CoreClient(connection));
            }
            services.AddSingleton(sp => new SettingsStore(sp.GetService<ICoreClient>(), action => Dispatcher.UIThread.Post(action)));
            services.AddSingleton(sp => new LibraryViewModel(
                sp.GetService<ICoreClient>(),
                LibraryScanner.DefaultScanFolders,
                action => Dispatcher.UIThread.Post(action),
                fileManager: new FreedesktopFileManager(connection),
                settings: sp.GetRequiredService<SettingsStore>()));
            services.AddSingleton(sp => new SettingsViewModel(sp.GetRequiredService<SettingsStore>(),
                sp.GetRequiredService<LibraryViewModel>()));
            services.AddTransient<MainWindow>();
            return services.BuildServiceProvider();
        }

        /// <param name="startupFiles">Import targets from the command line, imported once the core is reachable.</param>
        private static async Task InitializeCoreAsync(DBusConnection? connection, IReadOnlyList<string> startupFiles)
        {
            var library = Services.GetRequiredService<LibraryViewModel>();
            try
            {
                if (connection != null && !await DaemonLauncher.EnsureRunningAsync(connection, DaemonStartTimeout))
                {
                    library.SetCoreUnavailable("lively-daemon could not be started; see " + Constants.CommonPaths.LogDir + ".");
                    return;
                }
                await library.InitializeAsync();
                if (library.IsCoreAvailable && startupFiles.Count > 0)
                {
                    await library.ImportFilesAsync(startupFiles);
                }
            }
            catch (Exception e)
            {
                Logger.Error("Core initialization failed: " + e);
                library.SetCoreUnavailable("lively-daemon is not reachable: " + e.Message);
            }
        }

        /// <summary>Keeps the reason: on exit it decides whether lively-daemon quits too; only the user's close can.</summary>
        private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            closeReason = e.CloseReason;
        }

        /// <summary>
        /// lively-daemon stops (Quit, the tray's Quit or SIGTERM): the UI ends with it. The window then closes as
        /// <see cref="WindowCloseReason.ApplicationShutdown"/>, so this never calls Quit back.
        /// </summary>
        private void OnDaemonQuitting(IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (exiting)
            {
                return;
            }
            Logger.Info("lively-daemon is quitting: closing the UI.");
            desktop.Shutdown();
        }

        private void OnExit()
        {
            exiting = true;
            if (activationHandler != null)
            {
                activationHandler.Connection.RemoveMethodHandler(activationHandler.Path);
            }
            if (Services.GetService<ICoreClient>() is { } client)
            {
                var settings = Services.GetRequiredService<SettingsStore>();
                // A switch flipped just before the close is written, and the decision uses it.
                WaitForSettingsWrites(settings);
                if (closeReason is { } reason && CloseBehavior.QuitsDaemon(reason, settings))
                {
                    Logger.Info("Window closed with Close to system tray off: lively-daemon quits too.");
                    QuitDaemon(client);
                }
                client.DisposeAsync().AsTask().Wait(ExitCallTimeout);
            }
        }

        /// <summary>
        /// Waits at most <see cref="ExitWriteTimeout"/> for the settings writes that are still pending. They continue on
        /// the UI thread, so its queued jobs keep running meanwhile; window and input events are not handled. After the
        /// bound the store's <see cref="SettingsStore.Intended"/> settings still include the writes. Never throws: a
        /// queued job that throws is logged, and the wait goes on.
        /// </summary>
        private static void WaitForSettingsWrites(SettingsStore settings)
        {
            if (!settings.HasPendingWrites)
            {
                return;
            }
            var dispatcher = Dispatcher.UIThread;
            if (!dispatcher.CheckAccess())
            {
                // RunJobs does not check the thread: it would run the UI thread's jobs on this one.
                Logger.Warn("Cannot wait for the settings writes: not on the UI thread.");
                return;
            }
            var writes = settings.WaitForWritesAsync();
            var deadline = DateTime.UtcNow + ExitWriteTimeout;
            // A job's exception goes to the handler instead of out of RunJobs, which rethrows it otherwise.
            dispatcher.UnhandledException += OnJobFailed;
            try
            {
                while (!writes.IsCompleted && DateTime.UtcNow < deadline)
                {
                    try
                    {
                        dispatcher.RunJobs(DispatcherPriority.Default);
                    }
                    catch (Exception e)
                    {
                        // RunJobs' own: dispatcher processing is disabled, which Avalonia does not expose to check first,
                        // and every try fails the same way. (Or a job's, if an UnhandledExceptionFilter kept it from the
                        // handler; the app sets none.) The writes stay pending.
                        Logger.Warn("Cannot wait for the settings writes: running the UI thread's jobs failed: " + e);
                        break;
                    }
                    writes.Wait(TimeSpan.FromMilliseconds(10));
                }
            }
            finally
            {
                dispatcher.UnhandledException -= OnJobFailed;
            }
            if (!writes.IsCompleted)
            {
                Logger.Warn($"Settings writes not finished within {ExitWriteTimeout.TotalSeconds:0} s.");
            }

            static void OnJobFailed(object sender, DispatcherUnhandledExceptionEventArgs e)
            {
                Logger.Error("A UI job failed while the exit waited for the settings writes: " + e.Exception);
                e.Handled = true;
            }
        }

        /// <summary>Calls Quit and waits for the reply for at most <see cref="ExitCallTimeout"/>; a failure is logged.</summary>
        private static void QuitDaemon(ICoreClient client)
        {
            try
            {
                // On the thread pool: the reply must not need the UI thread, which waits here.
                if (!Task.Run(client.QuitAsync).Wait(ExitCallTimeout))
                {
                    Logger.Warn($"lively-daemon did not answer Quit within {ExitCallTimeout.TotalSeconds:0} s.");
                }
            }
            catch (AggregateException e)
            {
                Logger.Error("Asking lively-daemon to quit failed: " + e.InnerException?.Message);
            }
        }
    }
}
