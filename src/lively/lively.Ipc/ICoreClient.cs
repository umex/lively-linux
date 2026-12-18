using lively.Models;

namespace lively.Ipc
{
    /// <summary>
    /// Client of the core's D-Bus interface (io.github.lively_linux.Core1).
    /// </summary>
    /// <remarks>
    /// Failed calls throw <see cref="Tmds.DBus.Protocol.DBusErrorReplyException"/> whose ErrorName is one of
    /// <see cref="CoreErrors"/> (or a bus error such as org.freedesktop.DBus.Error.ServiceUnknown).
    /// Events are raised in signal order on a background thread, never on the caller's context.
    /// </remarks>
    public interface ICoreClient : IAsyncDisposable
    {
        /// <summary>Subscribes to the core's signals. Call once before relying on the events.</summary>
        Task ConnectAsync(CancellationToken ct = default);

        Task<IReadOnlyList<DisplayMonitor>> GetDisplaysAsync();

        Task<IReadOnlyList<RunningWallpaper>> GetWallpapersAsync();

        /// <param name="folder">Absolute path of the wallpaper folder (the one with LivelyInfo.json).</param>
        /// <param name="displayId">Display id, or "" for the primary display.</param>
        Task SetWallpaperAsync(string folder, string displayId);

        /// <param name="displayId">Display id, or "" for the primary display.</param>
        Task CloseWallpaperAsync(string displayId);

        Task CloseAllWallpapersAsync();

        Task<SettingsModel> GetSettingsAsync();

        Task SetSettingsAsync(SettingsModel settings);

        /// <summary>Sets the user's pause: pauses or resumes every wallpaper.</summary>
        Task SetPausedAsync(bool paused);

        /// <summary>The user's pause; automatic pause reasons do not change it.</summary>
        Task<bool> GetPausedAsync();

        /// <summary>
        /// The automatic pause reasons that are active, sorted (<c>battery</c>, <c>power-saver</c>); empty when none is.
        /// The wallpapers are paused while one is, whatever <see cref="GetPausedAsync"/> says.
        /// </summary>
        Task<IReadOnlyList<string>> GetAutoPauseAsync();

        /// <summary>Copies a video file into the library.</summary>
        /// <param name="path">Absolute path of the video file.</param>
        /// <returns>The new wallpaper folder.</returns>
        Task<string> ImportVideoAsync(string path);

        /// <summary>Copies an .html/.htm file, or a folder with a web page, into the library.</summary>
        /// <param name="path">Absolute path of the file or folder.</param>
        /// <returns>The new wallpaper folder.</returns>
        Task<string> ImportWebAsync(string path);

        /// <summary>Adds a website address to the library.</summary>
        /// <param name="url">Absolute http or https address.</param>
        /// <returns>The new wallpaper folder.</returns>
        Task<string> AddUrlAsync(string url);

        /// <summary>Extracts a Lively wallpaper package (.zip with LivelyInfo.json at its top level) into the library.</summary>
        /// <param name="path">Absolute path of the .zip file.</param>
        /// <returns>The new wallpaper folder.</returns>
        Task<string> ImportPackageAsync(string path);

        /// <summary>Writes a wallpaper as a Lively wallpaper package, replacing an existing file.</summary>
        /// <param name="folder">Absolute path of the wallpaper folder.</param>
        /// <param name="path">Absolute path of the .zip file to write.</param>
        Task ExportWallpaperAsync(string folder, string path);

        /// <summary>
        /// Closes the wallpaper on every display, deletes its folder from the library and raises
        /// <see cref="WallpaperDeleted"/>. Throws with <see cref="CoreErrors.WallpaperNotFound"/> for a folder that is
        /// not a wallpaper of the library.
        /// </summary>
        /// <param name="folder">Absolute path of the wallpaper folder.</param>
        Task DeleteWallpaperAsync(string folder);

        /// <summary>
        /// The LivelyProperties.json text of the wallpaper on the display, carrying the user's values for that display.
        /// Throws with <see cref="CoreErrors.NoProperties"/> when no wallpaper runs there or it has no properties.
        /// </summary>
        /// <param name="displayId">Display id, or "" for the primary display.</param>
        Task<string> GetWallpaperPropertiesAsync(string displayId);

        /// <summary>
        /// Sets one property of the wallpaper on the display, saves it and sends it to that display's player.
        /// Throws with <see cref="CoreErrors.InvalidProperty"/> for an unknown or read-only property or a value it
        /// does not accept.
        /// </summary>
        /// <param name="displayId">Display id, or "" for the primary display.</param>
        /// <param name="name">Property name (the key in LivelyProperties.json).</param>
        /// <param name="valueJson">The value as a JSON literal (75, true, "#FF8800", "file.jpg"); "null" presses a button.</param>
        Task SetWallpaperPropertyAsync(string displayId, string name, string valueJson);

        /// <summary>Restores the wallpaper's own values on the display.</summary>
        /// <param name="displayId">Display id, or "" for the primary display.</param>
        Task ResetWallpaperPropertiesAsync(string displayId);

        /// <summary>
        /// Asks the daemon to close its wallpapers and exit; it raises <see cref="Quitting"/> first. Never starts a
        /// daemon: when the name has no owner the call fails with org.freedesktop.DBus.Error.NameHasNoOwner.
        /// </summary>
        Task QuitAsync();

        event EventHandler<CoreWallpaperChangedEventArgs>? WallpaperChanged;

        event EventHandler? DisplaysChanged;

        event EventHandler<CoreErrorEventArgs>? Error;

        /// <summary>The user paused (true) or resumed (false) the wallpapers.</summary>
        event EventHandler<bool>? PausedChanged;

        /// <summary>The automatic pause reasons changed; the argument is the new list, as <see cref="GetAutoPauseAsync"/> gives it.</summary>
        event EventHandler<IReadOnlyList<string>>? AutoPauseChanged;

        /// <summary>A wallpaper folder's LivelyInfo.json changed (a web wallpaper got its thumbnail).</summary>
        event EventHandler<CoreWallpaperUpdatedEventArgs>? WallpaperUpdated;

        /// <summary>A wallpaper folder was deleted from the library.</summary>
        event EventHandler<CoreWallpaperDeletedEventArgs>? WallpaperDeleted;

        /// <summary>The properties of the wallpaper on a display were set or reset; the argument is the display id.</summary>
        event EventHandler<string>? WallpaperPropertiesChanged;

        /// <summary>
        /// The settings were replaced (SetSettings by any client, also when nothing changed); the argument is the new
        /// settings. A signal whose JSON cannot be read is logged and dropped.
        /// </summary>
        event EventHandler<SettingsModel>? SettingsChanged;

        /// <summary>
        /// lively-daemon is stopping (Quit, the tray's Quit or SIGTERM) and releases its bus name next. Not raised when it
        /// crashes, nor by a daemon from before this signal.
        /// </summary>
        event EventHandler? Quitting;

        /// <summary>
        /// After <see cref="ConnectAsync"/>: the core's bus name got an owner (true: lively-daemon started or restarted)
        /// or lost it (false: lively-daemon exited). Not raised for the state at connect time. Raised in order with the
        /// signals, so the signals of a new owner may come before its true.
        /// </summary>
        event EventHandler<bool>? AvailableChanged;
    }
}
