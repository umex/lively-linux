using lively.Models;
using lively.Models.Message;
using Newtonsoft.Json;

namespace lively.Tests;

public class IpcMessageSerializationTests
{
    [Fact]
    public void Serialize_WritesTypeFirstAsInteger()
    {
        Assert.Equal("{\"Type\":7}", IpcMessageJson.Serialize(new LivelySuspendCmd()));
        Assert.Equal("{\"Type\":2,\"Success\":true}", IpcMessageJson.Serialize(new LivelyMessageWallpaperLoaded { Success = true }));
        Assert.Equal("{\"Type\":9,\"Volume\":40}", IpcMessageJson.Serialize(new LivelyVolumeCmd { Volume = 40 }));
    }

    [Fact]
    public void Serialize_IsASingleLine()
    {
        var json = IpcMessageJson.Serialize(new LivelyMessageConsole { Message = "line one\nline two\r\n", Category = ConsoleMessageType.error });

        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain('\r', json);
        var back = Assert.IsType<LivelyMessageConsole>(IpcMessageJson.Deserialize(json));
        Assert.Equal("line one\nline two\r\n", back.Message);
        Assert.Equal(ConsoleMessageType.error, back.Category);
    }

    [Fact]
    public void MessageType_NumbersMatchUpstream()
    {
        Assert.Equal(0, (int)MessageType.msg_hwnd);
        Assert.Equal(5, (int)MessageType.cmd_close);
        Assert.Equal(12, (int)MessageType.lp_slider);
        Assert.Equal(19, (int)MessageType.lp_dropdown_scaler);
        Assert.Equal(20, Enum.GetValues<MessageType>().Length);
    }

    public static TheoryData<IpcMessage> AllMessages() =>
    [
        new LivelyCloseCmd(),
        new LivelySuspendCmd(),
        new LivelyResumeCmd(),
        new LivelyReloadCmd(),
        new LivelyVolumeCmd { Volume = 55 },
        new LivelyScreenshotCmd { Format = ScreenshotFormat.png, FilePath = "/tmp/shot.png", Delay = 250 },
        new LivelyMessageConsole { Message = "hello", Category = ConsoleMessageType.console },
        new LivelyMessageWallpaperLoaded { Success = true },
        new LivelyMessageScreenshot { FileName = "/tmp/shot.png", Success = true },
        new LivelySlider { Name = "speed", Value = 1.5, Step = 0.1 },
        new LivelyTextBox { Name = "text", Value = "hi" },
        new LivelyDropdown { Name = "list", Value = 2 },
        new LivelyFolderDropdown { Name = "images", Value = "a.jpg" },
        new LivelyButton { Name = "reset", IsDefault = true },
        new LivelyColorPicker { Name = "color", Value = "#FF0000" },
        new LivelyCheckbox { Name = "check", Value = true },
        new LivelyDropdownScaler { Name = "scaler", Value = 3 },
        new LivelySystemNowPlaying { Info = new NowPlayingInfo { Title = "song", Genres = ["Rock"] } },
        new LivelySystemNowPlaying(),
    ];

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void RoundTrip_KeepsClassAndValues(IpcMessage message)
    {
        var json = IpcMessageJson.Serialize(message);
        var back = IpcMessageJson.Deserialize(json);

        Assert.NotNull(back);
        Assert.IsType(message.GetType(), back);
        Assert.Equal(message.Type, back.Type);
        Assert.Equal(json, IpcMessageJson.Serialize(back));
    }

    [Fact]
    public void Screenshot_WireFormat()
    {
        // What lively-player-web receives and answers (see WebThumbnails).
        Assert.Equal("{\"Type\":6,\"Format\":0,\"FilePath\":\"/w/page/thumbnail.jpg\",\"Delay\":3000,\"Width\":480}",
            IpcMessageJson.Serialize(new LivelyScreenshotCmd { Format = ScreenshotFormat.jpeg, FilePath = "/w/page/thumbnail.jpg", Delay = 3000, Width = 480 }));
        // Width 0 (native size) is left out, as upstream writes the command; a missing Width reads as 0.
        Assert.Equal("{\"Type\":6,\"Format\":1,\"FilePath\":\"/tmp/a.png\",\"Delay\":0}",
            IpcMessageJson.Serialize(new LivelyScreenshotCmd { Format = ScreenshotFormat.png, FilePath = "/tmp/a.png" }));
        var upstream = Assert.IsType<LivelyScreenshotCmd>(IpcMessageJson.Deserialize("{\"Type\":6,\"Format\":0,\"FilePath\":\"/tmp/a.jpg\",\"Delay\":250}"));
        Assert.Equal((250u, 0u), (upstream.Delay, upstream.Width));

        var answer = Assert.IsType<LivelyMessageScreenshot>(IpcMessageJson.Deserialize("{\"Type\":3,\"FileName\":\"thumbnail.jpg\",\"Success\":true}"));
        Assert.Equal(("thumbnail.jpg", true), (answer.FileName, answer.Success));
        var byName = Assert.IsType<LivelyMessageScreenshot>(IpcMessageJson.Deserialize("{\"Type\":\"msg_screenshot\",\"FileName\":\"thumbnail.jpg\",\"Success\":false}"));
        Assert.False(byName.Success);
    }

