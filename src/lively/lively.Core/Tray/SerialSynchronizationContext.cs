namespace lively.Core.Tray
{
    /// <summary>
    /// Runs posted callbacks on the thread pool one after another, in the order they were posted. A D-Bus handler on
    /// it starts each call only after the previous one returned (or reached its first await), off the connection's
    /// receive loop.
    /// </summary>
    internal sealed class SerialSynchronizationContext : SynchronizationContext
    {
        private readonly object gate = new();
        private Task tail = Task.CompletedTask;

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (gate)
            {
                // A callback that throws does not stop the ones after it.
                tail = tail.ContinueWith(_ => d(state), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        public override SynchronizationContext CreateCopy() => this;
    }
}
