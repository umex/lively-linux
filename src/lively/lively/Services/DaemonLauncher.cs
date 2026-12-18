using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using lively.Common;
using lively.Core.Wallpapers;
using lively.Ipc;
using lively.Ipc.DBus;
using Tmds.DBus.Protocol;

namespace lively.Services
{
    /// <summary>
    /// Makes sure lively-daemon owns its bus name: by D-Bus activation when an activation file is installed
    /// (lively-daemon --install-user), else by starting the lively-daemon deployed next to the UI.
    /// </summary>
    /// <remarks>
    /// A daemon that is stopping (GetStopping) still owns the name until its players are closed. A new daemon cannot
    /// start before the name is free, so the launcher waits for it to go and then starts one as usual.
    /// </remarks>
    internal static class DaemonLauncher
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string DaemonName = "lively-daemon";

        /// <summary>After a failed activation, how long a daemon that is starting anyway may take to show up.</summary>
        private static readonly TimeSpan ActivationGrace = TimeSpan.FromSeconds(2);

        /// <summary>How long a daemon that is stopping may take to release its name.</summary>
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

        private const string UnknownMethod = "org.freedesktop.DBus.Error.UnknownMethod";

        /// <returns>True once the daemon owns <see cref="Constants.DBus.DaemonBusName"/>.</returns>
        public static Task<bool> EnsureRunningAsync(DBusConnection connection, TimeSpan timeout) =>
            EnsureRunningAsync(connection, timeout, Constants.DBus.DaemonBusName, StopTimeout, SpawnAsync);

        /// <param name="timeout">How long a daemon that is started may take to own <paramref name="busName"/>.</param>
        /// <param name="busName">The daemon's bus name; tests use their own.</param>
        /// <param name="stopTimeout">How long a daemon that is stopping may take to release <paramref name="busName"/>.</param>
        /// <param name="spawn">
        /// Starts the daemon when activation is not possible and returns true once it owns the name (it is given the
        /// name's watcher and <paramref name="timeout"/>); tests start their own.
        /// </param>
        /// <returns>True once a daemon that is not stopping owns <paramref name="busName"/>.</returns>
        internal static async Task<bool> EnsureRunningAsync(DBusConnection connection, TimeSpan timeout, string busName,
            TimeSpan stopTimeout, Func<NameOwnerWatcher, TimeSpan, Task<bool>> spawn)
        {
            using var watcher = await connection.WatchNameOwnerAsync(busName).ConfigureAwait(false);
            if (watcher.GetCurrentOwner() is { } owner)
            {
                if (!await IsStoppingAsync(connection, watcher, busName, owner).ConfigureAwait(false))
                {
                    Logger.Info("lively-daemon is running.");
                    return true;
                }
                Logger.Info("lively-daemon is stopping: waiting for it to exit before starting it again.");
                if (!await WaitForOwnerChangeAsync(watcher, owner, stopTimeout).ConfigureAwait(false))
                {
                    Logger.Error($"lively-daemon is stopping and did not exit within {stopTimeout.TotalSeconds:0} s.");
                    return false;
                }
                // Started below as usual. If another daemon took the name meanwhile, activation answers "running", and
                // a spawned daemon exits with code 2.
            }

            using (var cts = new CancellationTokenSource(timeout))
            {
                try
                {
                    // The bus replies once the activated daemon owns the name, or when it failed to start.
                    var result = await DBusActivation.StartServiceByNameAsync(connection, busName)
                        .WaitAsync(cts.Token).ConfigureAwait(false);
                    await watcher.WaitForOwnerAsync(cts.Token).ConfigureAwait(false);
                    Logger.Info(result == DBusActivation.StartReplyAlreadyRunning
                        ? "lively-daemon is running."
                        : "lively-daemon started by D-Bus activation.");
                    return true;
                }
                catch (DBusErrorReplyException e) when (e.ErrorName == DBusActivation.ServiceUnknown)
                {
                    Logger.Info($"No activation file, starting lively-daemon from {AppContext.BaseDirectory}");
                }
                catch (DBusExceptionBase e)
                {
                    // For example a stale activation file whose Exec= no longer exists.
                    Logger.Error("D-Bus activation of lively-daemon failed: " + e.Message);
                    if (await WaitForOwnerAsync(watcher, ActivationGrace).ConfigureAwait(false))
                    {
                        Logger.Info("lively-daemon is running.");
                        return true;
                    }
                    Logger.Info($"Starting lively-daemon from {AppContext.BaseDirectory}");
                }
                catch (OperationCanceledException)
                {
                    Logger.Error($"lively-daemon was not activated within {timeout.TotalSeconds:0} s.");
                    return false;
                }
            }

            return await spawn(watcher, timeout).ConfigureAwait(false);
        }

