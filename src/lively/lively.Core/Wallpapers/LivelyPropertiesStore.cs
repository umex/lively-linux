using lively.Models;
using lively.Models.LivelyControls;

namespace lively.Core.Wallpapers
{
    /// <summary>
    /// The user's values of a wallpaper's LivelyProperties.json: one copy per wallpaper and display under
    /// <c>&lt;root&gt;/&lt;wallpaper folder name&gt;/&lt;display&gt;/LivelyProperties.json</c>, as upstream keeps
    /// them under SaveData/wpdata. The wallpaper's own file is never written.
    /// </summary>
    public sealed class LivelyPropertiesStore
    {
        public const string FileName = "LivelyProperties.json";

        // One lock for every store: the daemon may write a copy while a player is being started.
        private static readonly object FileLock = new();

        private readonly string root;

        public LivelyPropertiesStore(string root)
        {
            ArgumentException.ThrowIfNullOrEmpty(root);
            this.root = root;
        }

        /// <summary>Where the copy of this wallpaper and display is, or null when the wallpaper has no LivelyProperties.json path.</summary>
        public string? CopyPathFor(LibraryModel model, string displayId)
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentException.ThrowIfNullOrEmpty(displayId);
            if (string.IsNullOrEmpty(model.LivelyPropertyPath) || string.IsNullOrEmpty(model.LivelyInfoFolderPath))
            {
                return null;
            }
            var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(model.LivelyInfoFolderPath));
            return Path.Combine(root, Segment(folder), Segment(displayId), FileName);
        }

        /// <summary>
        /// The copy's path, creating it from the wallpaper's file when missing, or null when the wallpaper has no
        /// LivelyProperties.json. An existing copy is brought in line with the wallpaper's file
        /// (<see cref="LivelyPropertiesDocument.MergeValues"/>: new controls added, removed ones dropped, the user's
        /// valid values kept) and rewritten only when that changes its text; an unreadable copy is replaced. The copy
        /// is always that merge's <see cref="LivelyPropertiesDocument.ToJson"/>, never the wallpaper's raw text.
        /// </summary>
        /// <exception cref="LivelyPropertyException">The wallpaper's file is not valid.</exception>
        /// <exception cref="IOException">The wallpaper's file cannot be read, or the copy cannot be written.</exception>
        /// <exception cref="UnauthorizedAccessException">No permission to read or write.</exception>
        public string? EnsureCopy(LibraryModel model, string displayId)
        {
            var copyPath = CopyPathFor(model, displayId);
            if (copyPath == null || !File.Exists(model.LivelyPropertyPath))
            {
                return null;
            }
            lock (FileLock)
            {
                var original = LivelyPropertiesDocument.Parse(File.ReadAllText(model.LivelyPropertyPath));
                LivelyPropertiesDocument? copy;
                string? copyText = null;
                try
                {
                    copyText = File.ReadAllText(copyPath);
                    copy = LivelyPropertiesDocument.Parse(copyText);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or LivelyPropertyException)
                {
                    // Missing or unreadable: start again from the wallpaper's file.
                    copy = null;
                }
                var merged = Merge(original, copy ?? original, model);
                // The copy on disk is always the normalised merge text, because the player parses it strictly
                // (upstream files may have trailing commas or comments); the merge is stable, so this rewrites at most once.
                if (!string.Equals(merged, copyText, StringComparison.Ordinal))
                {
                    WriteText(copyPath, merged);
                }
                return copyPath;
            }
        }

        /// <summary>Writes the wallpaper's file, normalised, over the copy (restore defaults). Does nothing without a LivelyProperties.json path.</summary>
        /// <exception cref="LivelyPropertyException">The wallpaper's file is not valid.</exception>
        /// <exception cref="IOException">The wallpaper's file cannot be read, or the copy cannot be written.</exception>
        public void Reset(LibraryModel model, string displayId)
        {
            var copyPath = CopyPathFor(model, displayId);
            if (copyPath == null)
            {
                return;
            }
            lock (FileLock)
            {
                var original = LivelyPropertiesDocument.Parse(File.ReadAllText(model.LivelyPropertyPath));
                WriteText(copyPath, Merge(original, original, model));
            }
        }

        /// <summary>
        /// Removes the copies of every display for the wallpaper folder <paramref name="wallpaperFolder"/> (they are kept
        /// by folder name). Does nothing when there are none.
        /// </summary>
        /// <exception cref="IOException">The copies cannot be removed.</exception>
        /// <exception cref="UnauthorizedAccessException">No permission to remove them.</exception>
        public void DeleteCopies(string wallpaperFolder)
        {
            ArgumentException.ThrowIfNullOrEmpty(wallpaperFolder);
            var folder = Path.Combine(root, Segment(Path.GetFileName(Path.TrimEndingDirectorySeparator(wallpaperFolder))));
            lock (FileLock)
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
        }

        /// <exception cref="LivelyPropertyException">Not a valid LivelyProperties.json.</exception>
        /// <exception cref="IOException">Cannot be read.</exception>
        public LivelyPropertiesDocument Read(string copyPath)
        {
            ArgumentException.ThrowIfNullOrEmpty(copyPath);
            lock (FileLock)
            {
                return LivelyPropertiesDocument.Parse(File.ReadAllText(copyPath));
            }
        }

        /// <summary>Replaces the file atomically (a temporary file renamed over it).</summary>
        public void Write(string copyPath, LivelyPropertiesDocument document)
        {
            ArgumentException.ThrowIfNullOrEmpty(copyPath);
            ArgumentNullException.ThrowIfNull(document);
            lock (FileLock)
            {
                WriteText(copyPath, document.ToJson());
            }
        }

        /// <summary>
        /// The text of a copy: <paramref name="copy"/>'s values on <paramref name="original"/>'s controls, normalised.
        /// Merging the original with itself gives a fresh copy in the same form (validated values, e.g. a slider's 50
        /// written as 50.0), so the next merge leaves its text unchanged.
        /// </summary>
        private static string Merge(LivelyPropertiesDocument original, LivelyPropertiesDocument copy, LibraryModel model) =>
            LivelyPropertiesDocument.MergeValues(original, copy, WallpaperFolder(model)).ToJson();

        /// <summary>The folder the wallpaper's folderDropdown paths are relative to.</summary>
        private static string WallpaperFolder(LibraryModel model) => Path.GetDirectoryName(model.LivelyPropertyPath)!;

        private static string Segment(string name)
        {
            var safe = PathNames.SafeFileName(name);
            return safe is "" or "." or ".." ? "_" : safe;
        }

        private static void WriteText(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, text);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
                throw;
            }
        }
    }
}
