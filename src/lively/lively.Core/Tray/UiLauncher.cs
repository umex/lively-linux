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
    /// <see cref="IUiLauncher"/> for the UI <c>lively</c> deployed next to lively-daemon (the UI's build copies the
    /// daemon into its folder, and <c>--install-user</c> run from there points the activation file at it).
    /// </summary>
    public sealed class UiLauncher : IUiLauncher
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string ExecutableName = "lively";
        private const string NameHasNoOwner = "org.freedesktop.DBus.Error.NameHasNoOwner";
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

        private readonly string busName;
        private readonly string objectPath;
        private readonly Func<PlayerLaunchInfo> resolve;
        private readonly Action<PlayerLaunchInfo, string?> start;

        public UiLauncher()
            : this(Constants.DBus.UiBusName, Constants.DBus.UiObjectPath, () => PlayerExecutableResolver.Resolve(ExecutableName, []),
                (launch, token) => _ = UiProcessStarter.Default().StartAsync(launch, token))
        {
        }

        /// <param name="resolve">Finds the UI's executable; throws <see cref="FileNotFoundException"/> when there is none.</param>
        /// <param name="start">Starts it with an activation token or null.</param>
        internal UiLauncher(string busName, string objectPath, Func<PlayerLaunchInfo> resolve, Action<PlayerLaunchInfo, string?> start)
        {
            this.busName = busName;
            this.objectPath = objectPath;
            this.resolve = resolve;
            this.start = start;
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
                catch (DBusErrorReplyException e) when (e.ErrorName is DBusActivation.ServiceUnknown or NameHasNoOwner)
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
                return;
            }
            start(launch, string.IsNullOrEmpty(activationToken) ? null : activationToken);
        }
    }
}
