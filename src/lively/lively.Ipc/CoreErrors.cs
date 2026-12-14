using lively.Common;

namespace lively.Ipc
{
    /// <summary>D-Bus error names returned by the core (io.github.lively_linux.Core1).</summary>
    public static class CoreErrors
    {
        /// <summary>
        /// The folder is not a readable wallpaper (no or invalid LivelyInfo.json, or a relative path); for DeleteWallpaper
        /// also a folder that does not exist or is not directly in a library folder.
        /// </summary>
        public const string WallpaperNotFound = Constants.DBus.ErrorPrefix + "WallpaperNotFound";

        /// <summary>No display with that id is connected (or "" was given and there is no display).</summary>
        public const string DisplayNotFound = Constants.DBus.ErrorPrefix + "DisplayNotFound";

        /// <summary>The player could not be started, did not load in time, or the wallpaper file is missing.</summary>
        public const string PlayerFailed = Constants.DBus.ErrorPrefix + "PlayerFailed";

        /// <summary>The settings JSON is malformed or not a settings object.</summary>
        public const string InvalidSettings = Constants.DBus.ErrorPrefix + "InvalidSettings";

        /// <summary>
        /// ImportVideo, ImportWeb, AddUrl or ImportPackage failed: relative or missing path, no video stream, ffmpeg
        /// missing or failing, no usable HTML page, not an http(s) address, not a Lively package, a wallpaper type that
        /// cannot be played, a package too large or with an entry outside its folder.
        /// </summary>
        public const string ImportFailed = Constants.DBus.ErrorPrefix + "ImportFailed";

        /// <summary>
        /// GetWallpaperProperties, SetWallpaperProperty or ResetWallpaperProperties: no wallpaper runs on the display,
        /// or it has no (valid) LivelyProperties.json.
        /// </summary>
        public const string NoProperties = Constants.DBus.ErrorPrefix + "NoProperties";

        /// <summary>
        /// SetWallpaperProperty: the property does not exist or cannot be set (label), the value is not a JSON literal,
        /// or the property does not accept it.
        /// </summary>
        public const string InvalidProperty = Constants.DBus.ErrorPrefix + "InvalidProperty";

        /// <summary>SetWallpaper on span with a wallpaper that is not a web wallpaper (web, webaudio, url).</summary>
        public const string NotSupported = Constants.DBus.ErrorPrefix + "NotSupported";

        /// <summary>
        /// Anything else, for example a call that arrives while the daemon shuts down, ExportWallpaper failing to write
        /// the package, or DeleteWallpaper failing to move the folder.
        /// </summary>
        public const string Failed = Constants.DBus.ErrorPrefix + "Failed";
    }
}
