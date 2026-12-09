using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Models.LivelyControls
{
    /// <summary>
    /// "folderDropdown": the value is the name of a file directly inside <see cref="Folder"/> (relative to the
    /// wallpaper folder) matching <see cref="Filter"/> ("*.jpg|*.png").
    /// </summary>
    public class FolderDropdownControl : LivelyControl
    {
        internal FolderDropdownControl(string name, JObject source) : base(name, source)
        {
            Folder = ReadString(source["folder"]);
            Filter = ReadString(source["filter"]);
        }

        public string Folder { get; }
        public string Filter { get; }

        /// <summary>
        /// File names in the folder matching the filter (case-insensitive), sorted; empty when the folder is missing.
        /// </summary>
        /// <exception cref="LivelyPropertyException">No folder, or the folder is outside the wallpaper folder.</exception>
        public IReadOnlyList<string> ListFiles(string wallpaperFolder)
        {
            var folder = ResolveFolder(wallpaperFolder);
            if (!Directory.Exists(folder))
            {
                return new string[0];
            }
            var patterns = GlobPatterns(Filter);
            return Directory.GetFiles(folder)
                .Select(Path.GetFileName)
                .Where(file => patterns.Count == 0 || patterns.Any(pattern => pattern.IsMatch(file)))
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public override JToken ValidateValue(JToken value, string wallpaperFolder)
        {
            if (value == null || value.Type != JTokenType.String)
            {
                throw Invalid("a folder dropdown value must be a file name.");
            }
            var file = (string)value;
            if (file.Length == 0 || file == "." || file == ".." || file.IndexOf('/') >= 0 || file.IndexOf('\\') >= 0)
            {
                throw Invalid("\"" + file + "\" is not a bare file name.");
            }
            if (!ListFiles(wallpaperFolder).Contains(file, StringComparer.Ordinal))
            {
                throw Invalid("\"" + file + "\" is not a file of folder \"" + Folder + "\" matching \"" + Filter + "\".");
            }
            return new JValue(file);
        }

        public override IpcMessage CreateMessage(JToken value, string wallpaperFolder)
        {
            var folder = (Folder ?? string.Empty).TrimEnd('/', '\\').Replace('\\', '/');
            var file = (string)value;
            return new LivelyFolderDropdown { Name = Name, Value = folder.Length == 0 ? file : folder + "/" + file };
        }

        private string ResolveFolder(string wallpaperFolder)
        {
            if (Folder == null)
            {
                throw Invalid("the folder dropdown has no \"folder\".");
            }
            var root = Path.GetFullPath(wallpaperFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // Folders written on Windows use backslashes.
            var relative = Folder.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
            var folder = Path.GetFullPath(Path.Combine(root, relative)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (folder != root && !folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw Invalid("folder \"" + Folder + "\" is outside the wallpaper folder.");
            }
            return folder;
        }

        private static List<Regex> GlobPatterns(string filter)
        {
            return (filter ?? string.Empty)
                .Split('|')
                .Select(glob => glob.Trim())
                .Where(glob => glob.Length > 0)
                .Select(glob => new Regex(
                    "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                .ToList();
        }
    }
}
