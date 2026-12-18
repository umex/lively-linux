using System.Buffers.Binary;
using System.Collections.Concurrent;
using lively.Core.Wallpapers;
using lively.Daemon;

namespace lively.Tests;

/// <summary>UserInstaller with the real templates (copied from lively.Daemon/data) and temporary XDG homes.</summary>
public sealed class UserInstallerTests : IDisposable
{
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private static readonly PlayerLaunchInfo Daemon = new("/opt/my apps/lively-daemon", []);
    private static readonly PlayerLaunchInfo Ui = new("/usr/bin/dotnet", ["/opt/my apps/lively.dll"]);

    private readonly TempDirectory tmp = new();
    private readonly string dataHome;
    private readonly string configHome;

    public UserInstallerTests()
    {
        dataHome = tmp.Combine("data");
        configHome = tmp.Combine("config");
    }

    public void Dispose() => tmp.Dispose();

    private UserInstaller Create(PlayerLaunchInfo? daemon = null, PlayerLaunchInfo? ui = null, bool withUi = true)
    {
        // No systemctl: nothing here may reach the user's systemd manager.
        return new UserInstaller(dataHome, configHome, DataDir, daemon ?? Daemon, withUi ? ui ?? Ui : null, systemctl: null);
    }

    /// <summary>An installer whose systemctl is a fake that records its calls and lists these unit folders.</summary>
    private UserInstaller CreateWithSystemctl(ConcurrentQueue<string> calls, string unitPath, int showExitCode = 0, int reloadExitCode = 0)
    {
        return new UserInstaller(dataHome, configHome, DataDir, Daemon, Ui, args =>
        {
            var line = string.Join(' ', args);
            calls.Enqueue(line);
            return line == "--user show --property=UnitPath --value"
                ? new SystemctlResult(showExitCode, unitPath + "\n")
                : new SystemctlResult(reloadExitCode, reloadExitCode == 0 ? "" : "Failed to reload daemon: Access denied");
        });
    }

    private static string ValueOf(string file, string key)
    {
        var line = File.ReadAllLines(file).Single(l => l.StartsWith(key + "=", StringComparison.Ordinal));
        return line[(key.Length + 1)..];
    }

    [Fact]
    public void Install_WritesActivationFileAndLauncher()
    {
        var written = Create().Install();

        var service = Path.Combine(dataHome, "dbus-1", "services", "io.github.lively_linux.Daemon.service");
        var unit = Path.Combine(dataHome, "systemd", "user", "io.github.lively_linux.Daemon.service");
        var icon = Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", "io.github.lively_linux.Lively.png");
        var launcher = Path.Combine(dataHome, "applications", "io.github.lively_linux.Lively.desktop");
        Assert.Equal([service, unit, icon, launcher], written);

        Assert.Equal("[D-BUS Service]", File.ReadLines(service).First());
        Assert.Equal("io.github.lively_linux.Daemon", ValueOf(service, "Name"));
        Assert.Equal("\"/opt/my apps/lively-daemon\"", ValueOf(service, "Exec"));
        Assert.Equal("io.github.lively_linux.Daemon.service", ValueOf(service, "SystemdService"));

        Assert.Equal("[Desktop Entry]", File.ReadLines(launcher).First());
        Assert.Equal("Lively Wallpaper", ValueOf(launcher, "Name"));
        Assert.Equal("/usr/bin/dotnet \"/opt/my apps/lively.dll\" %U", ValueOf(launcher, "Exec"));
        Assert.Contains("video/mp4;", ValueOf(launcher, "MimeType"));
        var launcherIcon = ValueOf(launcher, "Icon");
        Assert.True(Path.IsPathRooted(launcherIcon));
        Assert.True(File.Exists(launcherIcon), launcherIcon);
        Assert.DoesNotContain("@", File.ReadAllText(service) + File.ReadAllText(unit) + File.ReadAllText(launcher));
    }

    [Fact]
    public void Install_WritesTheSystemdUnit_PartOfTheGraphicalSession()
    {
        var installer = Create(daemon: new PlayerLaunchInfo("/opt/my $apps/lively-daemon", ["--log=100%", "$HOME"]));

        installer.Install();

        Assert.Equal(Path.Combine(dataHome, "systemd", "user", "io.github.lively_linux.Daemon.service"), installer.UnitPath);
        Assert.Equal("[Unit]", File.ReadLines(installer.UnitPath).First());
        Assert.Equal("graphical-session.target", ValueOf(installer.UnitPath, "PartOf"));
        Assert.Equal("graphical-session.target", ValueOf(installer.UnitPath, "After"));
        Assert.Equal("dbus", ValueOf(installer.UnitPath, "Type"));
        Assert.Equal("io.github.lively_linux.Daemon", ValueOf(installer.UnitPath, "BusName"));
        Assert.Equal("mixed", ValueOf(installer.UnitPath, "KillMode"));
        // systemd's own quoting: % doubled, and $ in the arguments (in the program it stays as it is).
        Assert.Equal("\"/opt/my $apps/lively-daemon\" --log=100%% $$HOME", ValueOf(installer.UnitPath, "ExecStart"));
        Assert.DoesNotContain("Requires=", File.ReadAllText(installer.UnitPath));
        Assert.DoesNotContain("[Install]", File.ReadAllText(installer.UnitPath));
        // The D-Bus activation file keeps Exec= for a bus that starts services itself.
        Assert.Equal("\"/opt/my \\$apps/lively-daemon\" --log=100% \"\\$HOME\"", ValueOf(installer.ServicePath, "Exec"));
    }