    private static NowPlayingInfo FullNowPlaying() => new()
    {
        AlbumArtist = "Various",
        AlbumTitle = "Best Of",
        AlbumTrackCount = 12,
        Artist = "Band",
        Genres = ["Rock", "Pop"],
        PlaybackType = "Music",
        Subtitle = "",
        Thumbnail = "iVBORw0KGgo=",
        Title = "Song",
        TrackNumber = 3,
    };

    [Fact]
    public void NowPlaying_WireFormat()
    {
        // Upstream NowPlayingModel field order, "Type" first.
        Assert.Equal("{\"Type\":11,\"Info\":{\"AlbumArtist\":\"Various\",\"AlbumTitle\":\"Best Of\",\"AlbumTrackCount\":12,"
            + "\"Artist\":\"Band\",\"Genres\":[\"Rock\",\"Pop\"],\"PlaybackType\":\"Music\",\"Subtitle\":\"\","
            + "\"Thumbnail\":\"iVBORw0KGgo=\",\"Title\":\"Song\",\"TrackNumber\":3}}",
            IpcMessageJson.Serialize(new LivelySystemNowPlaying { Info = FullNowPlaying() }));
    }

    [Fact]
    public void NowPlaying_NothingPlaying_WritesInfoNull()
    {
        Assert.Equal("{\"Type\":11,\"Info\":null}", IpcMessageJson.Serialize(new LivelySystemNowPlaying()));

        var back = Assert.IsType<LivelySystemNowPlaying>(IpcMessageJson.Deserialize("{\"Type\":11,\"Info\":null}"));
        Assert.Null(back.Info);
    }

    [Fact]
    public void NowPlaying_RoundTrip_KeepsFields()
    {
        var expected = FullNowPlaying();
        var back = Assert.IsType<LivelySystemNowPlaying>(
            IpcMessageJson.Deserialize(IpcMessageJson.Serialize(new LivelySystemNowPlaying { Info = expected })));

        var info = back.Info;
        Assert.NotNull(info);
        Assert.Equal(expected.AlbumArtist, info.AlbumArtist);
        Assert.Equal(expected.AlbumTitle, info.AlbumTitle);
        Assert.Equal(expected.AlbumTrackCount, info.AlbumTrackCount);
        Assert.Equal(expected.Artist, info.Artist);
        // Replaced, not appended to the constructor's empty list: exactly two, not four.
        Assert.Equal(["Rock", "Pop"], info.Genres);
        Assert.Equal(expected.PlaybackType, info.PlaybackType);
        Assert.Equal(expected.Subtitle, info.Subtitle);
        Assert.Equal(expected.Thumbnail, info.Thumbnail);
        Assert.Equal(expected.Title, info.Title);
        Assert.Equal(expected.TrackNumber, info.TrackNumber);

        // Reading into an object that already has genres replaces the list, it does not append.
        var reused = FullNowPlaying();
        JsonConvert.PopulateObject("{\"Genres\":[\"Jazz\",\"Blues\"]}", reused);
        Assert.Equal(["Jazz", "Blues"], reused.Genres);
    }

    [Fact]
    public void NowPlaying_ByEnumName_MissingFieldsDefault()
    {
        var msg = Assert.IsType<LivelySystemNowPlaying>(
            IpcMessageJson.Deserialize("{\"Type\":\"lsp_nowplaying\",\"Info\":{\"Title\":\"x\"}}"));

        Assert.NotNull(msg.Info);
        Assert.Equal("x", msg.Info.Title);
        Assert.Equal(0, msg.Info.AlbumTrackCount);
        Assert.Equal(0, msg.Info.TrackNumber);
        Assert.Empty(msg.Info.Genres);
        Assert.Null(msg.Info.Artist);
        Assert.Null(msg.Info.Thumbnail);
    }

    [Fact]
    public void NowPlayingInfo_DefaultsToEmptyGenres()
    {
        Assert.Equal("{\"AlbumArtist\":null,\"AlbumTitle\":null,\"AlbumTrackCount\":0,\"Artist\":null,\"Genres\":[],"
            + "\"PlaybackType\":null,\"Subtitle\":null,\"Thumbnail\":null,\"Title\":null,\"TrackNumber\":0}",
            JsonConvert.SerializeObject(new NowPlayingInfo()));
    }

    [Fact]
    public void Deserialize_AcceptsEnumName()
    {
        var msg = IpcMessageJson.Deserialize("{\"Type\":\"cmd_volume\",\"Volume\":10}");

        Assert.Equal(10, Assert.IsType<LivelyVolumeCmd>(msg).Volume);
    }

    [Fact]
    public void Deserialize_TypeNeedNotBeFirst()
    {
        var msg = IpcMessageJson.Deserialize("{\"Success\":false,\"Type\":2}");

        Assert.False(Assert.IsType<LivelyMessageWallpaperLoaded>(msg).Success);
    }

    [Theory]
    [InlineData("{\"Type\":0}")]
    [InlineData("{\"Type\":10}")]
    [InlineData("{\"Type\":999}")]
    [InlineData("{\"Type\":\"not_a_type\"}")]
    public void Deserialize_TypesWithoutClass_GiveNull(string json)
    {
        Assert.Null(IpcMessageJson.Deserialize(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not json")]
    [InlineData("42")]
    [InlineData("[1,2]")]
    [InlineData("{\"Volume\":5}")]
    [InlineData("{\"Type\":true}")]
    [InlineData("{\"Type\":7} trailing")]
    public void Deserialize_Malformed_ThrowsJsonException(string json)
    {
        Assert.ThrowsAny<JsonException>(() => IpcMessageJson.Deserialize(json));
    }
}
