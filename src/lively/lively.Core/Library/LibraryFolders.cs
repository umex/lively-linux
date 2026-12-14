using System.Text;

namespace lively.Core.Library
{
    /// <summary>A wallpaper could not be imported into the library; the message is meant for the user.</summary>
    public class ImportException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>Creates and removes wallpaper folders for the importers.</summary>
    internal static class LibraryFolders
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private const int MaxSlugLength = 60;

        // Folder name choice and creation are one step, so that parallel imports of the same title differ,
        // also when they come from different importers.
        private static readonly Lock FolderLock = new();

        /// <summary>
        /// Folder name for a title: lower-case a-z and 0-9, runs of other characters become one "-",
        /// at most 60 characters, <paramref name="fallback"/> when nothing is left.
        /// </summary>
        public static string Slugify(string title, string fallback)
        {
            var sb = new StringBuilder();
            var dash = false;
            foreach (var c in title.ToLowerInvariant())
            {
                if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                {
                    if (dash && sb.Length > 0)
                    {
                        sb.Append('-');
                    }
                    dash = false;
                    sb.Append(c);
                    if (sb.Length >= MaxSlugLength)
                    {
                        break;
                    }
                }
                else
                {
                    dash = true;
                }
            }
            if (sb.Length > MaxSlugLength)
            {
                sb.Length = MaxSlugLength;
            }
            var slug = sb.ToString().Trim('-');
            return slug.Length == 0 ? fallback : slug;
        }

        /// <summary>Path of <paramref name="slug"/> under <paramref name="parent"/>, with -2, -3, … appended while taken.</summary>
        public static string UniqueFolder(string parent, string slug)
        {
            var candidate = Path.Combine(parent, slug);
            for (var i = 2; Directory.Exists(candidate) || File.Exists(candidate); i++)
            {
                candidate = Path.Combine(parent, $"{slug}-{i}");
            }
            return candidate;
        }

        /// <summary>Creates <paramref name="parent"/> when missing and a new, empty <see cref="UniqueFolder"/> in it.</summary>
        /// <returns>The created folder.</returns>
        public static string CreateUnique(string parent, string slug)
        {
            Directory.CreateDirectory(parent);
            lock (FolderLock)
            {
                var folder = UniqueFolder(parent, slug);
                Directory.CreateDirectory(folder);
                return folder;
            }
        }

        /// <summary>
        /// Moves <paramref name="source"/>, a folder on the same file system as <paramref name="parent"/>, to a new
        /// <see cref="UniqueFolder"/> in <paramref name="parent"/>.
        /// </summary>
        /// <returns>The folder it was moved to.</returns>
        public static string MoveToUnique(string source, string parent, string slug)
        {
            Directory.CreateDirectory(parent);
            lock (FolderLock)
            {
                var folder = UniqueFolder(parent, slug);
                Directory.Move(source, folder);
                return folder;
            }
        }

        /// <summary>Name prefixes of the hidden work folders of package imports and deletes.</summary>
        internal static IReadOnlyList<string> WorkFolderPrefixes { get; } = [PackageImporter.WorkFolderPrefix, WallpaperDeleter.WorkFolderPrefix];

        /// <summary>
        /// Removes work folders (<see cref="WorkFolderPrefixes"/>) that a crash or a failed removal left directly in
        /// <paramref name="parents"/>, when last written before <paramref name="cutoffUtc"/>, so that the work of
        /// imports and deletes running now is not touched. A work folder that is a symbolic link loses the link only;
        /// links inside work folders are removed, not followed. Each removal and failure is logged.
        /// </summary>
        /// <returns>The number of folders removed.</returns>
        public static int SweepWorkFolders(IEnumerable<string> parents, DateTime cutoffUtc)
        {
            var removed = 0;
            foreach (var parent in parents)
            {
                IEnumerable<DirectoryInfo> leftovers;
                try
                {
                    leftovers = new DirectoryInfo(parent).EnumerateDirectories()
                        .Where(d => WorkFolderPrefixes.Any(p => d.Name.StartsWith(p, StringComparison.Ordinal)))
                        .ToList();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A missing library folder has nothing to sweep.
                    continue;
                }
                foreach (var leftover in leftovers)
                {
                    try
                    {
                        if (leftover.LinkTarget == null && leftover.LastWriteTimeUtc >= cutoffUtc)
                        {
                            continue;
                        }
                        // Removes a link itself, and the links inside a folder without following them.
                        Directory.Delete(leftover.FullName, recursive: true);
                        removed++;
                        Logger.Info($"Removed the leftover work folder {leftover.FullName}.");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Logger.Error($"Could not remove the leftover work folder {leftover.FullName}: {e.Message}");
                    }
                }
            }
            return removed;
        }

        /// <summary>Removes an incomplete wallpaper folder; null is ignored, failures are logged.</summary>
        public static void Delete(string? folder)
        {
            if (folder == null)
            {
                return;
            }
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Error($"Could not remove the incomplete wallpaper folder {folder}: {e.Message}");
            }
        }
    }
}
