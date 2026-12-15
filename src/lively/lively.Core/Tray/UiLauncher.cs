using System.Diagnostics;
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
            : this(Constants.DBus.UiBusName, Constants.DBus.UiObjectPath, () => PlayerExecutableResolver.Resolve(ExecutableName, []), Start)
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

        /// <summary>
        /// Starts the UI with the token as <c>XDG_ACTIVATION_TOKEN</c> (the daemon's own token and startup id are not
        /// passed on). When lively-daemon runs as a systemd unit (D-Bus activation, autostart), the UI goes into its own
        /// scope through <c>systemd-run --user --scope</c>: systemd stops every process of the daemon's unit when the
        /// daemon exits, and the UI must outlive a Quit.
        /// </summary>
        private static void Start(PlayerLaunchInfo launch, string? activationToken)
        {
            var systemdRun = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID")) ? null : FindOnPath("systemd-run");
            ProcessStartInfo psi;
            if (systemdRun != null)
            {
                psi = new ProcessStartInfo(systemdRun);
                psi.ArgumentList.Add("--user");
                psi.ArgumentList.Add("--scope");
                psi.ArgumentList.Add("--quiet");
                psi.ArgumentList.Add($"--unit=app-{Constants.DBus.UiBusName}-{Guid.NewGuid():N}");
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(launch.FileName);
            }
            else
            {
                psi = new ProcessStartInfo(launch.FileName);
            }
            foreach (var arg in launch.Arguments)
            {
                psi.ArgumentList.Add(arg);
            }
            // No stream redirection: the UI logs to its own file and must not die from a closed pipe.
            psi.UseShellExecute = false;
            psi.Environment.Remove("XDG_ACTIVATION_TOKEN");
            psi.Environment.Remove("DESKTOP_STARTUP_ID");
            if (activationToken != null)
            {
                psi.Environment["XDG_ACTIVATION_TOKEN"] = activationToken;
            }
            Logger.Info($"Starting the UI: {launch}{(systemdRun != null ? " (in its own systemd scope)" : string.Empty)}");
            using var process = Process.Start(psi);
        }

        private static string? FindOnPath(string name)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }
            return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(Path.IsPathRooted)
                .Select(dir => Path.Combine(dir, name))
                .FirstOrDefault(File.Exists);
        }
    }
}
