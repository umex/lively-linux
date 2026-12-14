using lively.Common;
using lively.Common.Helpers.Archive;
using lively.Common.Helpers.Storage;
using lively.Models;

namespace lively.Core.Library
{
    /// <summary>A wallpaper could not be exported; the message is meant for the user.</summary>
    public sealed class PackageExportException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>
    /// Writes a wallpaper as a Lively wallpaper package: a .zip with the wallpaper folder's files at its top level,
    /// the layout upstream Lively exports and <see cref="PackageImporter"/> reads.
    /// </summary>
    public sealed class PackageExporter
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>Called with the temporary zip once it is written, before it is moved into place. Lets tests fail an export midway.</summary>
        internal Action<string>? Written { get; set; }

        /// <summary>
        /// Writes <paramref name="model"/>'s folder to the zip at <paramref name="path"/>, replacing an existing file.
        /// The zip is written next to <paramref name="path"/> under a hidden temporary name and renamed when complete.
        /// A wallpaper whose LivelyInfo.json names its file by an absolute path gets that file (and a
        /// LivelyProperties.json beside it) in the zip and a LivelyInfo.json that names it relatively; the wallpaper
        /// folder itself is never changed. Such a web or webaudio wallpaper is refused, as its page needs more files than
        /// that. Symbolic links in the folder are skipped.
        /// </summary>
        /// <exception cref="PackageExportException">
        /// The path is not an absolute file path in an existing folder outside the wallpaper, the wallpaper's file is
        /// missing, it is a web page named by an absolute path, or writing failed.
        /// </exception>
        /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
        public Task ExportAsync(LibraryModel model, string path, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(model);
            // Compression is synchronous; keep it off the caller's thread.
            return Task.Run(() => Export(model, path, ct), CancellationToken.None);
        }

