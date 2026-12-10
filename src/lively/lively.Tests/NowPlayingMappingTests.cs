using lively.Core.NowPlaying;
using Tmds.DBus.Protocol;

namespace lively.Tests;

public class MprisTrackTests
{
    private static MprisTrack Track(params (string key, VariantValue value)[] entries) =>
        MprisTrack.FromMetadata(entries.ToDictionary(e => e.key, e => e.value));

    [Fact]
    public void FullMetadataIsRead()
    {
        var track = Track(
            ("xesam:title", VariantValue.String("Song")),
            ("xesam:artist", VariantValue.Array(new[] { "A", "B" })),
            ("xesam:album", VariantValue.String("Album")),
            ("xesam:albumArtist", VariantValue.Array(new[] { "C", "D" })),
            ("xesam:trackNumber", VariantValue.Int32(3)),
            ("xesam:genre", VariantValue.Array(new[] { "Rock", "Pop" })),
            ("mpris:artUrl", VariantValue.String("file:///tmp/cover.png")),
            ("mpris:trackid", VariantValue.ObjectPath(new ObjectPath("/org/mpris/MediaPlayer2/Track/1"))));

        Assert.Equal("Song", track.Title);
        Assert.Equal("A, B", track.Artist);
        Assert.Equal("Album", track.Album);
        Assert.Equal("C, D", track.AlbumArtist);
        Assert.Equal(3, track.TrackNumber);
        Assert.Equal(new[] { "Rock", "Pop" }, track.Genres);
        Assert.Equal("file:///tmp/cover.png", track.ArtUrl);
        Assert.Equal("/org/mpris/MediaPlayer2/Track/1", track.TrackId);
    }

    [Fact]
    public void SingleStringArtistsAndGenreAreAccepted()
    {
        var track = Track(
            ("xesam:artist", VariantValue.String("Solo")),
            ("xesam:albumArtist", VariantValue.String("Band")),
            ("xesam:genre", VariantValue.String("Jazz")),
            ("mpris:trackid", VariantValue.String("track-7")));

        Assert.Equal("Solo", track.Artist);
        Assert.Equal("Band", track.AlbumArtist);
        Assert.Equal(new[] { "Jazz" }, track.Genres);
        Assert.Equal("track-7", track.TrackId);
    }

    [Fact]
    public void WrongTypesGiveEmptyFields()
    {
        var track = Track(
            ("xesam:title", VariantValue.Int32(1)),
            ("xesam:artist", VariantValue.Int32(2)),
            ("xesam:album", VariantValue.Array(new[] { "x" })),
            ("xesam:albumArtist", VariantValue.Array(new[] { 1, 2 })),
            ("xesam:trackNumber", VariantValue.String("4")),
            ("xesam:genre", VariantValue.Bool(true)),
            ("mpris:artUrl", VariantValue.Int64(5)),
            ("mpris:trackid", VariantValue.Double(1.5)));

        Assert.Null(track.Title);
        Assert.Null(track.Artist);
        Assert.Null(track.Album);
        Assert.Null(track.AlbumArtist);
        Assert.Equal(0, track.TrackNumber);
        Assert.Empty(track.Genres);
        Assert.Null(track.ArtUrl);
        Assert.Null(track.TrackId);
    }

    [Theory]
    [MemberData(nameof(TrackNumbers))]
    public void TrackNumberAcceptsIntegerKinds(VariantValue value, int expected)
    {
        Assert.Equal(expected, Track(("xesam:trackNumber", value)).TrackNumber);
    }

    public static TheoryData<VariantValue, int> TrackNumbers() => new()
    {
        { VariantValue.Int64(12), 12 },
        { VariantValue.UInt32(7u), 7 },
        { VariantValue.Int16(5), 5 },
        { VariantValue.UInt16(6), 6 },
        { VariantValue.Byte(9), 9 },
        { VariantValue.UInt64(8ul), 8 },
        { VariantValue.Variant(VariantValue.Int32(4)), 4 },
        { VariantValue.Int64(long.MaxValue), 0 },
        { VariantValue.Int32(-1), 0 },
        { VariantValue.Double(3.0), 0 },
    };

    [Fact]
    public void ArrayOfVariantStringsIsAccepted()
    {
        var track = Track(("xesam:artist", VariantValue.ArrayOfVariant(new[] { VariantValue.String("A"), VariantValue.Int32(1), VariantValue.String("B") })));
        Assert.Equal("A, B", track.Artist);
    }