        /// <summary>
        /// Asks the daemon whether it is stopping, at its unique name, which the bus never activates. A daemon from
        /// before GetStopping is not stopping; one whose unique name is gone is.
        /// </summary>
        /// <remarks>
        /// A daemon that finishes its stop while it is asked answers with an error: UnknownMethod once its Core1 object
        /// is removed (after the name), NoReply when its connection closes first. Neither means it is running, so after
        /// an error it counts as stopping when it no longer owns the name.
        /// </remarks>
        /// <param name="owner">The owner, as <see cref="NameOwnerWatcher.GetCurrentOwner"/> gives it.</param>
        private static async Task<bool> IsStoppingAsync(DBusConnection connection, NameOwnerWatcher watcher, string busName,
            string owner)
        {
            var uniqueName = NameOwnerWatcher.GetOwnerBusName(owner);
            try
            {
                return await new Core1(connection, uniqueName, Constants.DBus.CoreObjectPath).GetStoppingAsync()
                    .ConfigureAwait(false);
            }
            catch (DBusErrorReplyException e) when (e.ErrorName is DBusActivation.NameHasNoOwner or DBusActivation.ServiceUnknown)
            {
                return true; // exited since
            }
            catch (DBusErrorReplyException e) when (e.ErrorName == UnknownMethod)
            {
                if (await IsOwnerGoneAsync(connection, watcher, busName, owner).ConfigureAwait(false))
                {
                    return true; // removed its Core1 object after it released the name
                }
                return false; // a daemon from before GetStopping
            }
            catch (DBusErrorReplyException e)
            {
                if (await IsOwnerGoneAsync(connection, watcher, busName, owner).ConfigureAwait(false))
                {
                    return true; // exited before it answered (NoReply)
                }
                Logger.Warn("Asking lively-daemon whether it is stopping failed: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// True when <paramref name="owner"/> no longer owns <paramref name="busName"/>. The watcher has the change when
        /// the bus sent NameOwnerChanged before the error reply (Tmds handles messages in order, and the signal before
        /// the reply's continuation). The bus is asked too, in case it sent them the other way round.
        /// </summary>
        private static async Task<bool> IsOwnerGoneAsync(DBusConnection connection, NameOwnerWatcher watcher, string busName,
            string owner)
        {
            if (watcher.GetCurrentOwner() != owner)
            {
                return true;
            }
            return await DBusActivation.GetNameOwnerAsync(connection, busName).ConfigureAwait(false)
                != NameOwnerWatcher.GetOwnerBusName(owner);
        }

        /// <returns>False when <paramref name="owner"/> still owns the name after <paramref name="timeout"/>.</returns>
        private static async Task<bool> WaitForOwnerChangeAsync(NameOwnerWatcher watcher, string owner, TimeSpan timeout)
        {
            try
            {
                await Task.Delay(timeout, watcher.GetOwnerChangedCancellationToken(owner)).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }

        private static async Task<bool> WaitForOwnerAsync(NameOwnerWatcher watcher, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await watcher.WaitForOwnerAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>Starts the lively-daemon next to the UI (development builds without --install-user).</summary>
        private static async Task<bool> SpawnAsync(NameOwnerWatcher watcher, TimeSpan timeout)
        {
            Process? process;
            try
            {
                var launch = PlayerExecutableResolver.Resolve(DaemonName, []);
                // No stream redirection: the daemon logs to its own file and to the inherited console,
                // and must not die from a closed pipe when the UI exits.
                var psi = new ProcessStartInfo(launch.FileName) { UseShellExecute = false };
                foreach (var arg in launch.Arguments)
                {
                    psi.ArgumentList.Add(arg);
                }
                Logger.Info("Starting " + launch);
                process = Process.Start(psi);
            }
            catch (Exception e)
            {
                Logger.Error("Cannot start lively-daemon: " + e.Message);
                return false;
            }
            if (process == null)
            {
                return false;
            }

            using (process)
            using (var cts = new CancellationTokenSource(timeout))
            {
                var owner = watcher.WaitForOwnerAsync(cts.Token);
                var exited = process.WaitForExitAsync(cts.Token);
                try
                {
                    if (await Task.WhenAny(owner, exited).ConfigureAwait(false) == exited && !owner.IsCompleted)
                    {
                        await exited.ConfigureAwait(false);
                        // Exit code 2: another daemon won the race and owns the name.
                        if (process.ExitCode != 2)
                        {
                            Logger.Error($"lively-daemon exited with code {process.ExitCode}.");
                            return false;
                        }
                    }
                    await owner.ConfigureAwait(false);
                    Logger.Info("lively-daemon started.");
                    return true;
                }
                catch (OperationCanceledException)
                {
                    Logger.Error($"lively-daemon did not take its bus name within {timeout.TotalSeconds:0} s.");
                    return false;
                }
            }
        }
    }
}
