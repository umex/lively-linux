using System.Collections.Concurrent;
using System.Diagnostics;
using lively.Common;
using lively.Core;
using lively.Core.Desktop;
using lively.Core.Display;
using lively.Core.Display.Wayland;
using lively.Core.Library;
using lively.Core.Wallpapers;
using lively.Models;
using lively.Models.LivelyControls;
using lively.Models.Message;
using lively.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;
using PlaybackState = lively.Core.Wallpapers.PlaybackState;

namespace lively.Tests;

/// <summary>
/// Runs lively-player-web on the real desktop through the real factory: a test page briefly covers the first
/// output's wallpaper. Serialized with the other tests that draw on the desktop.
/// </summary>
[Collection(DesktopCollection.Name)]
public sealed class WebPlayerProcessTests : IDisposable
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);

    private readonly ITestOutputHelper output;
    private readonly TempDirectory tmp = new();
    private readonly CoreOptions options;
    private readonly string? userCacheDir;
    private readonly bool userCacheExisted;
    private readonly string userDataDir;
    private readonly bool userDataExisted;
    private readonly bool wallpaperDataExisted;

    public WebPlayerProcessTests(ITestOutputHelper output)
    {
        this.output = output;
        // The players inherit these. Qt Quick keeps a shader pipeline cache under
        // ~/.cache/lively-wallpaper/lively-player-web; tests do not write into the user's home.
        Environment.SetEnvironmentVariable("QSG_RHI_DISABLE_DISK_CACHE", "1");
        // On the private bus of dbus-run-session, Qt's portal lookups would activate an xdg-desktop-portal that
        // outlives the bus (and keeps the test run's output pipe open).
        Environment.SetEnvironmentVariable("QT_NO_XDG_DESKTOP_PORTAL", "1");
        options = new CoreOptions
        {
            PlayerLogDirectory = tmp.CreateDirectory("logs"),
            WebProfileDirectory = tmp.Combine("WebEngine"),
            WallpapersDirectory = tmp.CreateDirectory("library", "wallpapers"),
            WallpaperDataDirectory = tmp.Combine("library", "saveData", "wpdata"),
        };
        userCacheDir = Path.Combine(Constants.CommonPaths.CacheDir, "lively-player-web");
        userCacheExisted = Directory.Exists(userCacheDir);
        // Where QtWebEngine puts a named profile without a storage path.
        userDataDir = Path.Combine(Constants.CommonPaths.AppDataDir, "lively-player-web");
        userDataExisted = Directory.Exists(userDataDir);
        wallpaperDataExisted = Directory.Exists(Constants.CommonPaths.WallpaperDataDir);
    }

    public void Dispose()
    {
        tmp.Dispose();
    }

    private static DisplayMonitor FirstDisplay()
    {
        var displays = WaylandOutputEnumerator.Enumerate();
        Assert.NotEmpty(displays);
        return displays[0];
    }

    private static WaylandDesktopBackend Backend() =>
        new(DesktopSessionDetector.Detect(), hasLayerShell: true);

    private ProcessWallpaperPlayer Create(LibraryModel model, DisplayMonitor display, int volume = 0)
    {
        var factory = new WallpaperPlayerFactory(options, Backend());
        return Assert.IsType<ProcessWallpaperPlayer>(factory.Create(model, display, new PlaybackState(volume, false)));
    }

    private LibraryModel WebModel() => LibraryScanner.ScanFolder(WallpaperFixture.CreateWeb(tmp, "page", "Page"))!;

    private string LogPath(DisplayMonitor display) => Path.Combine(options.PlayerLogDirectory, $"player-web-{display.Id}.log");

    private void AssertHomeUntouched()
    {
        if (!userCacheExisted)
        {
            Assert.False(Directory.Exists(userCacheDir), $"{userCacheDir} was created");
        }
        if (!userDataExisted)
        {
            Assert.False(Directory.Exists(userDataDir), $"{userDataDir} was created");
        }
        if (!wallpaperDataExisted)
        {
            Assert.False(Directory.Exists(Constants.CommonPaths.WallpaperDataDir), $"{Constants.CommonPaths.WallpaperDataDir} was created");
        }
    }

    [WebPlayerFact]
    public async Task LoadsScreenshotsTakesCommandsAndCloses()
    {
        var display = FirstDisplay();
        var log = LogPath(display);
        using var player = Create(WebModel(), display);
        Assert.EndsWith(WallpaperPlayerFactory.WebPlayerName, player.Launch.FileName);
        var console = new ConsoleRecorder(player);
        var shots = new ConcurrentQueue<LivelyMessageScreenshot>();
        player.MessageReceived += (_, m) =>
        {
            if (m is LivelyMessageScreenshot shot)
            {
                shots.Enqueue(shot);
            }
        };
        try
        {
            await player.ShowAsync();
            Assert.True(player.IsLoaded);
            console.WaitFor(m => m.Any(x => x.StartsWith("WebGL: ", StringComparison.Ordinal)), "WebGL probe reported.");
            var webGl = console.Messages.First(x => x.StartsWith("WebGL: ", StringComparison.Ordinal));
            Assert.StartsWith("WebGL: webgl", webGl);
            Assert.Contains("renderer", webGl);
            console.WaitFor(m => m.Any(x => x.Contains(WallpaperFixture.WebPageReadyMessage)), "the page drew a frame.");

            var file = tmp.Combine("shot.jpg");
            player.SendMessage(new LivelyScreenshotCmd { Format = ScreenshotFormat.jpeg, FilePath = file, Delay = 250, Width = 320 });
            Wait.Until(() => !shots.IsEmpty, "msg_screenshot. Log: " + ReadLog(log));
            var answer = Assert.Single(shots);
            Assert.True(answer.Success, "screenshot failed. Log: " + ReadLog(log));
            Assert.Equal("shot.jpg", answer.FileName);
            var (width, height) = JpegSize(File.ReadAllBytes(file));
            Assert.Equal(320, width);
            Assert.InRange(height, 320 * display.Height / display.Width - 1, 320 * display.Height / display.Width + 1);
            Assert.True(new FileInfo(file).Length > 1000, "a picture, not an empty frame");

            player.Pause();
            player.Play();
            player.SetVolume(30);
            player.SendMessage(new LivelyReloadCmd());
            console.WaitFor(m => m.Contains("received cmd_reload"), "commands echoed.");
            foreach (var name in new[] { "received cmd_suspend", "received cmd_resume", "received cmd_volume" })
            {
                Assert.Contains(name, console.Messages);
            }
            Assert.False(player.IsExited, "still running after the commands; log: " + ReadLog(log));

            var sw = Stopwatch.StartNew();
            await player.CloseAsync();
            Assert.True(player.IsExited);
            Assert.True(sw.Elapsed < CloseTimeout, "closed by cmd_close, not by the kill timeout");
            Assert.True(player.ExitCode == 0, $"exit code {player.ExitCode}; log: {ReadLog(log)}");
        }
        finally
        {
            player.Terminate();
        }

        // A web wallpaper without --audio never captures.
        Assert.DoesNotContain("audio:", ReadLog(log));
        var profile = Path.Combine(options.WebProfileDirectory, display.Id);
        Assert.True(Directory.Exists(profile) && Directory.EnumerateFileSystemEntries(profile).Any(), $"profile written to {profile}");
        Assert.Contains("profile: " + profile, ReadLog(log));
        AssertHomeUntouched();
    }

    [WebPlayerFact]
    public async Task SpansAllOutputs()
    {
        // One page across every output of the desktop (a span of one with a single display).
        var displays = WaylandOutputEnumerator.Enumerate();
        Assert.NotEmpty(displays);
        var span = SpanDisplay.From(displays);
        var log = LogPath(span);
        Assert.EndsWith("player-web-span.log", log);
        using var player = Create(WebModel(), span);
        var args = player.Launch.Arguments.ToList();
        Assert.Equal(string.Join(",", displays.Select(d => d.Id)), args[args.IndexOf("--wallpaper-span") + 1]);
        var console = new ConsoleRecorder(player);
        var shots = new ConcurrentQueue<LivelyMessageScreenshot>();
        player.MessageReceived += (_, m) =>
        {
            if (m is LivelyMessageScreenshot shot)
            {
                shots.Enqueue(shot);
            }
        };
        bool LogHas(string text) => ReadLog(log).Contains(text, StringComparison.Ordinal);
        try
        {
            await player.ShowAsync();
            Assert.True(player.IsLoaded);
            console.WaitFor(m => m.Any(x => x.StartsWith("WebGL: webgl", StringComparison.Ordinal)), "WebGL probe reported.");
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);
            Assert.True(LogHas("surface shown, "), "the surface was shown. Log: " + ReadLog(log));
            foreach (var display in displays)
            {
                Assert.True(LogHas($"slice {display.Id} shown"), $"a slice on {display.Id}. Log: " + ReadLog(log));
            }

            // The screenshot is the whole page, not one output.
            var file = tmp.Combine("span.jpg");
            player.SendMessage(new LivelyScreenshotCmd { Format = ScreenshotFormat.jpeg, FilePath = file, Delay = 250, Width = 480 });
            Wait.Until(() => !shots.IsEmpty, "msg_screenshot. Log: " + ReadLog(log));
            var answer = Assert.Single(shots);
            Assert.True(answer.Success, "screenshot failed. Log: " + ReadLog(log));
            var (width, height) = JpegSize(File.ReadAllBytes(file));
            Assert.Equal(480, width);
            Assert.InRange(height, 480 * span.Height / span.Width - 1, 480 * span.Height / span.Width + 1);

            player.Pause();
            player.Play();
            console.WaitFor("received cmd_resume");
            Assert.Contains("received cmd_suspend", console.Messages);
            Wait.Until(() => LogHas("rendering paused") && LogHas("rendering resumed"), "rendering paused and resumed. Log: " + ReadLog(log));
            Assert.False(player.IsExited, "still running after the commands; log: " + ReadLog(log));

            await player.CloseAsync();
            Assert.True(player.IsExited);
            Assert.True(player.ExitCode == 0, $"exit code {player.ExitCode}; log: {ReadLog(log)}");
        }
        finally
        {
            player.Terminate();
        }
        Assert.True(Directory.Exists(Path.Combine(options.WebProfileDirectory, DisplayMonitor.SpanId)), "the span's own profile");
        AssertHomeUntouched();
    }

    [WebPlayerFact]
    public async Task SpanMapsMouseToThePage()
    {
        // The player's input test aid (LIVELY_WEB_INPUT_TEST) sends a synthetic move to 10,20 and a click there to
        // the slice window of the last output; the page must get them at that point of the page. The user's
        // pointer is not touched.
        var displays = WaylandOutputEnumerator.Enumerate();
        Assert.NotEmpty(displays);
        var span = SpanDisplay.From(displays);
        var last = displays[^1];
        var x = last.X - span.X + 10;
        var y = last.Y - span.Y + 20;
        var log = LogPath(span);
        var model = LibraryScanner.ScanFolder(WallpaperFixture.CreateWebMouseLogger(tmp, "mouse", "Mouse", x, y))!;
        using var player = Create(model, span);
        var console = new ConsoleRecorder(player);
        try
        {
            // The player inherits the test process's environment when it starts.
            Environment.SetEnvironmentVariable("LIVELY_WEB_INPUT_TEST", "1");
            try
            {
                await player.ShowAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("LIVELY_WEB_INPUT_TEST", null);
            }
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);
            Assert.Contains($"input test: synthetic mouse events at 10,20 on {last.Id}", ReadLog(log));

            // Page console lines arrive as "console info: <text> (<source>:<line>)".
            foreach (var type in new[] { "mousemove", "mousedown", "mouseup" })
            {
                console.WaitFor($"console info: mouse {type} {x} {y} (");
            }
            Assert.Contains("input: forwarding mouse events from ", ReadLog(log));
            Assert.False(player.IsExited, "still running; log: " + ReadLog(log));
        }
        finally
        {
            player.Terminate();
        }
        AssertHomeUntouched();
    }

    [WebPlayerFact]
    public async Task MediaPlaysAgainAfterSuspendAndResume()
    {
        // Chromium pauses the <audio>/<video> elements of a frozen page and leaves them paused; the player plays
        // them again on resume. The file is silent and the player muted (volume 0), so nothing is heard.
        var display = FirstDisplay();
        var log = LogPath(display);
        var folder = WallpaperFixture.CreateWeb(tmp, "media", "Media");
        File.WriteAllBytes(Path.Combine(folder, "silence.wav"), SilentWav(seconds: 2));
        File.WriteAllText(Path.Combine(folder, "index.html"), """
            <!doctype html>
            <html><head><meta charset="utf-8"><title>media test</title></head>
            <body style="background:#000">
            <audio id="a" autoplay loop src="silence.wav"></audio>
            <script>
            const a = document.getElementById('a');
            a.addEventListener('playing', () => console.log('media playing'));
            a.addEventListener('pause', () => console.log('media paused'));
            </script>
            </body></html>
            """);
        using var player = Create(LibraryScanner.ScanFolder(folder)!, display);
        var console = new ConsoleRecorder(player);
        static int Count(IReadOnlyList<string> messages, string text) => messages.Count(m => m.Contains(text, StringComparison.Ordinal));
        try
        {
            await player.ShowAsync();
            console.WaitFor(m => Count(m, "media playing") == 1, "the page's audio started.");

            player.Pause();
            Wait.Until(() => ReadLog(log).Contains("suspended: page frozen", StringComparison.Ordinal), "page frozen. Log: " + ReadLog(log));
            player.Play();

            console.WaitFor(m => Count(m, "media paused") >= 1 && Count(m, "media playing") >= 2,
                "the frozen page paused its audio and it played again after the resume.");
        }
        finally
        {
            player.Terminate();
        }
    }

    /// <summary>The console text of a livelyPropertyListener call of the properties fixture page.</summary>
    private static string Prop(string nameAndValue) => "prop " + nameAndValue + " (";

    private (ProcessWallpaperPlayer Player, string Copy) CreatePropertiesPlayer(DisplayMonitor display,
        string arguments = "--pause-event true")
    {
        var model = LibraryScanner.ScanFolder(WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props", arguments: arguments))!;
        var player = Create(model, display);
        var args = player.Launch.Arguments.ToList();
        Assert.Equal("true", args[args.IndexOf("--wallpaper-pause-event") + 1]);
        var copy = args[args.IndexOf("--wallpaper-property") + 1];
        Assert.StartsWith(options.WallpaperDataDirectory + Path.DirectorySeparatorChar, copy);
        Assert.True(File.Exists(copy));
        return (player, copy);
    }

    [WebPlayerFact]
    public async Task LivelyProperties_AreRestoredAtLoadAndFollowLpMessages()
    {
        var display = FirstDisplay();
        var log = LogPath(display);
        var (player, copy) = CreatePropertiesPlayer(display);
        using var _ = player;
        var console = new ConsoleRecorder(player);
        try
        {
            await player.ShowAsync();
            foreach (var value in new[] { "speed=50", "glow=true", "mode=1", "tint=\"#FF8800\"", "caption=\"hello\"", "bg=\"images/one.jpg\"" })
            {
                console.WaitFor(Prop(value));
            }
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);
            Assert.DoesNotContain(console.Messages, m => m.Contains("prop shuffle", StringComparison.Ordinal) || m.Contains("prop info", StringComparison.Ordinal));

            player.SendMessage(new LivelySlider { Name = "speed", Value = 75, Step = 1 });
            console.WaitFor(Prop("speed=75"));
            player.SendMessage(new LivelyButton { Name = "shuffle" });
            console.WaitFor(Prop("shuffle=true"));

            // "Restore default": the core resets the copy, then the player restores every value from it.
            var store = new LivelyPropertiesStore(options.WallpaperDataDirectory);
            var doc = store.Read(copy);
            doc.SetValue("speed", new JValue(10));
            store.Write(copy, doc);
            player.SendMessage(new LivelyButton { Name = LivelyPropertiesDocument.ResetButtonName, IsDefault = true });
            console.WaitFor(Prop("speed=10"));
            Assert.False(player.IsExited, "still running; log: " + ReadLog(log));
        }
        finally
        {
            player.Terminate();
        }
        AssertHomeUntouched();
    }

    [WebPlayerFact]
    public async Task PauseEvent_AndHeldPropertyCalls()
    {
        var display = FirstDisplay();
        var log = LogPath(display);
        var (player, _) = CreatePropertiesPlayer(display);
        using var __ = player;
        var console = new ConsoleRecorder(player);
        try
        {
            await player.ShowAsync();
            console.WaitFor(Prop("speed=50"));
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);

            player.Pause();
            console.WaitFor("playback {\"IsPaused\":true}");
            player.SendMessage(new LivelySlider { Name = "speed", Value = 20, Step = 1 });
            Wait.Until(() => ReadLog(log).Contains("page call held: prop:speed", StringComparison.Ordinal), "the call was held. Log: " + ReadLog(log));
            await Task.Delay(300);
            Assert.DoesNotContain(console.Messages, m => m.Contains(Prop("speed=20"), StringComparison.Ordinal));

            player.Play();
            console.WaitFor(Prop("speed=20"));
            console.WaitFor("playback {\"IsPaused\":false}");
        }
        finally
        {
            player.Terminate();
        }
        AssertHomeUntouched();
    }

    /// <summary>Console lines of livelyCurrentTrack calls of the properties fixture page with a track titled <paramref name="title"/>.</summary>
    private static int TrackLines(ConsoleRecorder console, string title) =>
        console.Messages.Count(m => m.Contains("track {", StringComparison.Ordinal)
            && m.Contains("\"Title\":\"" + title + "\"", StringComparison.Ordinal));

    [WebPlayerFact]
    public async Task CurrentTrack_IsPassedAsJsonStringAndReplayedOnResume()
    {
        var display = FirstDisplay();
        var log = LogPath(display);
        var (player, _) = CreatePropertiesPlayer(display, "--system-nowplaying --pause-event true");
        using var __ = player;
        Assert.Contains("--wallpaper-system-nowplaying", player.Launch.Arguments);
        var console = new ConsoleRecorder(player);
        try
        {
            await player.ShowAsync();
            console.WaitFor(Prop("speed=50"));
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);

            // The page gets one string, the compact JSON of Info (keys sorted by the player, so only fields are checked).
            player.SendMessage(new LivelySystemNowPlaying
            {
                Info = new NowPlayingInfo { Title = "Song", Artist = "Band", PlaybackType = "Music", Subtitle = "" },
            });
            console.WaitFor(m => m.Any(x => x.Contains("track {", StringComparison.Ordinal)
                    && x.Contains("\"Title\":\"Song\"", StringComparison.Ordinal) && x.Contains("\"Artist\":\"Band\"", StringComparison.Ordinal)),
                "a livelyCurrentTrack call with the track.");
            player.SendMessage(new LivelySystemNowPlaying());
            console.WaitFor("track null");

            // Held while suspended, sent on resume.
            player.Pause();
            console.WaitFor("playback {\"IsPaused\":true}");
            player.SendMessage(new LivelySystemNowPlaying { Info = new NowPlayingInfo { Title = "Later", Artist = "Band" } });
            Wait.Until(() => ReadLog(log).Contains("page call held: nowplaying", StringComparison.Ordinal), "the call was held. Log: " + ReadLog(log));
            await Task.Delay(300);
            Assert.Equal(0, TrackLines(console, "Later"));
            player.Play();
            console.WaitFor(m => TrackLines(console, "Later") == 1, "the held livelyCurrentTrack call after resume.");

            // A new page gets the last track again. The reload logs ten page lines (eight properties, the track,
            // the first frame); let the player's page console limit (a burst of 20 refilling at 5/s) recover first.
            await Task.Delay(TimeSpan.FromSeconds(3));
            player.SendMessage(new LivelyReloadCmd());
            console.WaitFor(m => TrackLines(console, "Later") == 2, "the livelyCurrentTrack call replayed after the reload.");
            Wait.Until(() => ReadLog(log).Contains("nowplaying: replayed after load", StringComparison.Ordinal), "the replay was logged. Log: " + ReadLog(log));
            Assert.False(player.IsExited, "still running; log: " + ReadLog(log));
        }
        finally
        {
            player.Terminate();
        }
        AssertHomeUntouched();
    }

    [WebPlayerFact]
    public async Task CurrentTrack_WithoutTheOption_IsIgnored()
    {
        var display = FirstDisplay();
        var log = LogPath(display);
        var (player, _) = CreatePropertiesPlayer(display);
        using var __ = player;
        Assert.DoesNotContain("--wallpaper-system-nowplaying", player.Launch.Arguments);
        var console = new ConsoleRecorder(player);
        try
        {
            await player.ShowAsync();
            console.WaitFor(Prop("speed=50"));
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);

            player.SendMessage(new LivelySystemNowPlaying { Info = new NowPlayingInfo { Title = "Song", Artist = "Band" } });
            Wait.Until(() => ReadLog(log).Contains("nowplaying: ignored", StringComparison.Ordinal), "the message was ignored. Log: " + ReadLog(log));
            await Task.Delay(300);
            Assert.DoesNotContain(console.Messages, m => m.Contains("track ", StringComparison.Ordinal));
        }
        finally
        {
            player.Terminate();
        }
        AssertHomeUntouched();
    }

    [WebPlayerFact]
    public async Task AudioListener_GetsFramesOf128Numbers()
    {
        var display = FirstDisplay();
        var log = LogPath(display);
        var model = LibraryScanner.ScanFolder(WallpaperFixture.CreateAudioVisualizer(tmp, "audio", "Audio"))!;
        using var player = Create(model, display);
        Assert.Contains("--wallpaper-audio", player.Launch.Arguments);
        var console = new ConsoleRecorder(player);
        bool LogHas(string text) => ReadLog(log).Contains(text, StringComparison.Ordinal);
        try
        {
            await player.ShowAsync();
            console.WaitFor(WallpaperFixture.WebPageReadyMessage);

            // The capture starts once the probe finds livelyAudioListener, or reports why it cannot.
            Wait.Until(() => LogHas("audio: capture connecting") || LogHas("built without PipeWire") || LogHas("cannot start capture")
                    || LogHas("audio: no livelyAudioListener"),
                "the player started the capture or reported why not. Log: " + ReadLog(log));
            Assert.False(LogHas("audio: no livelyAudioListener"), "the page defines livelyAudioListener. Log: " + ReadLog(log));
            if (LogHas("built without PipeWire") || LogHas("cannot start capture"))
            {
                output.WriteLine("No audio capture on this machine: " + ReadLog(log));
                return;
            }

            // The passive capture node gets data only while something plays, and the test plays nothing itself.
            // Silence after a frame is still delivered (the all-zero frame after a quiet sink), so a frame comes
            // only when the system played sound during the wait.
            // The page's console.log lines arrive as "console info: <text> (<source>:<line>)".
            List<string> Frames() => console.Messages.Where(m => m.StartsWith("console info: audio ", StringComparison.Ordinal)).ToList();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline && Frames().Count == 0)
            {
                await Task.Delay(50);
            }
            var frames = Frames();
            if (frames.Count == 0)
            {
                output.WriteLine("No audio frame within 5 s: no audio was playing. Log: " + ReadLog(log));
            }
            else
            {
                Assert.Contains(WallpaperFixture.AudioFrameMessage, frames[0]);
            }
            Assert.False(player.IsExited, "still running; log: " + ReadLog(log));
        }
        finally
        {
            player.Terminate();
        }
    }

    /// <summary>A mono 16-bit 8 kHz WAV file of silence.</summary>
    private static byte[] SilentWav(int seconds)
    {
        const int rate = 8000;
        var dataLength = rate * 2 * seconds;
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8);
            w.Write(36 + dataLength);
            w.Write("WAVEfmt "u8);
            w.Write(16);
            w.Write((short)1); // PCM
            w.Write((short)1); // mono
            w.Write(rate);
            w.Write(rate * 2); // byte rate
            w.Write((short)2); // block align
            w.Write((short)16); // bits per sample
            w.Write("data"u8);
            w.Write(dataLength);
            w.Write(new byte[dataLength]);
        }
        return stream.ToArray();
    }

    [WebPlayerFact]
    public void ExitsOnStdinEof()
    {
        var display = FirstDisplay();
        PlayerLaunchInfo launch;
        using (var unstarted = Create(WebModel(), display))
        {
            launch = unstarted.Launch;
        }
        var psi = new ProcessStartInfo(launch.FileName) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in launch.Arguments)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi)!;
        try
        {
            var loaded = Task.Run(() =>
            {
                string? line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (line.StartsWith("{\"Type\":2,", StringComparison.Ordinal))
                    {
                        return line;
                    }
                }
                return null;
            });
            Assert.True(loaded.Wait(options.PlayerLoadTimeout), "msg_wploaded within the load timeout; log: " + ReadLog(LogPath(display)));
            Assert.Equal("{\"Type\":2,\"Success\":true}", loaded.Result);

            p.StandardInput.Close();

            Assert.True(p.WaitForExit((int)CloseTimeout.TotalMilliseconds), "exited after stdin EOF");
            Assert.True(p.ExitCode == 0, $"exit code {p.ExitCode}; log: {ReadLog(LogPath(display))}");
        }
        finally
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }
        }
    }

    [WebPlayerFact(NeedsFrames = false)]
    public async Task MissingPage_FailsWithExitCode1()
    {
        var display = FirstDisplay();
        var model = WebModel();
        File.Delete(model.FilePath);
        // The factory refuses a model whose file is gone, so start the player directly with the same arguments.
        var launch = PlayerExecutableResolver.Resolve(WallpaperPlayerFactory.WebPlayerName,
            ["--wallpaper-url", Path.Combine(model.LivelyInfoFolderPath, "index.html"), "--wallpaper-type", "web",
             "--wallpaper-display", display.Id, "--wallpaper-output", display.Id, "--web-log", LogPath(display)]);
        await AssertFailsAsync(new ProcessWallpaperPlayer(launch, model, display, options.PlayerLoadTimeout, CloseTimeout), "file not found: ");
    }

    [WebPlayerFact(NeedsFrames = false)]
    public async Task UnknownOutput_FailsWithExitCode1()
    {
        var display = new DisplayMonitor { Id = "LIVELY-TEST-NONE", Width = 1920, Height = 1080 };
        await AssertFailsAsync(Create(WebModel(), display), "unknown output LIVELY-TEST-NONE (outputs: ");
    }

    private async Task AssertFailsAsync(ProcessWallpaperPlayer player, string reason)
    {
        using var _ = player;
        var console = new ConsoleRecorder(player);
        var loaded = new ConcurrentQueue<bool>();
        player.MessageReceived += (_, m) =>
        {
            if (m is LivelyMessageWallpaperLoaded l)
            {
                loaded.Enqueue(l.Success);
            }
        };
        try
        {
            await Assert.ThrowsAsync<WallpaperPlayerException>(() => player.ShowAsync());
            Wait.Until(() => player.IsExited, "player exited");
            Assert.Equal(1, player.ExitCode);
            Assert.Equal([false], loaded);
            Assert.Contains(console.Messages, m => m.StartsWith(reason, StringComparison.Ordinal));
        }
        finally
        {
            player.Terminate();
        }
    }

    [WebPlayerFact]
    public async Task WallpaperService_MakesTheThumbnailOfAWebWallpaper()
    {
        var display = FirstDisplay();
        var folder = WallpaperFixture.CreateWeb(options.WallpapersDirectory, "aurora", "Aurora");
        var displays = new FakeDisplayManager([display]);
        var service = new WallpaperService(displays, new WallpaperPlayerFactory(options, Backend()), new MemoryLayoutStore(), null, options);
        var updated = new ConcurrentQueue<string>();
        service.WallpaperUpdated += (_, e) => updated.Enqueue(e.FolderPath);
        try
        {
            await service.SetWallpaperAsync(LibraryScanner.ScanFolder(folder)!, display);

            // The player waits WebThumbnails.CaptureDelayMs (3 s) after the load.
            await Wait.UntilAsync(() => updated.Contains(folder), "WallpaperUpdated. Log: " + ReadLog(LogPath(display)), TimeSpan.FromSeconds(15));
            var thumbnail = Path.Combine(folder, "thumbnail.jpg");
            Assert.Equal(480, JpegSize(File.ReadAllBytes(thumbnail)).Width);
            Assert.Equal("thumbnail.jpg", (string?)JObject.Parse(File.ReadAllText(Path.Combine(folder, "LivelyInfo.json")))["Thumbnail"]);
            Assert.Equal(thumbnail, LibraryScanner.ScanFolder(folder)!.ThumbnailPath);
        }
        finally
        {
            await service.ShutdownAsync();
            displays.Dispose();
        }
        AssertHomeUntouched();
    }

    /// <summary>Width and height from the first start-of-frame marker of a JPEG file.</summary>
    internal static (int Width, int Height) JpegSize(byte[] data)
    {
        Assert.True(data.Length > 4 && data[0] == 0xFF && data[1] == 0xD8, "JPEG start of image");
        var i = 2;
        while (i + 9 < data.Length)
        {
            Assert.True(data[i] == 0xFF, $"JPEG marker at {i}");
            var marker = data[i + 1];
            var length = (data[i + 2] << 8) | data[i + 3];
            // SOF0..SOF15, except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                var height = (data[i + 5] << 8) | data[i + 6];
                var width = (data[i + 7] << 8) | data[i + 8];
                return (width, height);
            }
            i += 2 + length;
        }
        Assert.Fail("no JPEG start-of-frame marker");
        return default;
    }

    private static string ReadLog(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return new StreamReader(stream).ReadToEnd();
        }
        catch (IOException e)
        {
            return "(no log: " + e.Message + ")";
        }
    }
}
