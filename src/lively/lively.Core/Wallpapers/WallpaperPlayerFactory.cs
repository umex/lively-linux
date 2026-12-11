using lively.Common;
using lively.Core.Desktop;
using lively.Models;
using lively.Models.LivelyControls;

namespace lively.Core.Wallpapers
{
    /// <summary>
    /// Picks the player for a wallpaper: the one the desktop backend names (<see cref="IDesktopBackend.PlayerFor"/>,
    /// lively-player-mpv for videos and GIFs and lively-player-web for web pages on Wayland), else lively-player-dummy.
    /// </summary>
    public sealed class WallpaperPlayerFactory : IWallpaperPlayerFactory
    {
        public const string DummyPlayerName = "lively-player-dummy";
        public const string MpvPlayerName = "lively-player-mpv";
        public const string WebPlayerName = "lively-player-web";

        /// <summary>The <see cref="WallpaperPlayerException"/> message when lively-player-web is not next to the daemon.</summary>
        public const string WebPlayerMissingMessage =
            "The web player (lively-player-web) is not built or installed. Building it needs cmake, a C++ compiler and the Qt 6 WebEngine "
            + "and LayerShellQt development packages (Fedora: gcc-c++ cmake qt6-qtbase-devel qt6-qtdeclarative-devel qt6-qtwebengine-devel layer-shell-qt-devel).";

        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly CoreOptions options;
        private readonly IDesktopBackend backend;

        public WallpaperPlayerFactory(CoreOptions options, IDesktopBackend backend)
        {
            this.options = options;
            this.backend = backend;
        }

        /// <summary>
        /// True for the wallpaper types that can span all displays (<see cref="SpanDisplay"/>): web pages and URLs
        /// (<c>web</c>, <c>webaudio</c>, <c>url</c>), which lively-player-web draws in one window per output.
        /// </summary>
        public static bool CanSpan(WallpaperType type) =>
            type is WallpaperType.web or WallpaperType.webaudio or WallpaperType.url;

        /// <summary>
        /// The <see cref="WallpaperNotSupportedException"/> message for <paramref name="model"/> on a
        /// <see cref="SpanDisplay"/> when it cannot span (<see cref="CanSpan"/>). Shared with WallpaperService, which
        /// refuses such a wallpaper before closing anything.
        /// </summary>
        public static string CannotSpanMessage(LibraryModel model) =>
            $"Only web wallpapers (web, webaudio, url) can span all displays; \"{model.Title}\" is a {model.LivelyInfo.Type} wallpaper.";

        /// <exception cref="WallpaperNotSupportedException"><paramref name="display"/> is a <see cref="SpanDisplay"/> and the wallpaper cannot span (<see cref="CanSpan"/>).</exception>
        /// <exception cref="WallpaperPlayerException">The wallpaper file or the player is missing.</exception>
        public IWallpaperPlayer Create(LibraryModel model, DisplayMonitor display, PlaybackState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            var type = model.LivelyInfo.Type;
            if (display is SpanDisplay && !CanSpan(type))
            {
                throw new WallpaperNotSupportedException(CannotSpanMessage(model));
            }
            var volume = Math.Clamp(state.Volume, 0, 100);
            var url = model.FilePath;
            if (string.IsNullOrEmpty(url))
            {
                throw new WallpaperPlayerException($"Wallpaper file of \"{model.Title}\" is missing ({model.LivelyInfo.FileName}).");
            }

            // The wallpaper's own LivelyInfo.json arguments first: a player keeps the last value of an option, so
            // the core's options below win.
            var args = new List<string>(LivelyArguments.ToPlayerArguments(model.LivelyInfo.Arguments));
            args.AddRange(new[]
            {
                "--wallpaper-url", url,
                "--wallpaper-type", model.LivelyInfo.Type.ToString(),
                "--wallpaper-display", display.Id,
                "--wallpaper-geometry", $"{display.Width}x{display.Height}",
                "--wallpaper-volume", volume.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
            if (model.LivelyInfo.Type == WallpaperType.webaudio && !LivelyArguments.Has(model.LivelyInfo.Arguments, "audio"))
            {
                // A webaudio wallpaper is an audio visualizer, and older upstream wallpapers of this type rely on the
                // type alone instead of writing --audio in their Arguments. One that writes --audio itself keeps its
                // own value (for example --audio false), so nothing is added then.
                args.Add(LivelyArguments.Prefix + "audio");
                args.Add("true");
            }
            args.AddRange(backend.GetPlayerArguments(display));

            var player = backend.PlayerFor(model.LivelyInfo.Type) ?? DummyPlayerName;
            var displayName = PathNames.SafeFileName(display.Id);
            if (LogName(player) is { } logName)
            {
                args.Add($"--{logName}-log");
                args.Add(Path.Combine(options.PlayerLogDirectory, $"player-{logName}-{displayName}.log"));
            }
            if (player == WebPlayerName)
            {
                // One profile per display: concurrent Chromium instances must not share a storage path.
                args.Add("--web-profile");
                args.Add(Path.Combine(options.WebProfileDirectory, displayName));
                if (PropertyCopy(model, display) is { } copy)
                {
                    args.Add("--wallpaper-property");
                    args.Add(copy);
                }
            }

            PlayerLaunchInfo launch;
            try
            {
                launch = PlayerExecutableResolver.Resolve(options.PlayerDirectory, player, args);
            }
            catch (FileNotFoundException e)
            {
                throw new WallpaperPlayerException(player == WebPlayerName ? WebPlayerMissingMessage : e.Message, e);
            }
            return new ProcessWallpaperPlayer(launch, model, display, options.PlayerLoadTimeout, options.PlayerCloseTimeout, volume);
        }

        /// <summary>The name in the player's <c>--&lt;name&gt;-log</c> argument and log file, null for an unknown player.</summary>
        private static string? LogName(string player) => player switch
        {
            DummyPlayerName => "dummy",
            MpvPlayerName => "mpv",
            WebPlayerName => "web",
            _ => null,
        };

        /// <summary>The display's copy of the wallpaper's LivelyProperties.json, or null (none, or it failed: the page then keeps its defaults).</summary>
        private string? PropertyCopy(LibraryModel model, DisplayMonitor display)
        {
            try
            {
                return new LivelyPropertiesStore(options.WallpaperDataDirectory).EnsureCopy(model, display.Id);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or LivelyPropertyException)
            {
                Logger.Warn(e, "LivelyProperties.json of \"{0}\" not used: {1}", model.Title, e.Message);
                return null;
            }
        }
    }
}
