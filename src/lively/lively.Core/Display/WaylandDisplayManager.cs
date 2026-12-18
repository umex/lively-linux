using lively.Core.Display.Wayland;
using lively.Models;

namespace lively.Core.Display
{
    /// <summary>
    /// Displays of the Wayland compositor (wl_output). Hot-plug is detected by re-enumerating
    /// every <c>pollInterval</c>; a persistent connection with an event loop can replace this later.
    /// </summary>
    /// <remarks>
    /// The compositor going away is noticed by a failed enumeration and, when there is a watch, by the watch's own
    /// connection being closed, which also catches a KWin restart that is over before the next enumeration. The first
    /// enumeration after either raises <see cref="IDisplayManager.DisplaysChanged"/> even when the displays are the same,
    /// with a new <see cref="IDisplayManager.CompositorGeneration"/>.
    /// </remarks>
    public sealed class WaylandDisplayManager : DisplayManagerBase
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly TimeSpan pollInterval;
        private readonly Func<IReadOnlyList<DisplayMonitor>> enumerate;
        private readonly ICompositorWatch? watch;
        private readonly object refreshSync = new();
        private readonly CancellationTokenSource cts = new();
        private Task? pollTask;
        private bool disposed;
        // Guarded by refreshSync: the compositor could not be reached (or the watch's connection was closed) since the
        // last enumeration that worked; the watch's connection count at the last check.
        private bool compositorLost;
        private long watchConnections;

        public WaylandDisplayManager(TimeSpan pollInterval) : this(pollInterval, WaylandOutputEnumerator.Enumerate, new WaylandCompositorWatch())
        {
        }

        /// <param name="enumerate">Source of the displays; replaceable for tests. Without a watch, only a failed enumeration tells that the compositor went away.</param>
        public WaylandDisplayManager(TimeSpan pollInterval, Func<IReadOnlyList<DisplayMonitor>> enumerate) : this(pollInterval, enumerate, null)
        {
        }

        /// <param name="watch">Notices a compositor that went away and came back between two enumerations; owned.</param>
        internal WaylandDisplayManager(TimeSpan pollInterval, Func<IReadOnlyList<DisplayMonitor>> enumerate, ICompositorWatch? watch)
        {
            this.pollInterval = pollInterval;
            this.enumerate = enumerate;
            this.watch = watch;
            RefreshCore(raise: false);
        }

        public override void Refresh() => RefreshCore(raise: true);

        public override void Start()
        {
            lock (refreshSync)
            {
                if (disposed || pollTask != null)
                {
                    return;
                }
                pollTask = Task.Run(() => PollAsync(cts.Token));
            }
        }

        public override void Dispose()
        {
            lock (refreshSync)
            {
                if (disposed)
                {
                    return;
                }
                disposed = true;
            }
            cts.Cancel();
            try
            {
                pollTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }
            cts.Dispose();
            lock (refreshSync)
            {
                watch?.Dispose();
            }
            base.Dispose();
        }

        private async Task PollAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(pollInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    RefreshCore(raise: true);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void RefreshCore(bool raise)
        {
            lock (refreshSync)
            {
                if (disposed)
                {
                    return;
                }
                IReadOnlyList<DisplayMonitor> next;
                var failedBefore = compositorLost;
                try
                {
                    if (watch != null)
                    {
                        var connections = watch.Check();
                        // The first connection is the start, not a return.
                        if (watchConnections != 0 && connections != watchConnections)
                        {
                            compositorLost = true;
                        }
                        watchConnections = connections;
                    }
                    next = enumerate();
                }
                catch (Exception e)
                {
                    // Logged as an error once per outage: a daemon left without its compositor polls on.
                    var message = "Display enumeration failed, keeping the previous list: " + e.Message;
                    if (failedBefore)
                    {
                        Logger.Debug(message);
                    }
                    else
                    {
                        Logger.Error(message);
                    }
                    compositorLost = true;
                    return;
                }
                var back = compositorLost;
                compositorLost = false;
                if (back)
                {
                    Logger.Info("The Wayland compositor is back: reporting the displays again.");
                }
                if (Update(next, raise, compositorBack: back))
                {
                    Logger.Info("Displays: " + string.Join("; ", next));
                }
            }
        }
    }
}
