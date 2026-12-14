using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace lively.Helpers
{
    /// <summary>
    /// Converts between command-line arguments, import targets and the URIs of org.freedesktop.Application.Open.
    /// An import target is an absolute local path, or an http(s) web address that is kept as given.
    /// </summary>
    public static class FileUris
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Import targets of the command-line arguments. Options (starting with "-") are skipped, relative paths are
        /// resolved against the current directory, file:// URIs become paths and http(s) addresses are kept.
        /// </summary>
        public static IReadOnlyList<string> CommandLineTargets(IEnumerable<string> args)
        {
            var targets = new List<string>();
            foreach (var arg in args)
            {
                if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith('-'))
                {
                    continue;
                }
                if (arg.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    targets.AddRange(FromUris([arg]));
                    continue;
                }
                targets.Add(IsWebAddress(arg) ? arg : Path.GetFullPath(arg));
            }
            return targets;
        }

        /// <summary>URIs of import targets: file:// URIs of the paths, web addresses unchanged.</summary>
        public static IReadOnlyList<string> ToUris(IEnumerable<string> targets) =>
            targets.Select(t => IsWebAddress(t) ? t : new Uri(Path.GetFullPath(t)).AbsoluteUri).ToList();

        /// <summary>
        /// Import targets of the URIs: local paths of file:// URIs, http(s) addresses unchanged; other schemes and
        /// malformed URIs are logged and skipped.
        /// </summary>
        public static IReadOnlyList<string> FromUris(IEnumerable<string> uris)
        {
            var targets = new List<string>();
            foreach (var uri in uris)
            {
                if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
                {
                    targets.Add(parsed.LocalPath);
                }
                else if (IsWebAddress(uri))
                {
                    targets.Add(uri);
                }
                else
                {
                    Logger.Warn("Ignoring a URI that is neither file:// nor http(s)://.");
                }
            }
            return targets;
        }

        /// <summary>
        /// Import targets of a drag and drop: the dropped local files and folders, then those named by the dropped text.
        /// Each text line (text/uri-list or plain text; "#" lines are comments) may be a file:// URI, an http(s) address
        /// or an absolute path of an existing file or folder; other lines are ignored. Duplicates are dropped.
        /// </summary>
        public static IReadOnlyList<string> DropTargets(IEnumerable<string> localPaths, string? text)
        {
            var targets = new List<string>();
            void Add(string target)
            {
                if (!targets.Contains(target, StringComparer.Ordinal))
                {
                    targets.Add(target);
                }
            }

            foreach (var path in localPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
                }
            }
            foreach (var raw in (text ?? string.Empty).Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }
                if (IsWebAddress(line))
                {
                    Add(line);
                }
                else if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    Add(Path.TrimEndingDirectorySeparator(uri.LocalPath));
                }
                else if (Path.IsPathRooted(line) && (File.Exists(line) || Directory.Exists(line)))
                {
                    Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(line)));
                }
            }
            return targets;
        }

        /// <summary>Whether the target starts with http:// or https:// (ignoring case); the core validates the rest.</summary>
        public static bool IsWebAddress(string target) =>
            target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }
}
