using ICSharpCode.SharpZipLib.Zip;
using lively.Common;
using lively.Common.Helpers.Archive;
using lively.Common.Helpers.Storage;
using lively.Models;

namespace lively.Core.Library
{
    /// <summary>A Lively wallpaper package could not be imported; the message is meant for the user.</summary>
    public sealed class PackageImportException(string message, Exception? inner = null) : ImportException(message, inner);

    /// <summary>
    /// Imports a Lively wallpaper package: a .zip with the wallpaper folder's contents and its LivelyInfo.json at the
    /// top level, as upstream Lively exports them. Only wallpaper types the players can show are accepted.
    /// </summary>
    public sealed class PackageImporter
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>Default <see cref="MaxSize"/>: 8 GiB.</summary>
        public const long DefaultMaxSize = 8L * 1024 * 1024 * 1024;
        /// <summary>Default <see cref="MaxEntries"/>.</summary>
        public const int DefaultMaxEntries = 20_000;
        /// <summary>Name prefix of the hidden folder a package is extracted into before it is checked.</summary>
        internal const string WorkFolderPrefix = ".import-";

        /// <summary>The wallpaper types a package may have: the ones the players can show.</summary>
        public static IReadOnlySet<WallpaperType> SupportedTypes { get; } = new HashSet<WallpaperType>
        {
            WallpaperType.video,
            WallpaperType.gif,
            WallpaperType.web,
            WallpaperType.webaudio,
            WallpaperType.url,
        };

        private readonly string wallpapersDirectory;

        /// <param name="wallpapersDirectory">Parent folder of the library's wallpapers; created when missing.</param>
        public PackageImporter(string wallpapersDirectory)
        {
            ArgumentException.ThrowIfNullOrEmpty(wallpapersDirectory);
            this.wallpapersDirectory = wallpapersDirectory;
        }

        public string WallpapersDirectory => wallpapersDirectory;

        /// <summary>Most bytes a package may hold once extracted (zip bombs). Settable for tests.</summary>
        internal long MaxSize { get; set; } = DefaultMaxSize;

        /// <summary>Most entries (files and folders) a package may have. Settable for tests.</summary>
        internal int MaxEntries { get; set; } = DefaultMaxEntries;

        /// <summary>Called with the work folder once the package is extracted. Lets tests cancel or fail an import midway.</summary>
        internal Action<string>? Extracted { get; set; }

        /// <summary>
        /// Extracts the package at <paramref name="path"/> into a new wallpaper folder named after its title. The
        /// package is extracted into a hidden work folder in the library first and moved to its name only once its
        /// LivelyInfo.json has been checked: a supported type, and for wallpapers with a file, a relative file name
        /// (no absolute path) of a file in the package. A missing thumbnail or preview is dropped from the
        /// LivelyInfo.json, a missing title becomes the package's file name; otherwise the file is kept as it is.
        /// </summary>
        /// <returns>The created wallpaper folder (it contains LivelyInfo.json).</returns>
        /// <exception cref="PackageImportException">
        /// The file is not a Lively package, is too large, has an entry outside its folder, has an unsupported type or
        /// a wallpaper file that is missing, or extracting failed.
        /// </exception>
        /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
        public Task<string> ImportAsync(string path, CancellationToken ct = default) =>
            // Extraction is synchronous; keep it off the caller's thread.
            Task.Run(() => Import(path, ct), CancellationToken.None);

