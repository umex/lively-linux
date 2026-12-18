using lively.Core.Desktop;
using lively.Core.Wallpapers;

namespace lively.Tests;

/// <summary>The command lines the installer writes, and the launcher's Exec= read back by Open Lively.</summary>
public sealed class ExecLineTests : IDisposable
{
    private static readonly PlayerLaunchInfo Daemon = new("/opt/my apps/lively-daemon", []);

    private readonly TempDirectory tmp = new();

    public void Dispose() => tmp.Dispose();

    [Fact]
    public void Quote_QuotesAPathWithASpace()
    {
        Assert.Equal("\"/opt/my apps/lively-daemon\"", ExecLine.Quote(Daemon, ExecSyntax.DesktopEntry));
        Assert.Equal("\"/opt/my apps/lively-daemon\"", ExecLine.Quote(Daemon, ExecSyntax.DBusService));
        Assert.Equal("\"/opt/my apps/lively-daemon\"", ExecLine.Quote(Daemon, ExecSyntax.SystemdUnit));
    }

    [Fact]
    public void Quote_DotnetForm_IsUnquoted()
    {
        var launch = new PlayerLaunchInfo("/usr/lib64/dotnet/dotnet", ["/home/me/lively/lively-daemon.dll"]);

        foreach (var syntax in Enum.GetValues<ExecSyntax>())
        {
            Assert.Equal("/usr/lib64/dotnet/dotnet /home/me/lively/lively-daemon.dll", ExecLine.Quote(launch, syntax));
        }
    }

    [Fact]
    public void Quote_EscapesReservedCharacters()
    {
        var launch = new PlayerLaunchInfo("/opt/a\"b$c`d\\e", ["100%", ""]);

        // Service files: shell-style quoting only.
        Assert.Equal("\"/opt/a\\\"b\\$c\\`d\\\\e\" 100% \"\"", ExecLine.Quote(launch, ExecSyntax.DBusService));
        // Desktop entries: then backslashes doubled (string escape) and % doubled.
        Assert.Equal("\"/opt/a\\\\\"b\\\\$c\\\\`d\\\\\\\\e\" 100%% \"\"", ExecLine.Quote(launch, ExecSyntax.DesktopEntry));
        // systemd: C escapes in quotes (` is not special there), then % doubled; $ is literal in the program.
        Assert.Equal("\"/opt/a\\\"b$c`d\\\\e\" 100%% \"\"", ExecLine.Quote(launch, ExecSyntax.SystemdUnit));
    }

    [Fact]
    public void Quote_Systemd_DoublesDollarsInTheArgumentsOnly()
    {
        var launch = new PlayerLaunchInfo("/opt/a$b 100%/lively-daemon", ["$HOME", "x $y", "50%"]);

        // systemd substitutes variables in the arguments, not in the program; specifiers in both.
        Assert.Equal("\"/opt/a$b 100%%/lively-daemon\" $$HOME \"x $$y\" 50%%", ExecLine.Quote(launch, ExecSyntax.SystemdUnit));
    }

    [Fact]
    public void Quote_Systemd_QuotesWhatItsParserReads()
    {
        var launch = new PlayerLaunchInfo("/opt/lively-daemon", [";", "it's", "a\tb\nc", "x\u0001", "--displays=DP-1:1920x1080@0,0"]);

        Assert.Equal("/opt/lively-daemon \";\" \"it's\" \"a\\tb\\nc\" \"x\\x01\" --displays=DP-1:1920x1080@0,0",
            ExecLine.Quote(launch, ExecSyntax.SystemdUnit));
    }

    [Fact]
    public void Parse_PlainCommand_DropsTheUrlFieldCode()
    {
        Assert.Equal(["/mnt/mydrive/Projects/lively-linux/src/lively/lively/bin/Debug/net10.0/lively"],
            ExecLine.ParseDesktopEntry("/mnt/mydrive/Projects/lively-linux/src/lively/lively/bin/Debug/net10.0/lively %U"));
        Assert.Equal(["/usr/bin/dotnet", "/opt/lively/lively.dll"], ExecLine.ParseDesktopEntry("  /usr/bin/dotnet\t/opt/lively/lively.dll  %U "));
    }

    [Fact]
    public void Parse_QuotedArguments()
    {
        Assert.Equal(["/usr/bin/dotnet", "/opt/my apps/lively.dll"], ExecLine.ParseDesktopEntry("/usr/bin/dotnet \"/opt/my apps/lively.dll\" %U"));
        Assert.Equal(["/opt/lively", ""], ExecLine.ParseDesktopEntry("/opt/lively \"\""));
        // \" \` \$ \\ in quotes; any other backslash stays. In the file every backslash is itself escaped.
        Assert.Equal(["/opt/a\"b`c$d\\e\\x"], ExecLine.ParseDesktopEntry("\"/opt/a\\\\\"b\\\\`c\\\\$d\\\\\\\\e\\\\x\""));
    }

    [Fact]
    public void Parse_StringEscapes_ComeFirst()
    {
        // \s is a space, which separates arguments unless quoted.
        Assert.Equal(["/opt/a", "b"], ExecLine.ParseDesktopEntry("/opt/a\\sb"));
        Assert.Equal(["/opt/a b"], ExecLine.ParseDesktopEntry("\"/opt/a\\sb\""));
    }

    [Fact]
    public void Parse_FieldCodes()
    {
        Assert.Equal(["/opt/lively", "100%", "--file="], ExecLine.ParseDesktopEntry("/opt/lively %f %F %u %U %i %c %k 100%% --file=%f %d %D %n %N %v %m"));
        Assert.Equal(["/opt/lively", "%"], ExecLine.ParseDesktopEntry("/opt/lively %%"));
        Assert.Equal(["/opt/lively", "100%"], ExecLine.ParseDesktopEntry("/opt/lively \"100%%\""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("%U %f")]
    [InlineData("\"/opt/my apps/lively")]
    [InlineData("/opt/lively %z")]
    [InlineData("/opt/lively 100%")]
    [InlineData("\"/opt/lively\"x")]
    [InlineData("/opt/li\"vely\"")]
    public void Parse_Invalid_IsNull(string value)
    {
        Assert.Null(ExecLine.ParseDesktopEntry(value));
    }

    [Theory]
    [InlineData("/opt/my apps/lively", new string[0])]
    [InlineData("/usr/bin/dotnet", new[] { "/opt/my apps/lively.dll" })]
    [InlineData("/opt/a\"b$c`d\\e", new[] { "100%", "", "x y", "it's" })]
    public void Parse_IsTheInverseOfQuote(string fileName, string[] args)
    {
        var line = ExecLine.Quote(new PlayerLaunchInfo(fileName, args), ExecSyntax.DesktopEntry) + " %U";

        Assert.Equal([fileName, .. args], ExecLine.ParseDesktopEntry(line));
    }

    [Fact]
    public void ReadExec_TakesTheDesktopEntryGroupsUnlocalizedKey()
    {
        var path = tmp.WriteFile("""
            # Exec=/comment
            [Desktop Action new]
            Exec=/opt/action
            [Desktop Entry]
            Name=Lively Wallpaper
            Exec[de]=/opt/localized
            Exec = /opt/lively %U
            [Other]
            Exec=/opt/other
            """, "a.desktop");

        Assert.Equal("/opt/lively %U", ExecLine.ReadDesktopEntryExec(path));
        Assert.Null(ExecLine.ReadDesktopEntryExec(tmp.WriteFile("[Desktop Entry]\nName=No exec\n", "b.desktop")));
    }
}
