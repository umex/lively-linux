using System.Collections.Concurrent;
using System.Diagnostics;
using lively.Core.Tray;
using lively.Core.Wallpapers;

namespace lively.Tests;

/// <summary>
/// How the tray starts the UI: the command line and environment, and systemd-run with its fallback. Stand-ins for
/// systemd-run are run for real; the UI itself never is.
/// </summary>
public sealed class UiProcessStarterTests : IDisposable
{
    private static readonly PlayerLaunchInfo Ui = new("/opt/lively/lively", ["--flag"]);

    private readonly TempDirectory tmp = new();
    private readonly ConcurrentQueue<ProcessStartInfo> started = new();

    public void Dispose() => tmp.Dispose();

    /// <summary>Runs <paramref name="systemdRun"/> for real when it is the one asked for; records everything.</summary>
    private UiProcessStarter Create(bool underUnit, string? systemdRun, TimeSpan? window = null) =>
        new(underUnit, systemdRun, psi =>
        {
            started.Enqueue(psi);
            return psi.FileName == systemdRun ? Process.Start(psi) : null;
        }, window ?? TimeSpan.FromSeconds(2));

    private string Script(string body)
    {
        var path = tmp.WriteFile("#!/bin/sh\n" + body + "\n", "systemd-run");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    [Fact]
    public void StartInfo_Direct_HasTheTokenAndNoneOfTheDaemonsUnitVariables()
    {
        var saved = UiProcessStarter.RemovedVariables.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in UiProcessStarter.RemovedVariables)
            {
                Environment.SetEnvironmentVariable(name, "from-the-daemon");
            }

            var psi = UiProcessStarter.CreateStartInfo(Ui, "token-1", systemdRun: null);

            Assert.Equal("/opt/lively/lively", psi.FileName);
            Assert.Equal(["--flag"], psi.ArgumentList);
            Assert.False(psi.UseShellExecute);
            Assert.Equal("token-1", psi.Environment["XDG_ACTIVATION_TOKEN"]);
            Assert.All(UiProcessStarter.RemovedVariables.Where(n => n != "XDG_ACTIVATION_TOKEN"),
                n => Assert.False(psi.Environment.ContainsKey(n), n));

            Assert.False(UiProcessStarter.CreateStartInfo(Ui, null, null).Environment.ContainsKey("XDG_ACTIVATION_TOKEN"));
        }
        finally
        {
            foreach (var (name, value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public void StartInfo_SystemdRun_PutsTheUiInAScopeOfItsOwn()
    {
        var psi = UiProcessStarter.CreateStartInfo(Ui, "token-1", "/usr/bin/systemd-run");

        Assert.Equal("/usr/bin/systemd-run", psi.FileName);
        var args = psi.ArgumentList.ToList();
        Assert.Equal(["--user", "--scope", "--quiet"], args[..3]);
        Assert.StartsWith("--unit=app-io.github.lively_linux.Lively-", args[3]);
        Assert.Equal(["--", "/opt/lively/lively", "--flag"], args[4..]);
        Assert.Equal("token-1", psi.Environment["XDG_ACTIVATION_TOKEN"]);
    }

    [Fact]
    public async Task NotUnderAUnit_StartsTheUiDirectly()
    {
        await Create(underUnit: false, "/usr/bin/true").StartAsync(Ui, "token-1");

        Assert.Equal(["/opt/lively/lively"], started.Select(p => p.FileName));
    }

    [Fact]
    public async Task UnderAUnit_SystemdRunWorks_StartsOnlyIt()
    {
        await Create(underUnit: true, "/usr/bin/true").StartAsync(Ui, null);

        Assert.Equal(["/usr/bin/true"], started.Select(p => p.FileName));
    }

    [Fact]
    public async Task UnderAUnit_SystemdRunFailsAtOnce_StartsTheUiDirectly()
    {
        await Create(underUnit: true, "/usr/bin/false").StartAsync(Ui, "token-1");

        Assert.Equal(["/usr/bin/false", "/opt/lively/lively"], started.Select(p => p.FileName));
        Assert.Equal("token-1", started.Last().Environment["XDG_ACTIVATION_TOKEN"]);
    }

    [Fact]
    public async Task UnderAUnit_AFailureAfterTheWindow_IsTheUisOwn()
    {
        var systemdRun = Script("sleep 1\nexit 1");

        await Create(underUnit: true, systemdRun, TimeSpan.FromMilliseconds(200)).StartAsync(Ui, null);

        Assert.Equal([systemdRun], started.Select(p => p.FileName));
    }

    [Fact]
    public async Task UnderAUnit_WithoutSystemdRun_StartsTheUiDirectly()
    {
        await Create(underUnit: true, systemdRun: null).StartAsync(Ui, null);

        Assert.Equal(["/opt/lively/lively"], started.Select(p => p.FileName));
    }

    [Fact]
    public async Task UnderAUnit_SystemdRunCannotRun_StartsTheUiDirectly()
    {
        await Create(underUnit: true, tmp.Combine("no-such-systemd-run")).StartAsync(Ui, null);

        Assert.Equal([tmp.Combine("no-such-systemd-run"), "/opt/lively/lively"], started.Select(p => p.FileName));
    }
}
