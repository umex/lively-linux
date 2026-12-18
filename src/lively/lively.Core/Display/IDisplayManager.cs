using lively.Models;

namespace lively.Core.Display
{
    public interface IDisplayManager : IDisposable
    {
        /// <summary>Snapshot of the connected displays.</summary>
        IReadOnlyList<DisplayMonitor> Displays { get; }

        DisplayMonitor? PrimaryDisplay { get; }

        /// <summary>
        /// Grows each time the display server is back after it was gone (a compositor restart, or one found again after
        /// it could not be reached); <see cref="DisplaysChanged"/> is raised then even when the displays are the same.
        /// A wallpaper player started under an older value may have died with the old compositor. Constant for a manager
        /// that cannot tell.
        /// </summary>
        long CompositorGeneration { get; }

        DisplayMonitor? FindById(string id);

        /// <summary>
        /// Re-reads the displays now; raises <see cref="DisplaysChanged"/> when anything differs or the compositor is back.
        /// </summary>
        void Refresh();

        /// <summary>Starts watching for display changes (hot-plug). Safe to call more than once.</summary>
        void Start();

        /// <summary>
        /// Raised after <see cref="Displays"/> has changed, on the thread that noticed it
        /// (a thread-pool thread for background polling).
        /// </summary>
        event EventHandler? DisplaysChanged;
    }
}