    [Fact]
    public void MissingKeysAndEmptyDictionaryGiveEmptyTrack()
    {
        var track = MprisTrack.FromMetadata(new Dictionary<string, VariantValue>());

        Assert.Null(track.Title);
        Assert.Null(track.Artist);
        Assert.Null(track.Album);
        Assert.Null(track.AlbumArtist);
        Assert.Equal(0, track.TrackNumber);
        Assert.Empty(track.Genres);
        Assert.Null(track.ArtUrl);
        Assert.Null(track.TrackId);

        var titleOnly = Track(("xesam:title", VariantValue.String("Only")));
        Assert.Equal("Only", titleOnly.Title);
        Assert.Null(titleOnly.Artist);
    }

    [Fact]
    public void EmptyStringsCountAsMissing()
    {
        var track = Track(
            ("xesam:title", VariantValue.String("")),
            ("xesam:artist", VariantValue.Array(new[] { "", "" })),
            ("xesam:albumArtist", VariantValue.Array(new[] { "", "X" })),
            ("mpris:artUrl", VariantValue.String("")));

        Assert.Null(track.Title);
        Assert.Null(track.Artist);
        Assert.Equal("X", track.AlbumArtist);
        Assert.Null(track.ArtUrl);
    }
}

public class NowPlayingMapperTests
{
    [Fact]
    public void FillsDefaultsForAnEmptyTrack()
    {
        var info = NowPlayingMapper.ToInfo(new MprisTrack(), null);

        Assert.Equal("", info.AlbumArtist);
        Assert.Equal("", info.AlbumTitle);
        Assert.Equal(0, info.AlbumTrackCount);
        Assert.Equal("", info.Artist);
        Assert.Empty(info.Genres);
        Assert.Equal("Music", info.PlaybackType);
        Assert.Equal("", info.Subtitle);
        Assert.Null(info.Thumbnail);
        Assert.Equal("", info.Title);
        Assert.Equal(0, info.TrackNumber);
    }

    [Fact]
    public void CopiesTheTrackAndPassesTheThumbnailThrough()
    {
        var track = new MprisTrack
        {
            Title = "Song",
            Artist = "A, B",
            Album = "Album",
            AlbumArtist = "C",
            TrackNumber = 4,
            Genres = new List<string> { "Rock" },
        };

        var info = NowPlayingMapper.ToInfo(track, "AAEC");

        Assert.Equal("Song", info.Title);
        Assert.Equal("A, B", info.Artist);
        Assert.Equal("Album", info.AlbumTitle);
        Assert.Equal("C", info.AlbumArtist);
        Assert.Equal(4, info.TrackNumber);
        Assert.Equal("AAEC", info.Thumbnail);
        Assert.Equal(new[] { "Rock" }, info.Genres);

        // A copy: changing one list leaves the other alone.
        track.Genres.Add("Pop");
        Assert.Equal(new[] { "Rock" }, info.Genres);
        Assert.NotSame(track.Genres, info.Genres);
    }
}

public sealed class ArtLoaderTests : IDisposable
{
    private readonly TempDirectory tmp = new();

