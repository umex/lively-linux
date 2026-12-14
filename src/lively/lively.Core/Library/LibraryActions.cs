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
            Importer = new PackageImporter(options.WallpapersDirectory);
            Exporter = new PackageExporter();
            Deleter = new WallpaperDeleter(wallpapers, [options.WallpapersDirectory, .. LibraryScanner.DefaultScanFolders.Skip(1)],
                options.WallpaperDataDirectory);
        }

        public PackageImporter Importer { get; }

        public PackageExporter Exporter { get; }

        public WallpaperDeleter Deleter { get; }
    }
}
