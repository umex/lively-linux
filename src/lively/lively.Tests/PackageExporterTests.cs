using ICSharpCode.SharpZipLib.Zip;
using lively.Common;
using lively.Common.Helpers.Storage;
using lively.Core.Library;
using lively.Models;
using Newtonsoft.Json.Linq;

namespace lively.Tests;

public sealed class PackageExporterTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly PackageExporter exporter = new();

    public void Dispose() => tmp.Dispose();

    private static LibraryModel Model(string folder) => LibraryScanner.ScanFolder(folder) ?? throw new InvalidOperationException("not a wallpaper");

    private static string[] ZipEntries(string zip)
    {
        using var zf = new ZipFile(zip);
        return zf.Cast<ZipEntry>().Select(e => e.Name).Order(StringComparer.Ordinal).ToArray();
    }

    private static string ZipText(string zip, string entry)
    {
        using var zf = new ZipFile(zip);
        using var reader = new StreamReader(zf.GetInputStream(zf.GetEntry(entry)));
        return reader.ReadToEnd();
    }

    private static string[] Files(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Export_PutsTheFolderAtTheTopLevel_AndImportsBack()
    {
        var source = WallpaperFixture.CreateLivelyProperties(tmp, "library/props", "Props");
        var zip = tmp.Combine("out", "props.zip");
        Directory.CreateDirectory(tmp.Combine("out"));

        await exporter.ExportAsync(Model(source), zip);

        Assert.Equal(["LivelyInfo.json", "LivelyProperties.json", "images/one.jpg", "images/skip.txt", "images/two.png", "index.html"], ZipEntries(zip));
        Assert.Equal(["props.zip"], Directory.GetFileSystemEntries(tmp.Combine("out")).Select(Path.GetFileName));

        var imported = await new PackageImporter(tmp.Combine("other-library")).ImportAsync(zip);
        Assert.Equal(Files(source), Files(imported));
        foreach (var file in Files(source))
        {
            Assert.Equal(File.ReadAllText(Path.Combine(source, file)), File.ReadAllText(Path.Combine(imported, file)));
        }
        Assert.Equal("Props", Model(imported).Title);
    }

    [Fact]
    public async Task Export_VideoWallpaper_RoundTrips()
    {
        var source = WallpaperFixture.Create(tmp, "rain", "Rain");
        var zip = tmp.Combine("rain.zip");

        await exporter.ExportAsync(Model(source), zip);

        Assert.Equal(["LivelyInfo.json", "thumb.jpg", "wallpaper.mp4"], ZipEntries(zip));
        var imported = Model(await new PackageImporter(tmp.Combine("other-library")).ImportAsync(zip));
        Assert.Equal(WallpaperType.video, imported.LivelyInfo.Type);
        Assert.Equal("video", File.ReadAllText(imported.FilePath));
    }

    [Fact]
    public async Task Export_VideoWallpaperWithPreview_CarriesThePreview()
    {
        var source = WallpaperFixture.Create(tmp, "rain", "Rain");
        File.WriteAllText(Path.Combine(source, VideoImporter.PreviewFileName), "gif");
        var infoPath = Path.Combine(source, "LivelyInfo.json");
        var info = JsonStorage<LivelyInfoModel>.LoadData(infoPath);
        info.Preview = VideoImporter.PreviewFileName;
        JsonStorage<LivelyInfoModel>.StoreData(infoPath, info);
        var zip = tmp.Combine("rain.zip");

        await exporter.ExportAsync(Model(source), zip);

        Assert.Equal(["LivelyInfo.json", "preview.gif", "thumb.jpg", "wallpaper.mp4"], ZipEntries(zip));
        var imported = Model(await new PackageImporter(tmp.Combine("other-library")).ImportAsync(zip));
        Assert.NotNull(imported.PreviewClipPath);
        Assert.Equal("gif", File.ReadAllText(imported.PreviewClipPath));
        Assert.Equal("preview.gif", imported.LivelyInfo.Preview);
    }

    [Fact]
    public async Task Export_UrlWallpaper_HasOnlyItsLivelyInfo()
    {
        var folder = new WebImporter(tmp.Combine("library")).AddUrl("https://example.com/aquarium");
        var zip = tmp.Combine("site.zip");

        await exporter.ExportAsync(Model(folder), zip);

        Assert.Equal(["LivelyInfo.json"], ZipEntries(zip));
        var imported = Model(await new PackageImporter(tmp.Combine("other-library")).ImportAsync(zip));
        Assert.Equal(WallpaperType.url, imported.LivelyInfo.Type);
        Assert.Equal("https://example.com/aquarium", imported.FilePath);
    }

    [Fact]
    public async Task Export_AbsolutePathWallpaper_CarriesItsFileAndARelativeLivelyInfo()
    {
        var video = tmp.WriteFile("clip data", "videos", "clip.mp4");
        tmp.WriteFile("{}", "videos", "LivelyProperties.json");
        tmp.WriteFile("unrelated", "videos", "other.mp4");
        var folder = tmp.CreateDirectory("library", "clip");
        File.WriteAllText(Path.Combine(folder, "thumb.jpg"), "image");
        var infoPath = Path.Combine(folder, "LivelyInfo.json");
        // Upstream's old auto-generated tiles stored every path absolutely.
        JsonStorage<LivelyInfoModel>.StoreData(infoPath, new LivelyInfoModel
        {
            Title = "Clip",
            Author = "someone",
            Type = WallpaperType.video,
            FileName = video,
            Thumbnail = Path.Combine(folder, "thumb.jpg"),
            Preview = Path.Combine(folder, "missing.gif"),
            IsAbsolutePath = true,
        });
        var before = File.ReadAllText(infoPath);
        var zip = tmp.Combine("clip.zip");

        await exporter.ExportAsync(Model(folder), zip);

        Assert.Equal(["LivelyInfo.json", "LivelyProperties.json", "clip.mp4", "thumb.jpg"], ZipEntries(zip));
        var info = JObject.Parse(ZipText(zip, "LivelyInfo.json"));
        Assert.Equal("clip.mp4", (string?)info["FileName"]);
        Assert.False((bool)info["IsAbsolutePath"]!);
        Assert.Equal("thumb.jpg", (string?)info["Thumbnail"]);
        Assert.Equal(JTokenType.Null, info["Preview"]!.Type);
        Assert.Equal("someone", (string?)info["Author"]);
        Assert.Equal("clip data", ZipText(zip, "clip.mp4"));
        // The library folder is unchanged.
        Assert.Equal(before, File.ReadAllText(infoPath));
        Assert.Equal(["LivelyInfo.json", "thumb.jpg"], Files(folder));

        var imported = Model(await new PackageImporter(tmp.Combine("other-library")).ImportAsync(zip));
        Assert.False(imported.LivelyInfo.IsAbsolutePath);
        Assert.Equal("clip data", File.ReadAllText(imported.FilePath));
    }

    [Theory]
    [InlineData(WallpaperType.web)]
    [InlineData(WallpaperType.webaudio)]
    public async Task Export_AbsolutePathWebWallpaper_IsRefused(WallpaperType type)
    {
        var page = tmp.WriteFile("<html></html>", "pages", "index.html");
        var folder = tmp.CreateDirectory("library", "page");
        JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(folder, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = "Page",
            Type = type,
            FileName = page,
            IsAbsolutePath = true,
        });
        Directory.CreateDirectory(tmp.Combine("out"));

        var e = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(folder), tmp.Combine("out", "page.zip")));

        Assert.StartsWith($"\"Page\" is a web page outside the library ({page})", e.Message);
        Assert.Empty(Directory.GetFileSystemEntries(tmp.Combine("out")));
    }

    [Fact]
    public async Task Export_AbsolutePathWallpaperWithoutItsFile_Fails()
    {
        var folder = tmp.CreateDirectory("library", "clip");
        JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(folder, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = "Clip",
            Type = WallpaperType.video,
            FileName = tmp.Combine("videos", "gone.mp4"),
            IsAbsolutePath = true,
        });

        var e = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(folder), tmp.Combine("clip.zip")));

        Assert.Contains("gone.mp4", e.Message);
        Assert.False(File.Exists(tmp.Combine("clip.zip")));
    }

    [Fact]
    public async Task Export_ReplacesAnExistingFile()
    {
        var source = WallpaperFixture.Create(tmp, "rain", "Rain");
        var zip = tmp.WriteFile("old", "rain.zip");

        await exporter.ExportAsync(Model(source), zip);

        Assert.Equal(["LivelyInfo.json", "thumb.jpg", "wallpaper.mp4"], ZipEntries(zip));
    }

    [Fact]
    public async Task Export_Failure_KeepsTheOldFileAndLeavesNoTemporaryFile()
    {
        var source = WallpaperFixture.Create(tmp, "library/rain", "Rain");
        var zip = tmp.WriteFile("old", "out", "rain.zip");
        exporter.Written = _ => throw new IOException("disk full");

        var e = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(source), zip));

        Assert.Equal("\"Rain\" could not be exported: disk full", e.Message);
        Assert.Equal("old", File.ReadAllText(zip));
        Assert.Equal(["rain.zip"], Directory.GetFileSystemEntries(tmp.Combine("out")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Export_Cancelled_LeavesNothing()
    {
        var source = WallpaperFixture.Create(tmp, "library/rain", "Rain");
        Directory.CreateDirectory(tmp.Combine("out"));
        using var cts = new CancellationTokenSource();
        exporter.Written = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.ExportAsync(Model(source), tmp.Combine("out", "rain.zip"), cts.Token));

        Assert.Empty(Directory.GetFileSystemEntries(tmp.Combine("out")));
    }

    [Fact]
    public async Task Export_SkipsLinks()
    {
        var source = WallpaperFixture.Create(tmp, "rain", "Rain");
        File.CreateSymbolicLink(Path.Combine(source, "secret.txt"), tmp.WriteFile("secret", "outside", "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(source, "outside"), tmp.Combine("outside"));
        var zip = tmp.Combine("rain.zip");

        await exporter.ExportAsync(Model(source), zip);

        Assert.Equal(["LivelyInfo.json", "thumb.jpg", "wallpaper.mp4"], ZipEntries(zip));
    }

    [Theory]
    [InlineData("relative.zip")]
    [InlineData("")]
    [InlineData("/somewhere/")]
    public async Task Export_ToANonAbsoluteFilePath_Fails(string path)
    {
        var source = WallpaperFixture.Create(tmp, "rain", "Rain");

        var e = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(source), path));

        Assert.EndsWith("is not an absolute file path.", e.Message);
    }

    [Fact]
    public async Task Export_IntoAMissingFolderOrTheWallpaper_Fails()
    {
        var source = WallpaperFixture.Create(tmp, "rain", "Rain");

        var missing = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(source), tmp.Combine("nope", "rain.zip")));
        var inside = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(source), Path.Combine(source, "rain.zip")));
        var folder = await Assert.ThrowsAsync<PackageExportException>(() => exporter.ExportAsync(Model(source), source));

        Assert.EndsWith("does not exist.", missing.Message);
        Assert.Equal("\"rain.zip\" cannot be written into the wallpaper's own folder.", inside.Message);
        Assert.EndsWith("is a folder.", folder.Message);
        Assert.Equal(["LivelyInfo.json", "thumb.jpg", "wallpaper.mp4"], Files(source));
    }
}