    [Fact]
    public void Install_WithoutUi_WritesTheActivationFileAndTheIcon()
    {
        var installer = Create(withUi: false);

        Assert.Equal([installer.ServicePath, installer.UnitPath, installer.ThemeIconPath], installer.Install());
        Assert.False(File.Exists(installer.LauncherPath));
    }

    [Fact]
    public void Install_CopiesTheIconIntoTheUsersHicolorTheme()
    {
        var installer = Create();

        installer.Install();

        Assert.Equal(Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", "io.github.lively_linux.Lively.png"), installer.ThemeIconPath);
        Assert.Equal(File.ReadAllBytes(installer.IconPath), File.ReadAllBytes(installer.ThemeIconPath));
        var png = File.ReadAllBytes(installer.ThemeIconPath);
        // A 256x256 PNG: the IHDR width and height, big-endian.
        Assert.Equal((256, 256), (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20))));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(installer.ThemeIconPath)!, "*.tmp"));
    }

    [Fact]
    public void Install_ReplacesAChangedIcon()
    {
        var installer = Create();
        Directory.CreateDirectory(Path.GetDirectoryName(installer.ThemeIconPath)!);
        File.WriteAllText(installer.ThemeIconPath, "old");

        installer.Install();

        Assert.Equal(File.ReadAllBytes(installer.IconPath), File.ReadAllBytes(installer.ThemeIconPath));
    }

    [Fact]
    public void Install_IsIdempotent()
    {
        var installer = Create();
        var first = installer.Install();
        var contents = first.Select(File.ReadAllText).ToList();
        var times = first.Select(File.GetLastWriteTimeUtc).ToList();

        var second = Create().Install();

        Assert.Equal(first, second);
        Assert.Equal(contents, second.Select(File.ReadAllText));
        Assert.Equal(times, second.Select(File.GetLastWriteTimeUtc));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(installer.ServicePath)!, "*.tmp"));
    }

    [Fact]
    public void Install_ResolvesABareHostThroughPath()
    {
        var installer = Create(daemon: new PlayerLaunchInfo("sh", ["/opt/lively-daemon.dll"]));

        installer.Install();

        var exec = ValueOf(installer.ServicePath, "Exec");
        Assert.EndsWith("/sh /opt/lively-daemon.dll", exec);
        Assert.True(Path.IsPathRooted(exec.Split(' ')[0]), exec);
    }

    [Fact]
    public void Install_HostNotOnPath_Fails()
    {
        var installer = Create(daemon: new PlayerLaunchInfo("no-such-host-" + Guid.NewGuid().ToString("N"), []));

        var e = Assert.Throws<FileNotFoundException>(() => installer.Install());
        Assert.Contains("PATH", e.Message);
    }

    [Fact]
    public void SetAutostart_WritesAndRemovesTheEntry()
    {
        var installer = Create();
        var path = Path.Combine(configHome, "autostart", "io.github.lively_linux.Daemon.desktop");

        Assert.Equal(path, installer.SetAutostart(true));
        Assert.Equal(path, installer.SetAutostart(true));
        Assert.Equal("\"/opt/my apps/lively-daemon\"", ValueOf(path, "Exec"));
        Assert.Equal("true", ValueOf(path, "NoDisplay"));
        Assert.Equal("true", ValueOf(path, "X-GNOME-Autostart-enabled"));

        Assert.Null(installer.SetAutostart(false));
        Assert.False(File.Exists(path));
        Assert.Null(installer.SetAutostart(false));
    }

    [Fact]
    public void Uninstall_RemovesEverything()
    {
        var installer = Create();
        installer.Install();
        installer.SetAutostart(true);

        var removed = installer.Uninstall();

        Assert.Equal([installer.ServicePath, installer.UnitPath, installer.ThemeIconPath, installer.LauncherPath, installer.AutostartPath], removed);
        Assert.All(removed, p => Assert.False(File.Exists(p), p));
        Assert.Empty(installer.Uninstall());
    }

    [Fact]
    public void ReloadSystemd_WhenTheManagerReadsTheUnitFolder_ReloadsIt()
    {
        var calls = new ConcurrentQueue<string>();
        var installer = CreateWithSystemctl(calls, "/etc/systemd/user " + Path.Combine(dataHome, "systemd", "user") + "/ /usr/lib/systemd/user");

        Assert.Equal("Reloaded the systemd user manager.", installer.ReloadSystemd());

        Assert.Equal(["--user show --property=UnitPath --value", "--user daemon-reload"], calls);
    }

    [Fact]
    public void ReloadSystemd_WhenTheManagerDoesNotReadTheUnitFolder_LeavesItAlone()
    {
        var calls = new ConcurrentQueue<string>();
        var installer = CreateWithSystemctl(calls, "/home/someone/.local/share/systemd/user /usr/lib/systemd/user");

        Assert.Contains("does not read units from " + Path.Combine(dataHome, "systemd", "user"), installer.ReloadSystemd());

        Assert.Equal(["--user show --property=UnitPath --value"], calls);
    }

    [Fact]
    public void ReloadSystemd_Failures_AreReportedNotThrown()
    {
        var calls = new ConcurrentQueue<string>();
        var unitDir = Path.Combine(dataHome, "systemd", "user");

        Assert.Contains("exited with code 1", CreateWithSystemctl(calls, unitDir, showExitCode: 1).ReloadSystemd());
        Assert.Contains("Access denied", CreateWithSystemctl(calls, unitDir, reloadExitCode: 1).ReloadSystemd());
        var throwing = new UserInstaller(dataHome, configHome, DataDir, Daemon, Ui, _ => throw new TimeoutException("too slow"));
        Assert.Contains("too slow", throwing.ReloadSystemd());
        Assert.Contains("not on PATH", Create().ReloadSystemd());
    }
}
