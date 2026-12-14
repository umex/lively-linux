using lively.Core.Wallpapers;

namespace lively.Core.Library
{
    /// <summary>The library actions served over D-Bus besides the importers: package import and export, and delete.</summary>
    public sealed class LibraryActions
    {
        /// <param name="wallpapers">Closes deleted wallpapers.</param>
        /// <param name="options">
        /// Packages are imported into <see cref="CoreOptions.WallpapersDirectory"/>; wallpapers in it and in the
        /// temporary import folder of <see cref="LibraryScanner.DefaultScanFolders"/> can be deleted, along with their
        /// copies under <see cref="CoreOptions.WallpaperDataDirectory"/>.
        /// </param>
        public LibraryActions(IWallpaperService wallpapers, CoreOptions options)
        {
            ArgumentNullException.ThrowIfNull(wallpapers);
            ArgumentNullException.ThrowIfNull(options);
            libraryFolders = [options.WallpapersDirectory, .. LibraryScanner.DefaultScanFolders.Skip(1)];
            Importer = new PackageImporter(options.WallpapersDirectory);
            Exporter = new PackageExporter();
            Deleter = new WallpaperDeleter(wallpapers, libraryFolders, options.WallpaperDataDirectory);
        }

        private readonly List<string> libraryFolders;

        public PackageImporter Importer { get; }

        public PackageExporter Exporter { get; }

        public WallpaperDeleter Deleter { get; }

        /// <summary>
        /// Removes the hidden work folders (<c>.import-*</c>, <c>.delete-*</c>) that a crash or a failed removal left in
        /// the library folders, when last written before <paramref name="cutoffUtc"/>. Call once at start, after taking
        /// the daemon's bus name (so no other daemon is working in them), with a time from before that.
        /// </summary>
        /// <returns>The number of folders removed.</returns>
        public int SweepWorkFolders(DateTime cutoffUtc) => LibraryFolders.SweepWorkFolders(libraryFolders, cutoffUtc);
    }
}
