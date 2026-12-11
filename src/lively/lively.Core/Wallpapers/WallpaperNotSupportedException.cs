namespace lively.Core.Wallpapers
{
    /// <summary>
    /// The wallpaper cannot be shown on the requested display, for example one that is not a web wallpaper on
    /// <see cref="lively.Models.SpanDisplay"/>.
    /// </summary>
    public class WallpaperNotSupportedException : Exception
    {
        public WallpaperNotSupportedException(string message) : base(message)
        {
        }
    }
}
