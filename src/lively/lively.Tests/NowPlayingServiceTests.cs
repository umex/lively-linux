using lively.Core.Display;
using lively.Core.Library;
using lively.Core.NowPlaying;
using lively.Core.Wallpapers;
using lively.Models.Message;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// <see cref="NowPlayingService"/> against fake MPRIS players on the session bus. Each test uses its own bus
/// namespace, so the user's real players (org.mpris.MediaPlayer2.*) are never seen; the service and each player have
/// a connection of their own, as in a real session.
/// </summary>
public sealed class NowPlayingServiceTests : IAsyncLifetime
{
    private readonly string ns = "io.github.lively_linux.Test.Mpris" + Guid.NewGuid().ToString("N")[..8];
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0;DP-2:1920x1080@1920,0");
    private readonly FakeWallpaperPlayerFactory factory = new();
    private readonly List<FakeMprisPlayer> mprisPlayers = [];
    private readonly List<DBusConnection> playerConnections = [];
    private readonly WallpaperService wallpapers;
    private readonly string wanting;
    private readonly string plain;
    private DBusConnection serviceConnection = null!;
    private NowPlayingService service = null!;

    public NowPlayingServiceTests()
    {
        wallpapers = new WallpaperService(displays, factory, new MemoryLayoutStore());
        wanting = WallpaperFixture.CreateLivelyProperties(tmp, "np", "NowPlaying", arguments: "--system-nowplaying");
        plain = WallpaperFixture.CreateLivelyProperties(tmp, "plain", "Plain");
    }

    public async Task InitializeAsync()
    {
        serviceConnection = await ConnectAsync();
        service = new NowPlayingService(wallpapers, new ArtLoader(fetch: (_, _) => Task.FromResult<(byte[], string?)?>(null)), ns,
            TimeSpan.FromMilliseconds(20));
        await service.StartAsync(serviceConnection);
    }

    public async Task DisposeAsync()
    {
        if (service != null)
        {
            await service.DisposeAsync();
        }
        foreach (var player in mprisPlayers)
        {
            await player.ReleaseAsync();
        }
        await wallpapers.ShutdownAsync();
        serviceConnection?.Dispose();
        foreach (var connection in playerConnections)
        {
            connection.Dispose();
        }
        displays.Dispose();
        tmp.Dispose();
    }

