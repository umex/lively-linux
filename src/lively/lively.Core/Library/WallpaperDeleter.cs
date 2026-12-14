using lively.Core.Wallpapers;

namespace lively.Core.Library
{
    public enum WallpaperDeleteError
    {
        /// <summary>The folder is not a wallpaper folder directly in one of the library folders, or does not exist.</summary>
        NotFound,

        /// <summary>The folder could not be moved out of the library.</summary>
        Failed,
    }

    /// <summary>A wallpaper could not be deleted; the message is meant for the user.</summary>
    public sealed class WallpaperDeleteException : Exception
    {
        public WallpaperDeleteException(WallpaperDeleteError kind, string message, Exception? inner = null)
            : base(message, inner)
        {
            Kind = kind;
        }

        public WallpaperDeleteError Kind { get; }
    }

    /// <summary>
    /// Deletes wallpaper folders from the library: closes the wallpaper wherever it runs, removes it from the layout and
    /// its per display LivelyProperties.json copies, then removes the folder.
    /// </summary>
    public sealed class WallpaperDeleter
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>Name prefix of the hidden folder a wallpaper is moved to while it is being deleted.</summary>
        internal const string WorkFolderPrefix = ".delete-";

        private readonly IWallpaperService wallpapers;
        private readonly List<string> libraryFolders;
        private readonly LivelyPropertiesStore properties;

        /// <param name="wallpapers">Closes the wallpaper and drops it from the layout.</param>
        /// <param name="libraryFolders">Parent folders whose wallpapers may be deleted (<see cref="LibraryScanner.DefaultScanFolders"/>).</param>
        /// <param name="wallpaperDataDirectory">Root of the per display LivelyProperties.json copies.</param>
        public WallpaperDeleter(IWallpaperService wallpapers, IEnumerable<string> libraryFolders, string wallpaperDataDirectory)
        {
            ArgumentNullException.ThrowIfNull(wallpapers);
            ArgumentNullException.ThrowIfNull(libraryFolders);
            this.wallpapers = wallpapers;
            this.libraryFolders = libraryFolders.Select(Normalize).Distinct(StringComparer.Ordinal).ToList();
            properties = new LivelyPropertiesStore(wallpaperDataDirectory);
        }

        /// <summary>A wallpaper folder was deleted; the argument is its path (absolute, without a trailing separator).</summary>
        public event EventHandler<string>? Deleted;

        /// <summary>Removes the renamed folder. Settable so that tests can make the removal fail.</summary>
        internal Action<string> RemoveFolder { get; set; } = folder => Directory.Delete(folder, recursive: true);

        /// <summary>
        /// Deletes the wallpaper folder <paramref name="folder"/>, which must be directly in one of the library folders
        /// and have a LivelyInfo.json. It is first renamed to a hidden name, so that it can no longer be set or listed;
        /// then every display showing it is closed (WallpaperChanged with no folder), it is removed from the layout,
        /// its LivelyProperties.json copies are removed, the folder is removed and <see cref="Deleted"/> is raised.
        /// Failures after the rename are logged and <see cref="Deleted"/> is still raised, as the wallpaper is gone from
        /// the library; a renamed folder that could not be removed is swept at the next start
        /// (<see cref="LibraryActions.SweepWorkFolders"/>).
        /// </summary>
        /// <exception cref="WallpaperDeleteException">
        /// <see cref="WallpaperDeleteError.NotFound"/> for a folder that is not a library wallpaper,
        /// <see cref="WallpaperDeleteError.Failed"/> when it could not be renamed; nothing was changed then.
        /// </exception>
        public async Task DeleteAsync(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder))
            {
                throw new WallpaperDeleteException(WallpaperDeleteError.NotFound, $"\"{folder}\" is not an absolute folder path.");
            }
            var full = Normalize(folder);
            var parent = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (parent == null || name.Length == 0 || name.StartsWith('.') || !libraryFolders.Contains(parent, StringComparer.Ordinal))
            {
                throw new WallpaperDeleteException(WallpaperDeleteError.NotFound, $"\"{full}\" is not a wallpaper folder of the library.");
            }
            if (!Directory.Exists(full))
            {
                throw new WallpaperDeleteException(WallpaperDeleteError.NotFound, $"\"{full}\" does not exist.");
            }
            if (!File.Exists(Path.Combine(full, LibraryScanner.LivelyInfoFileName)))
            {
                throw new WallpaperDeleteException(WallpaperDeleteError.NotFound, $"\"{full}\" has no {LibraryScanner.LivelyInfoFileName}.");
            }

            Logger.Info($"Deleting {full}.");
            var work = Path.Combine(parent, WorkFolderPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                // A wallpaper that is no longer there cannot be set or restored while its players are being closed.
                Directory.Move(full, work);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Error($"Deleting {full} failed: {e.Message}");
                throw new WallpaperDeleteException(WallpaperDeleteError.Failed, $"\"{name}\" could not be deleted: {e.Message}", e);
            }

            try
            {
                await wallpapers.CloseFolderAsync(full).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Shutting down: the players are closed anyway, and the layout entry is skipped on restore.
                Logger.Warn($"Not closing {full}: the wallpapers are shut down.");
            }

            try
            {
                properties.DeleteCopies(full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Error($"Could not remove the LivelyProperties.json copies of {full}: {e.Message}");
            }

            try
            {
                // A symbolic link loses the link only; links inside are removed, not followed.
                RemoveFolder(work);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Error($"Could not remove {work} (was {full}); it is removed at the next start: {e.Message}");
            }

            Logger.Info($"Deleted {full}.");
            try
            {
                Deleted?.Invoke(this, full);
            }
            catch (Exception e)
            {
                Logger.Error("Deleted handler failed: " + e);
            }
        }

        private static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }
}