        private string Import(string path, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            {
                throw new PackageImportException($"\"{path}\" is not an absolute file path.");
            }
            path = Path.GetFullPath(path);
            if (!File.Exists(path))
            {
                throw new PackageImportException($"\"{path}\" does not exist.");
            }

            var name = Path.GetFileName(path);
            Logger.Info($"Importing package {path}.");
            string? work = null;
            try
            {
                var infoEntry = Inspect(path, name);
                ct.ThrowIfCancellationRequested();

                Directory.CreateDirectory(wallpapersDirectory);
                work = Path.Combine(wallpapersDirectory, WorkFolderPrefix + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                ZipExtract.ZipExtractFile(path, work, livelyFileCheck: false, MaxSize);
                Extracted?.Invoke(work);
                ct.ThrowIfCancellationRequested();

                var info = CheckInfo(work, infoEntry, name);
                var folder = LibraryFolders.MoveToUnique(work, wallpapersDirectory, LibraryFolders.Slugify(info.Title, "wallpaper"));
                work = null;
                Logger.Info($"Imported {path} as {folder} ({info.Type}).");
                return folder;
            }
            catch (OperationCanceledException)
            {
                Logger.Info($"Import of {path} cancelled.");
                LibraryFolders.Delete(work);
                throw;
            }
            catch (PackageImportException e)
            {
                Logger.Error($"Import of {path} failed: {e.Message}");
                LibraryFolders.Delete(work);
                throw;
            }
            catch (Exception e) when (e is ZipException or InvalidDataException)
            {
                // A broken archive, an entry outside the folder, or more data than the headers said.
                Logger.Error($"Import of {path} failed: {e.Message}");
                LibraryFolders.Delete(work);
                throw new PackageImportException($"\"{name}\" is not a usable zip archive: {e.Message}", e);
            }
            catch (Exception e)
            {
                Logger.Error($"Import of {path} failed: {e}");
                LibraryFolders.Delete(work);
                throw new PackageImportException($"\"{name}\" could not be imported: {e.Message}", e);
            }
        }

        /// <summary>
        /// Checks the archive's entry count, declared size and encryption, and finds its top-level LivelyInfo.json
        /// (any letter case, as Windows does not tell them apart; two of them are refused).
        /// </summary>
        /// <returns>The name of the LivelyInfo.json entry.</returns>
        private string Inspect(string path, string name)
        {
            using var zip = new ZipFile(path);
            if (zip.Count > MaxEntries)
            {
                throw new PackageImportException($"\"{name}\" has {zip.Count} entries, more than the {MaxEntries} a wallpaper package may have.");
            }
            var infos = new List<string>();
            string? nestedInfo = null;
            long size = 0;
            foreach (ZipEntry entry in zip)
            {
                if (!entry.IsFile)
                {
                    continue;
                }
                if (entry.IsCrypted)
                {
                    throw new PackageImportException($"\"{name}\" is password protected.");
                }
                size += Math.Max(0, entry.Size);
                if (size > MaxSize)
                {
                    throw new PackageImportException($"\"{name}\" holds more than {MaxSize / (1024 * 1024)} MiB once extracted, more than a wallpaper package may.");
                }
                var parts = entry.Name.Split('/');
                if (parts[^1].Equals(LibraryScanner.LivelyInfoFileName, StringComparison.OrdinalIgnoreCase))
                {
                    if (parts.Length == 1)
                    {
                        infos.Add(entry.Name);
                    }
                    else if (parts.Length == 2)
                    {
                        nestedInfo ??= parts[0];
                    }
                }
            }
            if (infos.Count > 1)
            {
                // Which one upstream would read depends on the file system; refuse rather than guess.
                throw new PackageImportException(
                    $"\"{name}\" has more than one {LibraryScanner.LivelyInfoFileName} at its top level ({string.Join(", ", infos)}).");
            }
            if (infos.Count == 1)
            {
                return infos[0];
            }
            throw new PackageImportException(nestedInfo != null
                ? $"\"{name}\" has its {LibraryScanner.LivelyInfoFileName} in the folder \"{nestedInfo}\", not at the top level; zip the contents of that folder instead."
                : $"\"{name}\" is not a Lively wallpaper package: it has no {LibraryScanner.LivelyInfoFileName} at its top level.");
        }

        /// <summary>Reads and checks the extracted LivelyInfo.json, fixing what can be fixed (see <see cref="ImportAsync"/>).</summary>
        private static LivelyInfoModel CheckInfo(string folder, string infoEntry, string name)
        {
            var infoPath = Path.Combine(folder, LibraryScanner.LivelyInfoFileName);
            if (infoEntry != LibraryScanner.LivelyInfoFileName)
            {
                File.Move(Path.Combine(folder, infoEntry), infoPath);
            }
            LivelyInfoModel? info;
            try
            {
                info = JsonStorage<LivelyInfoModel>.LoadData(infoPath);
            }
            catch (Exception e)
            {
                throw new PackageImportException($"The {LibraryScanner.LivelyInfoFileName} of \"{name}\" cannot be read: {e.Message}", e);
            }
            if (info == null)
            {
                throw new PackageImportException($"The {LibraryScanner.LivelyInfoFileName} of \"{name}\" is empty.");
            }
            if (!SupportedTypes.Contains(info.Type))
            {
                throw new PackageImportException(
                    $"\"{name}\" is a wallpaper of type {info.Type}, which lively-linux cannot play; only video, gif, web, webaudio and url wallpapers can be imported.");
            }

            if (info.Type == WallpaperType.url)
            {
                try
                {
                    WebImporter.ParseUrl(info.FileName);
                }
                catch (WebImportException e)
                {
                    throw new PackageImportException($"\"{name}\" is a url wallpaper whose address is not usable: {e.Message}", e);
                }
            }
            else if (info.IsAbsolutePath)
            {
                throw new PackageImportException(
                    $"\"{name}\" names its wallpaper file by an absolute path; a package must contain the file and name it relative to its top level.");
            }
            else if (FileInFolder(folder, info.FileName) == null)
            {
                throw new PackageImportException($"The wallpaper file \"{info.FileName}\" named in the {LibraryScanner.LivelyInfoFileName} of \"{name}\" is not in the package.");
            }

            var changed = false;
            if (string.IsNullOrWhiteSpace(info.Title))
            {
                info.Title = Path.GetFileNameWithoutExtension(name);
                changed = true;
            }
            // Missing pictures would show as broken tiles; a web wallpaper without a thumbnail gets one when it first runs.
            if (info.Thumbnail != null && FileInFolder(folder, info.Thumbnail) == null)
            {
                info.Thumbnail = null;
                changed = true;
            }
            if (info.Preview != null && FileInFolder(folder, info.Preview) == null)
            {
                info.Preview = null;
                changed = true;
            }
            if (changed)
            {
                JsonStorage<LivelyInfoModel>.StoreData(infoPath, info);
            }
            return info;
        }

        /// <summary>The full path of <paramref name="name"/> when it is a relative path to a file inside <paramref name="folder"/>, else null.</summary>
        private static string? FileInFolder(string folder, string? name)
        {
            if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name))
            {
                return null;
            }
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(folder, name));
            return full.StartsWith(root, StringComparison.Ordinal) && File.Exists(full) ? full : null;
        }
    }
}
