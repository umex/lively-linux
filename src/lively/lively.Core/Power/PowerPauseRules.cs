using lively.Core.Settings;
using lively.Core.Wallpapers;
using lively.Models;

namespace lively.Core.Power
{
    /// <summary>
    /// Pauses every wallpaper while on battery (<see cref="SettingsModel.PauseOnBattery"/>) and in power-saver mode
    /// (<see cref="SettingsModel.PauseInPowerSaver"/>): the automatic pause reasons <see cref="BatteryReason"/> and
    /// <see cref="PowerSaverReason"/> of <see cref="IWallpaperService.SetAutoPauseReasonsAsync"/>, which follow the
    /// settings and the <see cref="IPowerMonitor"/>.
    /// </summary>
    /// <remarks>
    /// Settings and power changes only queue an update. Updates run one at a time, and each takes the settings and the
    /// power state as they are when its turn comes, so the last change always wins.
    /// </remarks>
    public sealed class PowerPauseRules : IAsyncDisposable
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>The automatic pause reason while on battery.</summary>
        public const string BatteryReason = "battery";

        /// <summary>The automatic pause reason while the power-saver profile is active.</summary>
        public const string PowerSaverReason = "power-saver";

        private readonly IWallpaperService wallpapers;
        private readonly ISettingsService settings;
        private readonly IPowerMonitor monitor;
        private readonly SemaphoreSlim gate = new(1, 1);
        private int started;
        private int disposed;
        // Changed with the gate held.
        private string[] applied = [];

        public PowerPauseRules(IWallpaperService wallpapers, ISettingsService settings, IPowerMonitor monitor)
        {
            ArgumentNullException.ThrowIfNull(wallpapers);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(monitor);
            this.wallpapers = wallpapers;
            this.settings = settings;
            this.monitor = monitor;
        }

        /// <summary>The update queued last; completed when none is waiting or running.</summary>
        internal Task LastUpdate { get; private set; } = Task.CompletedTask;

        /// <summary>The reasons that apply to <paramref name="s"/> in <paramref name="power"/>, sorted.</summary>
        public static IReadOnlyList<string> Reasons(SettingsModel s, PowerState power)
        {
            var reasons = new List<string>(2);
            if (s.PauseOnBattery && power.OnBattery)
            {
                reasons.Add(BatteryReason);
            }
            if (s.PauseInPowerSaver && power.PowerSaver)
            {
                reasons.Add(PowerSaverReason);
            }
            return reasons;
        }

        /// <summary>
        /// Follows the settings and the monitor (which the caller starts and disposes) and applies the rules once;
        /// completes when that is done.
        /// </summary>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        public Task StartAsync()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) == 1, this);
            if (Interlocked.Exchange(ref started, 1) == 1)
            {
                throw new InvalidOperationException("The power rules are already started.");
            }
            // Subscribed first: a change made meanwhile is then either read by the update below or queued.
            settings.SettingsChanged += OnSettingsChanged;
            monitor.Changed += OnPowerChanged;
            return QueueUpdate();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }
            settings.SettingsChanged -= OnSettingsChanged;
            monitor.Changed -= OnPowerChanged;
            // Waits for an update in progress; later ones see the flag.
            await gate.WaitAsync().ConfigureAwait(false);
            gate.Release();
        }

        /// <summary>Raised with the settings service's replace lock held: only queues.</summary>
        private void OnSettingsChanged(object? sender, SettingsModel s) => QueueUpdate();

        private void OnPowerChanged(object? sender, PowerState state) => QueueUpdate();

        private Task QueueUpdate()
        {
            var update = UpdateAsync();
            LastUpdate = update;
            return update;
        }

        private async Task UpdateAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref disposed) == 1)
                {
                    return;
                }
                var reasons = Reasons(settings.Settings, monitor.State);
                if (reasons.SequenceEqual(applied))
                {
                    return;
                }
                Logger.Info(Describe(reasons));
                await wallpapers.SetAutoPauseReasonsAsync(reasons).ConfigureAwait(false);
                applied = reasons.ToArray();
            }
            catch (ObjectDisposedException)
            {
                // The wallpaper service was shut down meanwhile.
            }
            catch (Exception e)
            {
                Logger.Error("Applying the power rules failed: " + e);
            }
            finally
            {
                gate.Release();
            }
        }

        private static string Describe(IReadOnlyList<string> reasons)
        {
            if (reasons.Count == 0)
            {
                return "No power rule pauses the wallpapers any more.";
            }
            var why = reasons.Select(r => r == BatteryReason ? "on battery" : r == PowerSaverReason ? "power-saver mode" : r);
            return "Pausing the wallpapers: " + string.Join(", ", why) + ".";
        }
    }
}
