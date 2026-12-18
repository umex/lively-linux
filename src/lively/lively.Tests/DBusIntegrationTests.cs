using System.Collections.Concurrent;
using lively.Common;
using lively.Core;
using lively.Core.DBus;
using lively.Core.Desktop;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Settings;
using lively.Core.Wallpapers;
using lively.Ipc;
using lively.Ipc.DBus;
using lively.Models;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// Core D-Bus server and client on two connections to the session bus, each test under its own bus name.
/// </summary>
public sealed class DBusIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string busName = "io.github.lively_linux.Test.T" + Guid.NewGuid().ToString("N");
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0;HDMI-A-1:2560x1440@1920,0");
    private readonly FakeWallpaperPlayerFactory fakeFactory = new();
    private readonly MemoryLayoutStore store = new();
    private readonly List<IAsyncDisposable> disposables = [];
    private readonly List<DBusConnection> connections = [];
    private readonly ConcurrentQueue<(string Display, string? Folder)> changed = new();
    private readonly ConcurrentQueue<(string Display, string Message)> errors = new();
    private int displaysChanged;
    private int quitCalls;
    // Run by the server's quit action after it counted the call, as lively-daemon stops on Quit.
    private Func<Task>? onQuit;
    private WallpaperService service = null!;
    private CoreClient client = null!;
    private string rain = null!;
    private string waves = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var d in Enumerable.Reverse(disposables))
        {
            await d.DisposeAsync();
        }
        if (service != null)
        {
            await service.ShutdownAsync();
        }
        foreach (var c in connections)
        {
            c.Dispose();
        }
        displays.Dispose();
        tmp.Dispose();
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        connections.Add(connection);
        await connection.ConnectAsync();
        return connection;
    }

    private async Task<CoreDBusServer> StartServerAsync(IWallpaperService wallpaperService)
    {
        var server = new CoreDBusServer(wallpaperService, displays, new JsonSettingsService(tmp.Combine("config", "Settings.json")),
            new VideoImporter(tmp.Combine("library", "wallpapers")), new WebImporter(tmp.Combine("library", "wallpapers")),
            new LibraryActions(wallpaperService, LibraryOptions()),
            new WallpaperPropertiesService(wallpaperService, LibraryOptions()),
            () =>
            {
                Interlocked.Increment(ref quitCalls);
                onQuit?.Invoke();
            });
        disposables.Add(server);
        Assert.True(await server.StartAsync(await ConnectAsync(), busName));
        return server;
    }

    /// <summary>The library and LivelyProperties.json copies of the server, under the test's directory.</summary>
    private CoreOptions LibraryOptions() => new()
    {
        WallpapersDirectory = tmp.Combine("library", "wallpapers"),
        WallpaperDataDirectory = tmp.Combine("wpdata"),
    };

    /// <summary>Starts the server (with fake players unless a factory is given) and a connected client.</summary>
    private async Task StartAsync(IWallpaperPlayerFactory? factory = null, CoreOptions? options = null)
    {
        rain = WallpaperFixture.Create(tmp, "rain", "Rain");
        waves = WallpaperFixture.Create(tmp, "waves", "Waves");
        service = new WallpaperService(displays, factory ?? fakeFactory, store, null, options);
        await StartServerAsync(service);

        client = new CoreClient(await ConnectAsync(), busName);
        disposables.Add(client);
        client.WallpaperChanged += (_, e) => changed.Enqueue((e.DisplayId, e.FolderPath));
        client.Error += (_, e) => errors.Enqueue((e.DisplayId, e.Message));
        client.DisplaysChanged += (_, _) => Interlocked.Increment(ref displaysChanged);
        await client.ConnectAsync();
    }

    private static async Task<string> ErrorNameOf(Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(call);
        return e.ErrorName;
    }

    [DBusFact]
    public async Task GetDisplays_ReturnsDisplaysWithOnePrimary()
    {
        await StartAsync();

        var result = await client.GetDisplaysAsync();

        Assert.Equal(["DP-1", "HDMI-A-1"], result.Select(x => x.Id));
        Assert.Equal([true, false], result.Select(x => x.IsPrimary));
        var hdmi = result[1];
        Assert.Equal((1920, 0, 2560, 1440, 1), (hdmi.X, hdmi.Y, hdmi.Width, hdmi.Height, hdmi.Scale));
        Assert.Equal("Fake display HDMI-A-1", hdmi.Description);
    }

    [DBusFact]
    public async Task SetWallpaper_EmptyDisplayMeansPrimary_AndSignals()
    {
        await StartAsync();

        await client.SetWallpaperAsync(rain, "");

        Assert.Equal([new RunningWallpaper("DP-1", rain)], await client.GetWallpapersAsync());
        Assert.Equal([("DP-1", rain)], store.Stored);
        await Wait.UntilAsync(() => changed.Contains(("DP-1", rain)), "WallpaperChanged signal");
    }

    [DBusFact]
    public async Task SetWallpaper_OnNamedDisplay_TrailingSeparatorIsIgnored()
    {
        await StartAsync();

        await client.SetWallpaperAsync(waves + "/", "HDMI-A-1");

        Assert.Equal([new RunningWallpaper("HDMI-A-1", waves)], await client.GetWallpapersAsync());
    }

    [DBusFact]
    public async Task SetWallpaper_Errors()
    {
        await StartAsync();

        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.SetWallpaperAsync(tmp.Combine("missing"), "")));
        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.SetWallpaperAsync("relative/path", "")));
        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.SetWallpaperAsync("", "")));
        Assert.Equal(CoreErrors.DisplayNotFound, await ErrorNameOf(() => client.SetWallpaperAsync(rain, "DP-9")));
        Assert.Empty(fakeFactory.Created);
        Assert.Empty(await client.GetWallpapersAsync());
    }

    [DBusFact]
    public async Task SetWallpaper_PlayerFailure_IsPlayerFailedAndErrorSignal()
    {
        await StartAsync();
        fakeFactory.Configure = p => p.OnShow = _ => throw new WallpaperPlayerException("boom");

        Assert.Equal(CoreErrors.PlayerFailed, await ErrorNameOf(() => client.SetWallpaperAsync(rain, "DP-1")));

        await Wait.UntilAsync(() => errors.Contains(("DP-1", "boom")), "Error signal");
        Assert.Empty(store.Stored);
    }

    [DBusFact]
    public async Task SetWallpaper_AfterShutdown_IsFailed()
    {
        await StartAsync();
        await service.ShutdownAsync();

        Assert.Equal(CoreErrors.Failed, await ErrorNameOf(() => client.SetWallpaperAsync(rain, "DP-1")));
        Assert.Equal(CoreErrors.Failed, await ErrorNameOf(() => client.SetPausedAsync(true)));
    }

    [DBusFact]
    public async Task SetPaused_RoundTripsAndSignals()
    {
        await StartAsync();
        var paused = new ConcurrentQueue<bool>();
        client.PausedChanged += (_, p) => paused.Enqueue(p);
        Assert.False(await client.GetPausedAsync());

        await client.SetPausedAsync(true);
        Assert.True(await client.GetPausedAsync());
        await Wait.UntilAsync(() => paused.Count == 1, "PausedChanged(true) signal");

        await client.SetPausedAsync(true); // unchanged: no signal
        await client.SetPausedAsync(false);
        Assert.False(await client.GetPausedAsync());
        await Wait.UntilAsync(() => paused.Count == 2, "PausedChanged(false) signal");
        Assert.Equal([true, false], paused);
    }

    [DBusFact]
    public async Task AutoPause_RoundTripsAndSignals_WithoutTheUsersPause()
    {
        await StartAsync();
        var reasons = new ConcurrentQueue<string[]>();
        var paused = new ConcurrentQueue<bool>();
        client.AutoPauseChanged += (_, r) => reasons.Enqueue(r.ToArray());
        client.PausedChanged += (_, p) => paused.Enqueue(p);
        Assert.Empty(await client.GetAutoPauseAsync());

        await service.SetAutoPauseReasonsAsync(["power-saver", "battery"]);
        Assert.Equal(["battery", "power-saver"], await client.GetAutoPauseAsync());
        await Wait.UntilAsync(() => reasons.Count == 1, "AutoPauseChanged signal");
        Assert.False(await client.GetPausedAsync());

        await service.SetAutoPauseReasonsAsync(["battery", "power-saver"]); // unchanged: no signal
        await service.SetAutoPauseReasonsAsync([]);
        Assert.Empty(await client.GetAutoPauseAsync());
        await Wait.UntilAsync(() => reasons.Count == 2, "AutoPauseChanged signal with no reason");

        Assert.Equal([["battery", "power-saver"], []], reasons);
        Assert.Empty(paused);
    }

    [DBusFact]
    public async Task SlowSetWallpaper_DoesNotBlockOtherCalls()
    {
        await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeFactory.Configure = p => p.OnShow = _ => release.Task;

        var set = client.SetWallpaperAsync(rain, "DP-1");
        await Wait.UntilAsync(() => fakeFactory.Created.Count == 1, "player created");

        var others = await client.GetDisplaysAsync().WaitAsync(Timeout);
        Assert.Equal(2, others.Count);
        Assert.False(set.IsCompleted);

        release.SetResult();
        await set.WaitAsync(Timeout);
        Assert.Equal([new RunningWallpaper("DP-1", rain)], await client.GetWallpapersAsync());
    }

    [DBusFact]
    public async Task CloseWallpaper_AndCloseAll_SignalEmptyFolder()
    {
        await StartAsync();
        await client.SetWallpaperAsync(rain, "DP-1");
        await client.SetWallpaperAsync(waves, "HDMI-A-1");

        await client.CloseWallpaperAsync("");   // primary = DP-1
        Assert.Equal([new RunningWallpaper("HDMI-A-1", waves)], await client.GetWallpapersAsync());
        await Wait.UntilAsync(() => changed.Contains(("DP-1", null)), "DP-1 closed signal");

        await client.CloseAllWallpapersAsync();
        Assert.Empty(await client.GetWallpapersAsync());
        Assert.Empty(store.Stored);
        await Wait.UntilAsync(() => changed.Contains(("HDMI-A-1", null)), "HDMI-A-1 closed signal");
    }

    [DBusFact]
    public async Task CloseWallpaper_UnknownDisplayIsNotAnError()
    {
        await StartAsync();

        await client.CloseWallpaperAsync("DP-9");
    }

    [DBusFact]
    public async Task SetWallpaper_Span_RunsOneWallpaperOnTheSpanId()
    {
        await StartAsync();
        var aurora = WallpaperFixture.Create(tmp, "aurora", "Aurora", WallpaperType.web);
        await client.SetWallpaperAsync(rain, "DP-1");

        await client.SetWallpaperAsync(aurora, DisplayMonitor.SpanId);

        Assert.Equal([new RunningWallpaper(DisplayMonitor.SpanId, aurora)], await client.GetWallpapersAsync());
        Assert.Equal([(DisplayMonitor.SpanId, aurora)], store.Stored);
        var span = Assert.IsType<SpanDisplay>(fakeFactory.Created[1].Screen);
        Assert.Equal((4480, 1440), (span.Width, span.Height));
        await Wait.UntilAsync(() => changed.Contains(("DP-1", null)) && changed.Contains((DisplayMonitor.SpanId, aurora)), "WallpaperChanged signals");
        // GetDisplays lists the real displays only.
        Assert.Equal(["DP-1", "HDMI-A-1"], (await client.GetDisplaysAsync()).Select(x => x.Id));

        await client.CloseWallpaperAsync(DisplayMonitor.SpanId);

        Assert.Empty(await client.GetWallpapersAsync());
        Assert.Empty(store.Stored);
        await Wait.UntilAsync(() => changed.Contains((DisplayMonitor.SpanId, null)), "span closed signal");
    }

    [DBusFact]
    public async Task SetWallpaper_VideoOnSpan_IsNotSupported()
    {
        await StartAsync();
        await client.SetWallpaperAsync(rain, "DP-1");

        Assert.Equal(CoreErrors.NotSupported, await ErrorNameOf(() => client.SetWallpaperAsync(waves, DisplayMonitor.SpanId)));

        Assert.Equal([new RunningWallpaper("DP-1", rain)], await client.GetWallpapersAsync());
        Assert.Single(fakeFactory.Created);
    }

    [DBusFact]
    public async Task WallpaperProperties_OnSpan_WorkByThatId()
    {
        await StartAsync();
        var propertiesChanged = new ConcurrentQueue<string>();
        client.WallpaperPropertiesChanged += (_, display) => propertiesChanged.Enqueue(display);
        await client.SetWallpaperAsync(WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props"), DisplayMonitor.SpanId);
        var player = Assert.Single(fakeFactory.Created);

        Assert.Contains("\"speed\"", await client.GetWallpaperPropertiesAsync(DisplayMonitor.SpanId));
        await client.SetWallpaperPropertyAsync(DisplayMonitor.SpanId, "speed", "75");
        await client.ResetWallpaperPropertiesAsync(DisplayMonitor.SpanId);

        var slider = Assert.Single(player.Sent.OfType<lively.Models.Message.LivelySlider>());
        Assert.Equal(("speed", 75.0), (slider.Name, slider.Value));
        await Wait.UntilAsync(() => propertiesChanged.Count == 2, "a signal for the set and the reset");
        Assert.Equal([DisplayMonitor.SpanId, DisplayMonitor.SpanId], propertiesChanged);
    }

    [DBusFact]
    public async Task Settings_RoundTrip_AndInvalidJson()
    {
        await StartAsync();

        Assert.Equal(0, (await client.GetSettingsAsync()).WallpaperVolume);
        await client.SetSettingsAsync(new SettingsModel { Language = "de-DE", Startup = true, WallpaperVolume = 40 });
        var settings = await client.GetSettingsAsync();
        Assert.Equal("de-DE", settings.Language);
        Assert.True(settings.Startup);
        Assert.Equal(40, settings.WallpaperVolume);

        var raw = new Core1(connections[^1], busName, lively.Common.Constants.DBus.CoreObjectPath);
        Assert.Equal(CoreErrors.InvalidSettings, await ErrorNameOf(() => raw.SetSettingsAsync("not json")));
        Assert.Equal(CoreErrors.InvalidSettings, await ErrorNameOf(() => raw.SetSettingsAsync("[1,2]")));
        Assert.Equal("de-DE", (await client.GetSettingsAsync()).Language);
    }

    [DBusFact]
    public async Task SetSettings_SignalsTheNewSettingsEveryTimeInOrder()
    {
        await StartAsync();
        var signalled = new ConcurrentQueue<SettingsModel>();
        client.SettingsChanged += (_, s) => signalled.Enqueue(s);

        await client.SetSettingsAsync(new SettingsModel { WallpaperVolume = 40, AnimatedPreviews = false });
        await client.SetSettingsAsync(new SettingsModel { WallpaperVolume = 40, AnimatedPreviews = false }); // unchanged: signalled too
        var raw = new Core1(connections[^1], busName, lively.Common.Constants.DBus.CoreObjectPath);
        await raw.SetSettingsAsync("""{"WallpaperVolume":70}"""); // the others get their defaults
        Assert.Equal(CoreErrors.InvalidSettings, await ErrorNameOf(() => raw.SetSettingsAsync("not json"))); // no signal

        await Wait.UntilAsync(() => signalled.Count == 3, "three SettingsChanged signals");
        Assert.Equal([40, 40, 70], signalled.Select(x => x.WallpaperVolume));
        Assert.Equal([false, false, true], signalled.Select(x => x.AnimatedPreviews));
        Assert.All(signalled, x => Assert.True(x.ShowTrayIcon));
        Assert.All(signalled, x => Assert.True(x.CloseToTray));
        await Task.Delay(200);
        Assert.Equal(3, signalled.Count);
    }

    [DBusFact]
    public async Task SettingsChanged_CarriesTheJsonOfGetSettings()
    {
        await StartAsync();
        var raw = new Core1(connections[^1], busName, lively.Common.Constants.DBus.CoreObjectPath);
        var json = new ConcurrentQueue<string>();
        using var watcher = await raw.WatchSettingsChangedAsync(s => json.Enqueue(s), emitOnCapturedContext: false);

        await raw.SetSettingsAsync("""{"Startup":true,"ShowTrayIcon":false}""");

        await Wait.UntilAsync(() => json.Count == 1, "SettingsChanged signal");
        Assert.Equal(await raw.GetSettingsAsync(), Assert.Single(json));
        Assert.Contains("\"ShowTrayIcon\":false", json.Single());
    }

    [DBusFact]
    public async Task ImportVideo_MissingFile_IsImportFailed()
    {
        await StartAsync();

        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.ImportVideoAsync(tmp.Combine("missing.mp4")));

        Assert.Equal(CoreErrors.ImportFailed, e.ErrorName);
        Assert.Contains("does not exist", e.ErrorMessage);
        Assert.False(Directory.Exists(tmp.Combine("library", "wallpapers")));
    }

    [DBusFact]
    public async Task ImportVideo_RelativePath_IsImportFailed()
    {
        await StartAsync();

        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportVideoAsync("videos/clip.mp4")));
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportVideoAsync("")));
    }

    [FfmpegDBusFact]
    public async Task ImportVideo_EndToEnd_ReturnsAWallpaperThatCanBeSet()
    {
        await StartAsync();
        var source = tmp.Combine("Tiny Clip.mp4");
        await VideoImporterTests.CreateTinyVideoAsync(source);

        var folder = await client.ImportVideoAsync(source);

        Assert.Equal(tmp.Combine("library", "wallpapers", "tiny-clip"), folder);
        Assert.NotNull(LibraryScanner.ScanFolder(folder)?.ThumbnailPath);
        await client.SetWallpaperAsync(folder, "DP-1");
        Assert.Equal([new RunningWallpaper("DP-1", folder)], await client.GetWallpapersAsync());

        var notVideo = tmp.WriteFile("text", "notes.mp4");
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportVideoAsync(notVideo)));
    }

    [DBusFact]
    public async Task ImportWeb_EndToEnd_ReturnsAWallpaperThatCanBeSet()
    {
        await StartAsync();
        var page = tmp.WriteFile("<title>Aurora</title>", "pages", "aurora.html");

        var folder = await client.ImportWebAsync(page);

        Assert.Equal(tmp.Combine("library", "wallpapers", "aurora"), folder);
        var model = LibraryScanner.ScanFolder(folder);
        Assert.NotNull(model);
        Assert.Equal((lively.Common.WallpaperType.web, "Aurora"), (model.LivelyInfo.Type, model.Title));
        await client.SetWallpaperAsync(folder, "DP-1");
        Assert.Equal([new RunningWallpaper("DP-1", folder)], await client.GetWallpapersAsync());
    }

    [DBusFact]
    public async Task ImportWeb_Failures_AreImportFailed()
    {
        await StartAsync();
        var empty = tmp.CreateDirectory("pages", "empty");

        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportWebAsync("pages/a.html")));
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportWebAsync("")));
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportWebAsync(tmp.Combine("missing.html"))));
        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.ImportWebAsync(empty));
        Assert.Equal(CoreErrors.ImportFailed, e.ErrorName);
        Assert.Equal("\"empty\" has no HTML file (.html or .htm) at its top level.", e.ErrorMessage);
        Assert.False(Directory.Exists(tmp.Combine("library", "wallpapers")));
    }

    [DBusFact]
    public async Task AddUrl_EndToEnd_ReturnsAWallpaperThatCanBeSet()
    {
        await StartAsync();

        var folder = await client.AddUrlAsync("https://example.com/aquarium");

        Assert.Equal(tmp.Combine("library", "wallpapers", "example-com-aquarium"), folder);
        var model = LibraryScanner.ScanFolder(folder);
        Assert.NotNull(model);
        Assert.Equal((lively.Common.WallpaperType.url, "https://example.com/aquarium"), (model.LivelyInfo.Type, model.FilePath));
        await client.SetWallpaperAsync(folder, "HDMI-A-1");
        Assert.Equal([new RunningWallpaper("HDMI-A-1", folder)], await client.GetWallpapersAsync());
    }

    [DBusFact]
    public async Task AddUrl_NotAWebAddress_IsImportFailed()
    {
        await StartAsync();

        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.AddUrlAsync("file:///etc/passwd"));

        Assert.Equal(CoreErrors.ImportFailed, e.ErrorName);
        Assert.Equal("\"file:///etc/passwd\" is not a web address; it must start with http:// or https://.", e.ErrorMessage);
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.AddUrlAsync("")));
        Assert.False(Directory.Exists(tmp.Combine("library", "wallpapers")));
    }

    private string WebPackage(string title = "Fluid") => PackageImporterTests.CreateZip(tmp.Combine("packages", "fluid.zip"),
        ("LivelyInfo.json", PackageImporterTests.Info(title, lively.Common.WallpaperType.web, "index.html")),
        ("index.html", "<title>Fluid</title>"));

    [DBusFact]
    public async Task ImportPackage_EndToEnd_ReturnsAWallpaperThatCanBeSet()
    {
        await StartAsync();

        var folder = await client.ImportPackageAsync(WebPackage());

        Assert.Equal(tmp.Combine("library", "wallpapers", "fluid"), folder);
        var model = LibraryScanner.ScanFolder(folder);
        Assert.NotNull(model);
        Assert.Equal((lively.Common.WallpaperType.web, "Fluid"), (model.LivelyInfo.Type, model.Title));
        await client.SetWallpaperAsync(folder, "DP-1");
        Assert.Equal([new RunningWallpaper("DP-1", folder)], await client.GetWallpapersAsync());
    }

    [DBusFact]
    public async Task ImportPackage_Failures_AreImportFailed()
    {
        await StartAsync();
        var app = PackageImporterTests.CreateZip(tmp.Combine("packages", "game.zip"),
            ("LivelyInfo.json", PackageImporterTests.Info("Game", lively.Common.WallpaperType.app, "game.exe")), ("game.exe", "MZ"));

        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportPackageAsync("packages/fluid.zip")));
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportPackageAsync("")));
        Assert.Equal(CoreErrors.ImportFailed, await ErrorNameOf(() => client.ImportPackageAsync(tmp.Combine("missing.zip"))));
        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.ImportPackageAsync(app));
        Assert.Equal(CoreErrors.ImportFailed, e.ErrorName);
        Assert.Equal("\"game.zip\" is a wallpaper of type app, which lively-linux cannot play; only video, gif, web, webaudio and url wallpapers can be imported.",
            e.ErrorMessage);
        Assert.Empty(Directory.GetFileSystemEntries(tmp.Combine("library", "wallpapers")));
    }

    [DBusFact]
    public async Task ExportWallpaper_WritesAPackageThatImportsBack()
    {
        await StartAsync();
        var zip = tmp.Combine("packages", "rain.zip");
        Directory.CreateDirectory(tmp.Combine("packages"));

        await client.ExportWallpaperAsync(rain + "/", zip);

        var folder = await client.ImportPackageAsync(zip);
        Assert.Equal(tmp.Combine("library", "wallpapers", "rain"), folder);
        Assert.Equal("video", File.ReadAllText(Path.Combine(folder, "wallpaper.mp4")));
    }

    [DBusFact]
    public async Task ExportWallpaper_Errors()
    {
        await StartAsync();

        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.ExportWallpaperAsync(tmp.Combine("missing"), tmp.Combine("a.zip"))));
        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.ExportWallpaperAsync("rain", tmp.Combine("a.zip"))));
        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.ExportWallpaperAsync(rain, tmp.Combine("nope", "a.zip")));
        Assert.Equal(CoreErrors.Failed, e.ErrorName);
        Assert.Equal($"The folder \"{tmp.Combine("nope")}\" does not exist.", e.ErrorMessage);
        Assert.Equal(CoreErrors.Failed, await ErrorNameOf(() => client.ExportWallpaperAsync(rain, "a.zip")));
    }

    [DBusFact]
    public async Task DeleteWallpaper_ClosesItEverywhere_AndSignals()
    {
        await StartAsync();
        // One queue for both signals, in the order the client raised them (signal order).
        var signals = new ConcurrentQueue<string>();
        client.WallpaperChanged += (_, e) => signals.Enqueue($"changed {e.DisplayId} {e.FolderPath ?? "-"}");
        client.WallpaperDeleted += (_, e) => signals.Enqueue($"deleted {e.FolderPath}");
        var folder = await client.ImportPackageAsync(WebPackage());
        await client.SetWallpaperAsync(folder, "DP-1");
        await client.SetWallpaperAsync(folder, "HDMI-A-1");
        await Wait.UntilAsync(() => signals.Count == 2, "WallpaperChanged signals of the sets");

        await client.DeleteWallpaperAsync(folder);

        Assert.Empty(await client.GetWallpapersAsync());
        Assert.Empty(store.Stored);
        Assert.False(Directory.Exists(folder));
        await Wait.UntilAsync(() => signals.Any(x => x.StartsWith("deleted ", StringComparison.Ordinal)), "WallpaperDeleted signal");
        var afterSets = signals.Skip(2).ToList();
        Assert.Equal(3, afterSets.Count);
        // The displays are closed before the folder is reported deleted.
        Assert.Equal(["changed DP-1 -", "changed HDMI-A-1 -"], afterSets.Take(2).Order(StringComparer.Ordinal));
        Assert.Equal($"deleted {folder}", afterSets[2]);
    }

    [DBusFact]
    public async Task DeleteWallpaper_OutsideTheLibraryOrMissing_IsWallpaperNotFound()
    {
        await StartAsync();

        var e = await Assert.ThrowsAsync<DBusErrorReplyException>(() => client.DeleteWallpaperAsync(rain));
        Assert.Equal(CoreErrors.WallpaperNotFound, e.ErrorName);
        Assert.Equal($"\"{rain}\" is not a wallpaper folder of the library.", e.ErrorMessage);
        Assert.True(Directory.Exists(rain));
        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.DeleteWallpaperAsync(tmp.Combine("library", "wallpapers", "gone"))));
        Assert.Equal(CoreErrors.WallpaperNotFound, await ErrorNameOf(() => client.DeleteWallpaperAsync("")));
    }

    [DBusFact]
    public async Task WallpaperUpdated_IsSignalledWhenAWebWallpaperGetsItsThumbnail()
    {
        await StartAsync(options: new CoreOptions { WallpapersDirectory = tmp.Combine("library", "wallpapers") });
        var updated = new ConcurrentQueue<string>();
        client.WallpaperUpdated += (_, e) => updated.Enqueue(e.FolderPath);
        var folder = await client.AddUrlAsync("https://example.com/");
        await client.SetWallpaperAsync(folder, "DP-1");
        var player = Assert.Single(fakeFactory.Created);
        var request = Assert.IsType<lively.Models.Message.LivelyScreenshotCmd>(Assert.Single(player.Sent));

        File.WriteAllText(request.FilePath, "jpeg");
        player.RaiseMessage(new lively.Models.Message.LivelyMessageScreenshot { FileName = "thumbnail.jpg", Success = true });

        await Wait.UntilAsync(() => updated.Contains(folder), "WallpaperUpdated signal");
        Assert.Equal(Path.Combine(folder, "thumbnail.jpg"), LibraryScanner.ScanFolder(folder)?.ThumbnailPath);
    }

    [DBusFact]
    public async Task WallpaperProperties_GetSetReset_RoundTripAndSignal()
    {
        await StartAsync();
        var propertiesChanged = new ConcurrentQueue<string>();
        client.WallpaperPropertiesChanged += (_, display) => propertiesChanged.Enqueue(display);
        var props = WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props");
        await client.SetWallpaperAsync(props, "DP-1");
        var player = Assert.Single(fakeFactory.Created);
        static double Speed(string json) => (double)Newtonsoft.Json.Linq.JObject.Parse(json)["speed"]!["value"]!;

        var json = await client.GetWallpaperPropertiesAsync("DP-1");
        Assert.Contains("\"speed\"", json);
        Assert.Equal(50, Speed(json));
        Assert.Equal(json, await client.GetWallpaperPropertiesAsync(""));

        await client.SetWallpaperPropertyAsync("DP-1", "speed", "75");
        await Wait.UntilAsync(() => propertiesChanged.Contains("DP-1"), "WallpaperPropertiesChanged signal");
        Assert.Equal(75, Speed(await client.GetWallpaperPropertiesAsync("DP-1")));
        var slider = Assert.Single(player.Sent.OfType<lively.Models.Message.LivelySlider>());
        Assert.Equal(("speed", 75.0), (slider.Name, slider.Value));

        await client.SetWallpaperPropertyAsync("", "shuffle", "null");
        var press = Assert.IsType<lively.Models.Message.LivelyButton>(player.Sent.Last());
        Assert.Equal(("shuffle", false), (press.Name, press.IsDefault));

        await client.ResetWallpaperPropertiesAsync("DP-1");
        Assert.Equal(50, Speed(await client.GetWallpaperPropertiesAsync("DP-1")));
        var reset = Assert.IsType<lively.Models.Message.LivelyButton>(player.Sent.Last());
        Assert.Equal((lively.Models.LivelyControls.LivelyPropertiesDocument.ResetButtonName, true), (reset.Name, reset.IsDefault));
        await Wait.UntilAsync(() => propertiesChanged.Count == 3, "a signal for each set and the reset");
        Assert.Equal(["DP-1", "DP-1", "DP-1"], propertiesChanged);
    }

    [DBusFact]
    public async Task WallpaperProperties_Errors()
    {
        await StartAsync();
        await client.SetWallpaperAsync(WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props"), "DP-1");
        await client.SetWallpaperAsync(rain, "HDMI-A-1");

        Assert.Equal(CoreErrors.NoProperties, await ErrorNameOf(() => client.GetWallpaperPropertiesAsync("HDMI-A-1")));
        Assert.Equal(CoreErrors.NoProperties, await ErrorNameOf(() => client.SetWallpaperPropertyAsync("HDMI-A-1", "speed", "1")));
        Assert.Equal(CoreErrors.NoProperties, await ErrorNameOf(() => client.ResetWallpaperPropertiesAsync("HDMI-A-1")));
        Assert.Equal(CoreErrors.InvalidProperty, await ErrorNameOf(() => client.SetWallpaperPropertyAsync("DP-1", "speed", "fast")));
        Assert.Equal(CoreErrors.InvalidProperty, await ErrorNameOf(() => client.SetWallpaperPropertyAsync("DP-1", "mode", "7")));
        Assert.Equal(CoreErrors.InvalidProperty, await ErrorNameOf(() => client.SetWallpaperPropertyAsync("DP-1", "missing", "1")));
        Assert.Equal(CoreErrors.DisplayNotFound, await ErrorNameOf(() => client.GetWallpaperPropertiesAsync("DP-9")));
        Assert.Equal(CoreErrors.DisplayNotFound, await ErrorNameOf(() => client.SetWallpaperPropertyAsync("DP-9", "speed", "1")));
        Assert.Equal(CoreErrors.DisplayNotFound, await ErrorNameOf(() => client.ResetWallpaperPropertiesAsync("DP-9")));
    }

    [DBusFact]
    public async Task DisplaysChanged_IsSignalled()
    {
        await StartAsync();

        displays.SetDisplays(FakeDisplayManager.Parse("DP-1:1920x1080@0,0"));

        await Wait.UntilAsync(() => Volatile.Read(ref displaysChanged) > 0, "DisplaysChanged signal");
        Assert.Equal(["DP-1"], (await client.GetDisplaysAsync()).Select(x => x.Id));
    }

    [DBusFact]
    public async Task Quit_InvokesTheQuitAction()
    {
        await StartAsync();

        await client.QuitAsync();

        await Wait.UntilAsync(() => Volatile.Read(ref quitCalls) == 1, "quit action");
    }

    [DBusFact]
    public async Task Quit_SignalsQuittingBeforeTheNameGoes()
    {
        await StartAsync();
        var server = disposables.OfType<CoreDBusServer>().First();
        var seen = new ConcurrentQueue<string>();
        // Subscribed before the call: the client raises both in the order the bus delivered them.
        client.Quitting += (_, _) => seen.Enqueue("Quitting");
        client.AvailableChanged += (_, available) => seen.Enqueue("AvailableChanged " + available);
        // As lively-daemon's stop does: Quitting first, the name last.
        onQuit = async () =>
        {
            server.MarkStopping();
            await server.DisposeAsync();
        };

        await client.QuitAsync();

        await Wait.UntilAsync(() => seen.Contains("AvailableChanged False"), "AvailableChanged(false)");
        Assert.Equal(["Quitting", "AvailableChanged False"], seen);
        // After dispose there is no object to send it from: nothing is sent, nothing is thrown.
        server.MarkStopping();
    }

    [DBusFact]
    public async Task GetStopping_IsTrueForAClientThatGotQuitting()
    {
        await StartAsync();
        var server = disposables.OfType<CoreDBusServer>().First();
        var proxy = new Core1(await ConnectAsync(), busName, Constants.DBus.CoreObjectPath);
        Assert.False(await proxy.GetStoppingAsync());
        var stoppingAtQuitting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Quitting += (_, _) => _ = proxy.GetStoppingAsync().ContinueWith(
            t => stoppingAtQuitting.TrySetResult(t.IsCompletedSuccessfully && t.Result), TaskScheduler.Default);

        server.MarkStopping();

        Assert.True(await stoppingAtQuitting.Task.WaitAsync(Timeout));
    }

    [DBusFact]
    public async Task Quit_IsStoppingAndHasSentQuitting_WhenItsReplyArrives()
    {
        await StartAsync();
        var server = disposables.OfType<CoreDBusServer>().First();
        var core = new Core1(await ConnectAsync(), busName, Constants.DBus.CoreObjectPath);
        var quitting = 0;
        var displaysChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Not on a captured context: Tmds runs these on its receive loop, in the order of the messages, so a signal
        // sent before a reply is seen before the call returns.
        using var quittingWatch = await core.WatchQuittingAsync(() => { Interlocked.Increment(ref quitting); },
            emitOnCapturedContext: false);
        using var displaysWatch = await core.WatchDisplaysChangedAsync(() => { displaysChanged.TrySetResult(); },
            emitOnCapturedContext: false);
        Assert.False(await core.GetStoppingAsync());

        // The test's quit action does not stop the server: only Quit itself marks it.
        await core.QuitAsync();

        Assert.Equal(1, Volatile.Read(ref quitting));
        Assert.True(await core.GetStoppingAsync());

        // As lively-daemon's stop does next: Quitting is not sent again. A later signal shows that none came.
        server.MarkStopping();
        displays.SetDisplays(FakeDisplayManager.Parse("DP-1:1920x1080@0,0"));
        await displaysChanged.Task.WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref quitting));
        await Wait.UntilAsync(() => Volatile.Read(ref quitCalls) == 1, "quit action");
    }

    [DBusFact]
    public async Task MarkStopping_SendsQuittingOnce()
    {
        // SIGTERM: the stop marks the daemon without a Quit call.
        await StartAsync();
        var server = disposables.OfType<CoreDBusServer>().First();
        var core = new Core1(await ConnectAsync(), busName, Constants.DBus.CoreObjectPath);
        var quitting = 0;
        var displaysChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var quittingWatch = await core.WatchQuittingAsync(() => { Interlocked.Increment(ref quitting); },
            emitOnCapturedContext: false);
        using var displaysWatch = await core.WatchDisplaysChangedAsync(() => { displaysChanged.TrySetResult(); },
            emitOnCapturedContext: false);

        server.MarkStopping();
        server.MarkStopping();

        Assert.True(await core.GetStoppingAsync());
        displays.SetDisplays(FakeDisplayManager.Parse("DP-1:1920x1080@0,0"));
        await displaysChanged.Task.WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref quitting));
        Assert.Equal(0, Volatile.Read(ref quitCalls));
    }

    [DBusFact]
    public async Task SecondServer_DoesNotGetTheName()
    {
        await StartAsync();
        var second = new CoreDBusServer(service, displays, new JsonSettingsService(tmp.Combine("other.json")),
            new VideoImporter(tmp.Combine("other-wallpapers")), new WebImporter(tmp.Combine("other-wallpapers")),
            new LibraryActions(service, new CoreOptions { WallpapersDirectory = tmp.Combine("other-wallpapers"), WallpaperDataDirectory = tmp.Combine("other-wpdata") }),
            new WallpaperPropertiesService(service, new CoreOptions { WallpaperDataDirectory = tmp.Combine("other-wpdata") }), () => { });
        disposables.Add(second);

        Assert.False(await second.StartAsync(await ConnectAsync(), busName));

        Assert.Equal(2, (await client.GetDisplaysAsync()).Count);
    }

    [DBusFact]
    public async Task Client_ReceivesSignalsFromARestartedServer()
    {
        await StartAsync();
        await disposables.OfType<CoreDBusServer>().First().DisposeAsync();
        Assert.Equal("org.freedesktop.DBus.Error.ServiceUnknown", await ErrorNameOf(() => client.GetDisplaysAsync()));

        await StartServerAsync(service);
        await client.SetWallpaperAsync(rain, "DP-1");

        await Wait.UntilAsync(() => changed.Contains(("DP-1", rain)), "signal from the new owner");
    }

    [DBusFact]
    public async Task Client_ReportsWhenTheServerGoesAndComesBack()
    {
        await StartAsync();
        var available = new ConcurrentQueue<bool>();
        client.AvailableChanged += (_, a) => available.Enqueue(a);

        await disposables.OfType<CoreDBusServer>().First().DisposeAsync();
        await Wait.UntilAsync(() => available.Count == 1, "AvailableChanged(false)");
        await StartServerAsync(service);
        await Wait.UntilAsync(() => available.Count == 2, "AvailableChanged(true)");

        Assert.Equal([false, true], available);
        Assert.Equal(2, (await client.GetDisplaysAsync()).Count);
    }

    [DBusFact]
    public async Task SetWallpaper_WithTheDummyPlayer_EndToEnd()
    {
        var options = new CoreOptions { PlayerLogDirectory = tmp.CreateDirectory("logs") };
        var backend = new NullDesktopBackend(new DesktopSession(SessionType.Unknown, DesktopEnvironment.Unknown, null));
        await StartAsync(new WallpaperPlayerFactory(options, backend));

        await client.SetWallpaperAsync(rain, "HDMI-A-1");

        var player = Assert.Single(service.Wallpapers);
        Assert.True(player.IsLoaded);
        Assert.NotNull(player.Pid);
        Assert.Equal([new RunningWallpaper("HDMI-A-1", rain)], await client.GetWallpapersAsync());

        await client.CloseWallpaperAsync("HDMI-A-1");
        Assert.True(player.IsExited);
        Assert.Contains("--wallpaper-display HDMI-A-1", File.ReadAllText(Path.Combine(options.PlayerLogDirectory, "player-dummy-HDMI-A-1.log")));
    }

    [DBusFact]
    public async Task StartServiceByName_UnknownName_IsServiceUnknown()
    {
        var connection = await ConnectAsync();

        Assert.Equal(DBusActivation.ServiceUnknown,
            await ErrorNameOf(() => DBusActivation.StartServiceByNameAsync(connection, busName)));
    }
}
