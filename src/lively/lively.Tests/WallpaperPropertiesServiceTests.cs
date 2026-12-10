using System.Collections.Concurrent;
using lively.Core;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Wallpapers;
using lively.Models;
using lively.Models.LivelyControls;
using lively.Models.Message;
using lively.Tests.Fakes;
using Newtonsoft.Json.Linq;

namespace lively.Tests;

public sealed class WallpaperPropertiesServiceTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0;DP-2:1920x1080@1920,0");
    private readonly FakeWallpaperPlayerFactory factory = new();
    private readonly WallpaperService wallpapers;
    private readonly WallpaperPropertiesService service;
    private readonly ConcurrentQueue<string> changed = new();
    private readonly string props;
    private readonly string dataDirectory;

    public WallpaperPropertiesServiceTests()
    {
        props = WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props");
        dataDirectory = tmp.Combine("wpdata");
        wallpapers = new WallpaperService(displays, factory, new MemoryLayoutStore());
        service = new WallpaperPropertiesService(wallpapers, new CoreOptions { WallpaperDataDirectory = dataDirectory });
        service.Changed += (_, display) => changed.Enqueue(display);
    }

    public void Dispose()
    {
        displays.Dispose();
        tmp.Dispose();
    }

    private string CopyPath(string display) => Path.Combine(dataDirectory, "props", display, "LivelyProperties.json");

    private async Task<FakeWallpaperPlayer> SetAsync(string folder, string display)
    {
        await wallpapers.SetWallpaperAsync(LibraryScanner.ScanFolder(folder)!, displays.FindById(display)!);
        return factory.Created.Single(p => p.Screen.Id == display && !p.IsDisposed);
    }

    private static JToken ValueOf(string json, string name) => JObject.Parse(json)[name]!["value"]!;

    /// <summary>The text of a fresh copy of the fixture's file: normalised, with validated values.</summary>
    private string FreshCopy()
    {
        var original = LivelyPropertiesDocument.Parse(WallpaperFixture.LivelyPropertiesSample);
        return LivelyPropertiesDocument.MergeValues(original, original, props).ToJson();
    }

    private async Task AssertError(WallpaperPropertiesError kind, Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<WallpaperPropertiesException>(call);
        Assert.Equal(kind, e.Kind);
    }

    [Fact]
    public async Task Get_NoWallpaper_IsNoProperties()
    {
        await AssertError(WallpaperPropertiesError.NoProperties, () => service.GetAsync("DP-1"));
        await AssertError(WallpaperPropertiesError.NoProperties, () => service.GetAsync("HDMI-A-9"));
    }

    [Fact]
    public async Task Get_VideoWallpaper_IsNoProperties()
    {
        await SetAsync(WallpaperFixture.Create(tmp, "rain", "Rain"), "DP-1");

        await AssertError(WallpaperPropertiesError.NoProperties, () => service.GetAsync("DP-1"));
        await AssertError(WallpaperPropertiesError.NoProperties, () => service.SetAsync("DP-1", "speed", "75"));
        await AssertError(WallpaperPropertiesError.NoProperties, () => service.ResetAsync("DP-1"));
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Get_CreatesTheCopyAndReturnsItsText()
    {
        await SetAsync(props, "DP-1");

        var text = await service.GetAsync("DP-1");

        Assert.True(File.Exists(CopyPath("DP-1")));
        Assert.Equal(File.ReadAllText(CopyPath("DP-1")), text);
        Assert.Equal(FreshCopy(), text);
        Assert.False(File.Exists(CopyPath("DP-2")));
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Set_WritesCopyAndSendsToThatDisplayOnly()
    {
        var first = await SetAsync(props, "DP-1");
        var second = await SetAsync(props, "DP-2");
        Assert.Equal([first, second], factory.Created);

        await service.SetAsync("DP-1", "speed", "75");

        var slider = Assert.Single(first.Sent.OfType<LivelySlider>());
        Assert.Equal(("speed", 75.0, 1.0), (slider.Name, slider.Value, slider.Step));
        Assert.Empty(second.Sent.OfType<LivelySlider>());
        Assert.Equal(75.0, (double)ValueOf(File.ReadAllText(CopyPath("DP-1")), "speed"));
        Assert.Equal(75.0, (double)ValueOf(await service.GetAsync("DP-1"), "speed"));
        Assert.Equal(50.0, (double)ValueOf(await service.GetAsync("DP-2"), "speed"));
        // The wallpaper's own file is untouched.
        Assert.Equal(WallpaperFixture.LivelyPropertiesSample, File.ReadAllText(Path.Combine(props, "LivelyProperties.json")));
    }

    [Theory]
    [InlineData("speed", "not json")]
    [InlineData("speed", "75 76")]
    [InlineData("speed", "")]
    [InlineData("speed", "\"fast\"")]
    [InlineData("missing", "1")]
    [InlineData("info", "\"text\"")]
    [InlineData("mode", "3")]
    [InlineData("mode", "-1")]
    [InlineData("bg", "\"skip.txt\"")]
    [InlineData("bg", "\"../LivelyInfo.json\"")]
    public async Task Set_Invalid_IsInvalidPropertyAndSendsNothing(string name, string value)
    {
        var player = await SetAsync(props, "DP-1");
        var before = await service.GetAsync("DP-1");
        var sent = player.Sent.Count;

        await AssertError(WallpaperPropertiesError.InvalidProperty, () => service.SetAsync("DP-1", name, value));

        Assert.Equal(sent, player.Sent.Count);
        Assert.Equal(before, File.ReadAllText(CopyPath("DP-1")));
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Set_SliderOutOfRange_IsClampedAndAccepted()
    {
        var player = await SetAsync(props, "DP-1");

        await service.SetAsync("DP-1", "speed", "150");

        Assert.Equal(100.0, Assert.Single(player.Sent.OfType<LivelySlider>()).Value);
        Assert.Equal(100.0, (double)ValueOf(await service.GetAsync("DP-1"), "speed"));
    }

    [Fact]
    public async Task Set_Button_SendsPressWithoutWriting()
    {
        var player = await SetAsync(props, "DP-1");
        var before = await service.GetAsync("DP-1");

        await service.SetAsync("DP-1", "shuffle", "null");

        var button = Assert.Single(player.Sent.OfType<LivelyButton>());
        Assert.Equal(("shuffle", false), (button.Name, button.IsDefault));
        Assert.Equal(before, File.ReadAllText(CopyPath("DP-1")));
        Assert.Equal(["DP-1"], changed);
    }

    [Fact]
    public async Task Set_FolderDropdown_SendsRelativePath()
    {
        var player = await SetAsync(props, "DP-1");

        await service.SetAsync("DP-1", "bg", "\"two.png\"");

        var message = Assert.Single(player.Sent.OfType<LivelyFolderDropdown>());
        Assert.Equal(("bg", "images/two.png"), (message.Name, message.Value));
        Assert.Equal("two.png", (string)ValueOf(await service.GetAsync("DP-1"), "bg")!);
    }

    [Fact]
    public async Task Set_KeepsTheOtherValuesAndUnknownFields()
    {
        await SetAsync(props, "DP-1");

        await service.SetAsync("DP-1", "glow", "false");
        await service.SetAsync("DP-1", "caption", "\"2024-01-01\"");

        var json = JObject.Parse(await service.GetAsync("DP-1"));
        Assert.False((bool)json["glow"]!["value"]!);
        Assert.Equal(1, (int)json["glow"]!["custom"]!);
        Assert.Equal("2024-01-01", (string)json["caption"]!["value"]!);
        Assert.Equal(50.0, (double)json["speed"]!["value"]!);
    }

    [Fact]
    public async Task Reset_RestoresAndSendsIsDefault()
    {
        var player = await SetAsync(props, "DP-1");
        await service.SetAsync("DP-1", "speed", "75");

        await service.ResetAsync("DP-1");

        Assert.Equal(FreshCopy(), File.ReadAllText(CopyPath("DP-1")));
        Assert.Equal(50.0, (double)ValueOf(await service.GetAsync("DP-1"), "speed"));
        var button = Assert.IsType<LivelyButton>(player.Sent.Last());
        Assert.Equal((LivelyPropertiesDocument.ResetButtonName, true), (button.Name, button.IsDefault));
    }

    [Fact]
    public async Task Changed_IsRaisedForSetAndReset()
    {
        await SetAsync(props, "DP-1");
        await SetAsync(props, "DP-2");

        await service.GetAsync("DP-1");
        await service.SetAsync("DP-2", "mode", "2");
        await service.ResetAsync("DP-1");

        Assert.Equal(["DP-2", "DP-1"], changed);
    }

    [Fact]
    public async Task Changed_HandlerCanCallBackIntoTheService()
    {
        await SetAsync(props, "DP-1");
        string? seen = null;
        service.Changed += (_, display) => seen = service.GetAsync(display).GetAwaiter().GetResult();

        await service.SetAsync("DP-1", "speed", "10");

        Assert.Equal(10.0, (double)ValueOf(seen!, "speed"));
    }
}
