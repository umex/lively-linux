using System.Diagnostics;
using System.Text;
using lively.Common;
using lively.Core.Desktop;
using lively.Core.Wallpapers;

namespace lively.Daemon
{
    /// <summary>
    /// Per-user desktop integration, written from the templates in the daemon's <c>data</c> directory:
    /// the D-Bus activation file (<c>&lt;dataHome&gt;/dbus-1/services</c>), the systemd user unit it names
    /// (<c>&lt;dataHome&gt;/systemd/user</c>, stopped with the graphical session), the icon in the user's hicolor theme
    /// (<c>&lt;dataHome&gt;/icons/hicolor/256x256/apps</c>, found by name by the tray), the application launcher
    /// (<c>&lt;dataHome&gt;/applications</c>) and the login autostart entry (<c>&lt;configHome&gt;/autostart</c>).
    /// Every operation is idempotent; directories are created as needed.
    /// </summary>
    public sealed class UserInstaller
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string ServiceFileName = Constants.DBus.DaemonBusName + ".service";
        public const string LauncherFileName = Constants.DBus.UiBusName + ".desktop";
        public const string AutostartFileName = Constants.DBus.DaemonBusName + ".desktop";
        public const string IconFileName = Constants.DBus.UiBusName + ".png";
        /// <summary>The systemd user unit; its template is in the <c>systemd</c> folder, as it has the activation file's name.</summary>
        public const string UnitFileName = Constants.DBus.DaemonBusName + ".service";

        private readonly string dataDir;
        private readonly PlayerLaunchInfo daemon;
        private readonly PlayerLaunchInfo? ui;
        private readonly Func<IReadOnlyList<string>, SystemctlResult>? systemctl;

        /// <param name="dataHome">$XDG_DATA_HOME.</param>
        /// <param name="configHome">$XDG_CONFIG_HOME.</param>
        /// <param name="dataDir">Directory with the templates and the icon.</param>
        /// <param name="daemon">How to start lively-daemon.</param>
        /// <param name="ui">How to start the UI, null to skip the launcher.</param>
        /// <remarks>
        /// A bare executable name (<c>dotnet</c> when the resolver found no absolute host) is resolved through
        /// PATH when a file is written, because the bus and the session start programs without our PATH.
        /// </remarks>
        public UserInstaller(string dataHome, string configHome, string dataDir, PlayerLaunchInfo daemon, PlayerLaunchInfo? ui)
            : this(dataHome, configHome, dataDir, daemon, ui, FindOnPath("systemctl") is { } tool ? args => RunSystemctl(tool, args) : null)
        {
        }

        /// <param name="systemctl">Runs <c>systemctl</c> with these arguments; null when it is not on PATH.</param>
        internal UserInstaller(string dataHome, string configHome, string dataDir, PlayerLaunchInfo daemon, PlayerLaunchInfo? ui,
            Func<IReadOnlyList<string>, SystemctlResult>? systemctl)
        {
            this.dataDir = dataDir;
            this.daemon = daemon;
            this.ui = ui;
            this.systemctl = systemctl;
            ServicePath = Path.Combine(dataHome, "dbus-1", "services", ServiceFileName);
            UnitPath = Path.Combine(dataHome, "systemd", "user", UnitFileName);
            LauncherPath = Path.Combine(dataHome, "applications", LauncherFileName);
            AutostartPath = Path.Combine(configHome, "autostart", AutostartFileName);
            ThemeIconPath = Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", IconFileName);
        }

        public string ServicePath { get; }

        public string UnitPath { get; }

        public string LauncherPath { get; }

        public string AutostartPath { get; }

        /// <summary>Referenced by absolute path from the launcher.</summary>
        public string IconPath => Path.Combine(dataDir, IconFileName);

        /// <summary>The copy of <see cref="IconPath"/> in the user's hicolor icon theme (a 256×256 PNG).</summary>
        public string ThemeIconPath { get; }

