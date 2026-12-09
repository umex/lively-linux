using lively.Common;
using lively.Core.Library;
using lively.Core.Wallpapers;
using lively.Models;
using Newtonsoft.Json.Linq;

namespace lively.Tests;

public sealed class LivelyPropertiesStoreTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly string root;
    private readonly LivelyPropertiesStore store;

    public LivelyPropertiesStoreTests()
    {
        root = tmp.Combine("wpdata");
        store = new LivelyPropertiesStore(root);
    }

    public void Dispose() => tmp.Dispose();

    private LibraryModel Model(string folder = "props") =>
        LibraryScanner.ScanFolder(WallpaperFixture.CreateLivelyProperties(tmp, folder, "Props"))!;

    private void SetSpeed(string copy, int value)
    {
        var doc = store.Read(copy);
        doc.SetValue("speed", new JValue(value));
        store.Write(copy, doc);
    }

    private double Speed(string copy) => (double)store.Read(copy).Find("speed").CurrentValue;

    [Fact]
    public void EnsureCopy_CreatesPerFolderAndDisplay()
    {
        var model = Model();

        var copy = store.EnsureCopy(model, "DP-1");
        var other = store.EnsureCopy(model, "HDMI-A-1");

        Assert.Equal(Path.Combine(root, "props", "DP-1", "LivelyProperties.json"), copy);
        Assert.Equal(Path.Combine(root, "props", "HDMI-A-1", "LivelyProperties.json"), other);
        Assert.Equal(copy, store.CopyPathFor(model, "DP-1"));
        Assert.Equal(File.ReadAllText(model.LivelyPropertyPath), File.ReadAllText(copy!));
        Assert.Equal(File.ReadAllText(model.LivelyPropertyPath), File.ReadAllText(other!));
        Assert.False(File.Exists(copy + ".tmp"));
    }

    [Fact]
    public void EnsureCopy_KeepsCustomisedValue()
    {
        var model = Model();
        var copy = store.EnsureCopy(model, "DP-1")!;
        SetSpeed(copy, 75);
        var written = File.GetLastWriteTimeUtc(copy);
        var text = File.ReadAllText(copy);

        Assert.Equal(copy, store.EnsureCopy(model, "DP-1"));

        Assert.Equal(75, Speed(copy));
        Assert.Equal(text, File.ReadAllText(copy));
        Assert.Equal(written, File.GetLastWriteTimeUtc(copy));
        Assert.Equal(50, (double)JObject.Parse(File.ReadAllText(model.LivelyPropertyPath))["speed"]!["value"]!);
    }

    [Fact]
    public void EnsureCopy_MergesNewControlsAndDropsRemoved()
    {
        var model = Model();
        var copy = store.EnsureCopy(model, "DP-1")!;
        var saved = store.Read(copy);
        saved.SetValue("speed", new JValue(75));
        saved.SetValue("bg", new JValue("two.png"));
        store.Write(copy, saved);
        // A wallpaper update: caption removed, extra added.
        var original = JObject.Parse(File.ReadAllText(model.LivelyPropertyPath));
        original.Remove("caption");
        original["extra"] = new JObject { ["type"] = "checkbox", ["text"] = "Extra", ["value"] = false };
        File.WriteAllText(model.LivelyPropertyPath, original.ToString());

        store.EnsureCopy(model, "DP-1");

        var doc = store.Read(copy);
        Assert.Equal(75, (double)doc.Find("speed").CurrentValue);
        Assert.Null(doc.Find("caption"));
        Assert.False((bool)doc.Find("extra").CurrentValue);
        Assert.Equal("two.png", (string?)doc.Find("bg").CurrentValue);
    }

    [Fact]
    public void EnsureCopy_UnreadableCopyIsReplaced()
    {
        var model = Model();
        var copy = store.EnsureCopy(model, "DP-1")!;
        File.WriteAllText(copy, "{ not json");

        Assert.Equal(copy, store.EnsureCopy(model, "DP-1"));

        Assert.Equal(File.ReadAllText(model.LivelyPropertyPath), File.ReadAllText(copy));
    }

    [Fact]
    public void EnsureCopy_InvalidOriginal_Throws()
    {
        var model = Model();
        File.WriteAllText(model.LivelyPropertyPath, "[1, 2]");

        Assert.Throws<lively.Models.LivelyControls.LivelyPropertyException>(() => store.EnsureCopy(model, "DP-1"));
    }

    [Fact]
    public void Reset_RestoresOriginal()
    {
        var model = Model();
        var copy = store.EnsureCopy(model, "DP-1")!;
        SetSpeed(copy, 75);

        store.Reset(model, "DP-1");

        Assert.Equal(50, Speed(copy));
        Assert.Equal(File.ReadAllText(model.LivelyPropertyPath), File.ReadAllText(copy));
    }

    [Fact]
    public void NoPropertiesFile_GivesNull()
    {
        var model = LibraryScanner.ScanFolder(WallpaperFixture.CreateWeb(tmp, "plain", "Plain"))!;
        Assert.Null(store.EnsureCopy(model, "DP-1"));

        var site = new LibraryModel(new LivelyInfoModel { Title = "Site", Type = WallpaperType.url, FileName = "https://example.com/" }, tmp.CreateDirectory("site"));
        Assert.Null(store.CopyPathFor(site, "DP-1"));
        Assert.Null(store.EnsureCopy(site, "DP-1"));

        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void DisplayIdIsSanitised()
    {
        var model = Model();

        var copy = store.EnsureCopy(model, "HDMI-A-1/x");
        var dots = store.CopyPathFor(model, "..");

        Assert.Equal(Path.Combine(root, "props", "HDMI-A-1_x", "LivelyProperties.json"), copy);
        Assert.False(Directory.Exists(Path.Combine(root, "props", "HDMI-A-1")));
        Assert.Equal(Path.Combine(root, "props", "_", "LivelyProperties.json"), dots);
    }
}
