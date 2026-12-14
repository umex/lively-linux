namespace lively.Core.Wallpapers
{
    public class WallpaperPlayerException : Exception
    {
        public WallpaperPlayerException(string message, Exception? inner = null) : base(message, inner)
        {
        }
    }

    /// <summary>
    /// The wallpaper folder no longer has its LivelyInfo.json when the call gets its turn (it was deleted while the
    /// call waited); nothing was closed or started.
    /// </summary>
    public sealed class WallpaperNotFoundException : WallpaperPlayerException
    {
        public WallpaperNotFoundException(string message) : base(message)
        {
        }
    }
}
