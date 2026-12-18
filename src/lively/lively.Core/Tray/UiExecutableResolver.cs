using lively.Common;
using lively.Core.Desktop;
using lively.Core.Wallpapers;

namespace lively.Core.Tray
{
    /// <summary>
    /// Finds the UI for Open Lively: <c>lively</c> next to lively-daemon (the UI's build folder), else the program of the
    /// installed launcher (<c>io.github.lively_linux.Lively.desktop</c> in <c>$XDG_DATA_HOME/applications</c>, then in
    /// each <c>$XDG_DATA_DIRS/applications</c>), else <c>lively</c> on PATH.
    /// </summary>
    internal sealed class UiExecutableResolver
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string LauncherFileName = Constants.DBus.UiBusName + ".desktop";

        private readonly Func<PlayerLaunchInfo> nextToDaemon;
        private readonly IReadOnlyList<string> launcherDirs;
        private readonly string? path;

        /// <param name="nextToDaemon">The UI next to lively-daemon; throws <see cref="FileNotFoundException"/> when there is none.</param>
        /// <param name="dataHome">$XDG_DATA_HOME.</param>
        /// <param name="dataDirs">$XDG_DATA_DIRS, in order.</param>
        /// <param name="path">$PATH.</param>
        public UiExecutableResolver(Func<PlayerLaunchInfo> nextToDaemon, string dataHome, IEnumerable<string> dataDirs, string? path)
        {
            this.nextToDaemon = nextToDaemon;
            launcherDirs = new[] { dataHome }.Concat(dataDirs).Select(dir => Path.Combine(dir, "applications")).ToList();
            this.path = path;
        }

        /// <summary>For this process: its folder, its XDG directories and PATH.</summary>
        public static UiExecutableResolver Default() =>
            new(() => PlayerExecutableResolver.Resolve(UiLauncher.ExecutableName, []), Constants.CommonPaths.XdgDataHome,
                ParseDataDirs(Environment.GetEnvironmentVariable("XDG_DATA_DIRS")), Environment.GetEnvironmentVariable("PATH"));

        /// <summary>The absolute folders of $XDG_DATA_DIRS; the spec's default when it is unset or empty.</summary>
        public static IReadOnlyList<string> ParseDataDirs(string? value)
        {
            var dirs = (value ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Where(Path.IsPathRooted).ToList();
            return dirs.Count > 0 ? dirs : ["/usr/local/share", "/usr/share"];
        }

        /// <exception cref="FileNotFoundException">None of the three has a UI; the message says where it looked.</exception>
        public PlayerLaunchInfo Resolve()
        {
            try
            {
                return nextToDaemon();
            }
            catch (FileNotFoundException e)
            {
                Logger.Debug(e.Message);
            }
            foreach (var dir in launcherDirs)
            {
                var launcher = Path.Combine(dir, LauncherFileName);
                if (FromLauncher(launcher) is { } launch)
                {
                    Logger.Info($"Using the UI of the launcher {launcher}.");
                    return launch;
                }
            }
            if (FindOnPath(UiLauncher.ExecutableName) is { } onPath)
            {
                Logger.Info($"Using the UI on PATH: {onPath}.");
                return new PlayerLaunchInfo(onPath, []);
            }
            throw new FileNotFoundException(
                $"\"{UiLauncher.ExecutableName}\" is not next to lively-daemon ({AppContext.BaseDirectory}), no launcher " +
                $"{LauncherFileName} with an existing program is in {string.Join(", ", launcherDirs)}, and it is not on PATH.",
                UiLauncher.ExecutableName);
        }

        /// <returns>Null when the launcher does not exist or its program does not.</returns>
        private PlayerLaunchInfo? FromLauncher(string launcher)
        {
            if (!File.Exists(launcher))
            {
                return null;
            }
            string? exec;
            try
            {
                exec = ExecLine.ReadDesktopEntryExec(launcher);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Cannot read the launcher {launcher}: {e.Message}");
                return null;
            }
            var words = exec == null ? null : ExecLine.ParseDesktopEntry(exec);
            if (words == null)
            {
                Logger.Warn($"The launcher {launcher} has no usable Exec= line.");
                return null;
            }
            var program = Path.IsPathRooted(words[0]) ? words[0] : FindOnPath(words[0]);
            if (program == null || !IsExecutable(program))
            {
                Logger.Warn($"The launcher {launcher} runs {words[0]}, which does not exist or is not executable.");
                return null;
            }
            return new PlayerLaunchInfo(program, words.Skip(1).ToList());
        }

        private string? FindOnPath(string name)
        {
            if (string.IsNullOrEmpty(path) || name.Contains('/'))
            {
                return null;
            }
            return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(Path.IsPathRooted)
                .Select(dir => Path.Combine(dir, name))
                .FirstOrDefault(IsExecutable);
        }

        private static bool IsExecutable(string file)
        {
            if (!File.Exists(file))
            {
                return false;
            }
            if (OperatingSystem.IsWindows())
            {
                return true;
            }
            try
            {
                return (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            }
            catch (IOException)
            {
                return false;
            }
        }
    }
}
