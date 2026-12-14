using System.Collections.Concurrent;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Wallpapers;
using lively.Models;
using lively.Tests.Fakes;
using WallpaperType = lively.Common.WallpaperType;

namespace lively.Tests;

public sealed class WallpaperDeleterTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0;DP-2:1920x1080@1920,0");
    private readonly FakeWallpaperPlayerFactory factory = new();
    private readonly MemoryLayoutStore store;
    private readonly WallpaperService service;
    private readonly WallpaperDeleter deleter;
    private readonly ConcurrentQueue<(string Display, string? Folder)> changed = new();
    private readonly List<string> deleted = [];
    private readonly string library;
    private readonly string wpdata;
    private readonly string rain;
    private readonly string waves;

    public WallpaperDeleterTests()
    {
        library = tmp.CreateDirectory("library", "wallpapers");
        wpdata = tmp.Combine("library", "saveData", "wpdata");
        rain = WallpaperFixture.Create(tmp, "library/wallpapers/rain", "Rain");
        waves = WallpaperFixture.Create(tmp, "library/wallpapers/waves", "Waves");
        // The layout may name a display that is unplugged now.
        store = new MemoryLayoutStore(new WallpaperLayoutModel("HDMI-A-1", rain));
        service = new WallpaperService(displays, factory, store);
        service.WallpaperChanged += (_, e) => changed.Enqueue((e.DisplayId, e.FolderPath));
        deleter = new WallpaperDeleter(service, [library, tmp.Combine("library", "saveData", "wptmp")], wpdata);
        deleter.Deleted += (_, folder) => deleted.Add(folder);
    }

    public void Dispose()
    {
        service.ShutdownAsync().Wait();
        displays.Dispose();
        tmp.Dispose();
    }

    private static LibraryModel Model(string folder) => LibraryScanner.ScanFolder(folder)!;

    private string[] LibraryEntries() =>
        Directory.GetFileSystemEntries(library).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    private async Task<WallpaperDeleteException> DeleteFailsAsync(string folder, WallpaperDeleteError kind)
    {
        var e = await Assert.ThrowsAsync<WallpaperDeleteException>(() => deleter.DeleteAsync(folder));
        Assert.Equal(kind, e.Kind);
        Assert.Empty(deleted);
        return e;
    }

    [Fact]
    public async Task Delete_ClosesTheWallpaperEverywhereAndDropsItFromTheLayout()
    {
        await service.SetWallpaperAsync(Model(rain), displays.FindById("DP-1")!);
        await service.SetWallpaperAsync(Model(waves), displays.FindById("DP-2")!);
        changed.Clear();

        await deleter.DeleteAsync(rain);

        Assert.Equal([("DP-2", waves)], service.Wallpapers.Select(p => (p.Screen.Id, p.Model.LivelyInfoFolderPath)));
        Assert.Equal([("DP-2", waves)], store.Stored);
        Assert.Equal([("DP-1", (string?)null)], changed);
        Assert.True(factory.Created[0].IsDisposed);
        Assert.Equal(["waves"], LibraryEntries());
        Assert.Equal([rain], deleted);
    }

    [Fact]
    public async Task SetQueuedBehindDelete_DoesNotStartTheDeletedWallpaper()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Configure = p => { if (p.Screen.Id == "DP-2") p.OnShow = _ => release.Task; };
        var model = Model(rain);
        // Holds the service's gate until released, so that the delete and the set below wait for it.
        var slow = service.SetWallpaperAsync(Model(waves), displays.FindById("DP-2")!);
        await Wait.UntilAsync(() => factory.Created.Count == 1, "slow player created");

        var delete = deleter.DeleteAsync(rain);
        var set = service.SetWallpaperAsync(model, displays.FindById("DP-1")!);
        release.SetResult();
        await slow;
        await delete;

        await Assert.ThrowsAsync<WallpaperNotFoundException>(() => set);
        Assert.Equal([("DP-2", waves)], service.Wallpapers.Select(p => (p.Screen.Id, p.Model.LivelyInfoFolderPath)));
        Assert.Equal([("DP-2", waves)], store.Stored);
        Assert.Single(factory.Created);
        Assert.Equal([rain], deleted);
    }

    [Fact]
    public async Task Delete_ClosesTheSpanWallpaper()
    {
        var web = WallpaperFixture.Create(tmp, "library/wallpapers/web", "Web", WallpaperType.web);
        await service.SetWallpaperAsync(Model(web), SpanDisplay.From(displays.Displays));
        changed.Clear();

        await deleter.DeleteAsync(web + "/");

        Assert.Empty(service.Wallpapers);
        // The span wallpaper replaced the HDMI-A-1 entry: nothing is left.
        Assert.Empty(store.Stored);
        Assert.Equal([(DisplayMonitor.SpanId, (string?)null)], changed);
        Assert.Equal([web], deleted);
        Assert.False(Directory.Exists(web));
    }

    [Fact]
    public async Task Delete_NotRunning_DropsLayoutEntriesOfUnpluggedDisplays()
    {
        await deleter.DeleteAsync(rain);

        Assert.Empty(store.Stored);
        Assert.Empty(changed);
        Assert.Equal(["waves"], LibraryEntries());
    }

    [Fact]
    public async Task Delete_RemovesTheLivelyPropertiesCopiesOfThatWallpaperOnly()
    {
        tmp.WriteFile("{}", "library", "saveData", "wpdata", "rain", "DP-1", "LivelyProperties.json");
        tmp.WriteFile("{}", "library", "saveData", "wpdata", "rain", "__span__", "LivelyProperties.json");
        var wavesCopy = tmp.WriteFile("{}", "library", "saveData", "wpdata", "waves", "DP-1", "LivelyProperties.json");

        await deleter.DeleteAsync(rain);

        Assert.False(Directory.Exists(Path.Combine(wpdata, "rain")));
        Assert.True(File.Exists(wavesCopy));
    }

    [Fact]
    public async Task Delete_InTheTemporaryLibraryFolder_IsAllowed()
    {
        var temporary = WallpaperFixture.Create(tmp, "library/saveData/wptmp/clip", "Clip");

        await deleter.DeleteAsync(temporary);

        Assert.False(Directory.Exists(temporary));
        Assert.Equal([temporary], deleted);
    }

    [Fact]
    public async Task Delete_OutsideTheLibrary_IsRefusedAndKeepsTheFolder()
    {
        var outside = WallpaperFixture.Create(tmp, "elsewhere/rain", "Rain");
        var nested = WallpaperFixture.Create(tmp, "library/wallpapers/waves/inner", "Inner");

        var e = await DeleteFailsAsync(outside, WallpaperDeleteError.NotFound);
        await DeleteFailsAsync(nested, WallpaperDeleteError.NotFound);
        await DeleteFailsAsync(library, WallpaperDeleteError.NotFound);
        await DeleteFailsAsync(Path.Combine(library, "..", "..", "elsewhere", "rain"), WallpaperDeleteError.NotFound);

        Assert.Equal($"\"{outside}\" is not a wallpaper folder of the library.", e.Message);
        Assert.True(File.Exists(Path.Combine(outside, "LivelyInfo.json")));
        Assert.True(File.Exists(Path.Combine(nested, "LivelyInfo.json")));
        Assert.Equal(["rain", "waves"], LibraryEntries());
    }

    [Fact]
    public async Task Delete_HiddenOrNotAWallpaper_IsRefused()
    {
        var hidden = WallpaperFixture.Create(tmp, "library/wallpapers/.import-1", "Half");
        var notAWallpaper = tmp.CreateDirectory("library", "wallpapers", "notes");

        await DeleteFailsAsync(hidden, WallpaperDeleteError.NotFound);
        var e = await DeleteFailsAsync(notAWallpaper, WallpaperDeleteError.NotFound);

        Assert.EndsWith("has no LivelyInfo.json.", e.Message);
        Assert.True(Directory.Exists(hidden));
        Assert.True(Directory.Exists(notAWallpaper));
    }

    [Fact]
    public async Task Delete_SymlinkedWallpaper_RemovesTheLinkOnly()
    {
        var target = WallpaperFixture.Create(tmp, "elsewhere/real", "Real");
        var link = Path.Combine(library, "linked");
        Directory.CreateSymbolicLink(link, target);
        await service.SetWallpaperAsync(Model(link), displays.FindById("DP-1")!);

        await deleter.DeleteAsync(link);

        Assert.False(Directory.Exists(link));
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.Equal(["rain", "waves"], LibraryEntries());
        Assert.Equal(["LivelyInfo.json", "thumb.jpg", "wallpaper.mp4"],
            Directory.GetFiles(target).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(service.Wallpapers);
        Assert.Equal([link], deleted);
    }

    [Fact]
    public async Task Delete_InAFolderThatOnlySharesTheLibraryPrefix_IsRefused()
    {
        var sibling = WallpaperFixture.Create(tmp, "library/wallpapers2/rain", "Rain");

        await DeleteFailsAsync(sibling, WallpaperDeleteError.NotFound);

        Assert.True(File.Exists(Path.Combine(sibling, "LivelyInfo.json")));
    }

    [Fact]
    public async Task Delete_RemovalFailsAfterTheRename_StillReportsItDeleted_AndTheNextStartSweepsIt()
    {
        await service.SetWallpaperAsync(Model(rain), displays.FindById("DP-1")!);
        tmp.WriteFile("{}", "library", "saveData", "wpdata", "rain", "DP-1", "LivelyProperties.json");
        deleter.RemoveFolder = _ => throw new IOException("device busy");

        await deleter.DeleteAsync(rain);

        Assert.Equal([rain], deleted);
        Assert.Empty(service.Wallpapers);
        Assert.Empty(store.Stored);
        Assert.False(Directory.Exists(Path.Combine(wpdata, "rain")));
        var leftover = Assert.Single(Directory.GetDirectories(library), d => Path.GetFileName(d).StartsWith(WallpaperDeleter.WorkFolderPrefix, StringComparison.Ordinal));
        Assert.Equal(["Waves"], LibraryScanner.ScanFolders([library]).Select(x => x.Title));

        // The next daemon start.
        Assert.Equal(1, LibraryFolders.SweepWorkFolders([library], DateTime.UtcNow.AddMinutes(1)));
        Assert.False(Directory.Exists(leftover));
        Assert.Equal(["waves"], LibraryEntries());
    }

    [Fact]
    public async Task Delete_AfterTheServiceShutDown_StillDeletesTheFolder()
    {
        await service.ShutdownAsync();

        await deleter.DeleteAsync(rain);

        Assert.Equal(["waves"], LibraryEntries());
        Assert.Equal([rain], deleted);
    }

    [Theory]
    [InlineData("relative/rain")]
    [InlineData("")]
    public async Task Delete_RelativePath_IsRefused(string folder)
    {
        var e = await DeleteFailsAsync(folder, WallpaperDeleteError.NotFound);

        Assert.EndsWith("is not an absolute folder path.", e.Message);
    }

    [Fact]
    public async Task Delete_MissingFolder_IsRefused()
    {
        var e = await DeleteFailsAsync(Path.Combine(library, "gone"), WallpaperDeleteError.NotFound);

        Assert.EndsWith("does not exist.", e.Message);
        Assert.Equal([("HDMI-A-1", rain)], store.Stored);
    }
}
