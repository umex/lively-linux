using lively.Core.Tray;
using lively.Core.Wallpapers;

namespace lively.Tests;

/// <summary>Where Open Lively finds the UI: next to lively-daemon, the installed launcher, PATH.</summary>
public sealed class UiExecutableResolverTests : IDisposable
{
    private static readonly PlayerLaunchInfo NextToDaemon = new("/opt/build/lively", []);

    private readonly TempDirectory tmp = new();
    private readonly string dataHome;
    private readonly string dataDir1;
    private readonly string dataDir2;
    private readonly string bin;

    public UiExecutableResolverTests()
    {
        dataHome = tmp.CreateDirectory("data-home");
        dataDir1 = tmp.CreateDirectory("data-1");
        dataDir2 = tmp.CreateDirectory("data-2");
        bin = tmp.CreateDirectory("bin");
    }

    public void Dispose() => tmp.Dispose();

    private static PlayerLaunchInfo NotNextToDaemon() => throw new FileNotFoundException("Executable \"lively\" was not found in /opt/daemon.");

    private UiExecutableResolver Create(Func<PlayerLaunchInfo>? nextToDaemon = null, string? path = null) =>
        new(nextToDaemon ?? NotNextToDaemon, dataHome, [dataDir1, dataDir2], path);

    /// <summary>An executable file (or not) in the test's folder.</summary>
    private string Program(string name, bool executable = true)
    {
        return SetMode(tmp.WriteFile("#!/bin/sh\n", "programs", name), executable);
    }

    private static string SetMode(string file, bool executable = true)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | (executable ? UnixFileMode.UserExecute : 0));
        }
        return file;
    }

    private static void Launcher(string dataDir, string exec) =>
        File.WriteAllText(Directory.CreateDirectory(Path.Combine(dataDir, "applications")).FullName + "/io.github.lively_linux.Lively.desktop",
            $"[Desktop Entry]\nType=Application\nName=Lively Wallpaper\nExec={exec}\n");

    [Fact]
    public void NextToTheDaemon_Wins()
    {
        Launcher(dataHome, Program("lively") + " %U");

        Assert.Equal(NextToDaemon, Create(() => NextToDaemon).Resolve());
    }

    [Fact]
    public void Launcher_InDataHome_IsUsed_WithItsArguments_WithoutFieldCodes()
    {
        var dotnet = Program("dotnet");
        Launcher(dataHome, $"{dotnet} \"/opt/my apps/lively.dll\" %U");
        Launcher(dataDir1, Program("other") + " %U");

        var launch = Create().Resolve();

        Assert.Equal(dotnet, launch.FileName);
        Assert.Equal(["/opt/my apps/lively.dll"], launch.Arguments);
    }

    [Fact]
    public void Launcher_WithAMissingOrNonExecutableProgram_OrABadExec_IsSkipped_InXdgDataDirsOrder()
    {
        Launcher(dataHome, tmp.Combine("programs", "gone") + " %U");
        Launcher(dataDir1, Program("not-executable", executable: false) + " %U");
        var good = Program("lively");
        Launcher(dataDir2, good + " %U");

        Assert.Equal(good, Create().Resolve().FileName);

        Launcher(dataDir2, "\"" + good + " %U");
        Assert.Throws<FileNotFoundException>(() => Create().Resolve());
    }

    [Fact]
    public void Launcher_WithABareProgramName_IsLookedUpOnPath()
    {
        Launcher(dataHome, "lively-ui %U");
        var onPath = SetMode(tmp.WriteFile("", "bin", "lively-ui"));

        Assert.Equal(onPath, Create(path: "relative:" + bin).Resolve().FileName);
    }

    [Fact]
    public void Path_IsTheLastResort()
    {
        var onPath = SetMode(tmp.WriteFile("", "bin", "lively"));

        var launch = Create(path: tmp.Combine("nothing-here") + ":" + bin).Resolve();

        Assert.Equal(new PlayerLaunchInfo(onPath, []), launch);
    }

    [Fact]
    public void Nothing_Throws_SayingWhereItLooked()
    {
        var e = Assert.Throws<FileNotFoundException>(() => Create(path: bin).Resolve());

        Assert.Contains(Path.Combine(dataHome, "applications"), e.Message);
        Assert.Contains(Path.Combine(dataDir2, "applications"), e.Message);
        Assert.Contains("PATH", e.Message);
    }

    [Fact]
    public void DataDirs_DefaultAndOnlyAbsolute()
    {
        Assert.Equal(["/usr/local/share", "/usr/share"], UiExecutableResolver.ParseDataDirs(null));
        Assert.Equal(["/usr/local/share", "/usr/share"], UiExecutableResolver.ParseDataDirs(""));
        Assert.Equal(["/opt/share", "/usr/share"], UiExecutableResolver.ParseDataDirs("/opt/share:relative::/usr/share"));
    }
}