        private void Export(LibraryModel model, string path, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || Path.EndsInDirectorySeparator(path))
            {
                throw new PackageExportException($"\"{path}\" is not an absolute file path.");
            }
            path = Path.GetFullPath(path);
            var name = Path.GetFileName(path);
            var directory = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(directory))
            {
                throw new PackageExportException($"The folder \"{directory}\" does not exist.");
            }
            if (Directory.Exists(path))
            {
                throw new PackageExportException($"\"{path}\" is a folder.");
            }
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(model.LivelyInfoFolderPath));
            if (path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new PackageExportException($"\"{name}\" cannot be written into the wallpaper's own folder.");
            }

            Logger.Info($"Exporting {folder} to {path}.");
            string? temp = null;
            DirectoryInfo? infoDirectory = null;
            try
            {
                var files = new List<ZipCreate.FileData>();
                var info = model.LivelyInfo;
                if (info.IsAbsolutePath && info.Type is (WallpaperType.web or WallpaperType.webaudio))
                {
                    // The page's other files (scripts, pictures) are wherever it is; one file would not make a wallpaper.
                    throw new PackageExportException(
                        $"\"{model.Title}\" is a web page outside the library ({info.FileName}); only its folder could hold everything the page needs. Import the page's folder first, then export that.");
                }
                if (info.IsAbsolutePath && info.Type is not (WallpaperType.url or WallpaperType.videostream))
                {
                    infoDirectory = Directory.CreateTempSubdirectory("lively-export-");
                    files.AddRange(AbsoluteFiles(model, folder, infoDirectory.FullName));
                }
                else
                {
                    files.Add(new ZipCreate.FileData { ParentDirectory = folder, Files = FolderFiles(folder, _ => true) });
                }
                ct.ThrowIfCancellationRequested();

                temp = Path.Combine(directory, $".{name}.{Guid.NewGuid():N}.part");
                ZipCreate.CreateZip(temp, files);
                Written?.Invoke(temp);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
                temp = null;
                Logger.Info($"Exported {folder} to {path}.");
            }
            catch (OperationCanceledException)
            {
                Logger.Info($"Export of {folder} cancelled.");
                throw;
            }
            catch (PackageExportException e)
            {
                Logger.Error($"Export of {folder} failed: {e.Message}");
                throw;
            }
            catch (Exception e)
            {
                Logger.Error($"Export of {folder} to {path} failed: {e}");
                throw new PackageExportException($"\"{model.Title}\" could not be exported: {e.Message}", e);
            }
            finally
            {
                DeleteQuietly(temp);
                if (infoDirectory != null)
                {
                    try
                    {
                        infoDirectory.Delete(recursive: true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Logger.Warn($"Could not remove {infoDirectory.FullName}: {e.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// The zip contents of a wallpaper whose file is named by an absolute path: the folder's files without its
        /// LivelyInfo.json, the wallpaper file, a LivelyProperties.json beside it, and a new LivelyInfo.json in
        /// <paramref name="infoDirectory"/> that names them relatively.
        /// </summary>
        private static IEnumerable<ZipCreate.FileData> AbsoluteFiles(LibraryModel model, string folder, string infoDirectory)
        {
            var file = model.FilePath;
            if (string.IsNullOrEmpty(file) || !File.Exists(file))
            {
                throw new PackageExportException($"The wallpaper file \"{model.LivelyInfo.FileName}\" of \"{model.Title}\" does not exist.");
            }
            var fileName = Path.GetFileName(file);
            var extra = new List<string> { file };
            var properties = Path.Combine(Path.GetDirectoryName(file)!, "LivelyProperties.json");
            if (File.Exists(properties) && fileName != "LivelyProperties.json")
            {
                extra.Add(properties);
            }
            var taken = extra.Select(Path.GetFileName).Append(LibraryScanner.LivelyInfoFileName).ToHashSet(StringComparer.Ordinal);

            // The folder's own LivelyInfo.json, not the model's copy, so that fields the model does not keep survive.
            var info = JsonStorage<LivelyInfoModel>.LoadData(Path.Combine(folder, LibraryScanner.LivelyInfoFileName));
            info.FileName = fileName;
            info.IsAbsolutePath = false;
            // Old absolute wallpapers stored the pictures by absolute path too; they are always in the folder.
            info.Thumbnail = PictureInFolder(folder, info.Thumbnail);
            info.Preview = PictureInFolder(folder, info.Preview);
            JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(infoDirectory, LibraryScanner.LivelyInfoFileName), info);

            var folderFiles = FolderFiles(folder, relative => !taken.Contains(relative));
            return
            [
                new ZipCreate.FileData { ParentDirectory = folder, Files = folderFiles },
                new ZipCreate.FileData { ParentDirectory = Path.GetDirectoryName(file)!, Files = [file] },
                .. extra.Skip(1).Select(f => new ZipCreate.FileData { ParentDirectory = Path.GetDirectoryName(f)!, Files = [f] }),
                new ZipCreate.FileData { ParentDirectory = infoDirectory, Files = [Path.Combine(infoDirectory, LibraryScanner.LivelyInfoFileName)] },
            ];
        }

        /// <summary>The file name of a picture when the folder has it, else null.</summary>
        private static string? PictureInFolder(string folder, string? picture)
        {
            if (string.IsNullOrWhiteSpace(picture))
            {
                return null;
            }
            var fileName = Path.GetFileName(picture);
            return fileName.Length > 0 && File.Exists(Path.Combine(folder, fileName)) ? fileName : null;
        }

        /// <summary>The files below <paramref name="folder"/> whose relative path passes <paramref name="include"/>; links are skipped.</summary>
        private static List<string> FolderFiles(string folder, Func<string, bool> include)
        {
            var files = new List<string>();
            AddFiles(new DirectoryInfo(folder));
            return files;

            void AddFiles(DirectoryInfo directory)
            {
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if (entry.LinkTarget != null)
                    {
                        Logger.Warn($"Not exporting {entry.FullName}: a link to {entry.LinkTarget}.");
                    }
                    else if (entry is DirectoryInfo sub)
                    {
                        AddFiles(sub);
                    }
                    else if (include(Path.GetRelativePath(folder, entry.FullName)))
                    {
                        files.Add(entry.FullName);
                    }
                }
            }
        }

        private static void DeleteQuietly(string? file)
        {
            if (file == null)
            {
                return;
            }
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Could not remove {file}: {e.Message}");
            }
        }
    }
}
