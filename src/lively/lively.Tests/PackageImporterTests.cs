using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using lively.Common;
using lively.Common.Helpers.Storage;
using lively.Core.Library;
using lively.Models;
using Newtonsoft.Json;

namespace lively.Tests;

public sealed class PackageImporterTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly string wallpapers;
    private readonly PackageImporter importer;

    public PackageImporterTests()
    {
        wallpapers = tmp.Combine("library", "wallpapers");
        importer = new PackageImporter(wallpapers);
    }

    public void Dispose() => tmp.Dispose();

    /// <summary>LivelyInfo.json text as upstream writes it (Type as a number).</summary>
    internal static string Info(string? title, WallpaperType type, string? fileName, string? thumbnail = null, bool absolute = false,
        string? preview = null, string? author = null) =>
        JsonConvert.SerializeObject(new
        {
            AppVersion = "2.1.0.0",
            Title = title,
            Thumbnail = thumbnail,
            Preview = preview,
            Desc = "a description",
            Author = author,
            License = "MIT",
            Contact = "https://example.com",
            Type = (int)type,
            FileName = fileName,
            Arguments = (string?)null,
            IsAbsolutePath = absolute,
        }, Formatting.Indented);

    /// <summary>Writes a zip with the entries (names used verbatim; a name ending in "/" is a folder entry).</summary>
    internal static string CreateZip(string path, params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        // No name transform: names such as "/abs" or "../x" are written as they are.
        using var zs = new ZipOutputStream(fs) { NameTransform = null };
        foreach (var (name, content) in entries)
        {
            zs.PutNextEntry(new ZipEntry(name));
            if (!name.EndsWith('/'))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                zs.Write(bytes, 0, bytes.Length);
            }
            zs.CloseEntry();
        }
        return path;
    }

    private string Package(params (string Name, string Content)[] entries) => CreateZip(tmp.Combine("in", "package.zip"), entries);

    private string WebPackage(string title = "Fluid Simulation") => Package(
        ("LivelyInfo.json", Info(title, WallpaperType.web, "index.html", thumbnail: "thumbnail.jpg", author: "Pavel Dobryakov")),
        ("index.html", "<html></html>"),
        ("thumbnail.jpg", "jpg"),
        ("js/", ""),
        ("js/script.js", "console.log(1);"));

    /// <summary>Every file and folder under the library, hidden ones included, relative to it.</summary>
    private string[] LibraryEntries() => Directory.Exists(wallpapers)
        ? Directory.GetFileSystemEntries(wallpapers, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(wallpapers, f)).Order(StringComparer.Ordinal).ToArray()
        : [];

    private async Task<string> ImportFailsAsync(string path)
    {
        var e = await Assert.ThrowsAsync<PackageImportException>(() => importer.ImportAsync(path));
        Assert.Empty(LibraryEntries());
        return e.Message;
    }

    [Fact]
    public async Task WebPackage_IsExtractedIntoAFolderNamedAfterItsTitle()
    {
        var zip = WebPackage();

        var folder = await importer.ImportAsync(zip);

        Assert.Equal(Path.Combine(wallpapers, "fluid-simulation"), folder);
        Assert.Equal(["fluid-simulation", "fluid-simulation/LivelyInfo.json", "fluid-simulation/index.html", "fluid-simulation/js",
            "fluid-simulation/js/script.js", "fluid-simulation/thumbnail.jpg"], LibraryEntries());
        // Kept as it was: nothing needed fixing.
        Assert.Equal(Info("Fluid Simulation", WallpaperType.web, "index.html", thumbnail: "thumbnail.jpg", author: "Pavel Dobryakov"),
            File.ReadAllText(Path.Combine(folder, "LivelyInfo.json")));
        var item = LibraryScanner.ScanFolder(folder);
        Assert.NotNull(item);
        Assert.Equal(WallpaperType.web, item.LivelyInfo.Type);
        Assert.Equal(Path.Combine(folder, "index.html"), item.FilePath);
        Assert.Equal(Path.Combine(folder, "thumbnail.jpg"), item.ThumbnailPath);
        Assert.True(File.Exists(zip));
    }

    [Theory]
    [InlineData(WallpaperType.video, "clip.mp4")]
    [InlineData(WallpaperType.gif, "loop.gif")]
    [InlineData(WallpaperType.webaudio, "index.html")]
    public async Task OtherPlayableTypes_AreImported(WallpaperType type, string file)
    {
        var folder = await importer.ImportAsync(Package(("LivelyInfo.json", Info("Clip", type, file)), (file, "data")));

        Assert.Equal(type, LibraryScanner.ScanFolder(folder)!.LivelyInfo.Type);
    }

    [Fact]
    public async Task UrlPackage_IsImportedWithoutAFile()
    {
        var folder = await importer.ImportAsync(Package(("LivelyInfo.json", Info("Aquarium", WallpaperType.url, "https://example.com/aquarium"))));

        var item = LibraryScanner.ScanFolder(folder)!;
        Assert.Equal(WallpaperType.url, item.LivelyInfo.Type);
        Assert.Equal("https://example.com/aquarium", item.FilePath);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@example.com/")]
    [InlineData(null)]
    public async Task UrlPackage_WithAnUnusableAddress_IsRefused(string? address)
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Site", WallpaperType.url, address))));

        Assert.Contains("address is not usable", message);
        Assert.DoesNotContain("secret", message);
    }

    [Theory]
    [InlineData(WallpaperType.app)]
    [InlineData(WallpaperType.unity)]
    [InlineData(WallpaperType.godot)]
    [InlineData(WallpaperType.bizhawk)]
    [InlineData(WallpaperType.unityaudio)]
    [InlineData(WallpaperType.videostream)]
    [InlineData(WallpaperType.picture)]
    public async Task UnsupportedType_IsRefusedNamingTheType(WallpaperType type)
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Game", type, "game.exe")), ("game.exe", "MZ")));

        Assert.Equal($"\"package.zip\" is a wallpaper of type {type}, which lively-linux cannot play; only video, gif, web, webaudio and url wallpapers can be imported.", message);
    }

    [Fact]
    public async Task UnknownTypeNumber_IsRefused()
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Future", (WallpaperType)42, "index.html")), ("index.html", "")));

        Assert.Contains("type 42", message);
    }

    [Fact]
    public async Task MissingLivelyInfo_IsRefused()
    {
        var message = await ImportFailsAsync(Package(("index.html", "<html></html>")));

        Assert.Equal("\"package.zip\" is not a Lively wallpaper package: it has no LivelyInfo.json at its top level.", message);
    }

    [Fact]
    public async Task LivelyInfoInATopFolder_IsRefusedNamingTheFolder()
    {
        var message = await ImportFailsAsync(Package(
            ("WebGL-Fluid-Simulation-lively/LivelyInfo.json", Info("Fluid", WallpaperType.web, "index.html")),
            ("WebGL-Fluid-Simulation-lively/index.html", "")));

        Assert.Contains("in the folder \"WebGL-Fluid-Simulation-lively\", not at the top level", message);
    }

    [Fact]
    public async Task LivelyInfoInOtherLetterCase_IsAcceptedAndRenamed()
    {
        var folder = await importer.ImportAsync(Package(("livelyinfo.json", Info("Rain", WallpaperType.video, "rain.mp4")), ("rain.mp4", "v")));

        Assert.True(File.Exists(Path.Combine(folder, "LivelyInfo.json")));
        Assert.False(File.Exists(Path.Combine(folder, "livelyinfo.json")));
        Assert.NotNull(LibraryScanner.ScanFolder(folder));
    }

    [Fact]
    public async Task TwoLivelyInfosDifferingInCase_AreRefused()
    {
        var message = await ImportFailsAsync(Package(
            ("LivelyInfo.json", Info("Rain", WallpaperType.video, "rain.mp4")),
            ("livelyinfo.json", Info("Other", WallpaperType.app, "game.exe")),
            ("rain.mp4", "v")));

        Assert.Equal("\"package.zip\" has more than one LivelyInfo.json at its top level (LivelyInfo.json, livelyinfo.json).", message);
    }

    [Fact]
    public async Task EncryptedEntry_IsRefused()
    {
        var zip = tmp.Combine("in", "locked.zip");
        Directory.CreateDirectory(tmp.Combine("in"));
        using (var fs = File.Create(zip))
        using (var zs = new ZipOutputStream(fs) { Password = "secret" })
        {
            foreach (var (entry, content) in new[] { ("LivelyInfo.json", Info("Locked", WallpaperType.web, "index.html")), ("index.html", "") })
            {
                zs.PutNextEntry(new ZipEntry(entry));
                var bytes = Encoding.UTF8.GetBytes(content);
                zs.Write(bytes, 0, bytes.Length);
                zs.CloseEntry();
            }
        }

        var message = await ImportFailsAsync(zip);

        Assert.Equal("\"locked.zip\" is password protected.", message);
    }

    [Fact]
    public async Task UnreadableLivelyInfo_IsRefused()
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", "{ not json"), ("index.html", "")));

        Assert.StartsWith("The LivelyInfo.json of \"package.zip\" cannot be read", message);
    }

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("js/../../escaped.txt")]
    [InlineData("/tmp/lively-escaped.txt")]
    public async Task EntryOutsideTheFolder_IsRefusedAndNothingIsWritten(string entry)
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Evil", WallpaperType.web, "index.html")), ("index.html", ""), (entry, "evil")));

        Assert.StartsWith("\"package.zip\" is not a usable zip archive", message);
        Assert.False(File.Exists(tmp.Combine("library", "escaped.txt")));
        Assert.False(File.Exists(tmp.Combine("escaped.txt")));
        Assert.False(File.Exists("/tmp/lively-escaped.txt"));
    }

    [Theory]
    [InlineData("../outside.html")]
    [InlineData("missing.html")]
    [InlineData("")]
    [InlineData("js")]
    public async Task WallpaperFileNotInThePackage_IsRefused(string fileName)
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Page", WallpaperType.web, fileName)), ("js/a.js", "")));

        Assert.Equal($"The wallpaper file \"{fileName}\" named in the LivelyInfo.json of \"package.zip\" is not in the package.", message);
    }

    [Fact]
    public async Task AbsoluteWallpaperFile_IsRefused()
    {
        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Clip", WallpaperType.video, "/home/someone/clip.mp4", absolute: true)), ("clip.mp4", "")));

        Assert.Contains("absolute path", message);
    }

    [Fact]
    public async Task MissingPicturesAndTitle_AreFixedInLivelyInfo()
    {
        var folder = await importer.ImportAsync(Package(
            ("LivelyInfo.json", Info("  ", WallpaperType.web, "index.html", thumbnail: "gone.jpg", preview: "../escaped.gif")),
            ("index.html", "")));

        var info = JsonStorage<LivelyInfoModel>.LoadData(Path.Combine(folder, "LivelyInfo.json"));
        Assert.Equal("package", info.Title);
        Assert.Null(info.Thumbnail);
        Assert.Null(info.Preview);
        Assert.Equal("MIT", info.License);
        Assert.Equal(Path.Combine(wallpapers, "package"), folder);
    }

    [Fact]
    public async Task TitleClash_GetsANumberedFolder()
    {
        var first = await importer.ImportAsync(WebPackage());
        var second = await importer.ImportAsync(WebPackage());

        Assert.Equal(Path.Combine(wallpapers, "fluid-simulation"), first);
        Assert.Equal(Path.Combine(wallpapers, "fluid-simulation-2"), second);
    }

    [Fact]
    public async Task MoreThanTheSizeLimit_IsRefused()
    {
        importer.MaxSize = 1000;

        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Big", WallpaperType.web, "index.html")), ("index.html", new string('x', 2000))));

        Assert.Contains("once extracted", message);
    }

    [Fact]
    public async Task MoreThanTheEntryLimit_IsRefused()
    {
        importer.MaxEntries = 3;

        var message = await ImportFailsAsync(Package(("LivelyInfo.json", Info("Many", WallpaperType.web, "index.html")),
            ("index.html", ""), ("a.js", ""), ("b.js", "")));

        Assert.Equal("\"package.zip\" has 4 entries, more than the 3 a wallpaper package may have.", message);
    }

    [Fact]
    public async Task NotAZip_IsRefused()
    {
        var message = await ImportFailsAsync(tmp.WriteFile("just text", "in", "fake.zip"));

        Assert.StartsWith("\"fake.zip\" is not a usable zip archive", message);
    }

    [Theory]
    [InlineData("relative/package.zip")]
    [InlineData("")]
    public async Task RelativePath_IsRefused(string path)
    {
        var message = await ImportFailsAsync(path);

        Assert.Contains("is not an absolute file path", message);
    }

    [Fact]
    public async Task MissingFile_IsRefused()
    {
        var message = await ImportFailsAsync(tmp.Combine("in", "missing.zip"));

        Assert.EndsWith("does not exist.", message);
    }

    [Fact]
    public async Task FailureAfterExtraction_RemovesTheWorkFolder()
    {
        string? work = null;
        importer.Extracted = folder =>
        {
            work = folder;
            throw new IOException("disk full");
        };

        var message = await ImportFailsAsync(WebPackage());

        Assert.Equal("\"package.zip\" could not be imported: disk full", message);
        Assert.StartsWith(PackageImporter.WorkFolderPrefix, Path.GetFileName(work));
        Assert.Equal(wallpapers, Path.GetDirectoryName(work));
    }

    [Fact]
    public async Task Cancelled_RemovesTheWorkFolder()
    {
        using var cts = new CancellationTokenSource();
        importer.Extracted = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.ImportAsync(WebPackage(), cts.Token));

        Assert.Empty(LibraryEntries());
    }
}
