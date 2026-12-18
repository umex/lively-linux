using lively.Common;
using lively.Core.Wallpapers;
using lively.Ipc;
using Tmds.DBus.Protocol;
using FreeDesktopApplication = lively.Ipc.DBus.FreeDesktop.Application;

namespace lively.Core.Tray
{
    /// <summary>Opens the UI for the tray icon.</summary>
    public interface IUiLauncher
    {
        /// <summary>
        /// Shows the UI's window: org.freedesktop.Application.Activate when the UI owns its bus name, else starts the UI.
        /// </summary>
        /// <param name="activationToken">An XDG activation token from the tray host, so the window may take the focus.</param>
        Task OpenAsync(DBusConnection connection, string? activationToken);
    }

    /// <summary>
    /// <see cref="IUiLauncher"/> for the UI <c>lively</c>: deployed next to lively-daemon (the UI's build copies the
    /// daemon into its folder, and <c>--install-user</c> run from there points the activation file at it), else the
    /// installed launcher's program, else <c>lively</c> on PATH (<see cref="UiExecutableResolver"/>). When there is none,
    /// or it cannot be started, a desktop notification says so.
    /// </summary>
    public sealed class UiLauncher : IUiLauncher
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string ExecutableName = "lively";
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

        private readonly string busName;
        private readonly string objectPath;
        internal const string CannotOpenSummary = "Cannot open Lively";
        private const string InstallHint = "Run lively-daemon --install-user from the UI's build folder " +
            "(src/lively/lively/bin/Debug/net10.0 or bin/Release/net10.0), then try again.";

        private readonly Func<PlayerLaunchInfo> resolve;
        private readonly Func<PlayerLaunchInfo, string?, Task<bool>> start;
        private readonly Func<DBusConnection, string, string, Task> notify;

        public UiLauncher()
            : this(Constants.DBus.UiBusName, Constants.DBus.UiObjectPath, UiExecutableResolver.Default().Resolve,
                UiProcessStarter.Default().StartAsync, new DesktopNotifier().NotifyAsync)
        {
        }

        /// <param name="resolve">Finds the UI's executable; throws <see cref="FileNotFoundException"/> when there is none.</param>
        /// <param name="start">Starts it with an activation token or null; false when it could not be started.</param>
        /// <param name="notify">Shows a desktop notification (summary, body) on this connection; never throws.</param>
        internal UiLauncher(string busName, string objectPath, Func<PlayerLaunchInfo> resolve, Func<PlayerLaunchInfo, string?, Task<bool>> start,
            Func<DBusConnection, string, string, Task> notify)
        {
            this.busName = busName;
            this.objectPath = objectPath;
            this.resolve = resolve;
            this.start = start;
            this.notify = notify;
        }

        public async Task OpenAsync(DBusConnection connection, string? activationToken)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (await DBusActivation.NameHasOwnerAsync(connection, busName).WaitAsync(CallTimeout).ConfigureAwait(false))
            {
                var platformData = new Dictionary<string, VariantValue>();
                if (!string.IsNullOrEmpty(activationToken))
                {
                    platformData["activation-token"] = activationToken;
                }
                try
                {
                    await new FreeDesktopApplication(connection, busName, objectPath).ActivateAsync(platformData)
                        .WaitAsync(CallTimeout).ConfigureAwait(false);
                    Logger.Info("Activated the running UI.");
                    return;
                }
                catch (DBusErrorReplyException e) when (e.ErrorName is DBusActivation.ServiceUnknown or DBusActivation.NameHasNoOwner)
                {
                    Logger.Info("The UI quit before it could be activated; starting it.");
                }
                catch (Exception e) when (e is DBusExceptionBase or TimeoutException)
                {
                    Logger.Warn("The UI is running but could not be activated: " + e.Message);
                    return;
                }
            }

            PlayerLaunchInfo launch;
            try
            {
                launch = resolve();
            }
            catch (FileNotFoundException e)
            {
                Logger.Warn($"Cannot start the UI: {e.Message} Use the lively-daemon in the UI's build folder " +
                    "(run lively-daemon --install-user there).");
                await notify(connection, CannotOpenSummary, "The Lively window (lively) was not found. " + InstallHint).ConfigureAwait(false);
                return;
            }
            if (!await start(launch, string.IsNullOrEmpty(activationToken) ? null : activationToken).ConfigureAwait(false))
            {
                await notify(connection, CannotOpenSummary, $"{launch.FileName} could not be started. " + InstallHint).ConfigureAwait(false);
            }
        }
    }
}
