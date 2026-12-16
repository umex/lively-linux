namespace lively.Core.Power
{
    /// <summary>What the power rules look at.</summary>
    /// <param name="OnBattery">The computer runs on battery.</param>
    /// <param name="PowerSaver">The power-saver power profile is active.</param>
    public sealed record PowerState(bool OnBattery, bool PowerSaver);

    /// <summary>Follows the power source and the power profile.</summary>
    public interface IPowerMonitor : IAsyncDisposable
    {
        /// <summary>The state as last seen; both false before <see cref="StartAsync"/> has completed.</summary>
        PowerState State { get; }

        /// <summary>
        /// <see cref="State"/> changed; the argument is the new state. Raised only on a change after
        /// <see cref="StartAsync"/> has completed, one at a time, never with a lock of the caller held.
        /// </summary>
        event EventHandler<PowerState>? Changed;

        /// <summary>Starts following; completes once <see cref="State"/> holds the first values.</summary>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        /// <exception cref="ObjectDisposedException">Disposed.</exception>
        Task StartAsync();
    }
}
