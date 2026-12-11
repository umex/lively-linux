using lively.Core.Wallpapers;

namespace lively.Tests;

public class LivelyArgumentsTests
{
    [Fact]
    public void Audio_PauseEvent_GetPrefix()
    {
        Assert.Equal(["--wallpaper-audio", "--wallpaper-pause-event", "true"], LivelyArguments.ToPlayerArguments("--audio --pause-event true"));
        Assert.Equal(["--wallpaper-system-nowplaying"], LivelyArguments.ToPlayerArguments("  --system-nowplaying\t"));
    }

    [Fact]
    public void AlreadyPrefixed_IsKept()
    {
        Assert.Equal(["--wallpaper-audio", "--wallpaper-pause-event", "false"],
            LivelyArguments.ToPlayerArguments("--wallpaper-audio --wallpaper-pause-event false"));
    }

    [Fact]
    public void ReservedNamesAreDroppedWithTheirValue()
    {
        Assert.Equal(["--wallpaper-audio"], LivelyArguments.ToPlayerArguments("--url /etc/passwd --audio"));
        Assert.Equal(["--wallpaper-audio"], LivelyArguments.ToPlayerArguments("--wallpaper-type video --audio"));
        Assert.Empty(LivelyArguments.ToPlayerArguments(
            "--display x --geometry 1x1 --volume 100 --backend b --output o --desktop d --property /tmp/p.json --wallpaper-URL u"));
    }

    [Fact]
    public void Span_IsReserved()
    {
        Assert.Equal(["--wallpaper-audio"], LivelyArguments.ToPlayerArguments("--span x --audio"));
        Assert.Equal(["--wallpaper-audio"], LivelyArguments.ToPlayerArguments("--audio --wallpaper-span DP-1,DP-2"));
    }

    [Fact]
    public void StrayValue_IsDropped()
    {
        Assert.Equal(["--wallpaper-audio"], LivelyArguments.ToPlayerArguments("stray --audio"));
        Assert.Equal(["--wallpaper-pause-event", "true", "--wallpaper-audio"],
            LivelyArguments.ToPlayerArguments("--pause-event true extra --audio -- more"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t ")]
    public void NullOrBlank_GivesNothing(string? arguments)
    {
        Assert.Empty(LivelyArguments.ToPlayerArguments(arguments));
        Assert.False(LivelyArguments.Has(arguments, "audio"));
    }

    [Fact]
    public void Has_FindsFlag()
    {
        Assert.True(LivelyArguments.Has("--audio --pause-event true", "audio"));
        Assert.True(LivelyArguments.Has("--audio --pause-event true", "pause-event"));
        Assert.True(LivelyArguments.Has("--wallpaper-pause-event", "pause-event"));
        Assert.False(LivelyArguments.Has("--audio", "pause-event"));
        Assert.False(LivelyArguments.Has("--url x", "url"));
        Assert.False(LivelyArguments.Has("audio", "audio"));
    }
}