        /// <summary>Writes the activation file, the unit, the theme icon and, unless no UI was given, the launcher.</summary>
        /// <returns>The files written.</returns>
        /// <exception cref="IOException">
        /// A template or the icon is missing, a bare host name is not on PATH, or a file cannot be written.
        /// </exception>
        public IReadOnlyList<string> Install()
        {
            var written = new List<string>();
            var daemonLaunch = WithAbsoluteFileName(daemon);
            WriteFile(ServicePath, Render(ServiceFileName, ("@EXEC@", ExecLine.Quote(daemonLaunch, ExecSyntax.DBusService))));
            written.Add(ServicePath);
            WriteFile(UnitPath, Render(Path.Combine("systemd", UnitFileName), ("@EXEC@", ExecLine.Quote(daemonLaunch, ExecSyntax.SystemdUnit))));
            written.Add(UnitPath);
            if (!File.Exists(IconPath))
            {
                throw new FileNotFoundException("Icon not found: " + IconPath, IconPath);
            }
            WriteFile(ThemeIconPath, File.ReadAllBytes(IconPath));
            written.Add(ThemeIconPath);
            if (ui != null)
            {
                WriteFile(LauncherPath, Render(LauncherFileName, ("@UI_EXEC@", ExecLine.Quote(WithAbsoluteFileName(ui), ExecSyntax.DesktopEntry)),
                    ("@ICON@", EscapeValue(IconPath))));
                written.Add(LauncherPath);
                UpdateDesktopDatabase();
            }
            return written;
        }