    public void Dispose() => tmp.Dispose();

    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };

    private string WriteBytes(string name, byte[] bytes)
    {
        var file = tmp.Combine(name);
        File.WriteAllBytes(file, bytes);
        return file;
    }

    /// <summary>A fake fetch that records the URIs it was asked for.</summary>
    private sealed class FakeFetch
    {
        public List<Uri> Calls { get; } = new();
        public Func<Uri, (byte[] bytes, string? contentType)?> Respond { get; set; } = _ => (Png, "image/png");

        public Task<(byte[] bytes, string? contentType)?> Invoke(Uri uri, CancellationToken ct)
        {
            Calls.Add(uri);
            return Task.FromResult(Respond(uri));
        }
    }

    [Fact]
    public async Task FileUrlGivesTheBytesAsBase64()
    {
        var file = WriteBytes("cover.png", Png);
        var loader = new ArtLoader(new FakeFetch().Invoke);

        Assert.Equal(Convert.ToBase64String(Png), await loader.LoadAsync(new Uri(file).AbsoluteUri));
    }

    [Fact]
    public async Task FileOverTheLimitGivesNull()
    {
        var file = WriteBytes("big.png", new byte[65]);
        var loader = new ArtLoader(new FakeFetch().Invoke, maxBytes: 64);

        Assert.Null(await loader.LoadAsync(new Uri(file).AbsoluteUri));
    }

    [Fact]
    public async Task MissingFileGivesNull()
    {
        var loader = new ArtLoader(new FakeFetch().Invoke);

        Assert.Null(await loader.LoadAsync(new Uri(tmp.Combine("missing.png")).AbsoluteUri));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ftp://host/a.png")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("cover.png")]
    [InlineData("/tmp/cover.png")]
    public async Task OtherUrlsGiveNullWithoutFetching(string? url)
    {
        var fetch = new FakeFetch();
        var loader = new ArtLoader(fetch.Invoke);

        Assert.Null(await loader.LoadAsync(url));
        Assert.Empty(fetch.Calls);
    }

    [Fact]
    public async Task HttpUrlIsFetched()
    {
        var fetch = new FakeFetch();
        var loader = new ArtLoader(fetch.Invoke);

        Assert.Equal(Convert.ToBase64String(Png), await loader.LoadAsync("https://example.com/a.png"));
        Assert.Equal(new Uri("https://example.com/a.png"), Assert.Single(fetch.Calls));
    }

    [Theory]
    [InlineData("text/html", false)]
    [InlineData("image/jpeg", true)]
    [InlineData(null, true)]
    public async Task OnlyImageContentTypesAreAccepted(string? contentType, bool accepted)
    {
        var fetch = new FakeFetch { Respond = _ => (Png, contentType) };
        var loader = new ArtLoader(fetch.Invoke);

        var result = await loader.LoadAsync("http://example.com/a");

        Assert.Equal(accepted ? Convert.ToBase64String(Png) : null, result);
    }

    [Fact]
    public async Task FetchedBytesOverTheLimitGiveNull()
    {
        var fetch = new FakeFetch { Respond = _ => (new byte[65], "image/png") };
        var loader = new ArtLoader(fetch.Invoke, maxBytes: 64);

        Assert.Null(await loader.LoadAsync("http://example.com/a.png"));
    }

    [Fact]
    public async Task SecondLoadOfTheSameUrlHitsTheCache()
    {
        var fetch = new FakeFetch();
        var loader = new ArtLoader(fetch.Invoke);

        var first = await loader.LoadAsync("https://example.com/a.png");
        var second = await loader.LoadAsync("https://example.com/a.png");

        Assert.Equal(first, second);
        Assert.Single(fetch.Calls);
        Assert.Equal(1, loader.CacheCount);
    }

    [Fact]
    public async Task FailuresAreCachedToo()
    {
        var fetch = new FakeFetch { Respond = _ => null };
        var loader = new ArtLoader(fetch.Invoke);

        Assert.Null(await loader.LoadAsync("https://example.com/a.png"));
        Assert.Null(await loader.LoadAsync("https://example.com/a.png"));
        Assert.Single(fetch.Calls);
    }

    [Fact]
    public async Task CacheEvictsTheOldestPastItsSize()
    {
        var fetch = new FakeFetch();
        var loader = new ArtLoader(fetch.Invoke, cacheSize: 2);

        await loader.LoadAsync("https://example.com/1.png");
        await loader.LoadAsync("https://example.com/2.png");
        await loader.LoadAsync("https://example.com/3.png");
        Assert.Equal(2, loader.CacheCount);

        // 1 was evicted: fetched again. 3 is still cached.
        await loader.LoadAsync("https://example.com/1.png");
        await loader.LoadAsync("https://example.com/3.png");
        Assert.Equal(4, fetch.Calls.Count);
        Assert.Equal(new Uri("https://example.com/1.png"), fetch.Calls[^1]);
    }

    [Fact]
    public async Task ThrowingFetchGivesNull()
    {
        var loader = new ArtLoader((_, _) => throw new HttpRequestException("boom"));

        Assert.Null(await loader.LoadAsync("https://example.com/a.png"));
    }

    [Fact]
    public async Task FaultedFetchTaskGivesNull()
    {
        var loader = new ArtLoader((_, _) => Task.FromException<(byte[] bytes, string? contentType)?>(new IOException("boom")));

        Assert.Null(await loader.LoadAsync("https://example.com/a.png"));
    }
}
