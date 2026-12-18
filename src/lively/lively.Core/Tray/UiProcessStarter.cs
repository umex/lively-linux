using System.ComponentModel;
using System.Diagnostics;
using lively.Common;
using lively.Core.Wallpapers;

namespace lively.Core.Tray
{
    /// <summary>
    /// Starts the UI process for <see cref="UiLauncher"/>, with the activation token as <c>XDG_ACTIVATION_TOKEN</c>.
    /// </summary>
    /// <remarks>
    /// When lively-daemon runs as a systemd unit (D-Bus activation, autostart), systemd stops every process of that
    /// unit when the daemon exits, so the UI goes into a scope of its own through <c>systemd-run --user --scope</c>.
    /// systemd-run then becomes the UI (it execs it), so its exit code is the UI's: a non-zero exit within
    /// <see cref="FailureWindow"/> is taken as systemd-run failing, and the UI is started directly instead.
    /// </remarks>
    internal sealed class UiProcessStarter
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Set by the daemon's environment or by systemd for the daemon's unit; none of it describes the UI. The UI's
        /// own token, if any, is set again.
        /// </summary>
        internal static readonly string[] RemovedVariables =
        [
            "XDG_ACTIVATION_TOKEN", "DESKTOP_STARTUP_ID",
            "INVOCATION_ID", "JOURNAL_STREAM", "SYSTEMD_EXEC_PID", "MEMORY_PRESSURE_WATCH", "MEMORY_PRESSURE_WRITE",
        ];

        private readonly bool underSystemdUnit;
        private readonly string? systemdRun;
        private readonly Func<ProcessStartInfo, Process?> startProcess;

        /// <param name="underSystemdUnit">lively-daemon runs as a systemd unit (<c>INVOCATION_ID</c> is set).</param>
        /// <param name="systemdRun">The systemd-run executable, null when it is not on PATH.</param>
        /// <param name="startProcess">Starts a process (<see cref="Process.Start(ProcessStartInfo)"/>).</param>
        internal UiProcessStarter(bool underSystemdUnit, string? systemdRun, Func<ProcessStartInfo, Process?> startProcess, TimeSpan failureWindow)
        {
            this.underSystemdUnit = underSystemdUnit;
            this.systemdRun = systemdRun;
            this.startProcess = startProcess;
            FailureWindow = failureWindow;
        }

        public TimeSpan FailureWindow { get; }

        /// <summary>For this process: a unit when <c>INVOCATION_ID</c> is set, systemd-run from PATH.</summary>
        public static UiProcessStarter Default() =>
            new(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID")), FindOnPath("systemd-run"), Process.Start,
                TimeSpan.FromSeconds(2));

        /// <summary>
        /// Starts the UI. The returned task ends once it is known whether systemd-run worked (at most
        /// <see cref="FailureWindow"/>) and never fails; a failure is logged.
        /// </summary>
        /// <returns>False when the UI could not be started at all (systemd-run failed and so did the direct start).</returns>
        public async Task<bool> StartAsync(PlayerLaunchInfo launch, string? activationToken)
        {
            try
            {
                if (underSystemdUnit && systemdRun == null)
                {
                    Logger.Warn("lively-daemon runs as a systemd unit and systemd-run is not on PATH: the UI starts in the " +
                        "daemon's unit, so quitting lively-daemon also ends the UI.");
                }
                else if (underSystemdUnit && await TryScopeAsync(launch, activationToken).ConfigureAwait(false))
                {
                    return true;
                }
                Logger.Info("Starting the UI: " + launch);
                using var process = startProcess(CreateStartInfo(launch, activationToken, null));
                return true;
            }
            catch (Exception e)
            {
                Logger.Error("Cannot start the UI: " + e.Message);
                return false;
            }
        }

        /// <returns>False when systemd-run could not be started or failed at once.</returns>
        private async Task<bool> TryScopeAsync(PlayerLaunchInfo launch, string? activationToken)
        {
            Logger.Info("Starting the UI in its own systemd scope: " + launch);
            Process? process;
            try
            {
                process = startProcess(CreateStartInfo(launch, activationToken, systemdRun));
            }
            catch (Win32Exception e)
            {
                Logger.Warn($"Cannot run {systemdRun}: {e.Message}. Starting the UI directly; quitting lively-daemon also ends it.");
                return false;
            }
            if (process == null)
            {
                return true;
            }
            using (process)
            {
                try
                {
                    await process.WaitForExitAsync().WaitAsync(FailureWindow).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Still running: the UI.
                    return true;
                }
                if (process.ExitCode == 0)
                {
                    return true;
                }
                Logger.Warn($"systemd-run exited with code {process.ExitCode} at once. Starting the UI directly; quitting " +
                    "lively-daemon also ends it.");
                return false;
            }
        }

        /// <param name="systemdRun">Run the UI through this systemd-run in a scope of its own; null to run it directly.</param>
        internal static ProcessStartInfo CreateStartInfo(PlayerLaunchInfo launch, string? activationToken, string? systemdRun)
        {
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
            foreach (var name in RemovedVariables)
            {
                psi.Environment.Remove(name);
            }
            if (!string.IsNullOrEmpty(activationToken))
            {
                psi.Environment["XDG_ACTIVATION_TOKEN"] = activationToken;
            }
            return psi;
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