        /// <summary>Removes the activation file, the unit, the theme icon, the launcher and the autostart entry.</summary>
        /// <returns>The files that existed and were removed.</returns>
        public IReadOnlyList<string> Uninstall()
        {
            var removed = new List<string>();
            foreach (var path in new[] { ServicePath, UnitPath, ThemeIconPath, LauncherPath, AutostartPath })
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    removed.Add(path);
                }
            }
            if (removed.Contains(LauncherPath))
            {
                UpdateDesktopDatabase();
            }
            return removed;
        }

        /// <summary>Writes or removes the autostart entry that starts lively-daemon at login.</summary>
        /// <returns>The entry's path when written, null when removed.</returns>
        /// <exception cref="IOException">See <see cref="Install"/>.</exception>
        public string? SetAutostart(bool enabled)
        {
            if (!enabled)
            {
                if (File.Exists(AutostartPath))
                {
                    File.Delete(AutostartPath);
                    Logger.Info("Removed the autostart entry " + AutostartPath);
                }
                return null;
            }
            if (WriteFile(AutostartPath, Render(AutostartFileName, ("@EXEC@", ExecLine.Quote(WithAbsoluteFileName(daemon), ExecSyntax.DesktopEntry)))))
            {
                Logger.Info("Wrote the autostart entry " + AutostartPath);
            }
            return AutostartPath;
        }

        /// <summary>
        /// After <see cref="Install"/> or <see cref="Uninstall"/>: <c>systemctl --user daemon-reload</c>, so the user
        /// manager sees the new or removed unit, when systemctl is on PATH and the manager reads units from
        /// <see cref="UnitPath"/>'s folder (its own <c>$XDG_DATA_HOME</c> may differ from this process's). Never throws.
        /// </summary>
        /// <returns>What was done, for the console.</returns>
        public string ReloadSystemd()
        {
            if (systemctl == null)
            {
                return "systemctl is not on PATH: not reloading the systemd user manager.";
            }
            var unitDir = NormalizeDir(Path.GetDirectoryName(UnitPath)!);
            try
            {
                var show = systemctl(["--user", "show", "--property=UnitPath", "--value"]);
                if (show.ExitCode != 0)
                {
                    return $"Cannot ask the systemd user manager for its unit folders (systemctl exited with code {show.ExitCode}): " +
                        "not reloading it." + Detail(show.Output);
                }
                var read = show.Output.Split((char[])[' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(Path.IsPathRooted)
                    .Any(dir => NormalizeDir(dir) == unitDir);
                if (!read)
                {
                    return $"The systemd user manager does not read units from {unitDir} (its XDG_DATA_HOME differs): not " +
                        "reloading it (activation through systemd only finds units in the manager's own folders).";
                }
                var reload = systemctl(["--user", "daemon-reload"]);
                return reload.ExitCode == 0
                    ? "Reloaded the systemd user manager."
                    : $"systemctl --user daemon-reload exited with code {reload.ExitCode}." + Detail(reload.Output);
            }
            catch (Exception e)
            {
                return "Cannot reload the systemd user manager: " + e.Message;
            }

            static string Detail(string output) => string.IsNullOrWhiteSpace(output) ? "" : " " + output.Trim();
        }

        private static string NormalizeDir(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

        /// <summary>Runs systemctl with a timeout; its output and error output together.</summary>
        private static SystemctlResult RunSystemctl(string tool, IReadOnlyList<string> args)
        {
            var psi = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            using var process = Process.Start(psi) ?? throw new IOException("systemctl did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                process.Kill();
                throw new TimeoutException("systemctl " + string.Join(' ', args) + " did not finish in 10 s.");
            }
            return new SystemctlResult(process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
        }

        /// <summary>Desktop Entry string escapes for a plain value such as <c>Icon=</c>.</summary>
        private static string EscapeValue(string value)
        {
            return value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\r", "\\r");
        }

        private string Render(string template, params (string Placeholder, string Value)[] values)
        {
            var path = Path.Combine(dataDir, template);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Template not found: " + path, path);
            }
            var text = File.ReadAllText(path);
            foreach (var (placeholder, value) in values)
            {
                text = text.Replace(placeholder, value);
            }
            return text;
        }

        /// <returns>False when the file already had this content.</returns>
        private static bool WriteFile(string path, string content) => WriteFile(path, Encoding.UTF8.GetBytes(content));

        /// <returns>False when the file already had this content.</returns>
        private static bool WriteFile(string path, byte[] content)
        {
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
            {
                return false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Written next to the target and renamed, so the bus never reads a half-written file.
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, content);
            File.Move(tmp, path, overwrite: true);
            return true;
        }

        /// <summary>Resolves a bare executable name (the <c>dotnet</c> host) through PATH.</summary>
        private static PlayerLaunchInfo WithAbsoluteFileName(PlayerLaunchInfo launch)
        {
            if (Path.IsPathRooted(launch.FileName))
            {
                return launch;
            }
            var found = FindOnPath(launch.FileName)
                ?? throw new FileNotFoundException(
                    $"\"{launch.FileName}\" is not on PATH. Set DOTNET_HOST_PATH to the dotnet executable or run " +
                    "lively-daemon through an absolute path to dotnet.", launch.FileName);
            return launch with { FileName = found };
        }

        private static string? FindOnPath(string name)
        {
            var path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Path.IsPathRooted(dir))
                {
                    continue;
                }
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)
                    && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) & UnixFileMode.UserExecute) != 0))
                {
                    return candidate;
                }
            }
            return null;
        }

        private void UpdateDesktopDatabase()
        {
            var applications = Path.GetDirectoryName(LauncherPath)!;
            if (FindOnPath("update-desktop-database") is not { } tool || !Directory.Exists(applications))
            {
                return;
            }
            try
            {
                var psi = new ProcessStartInfo(tool)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add(applications);
                using var process = Process.Start(psi);
                if (process == null)
                {
                    return;
                }
                _ = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(10_000))
                {
                    process.Kill();
                }
            }
            catch (Exception e)
            {
                Logger.Warn("update-desktop-database failed: " + e.Message);
            }
        }
    }

    /// <summary>A finished systemctl run.</summary>
    /// <param name="Output">Its output and error output.</param>
    public sealed record SystemctlResult(int ExitCode, string Output);
}