    private static async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        await connection.ConnectAsync();
        return connection;
    }

    private async Task<FakeMprisPlayer> StartPlayerAsync(string name)
    {
        var connection = await ConnectAsync();
        playerConnections.Add(connection);
        var player = new FakeMprisPlayer(connection, ns + "." + name);
        mprisPlayers.Add(player);
        await player.StartAsync();
        return player;
    }

    private async Task<FakeWallpaperPlayer> SetWallpaperAsync(string folder, string display)
    {
        await wallpapers.SetWallpaperAsync(LibraryScanner.ScanFolder(folder)!, displays.FindById(display)!);
        return factory.Created.Single(p => p.Screen.Id == display && !p.IsDisposed);
    }

    private static List<LivelySystemNowPlaying> NowPlaying(FakeWallpaperPlayer player) =>
        player.SentSnapshot().OfType<LivelySystemNowPlaying>().ToList();

    private static Task WaitForTitleAsync(FakeWallpaperPlayer player, string title) =>
        Wait.UntilAsync(() => NowPlaying(player).Any(m => m.Info?.Title == title), $"a now-playing message with title \"{title}\"");

    private static Task WaitForLastTitleAsync(FakeWallpaperPlayer player, string? title) =>
        Wait.UntilAsync(() => NowPlaying(player).LastOrDefault()?.Info?.Title == title, $"the last now-playing title to be \"{title}\"");

    [DBusFact]
    public async Task WatchesOnlyWhileAWallpaperWantsIt()
    {
        Assert.False(service.IsWatching);

        await SetWallpaperAsync(plain, "DP-2");
        await Task.Delay(100);
        Assert.False(service.IsWatching);

        await SetWallpaperAsync(wanting, "DP-1");
        await Wait.UntilAsync(() => service.IsWatching, "watching after a wallpaper with --system-nowplaying started");

        await wallpapers.CloseWallpaperAsync("DP-1");
        await Wait.UntilAsync(() => !service.IsWatching, "not watching after the last such wallpaper closed");
    }

    [DBusFact]
    public async Task NewWallpaperGetsTheCurrentTrack()
    {
        var mpris = await StartPlayerAsync("player1");
        await mpris.SetTrackAsync("Song", "Band");
        await mpris.SetStatusAsync("Playing");

        var player = await SetWallpaperAsync(wanting, "DP-1");

        await WaitForTitleAsync(player, "Song");
        var message = Assert.Single(NowPlaying(player));
        Assert.Equal("Band", message.Info.Artist);
        Assert.Equal("Music", message.Info.PlaybackType);
    }

    [DBusFact]
    public async Task TrackChangeIsSentOnce()
    {
        var mpris = await StartPlayerAsync("player1");
        var player = await SetWallpaperAsync(wanting, "DP-1");
        await mpris.SetTrackAsync("A", "Band");
        await mpris.SetStatusAsync("Playing");
        await WaitForTitleAsync(player, "A");

        await mpris.SetTrackAsync("B", "Band");
        await WaitForTitleAsync(player, "B");
        await Task.Delay(300);

        var titles = NowPlaying(player).Select(m => m.Info?.Title).ToList();
        Assert.Single(titles, t => t == "B");
        Assert.True(titles.IndexOf("A") >= 0 && titles.IndexOf("A") < titles.IndexOf("B"), "A is sent before B: " + string.Join(", ", titles));
    }

    [DBusFact]
    public async Task PlayerGoneGivesNull()
    {
        var mpris = await StartPlayerAsync("player1");
        await mpris.SetTrackAsync("Song", "Band");
        await mpris.SetStatusAsync("Playing");
        var player = await SetWallpaperAsync(wanting, "DP-1");
        await WaitForTitleAsync(player, "Song");

        await mpris.ReleaseAsync();

        await Wait.UntilAsync(() =>
        {
            var messages = NowPlaying(player);
            var song = messages.FindIndex(m => m.Info?.Title == "Song");
            return messages.FindIndex(song + 1, m => m.Info == null) > song;
        }, "a message without a track after the player left");
    }

    [DBusFact]
    public async Task PlayingIsPreferredOverPaused()
    {
        var player1 = await StartPlayerAsync("player1");
        var player2 = await StartPlayerAsync("player2");
        await player1.SetTrackAsync("P", "Band");
        await player1.SetStatusAsync("Paused");
        await player2.SetTrackAsync("Q", "Band");
        await player2.SetStatusAsync("Playing");
        var player = await SetWallpaperAsync(wanting, "DP-1");

        await WaitForLastTitleAsync(player, "Q");

        await player1.SetStatusAsync("Playing");
        await WaitForLastTitleAsync(player, "P");
        await player1.SetStatusAsync("Paused");
        await WaitForLastTitleAsync(player, "Q");
    }

    [DBusFact]
    public async Task PausedPlayersGiveNothing()
    {
        var player1 = await StartPlayerAsync("player1");
        var player2 = await StartPlayerAsync("player2");
        await player1.SetTrackAsync("P", "Band");
        await player1.SetStatusAsync("Paused");
        await player2.SetTrackAsync("Q", "Band");
        await player2.SetStatusAsync("Playing");
        var player = await SetWallpaperAsync(wanting, "DP-1");
        await WaitForLastTitleAsync(player, "Q");

        await player2.SetStatusAsync("Paused");

        await Wait.UntilAsync(() => NowPlaying(player) is [.., { Info: null }], "a message without a track after the last player paused");
    }

    [DBusFact]
    public async Task WallpaperWithoutTheFlagGetsNothing()
    {
        var mpris = await StartPlayerAsync("player1");
        var other = await SetWallpaperAsync(plain, "DP-2");
        var player = await SetWallpaperAsync(wanting, "DP-1");

        await mpris.SetTrackAsync("Song", "Band");
        await mpris.SetStatusAsync("Playing");
        await WaitForTitleAsync(player, "Song");
        await Task.Delay(100);

        Assert.Empty(NowPlaying(other));
    }

    [DBusFact]
    public async Task FileArtIsBase64()
    {
        var bytes = new byte[] { 0x89, 0x50, 0x4e, 0x47, 1, 2, 3 };
        var art = tmp.Combine("cover.png");
        File.WriteAllBytes(art, bytes);
        var mpris = await StartPlayerAsync("player1");
        var player = await SetWallpaperAsync(wanting, "DP-1");

        await mpris.SetTrackAsync("Song", "Band", new Uri(art).AbsoluteUri);
        await mpris.SetStatusAsync("Playing");

        await WaitForTitleAsync(player, "Song");
        Assert.Equal(Convert.ToBase64String(bytes), NowPlaying(player).Last(m => m.Info?.Title == "Song").Info.Thumbnail);
    }

    [DBusFact]
    public async Task TwoWallpapersBothGetTheTrack()
    {
        var mpris = await StartPlayerAsync("player1");
        var first = await SetWallpaperAsync(wanting, "DP-1");
        var second = await SetWallpaperAsync(wanting, "DP-2");

        await mpris.SetTrackAsync("Song", "Band");
        await mpris.SetStatusAsync("Playing");

        await WaitForTitleAsync(first, "Song");
        await WaitForTitleAsync(second, "Song");
    }
}
