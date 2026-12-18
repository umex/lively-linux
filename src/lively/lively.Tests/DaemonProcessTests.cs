using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using lively.Common;
using lively.Common.Helpers.Storage;
using lively.Core.Desktop;
using lively.Core.Wallpapers;
using lively.Daemon;
using lively.Ipc;
using lively.Ipc.DBus;
using lively.Models;
using lively.Services;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// Runs the real lively-daemon binary, with its XDG directories in a temporary folder. The bus tests are
/// meant for dbus-run-session; on a desktop session that already runs lively-daemon they do nothing.
/// </summary>
public sealed class DaemonProcessTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly List<Process> processes = [];

    public void Dispose()
    {
        foreach (var p in processes)
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }
            p.Dispose();
        }
        tmp.Dispose();
    }

    /// <summary>The daemon's XDG directories, in the test's folder.</summary>
    private Dictionary<string, string> DaemonEnvironment() => new()
    {
        ["XDG_CONFIG_HOME"] = tmp.CreateDirectory("config"),
        ["XDG_DATA_HOME"] = tmp.CreateDirectory("data"),
        ["XDG_STATE_HOME"] = tmp.CreateDirectory("state"),
        ["XDG_CACHE_HOME"] = tmp.CreateDirectory("cache"),
    };

    /// <param name="busAddress">The session bus to use; null for the test's own.</param>
    private ProcessStartInfo DaemonStartInfo(string[] args, string? busAddress = null)
    {
        var launch = PlayerExecutableResolver.Resolve("lively-daemon", args);
        var psi = new ProcessStartInfo(launch.FileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in launch.Arguments)
        {
            psi.ArgumentList.Add(a);
        }
        foreach (var (key, value) in DaemonEnvironment())
        {
            psi.Environment[key] = value;
        }
        if (busAddress != null)
        {
            psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = busAddress;
        }
        return psi;
    }

    private Process StartDaemon(params string[] args) => StartDaemonOnBus(null, args);

    /// <param name="busAddress">The session bus to use; null for the test's own.</param>
    private Process StartDaemonOnBus(string? busAddress, params string[] args)
    {
        var process = Process.Start(DaemonStartInfo(args, busAddress))!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        processes.Add(process);
        return process;
    }

    [DBusFact]
    public async Task Daemon_IsSingleInstance_AndQuitsOverDBus()
    {
        using var connection = new DBusConnection(DBusAddress.Session!);
        await connection.ConnectAsync();
        using var watcher = await connection.WatchNameOwnerAsync(Constants.DBus.DaemonBusName);
        if (watcher.GetCurrentOwner() != null)
        {
            return; // a real daemon runs on this bus
        }

        var first = StartDaemon("--no-restore", "--displays", "DP-1:1920x1080@0,0");
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            await watcher.WaitForOwnerAsync(cts.Token);
        }

        var second = StartDaemon("--no-restore", "--displays", "DP-1:1920x1080@0,0");
        await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, second.ExitCode);

        await using var client = new CoreClient(connection);
        var quitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Quitting += (_, _) => quitting.TrySetResult();
        await client.ConnectAsync();
        Assert.Equal(["DP-1"], (await client.GetDisplaysAsync()).Select(x => x.Id));
        await client.QuitAsync();
        await quitting.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, first.ExitCode);
        Assert.True(File.Exists(tmp.Combine("state", "lively-wallpaper", "logs", "daemon.log")));
    }

    [DBusFact]
    public async Task Daemon_SendsQuittingOnSigterm_BeforeItsNameGoes()
    {
        using var connection = new DBusConnection(DBusAddress.Session!);
        await connection.ConnectAsync();
        using var watcher = await connection.WatchNameOwnerAsync(Constants.DBus.DaemonBusName);
        if (watcher.GetCurrentOwner() != null)
        {
            return; // a real daemon runs on this bus
        }

        var daemon = StartDaemon("--no-restore", "--displays", "DP-1:1920x1080@0,0");
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            await watcher.WaitForOwnerAsync(cts.Token);
        }
        await using var client = new CoreClient(connection);
        var seen = new ConcurrentQueue<string>();
        client.Quitting += (_, _) => seen.Enqueue("Quitting");
        client.AvailableChanged += (_, available) => seen.Enqueue("AvailableChanged " + available);
        await client.ConnectAsync();

        // As systemctl --user stop and a logout do.
        Assert.Equal(0, Kill(daemon.Id, SigTerm));

        await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, daemon.ExitCode);
        await Wait.UntilAsync(() => seen.Contains("AvailableChanged False"), "AvailableChanged(false)");
        Assert.Equal(["Quitting", "AvailableChanged False"], seen);
    }

    [DBusFact]
    public async Task Daemon_KeepsTheLayoutOnSigterm_AndTheNextStartRestoresIt()
    {
        using var connection = new DBusConnection(DBusAddress.Session!);
        await connection.ConnectAsync();
        using var watcher = await connection.WatchNameOwnerAsync(Constants.DBus.DaemonBusName);
        if (watcher.GetCurrentOwner() != null)
        {
            return; // a real daemon runs on this bus
        }
        var rain = WallpaperFixture.Create(tmp, "rain", "Rain");

        var first = StartDaemon("--displays", "DP-1:1920x1080@0,0");
        string firstOwner;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            firstOwner = await watcher.WaitForOwnerAsync(cts.Token);
        }
        await using var client = new CoreClient(connection);
        await client.ConnectAsync();
        await client.SetWallpaperAsync(rain, "DP-1");

        // As systemd does at logout, for the unit that is part of graphical-session.target.
        Assert.Equal(0, Kill(first.Id, SigTerm));
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, first.ExitCode);
        var stored = Assert.Single(new JsonWallpaperLayoutStore(tmp.Combine("config", "lively-wallpaper", "WallpaperLayout.json")).Load());
        Assert.Equal(("DP-1", rain), (stored.DisplayId, stored.LivelyInfoPath));

        await Wait.UntilAsync(() => watcher.GetCurrentOwner() == null, "the first daemon's name released");

        // The next login's daemon.
        StartDaemon("--displays", "DP-1:1920x1080@0,0");
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            Assert.NotEqual(firstOwner, await watcher.WaitForOwnerAsync(cts.Token));
        }
        IReadOnlyList<RunningWallpaper> running = [];
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (running.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            running = await client.GetWallpapersAsync();
        }
        Assert.Equal([new RunningWallpaper("DP-1", rain)], running);
        await client.QuitAsync();
    }

    [PrivateBusFact]
    public async Task StartingLively_WhileTheDaemonStops_WaitsForIt_AndStartsANewOne()
    {
        // A bus of the test's own, with an activation file for lively-daemon: activation on the session bus could
        // start the user's installed daemon.
        string[] args = ["--no-restore", "--displays", "DP-1:1920x1080@0,0"];
        var exec = ExecLine.Quote(PlayerExecutableResolver.Resolve("lively-daemon", args), ExecSyntax.DBusService);
        using var bus = PrivateBus.Start([(Constants.DBus.DaemonBusName, exec)], DaemonEnvironment());
        using var connection = new DBusConnection(bus.Address);
        await connection.ConnectAsync();
        using var watcher = await connection.WatchNameOwnerAsync(Constants.DBus.DaemonBusName);

        var first = StartDaemonOnBus(bus.Address, args);
        string firstOwner;
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            firstOwner = await watcher.WaitForOwnerAsync(cts.Token);
        }
        await using var client = new CoreClient(connection);
        var quitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Quitting += (_, _) => quitting.TrySetResult();
        await client.ConnectAsync();
        // Its player takes 2 s to close (the dummy's close delay, passed on from LivelyInfo.json): so does the stop.
        var slow = WallpaperFixture.Create(tmp, "slow", "Slow");
        var info = Path.Combine(slow, "LivelyInfo.json");
        var model = JsonStorage<LivelyInfoModel>.LoadData(info)!;
        model.Arguments = "--dummy-close-delay 2000";
        JsonStorage<LivelyInfoModel>.StoreData(info, model);
        await client.SetWallpaperAsync(slow, "DP-1");

        await client.QuitAsync();
        await quitting.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var firstCore = new Core1(connection, NameOwnerWatcher.GetOwnerBusName(firstOwner), Constants.DBus.CoreObjectPath);
        Assert.True(await firstCore.GetStoppingAsync());

        // As the UI does when it starts now.
        Assert.True(await DaemonLauncher.EnsureRunningAsync(connection, TimeSpan.FromSeconds(20)));

        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, first.ExitCode);
        var secondOwner = watcher.GetCurrentOwner();
        Assert.NotNull(secondOwner);
        Assert.NotEqual(firstOwner, secondOwner);
        Assert.Equal(["DP-1"], (await client.GetDisplaysAsync()).Select(x => x.Id));
        Assert.False(await new Core1(connection, NameOwnerWatcher.GetOwnerBusName(secondOwner), Constants.DBus.CoreObjectPath)
            .GetStoppingAsync());

        // The activated daemon is the bus's child, not the test's: quit it.
        await client.QuitAsync();
        await Task.Delay(TimeSpan.FromSeconds(20), watcher.GetOwnerChangedCancellationToken(secondOwner))
            .ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.Null(watcher.GetCurrentOwner());
    }

    private const int SigTerm = 15;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    /// <summary>Runs lively-daemon to completion and returns its exit code and standard output.</summary>
    private async Task<(int ExitCode, string Output)> RunDaemonAsync(params string[] args)
    {
        using var process = Process.Start(DaemonStartInfo(args))!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, await output + await error);
    }

    [Fact]
    public async Task InstallUser_WritesFilesIntoXdgDirs()
    {
        tmp.WriteFile("{\"Startup\": true}", "config", "lively-wallpaper", "Settings.json");
        var service = tmp.Combine("data", "dbus-1", "services", "io.github.lively_linux.Daemon.service");
        var unit = tmp.Combine("data", "systemd", "user", "io.github.lively_linux.Daemon.service");
        var launcher = tmp.Combine("data", "applications", "io.github.lively_linux.Lively.desktop");
        var autostart = tmp.Combine("config", "autostart", "io.github.lively_linux.Daemon.desktop");

        var (exitCode, output) = await RunDaemonAsync("--install-user");

        Assert.True(exitCode == 0, output);
        foreach (var file in new[] { service, unit, launcher, autostart })
        {
            Assert.True(File.Exists(file), file + "\n" + output);
            Assert.Contains(file, output);
        }
        var daemonExec = ExecLine.Quote(PlayerExecutableResolver.Resolve("lively-daemon", []), ExecSyntax.DBusService);
        Assert.Contains("Exec=" + daemonExec + "\n", File.ReadAllText(service));
        Assert.Contains("SystemdService=io.github.lively_linux.Daemon.service\n", File.ReadAllText(service));
        Assert.Contains("ExecStart=" + ExecLine.Quote(PlayerExecutableResolver.Resolve("lively-daemon", []), ExecSyntax.SystemdUnit) + "\n",
            File.ReadAllText(unit));
        Assert.Contains("Exec=" + ExecLine.Quote(PlayerExecutableResolver.Resolve("lively", []), ExecSyntax.DesktopEntry) + " %U\n",
            File.ReadAllText(launcher));
        // The temporary XDG_DATA_HOME is none of the user manager's unit folders: it is not reloaded.
        Assert.DoesNotContain("Reloaded the systemd user manager", output);

        (exitCode, output) = await RunDaemonAsync("--uninstall-user");

        Assert.True(exitCode == 0, output);
        foreach (var file in new[] { service, unit, launcher, autostart })
        {
            Assert.False(File.Exists(file), file);
            Assert.Contains(file, output);
        }
    }

    [DBusFact]
    public async Task Daemon_KeepsTheAutostartEntryInLineWithTheStartupSetting()
    {
        using var connection = new DBusConnection(DBusAddress.Session!);
        await connection.ConnectAsync();
        using var watcher = await connection.WatchNameOwnerAsync(Constants.DBus.DaemonBusName);
        if (watcher.GetCurrentOwner() != null)
        {
            return; // a real daemon runs on this bus
        }
        tmp.WriteFile("{\"Startup\": true}", "config", "lively-wallpaper", "Settings.json");
        var autostart = tmp.Combine("config", "autostart", "io.github.lively_linux.Daemon.desktop");

        var daemon = StartDaemon("--no-restore", "--displays", "DP-1:1920x1080@0,0");
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            await watcher.WaitForOwnerAsync(cts.Token);
        }
        // Written right after the daemon takes its name.
        Wait.Until(() => File.Exists(autostart), "autostart entry written");

        await using var client = new CoreClient(connection);
        var settings = await client.GetSettingsAsync();
        settings.Startup = false;
        await client.SetSettingsAsync(settings);
        Wait.Until(() => !File.Exists(autostart), "autostart entry removed");

        await client.QuitAsync();
        await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, daemon.ExitCode);
    }
}
