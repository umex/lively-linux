using lively.Models;

namespace lively.Core.Wallpapers
{
    public sealed class WallpaperChangedEventArgs : EventArgs
    {
        public WallpaperChangedEventArgs(string displayId, string? folderPath)
        {
            DisplayId = displayId;
            FolderPath = folderPath;
        }

        public string DisplayId { get; }

        /// <summary>Wallpaper folder now running on the display, null when it was closed.</summary>
        public string? FolderPath { get; }
    }

    public sealed class WallpaperUpdatedEventArgs : EventArgs
    {
        public WallpaperUpdatedEventArgs(string folderPath)
        {
            FolderPath = folderPath;
        }

        /// <summary>Wallpaper folder whose LivelyInfo.json changed.</summary>
        public string FolderPath { get; }
    }

    public sealed class WallpaperErrorEventArgs : EventArgs
    {
        public WallpaperErrorEventArgs(string displayId, Exception error)
        {
            DisplayId = displayId;
            Error = error;
        }

        public string DisplayId { get; }

        public Exception Error { get; }
    }

    /// <summary>
    /// Owns the running wallpapers (one per display, or one on the pseudo display <see cref="DisplayMonitor.SpanId"/>
    /// across all of them) and the persisted layout.
    /// The layout file is the user's intent; running players are that intent limited to present displays.
    /// It holds either per-display entries or one span entry, never both.
    /// </summary>
    /// <remarks>
    /// Events are raised while the service's internal lock is held, so handlers must not wait on calls
    /// into the service. Pause and volume apply to every running player and to players started later.
    /// The players are suspended while the user paused them (<see cref="IsPaused"/>) or any automatic pause reason
    /// is active (<see cref="AutoPauseReasons"/>); the two are kept apart, so that a user's pause outlives the
    /// reasons and the reasons never change <see cref="IsPaused"/>.
    /// </remarks>
    public interface IWallpaperService
    {
        /// <summary>Snapshot of the running players.</summary>
        IReadOnlyList<IWallpaperPlayer> Wallpapers { get; }

        /// <summary>True while the user has the wallpapers paused (<see cref="SetPausedAsync"/>).</summary>
        bool IsPaused { get; }

        /// <summary>
        /// The automatic pause reasons that are active, such as <c>battery</c> or <c>power-saver</c>; empty when none
        /// is. A snapshot, sorted by ordinal comparison.
        /// </summary>
        IReadOnlySet<string> AutoPauseReasons { get; }

        /// <summary>Volume of the wallpapers, 0-100.</summary>
        int Volume { get; }

        /// <summary>
        /// Replaces the wallpaper on <paramref name="display"/> and records it in the layout.
        /// Completes once the player has loaded the wallpaper.
        /// </summary>
        /// <remarks>
        /// A display with the id <see cref="DisplayMonitor.SpanId"/> means all connected displays
        /// (<see cref="SpanDisplay"/>): every per-display wallpaper is closed and removed from the layout. A wallpaper
        /// on a single display closes and removes the span one. Those are closed before the new player starts, so they
        /// stay closed and forgotten when it fails.
        /// </remarks>
        /// <exception cref="ArgumentException">The display is not connected, or for span no display is.</exception>
        /// <exception cref="WallpaperNotSupportedException">
        /// The wallpaper cannot span (<see cref="WallpaperPlayerFactory.CanSpan"/>); nothing was closed.
        /// </exception>
        /// <exception cref="WallpaperNotFoundException">
        /// The folder lost its LivelyInfo.json before the call got its turn (it was deleted); nothing was changed.
        /// </exception>
        /// <exception cref="WallpaperPlayerException">
        /// The player failed; the layout is unchanged apart from the replaced wallpapers of the other kind.
        /// </exception>
        Task SetWallpaperAsync(LibraryModel model, DisplayMonitor display, CancellationToken ct = default);

        /// <summary>Closes the wallpaper on the display and removes it from the layout.</summary>
        Task CloseWallpaperAsync(string displayId);

        /// <summary>Closes every wallpaper and clears the layout.</summary>
        Task CloseAllWallpapersAsync();

        /// <summary>
        /// Closes every wallpaper running from <paramref name="folderPath"/> (the span one included) and removes the
        /// folder from the layout, also from entries of displays that are not connected. Used before the folder is
        /// deleted.
        /// </summary>
        /// <param name="folderPath">Absolute wallpaper folder; a trailing separator is ignored.</param>
        Task CloseFolderAsync(string folderPath);

        /// <summary>Starts the layout's wallpapers on the displays that are present and not running one.</summary>
        Task RestoreWallpaperAsync(CancellationToken ct = default);

        /// <summary>
        /// Sets the user's pause. The wallpapers are suspended while it or an automatic reason is active, and resumed
        /// when neither is; wallpapers started later follow.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The service has been shut down.</exception>
        Task SetPausedAsync(bool paused);

        /// <summary>
        /// Replaces the automatic pause reasons (<see cref="AutoPauseReasons"/>); none resumes the wallpapers unless the
        /// user paused them.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The service has been shut down.</exception>
        Task SetAutoPauseReasonsAsync(IEnumerable<string> reasons);

        /// <summary>Sets the volume of every running wallpaper and of those started later.</summary>
        /// <param name="volume">Clamped to 0-100.</param>
        /// <exception cref="ObjectDisposedException">The service has been shut down.</exception>
        Task SetVolumeAsync(int volume);

        /// <summary>Closes every player without touching the layout; the service is unusable afterwards.</summary>
        Task ShutdownAsync();

        event EventHandler<WallpaperChangedEventArgs>? WallpaperChanged;

        event EventHandler<WallpaperErrorEventArgs>? WallpaperError;

        /// <summary>
        /// <see cref="IsPaused"/> changed; the argument is the new value. Raised only on a change, with the
        /// service's lock held like the other events, so handlers must not call back into the service.
        /// </summary>
        event EventHandler<bool>? PausedChanged;

        /// <summary>
        /// <see cref="AutoPauseReasons"/> changed; the argument is the new set, sorted. Raised only on a change, with the
        /// service's lock held like the other events.
        /// </summary>
        event EventHandler<IReadOnlyList<string>>? AutoPauseChanged;

        /// <summary>
        /// A wallpaper folder's LivelyInfo.json changed, for now only when a web wallpaper got its thumbnail.
        /// Raised on a thread-pool thread without the service's lock.
        /// </summary>
        event EventHandler<WallpaperUpdatedEventArgs>? WallpaperUpdated;
    }
}
