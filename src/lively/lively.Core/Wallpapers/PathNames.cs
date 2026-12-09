namespace lively.Core.Wallpapers
{
    /// <summary>File and directory names made from outside text (display ids, wallpaper folder names).</summary>
    internal static class PathNames
    {
        /// <summary>The name with every character that is invalid in a file name (and '/') replaced by '_'.</summary>
        internal static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(name.Select(c => invalid.Contains(c) || c == '/' ? '_' : c).ToArray());
        }
    }
}
