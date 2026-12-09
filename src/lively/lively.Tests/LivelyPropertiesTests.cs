using lively.Models.LivelyControls;
using lively.Models.Message;
using Newtonsoft.Json.Linq;

namespace lively.Tests;

public class LivelyPropertiesTests
{
    private static LivelyPropertiesDocument Sample() => LivelyPropertiesDocument.Parse(WallpaperFixture.LivelyPropertiesSample);

    private static T Control<T>(LivelyPropertiesDocument document, string name) where T : LivelyControl =>
        Assert.IsType<T>(document.Find(name));

    /// <summary>A wallpaper folder with images/one.jpg, images/two.png and images/skip.txt.</summary>
    private static TempDirectory WallpaperWithImages()
    {
        var temp = new TempDirectory();
        temp.WriteFile("jpg", "images", "one.jpg");
        temp.WriteFile("png", "images", "two.png");
        temp.WriteFile("text", "images", "skip.txt");
        return temp;
    }

    private static string Message(LivelyPropertiesDocument document, string name, JToken value, string folder = "/nonexistent")
    {
        var control = document.Find(name)!;
        return IpcMessageJson.Serialize(control.CreateMessage(control.ValidateValue(value, folder), folder));
    }

    [Fact]
    public void Parse_Sample_ReadsEveryControlInFileOrder()
    {
        var document = Sample();

        Assert.Equal(
            ["info", "speed", "glow", "mode", "tint", "caption", "bg", "zoom", "scale", "shuffle"],
            document.Controls.Select(control => control.Name));
        Assert.Equal(
            [typeof(LabelControl), typeof(SliderControl), typeof(CheckboxControl), typeof(DropdownControl), typeof(ColorControl),
             typeof(TextboxControl), typeof(FolderDropdownControl), typeof(SliderControl), typeof(ScalerDropdownControl), typeof(ButtonControl)],
            document.Controls.Select(control => control.GetType()));
        Assert.Equal("folderDropdown", document.Find("bg")!.Type);
        Assert.Equal("Speed", document.Find("speed")!.Text);
        Assert.Equal("Animation speed", document.Find("speed")!.Help);
        Assert.Equal(["a", "b", "c"], Control<DropdownControl>(document, "mode").Items);
        Assert.Equal("images", Control<FolderDropdownControl>(document, "bg").Folder);
        Assert.Equal("*.jpg|*.png", Control<FolderDropdownControl>(document, "bg").Filter);
        Assert.Equal(1, (int)document.Find("mode")!.CurrentValue!);
        Assert.Null(document.Find("missing"));
    }

    [Fact]
    public void Parse_StepDefaultsTo1_TextAndHelpOptional()
    {
        var zoom = Control<SliderControl>(Sample(), "zoom");

        Assert.Equal(1, zoom.Step);
        Assert.Equal(0.5, zoom.Min);
        Assert.Equal(3, zoom.Max);
        Assert.Null(zoom.Text);
        Assert.Null(zoom.Help);
        Assert.Equal(1.5, (double)zoom.CurrentValue!);
    }

    [Fact]
    public void Parse_TypeNamesAreCaseInsensitive()
    {
        var document = LivelyPropertiesDocument.Parse("""{ "a": { "type": "FolderDropDown" }, "b": { "type": "SLIDER" } }""");

        Assert.IsType<FolderDropdownControl>(document.Find("a"));
        Assert.IsType<SliderControl>(document.Find("b"));
    }

    [Fact]
    public void Parse_UnknownType_IsKeptAndNotSettable()
    {
        var document = LivelyPropertiesDocument.Parse("""{ "video": { "type": "videoPicker", "value": "a.mp4" }, "speed": { "type": "slider", "max": 10 } }""");

        var unknown = Control<UnknownControl>(document, "video");
        Assert.Equal("videoPicker", unknown.Type);
        Assert.False(unknown.IsSettable);
        Assert.Throws<LivelyPropertyException>(() => document.SetValue("video", "b.mp4"));
        Assert.Contains("videoPicker", document.ToJson());
        Assert.Equal(["video", "speed"], document.Controls.Select(control => control.Name));
    }

    [Fact]
    public void Parse_NonObjectControl_IsUnknown()
    {
        var document = LivelyPropertiesDocument.Parse("""{ "odd": 5, "list": [1, 2], "ok": { "type": "checkbox", "value": false } }""");

        Assert.False(Control<UnknownControl>(document, "odd").IsSettable);
        Assert.Null(document.Find("odd")!.Type);
        Assert.Null(document.Find("odd")!.CurrentValue);
        Assert.IsType<UnknownControl>(document.Find("list"));
        Assert.IsType<CheckboxControl>(document.Find("ok"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"a\": ")]
    [InlineData("not json")]
    [InlineData("{} {}")]
    public void Parse_InvalidJson_Throws(string json)
    {
        Assert.Throws<LivelyPropertyException>(() => LivelyPropertiesDocument.Parse(json));
    }

    [Theory]
    [InlineData("[ { \"type\": \"slider\" } ]")]
    [InlineData("42")]
    public void Parse_ArrayRoot_Throws(string json)
    {
        Assert.Throws<LivelyPropertyException>(() => LivelyPropertiesDocument.Parse(json));
    }

    [Fact]
    public void Validate_SliderClampsAndRejectsStrings()
    {
        var speed = Sample().Find("speed")!;

        Assert.Equal(75.0, (double)speed.ValidateValue(75, ""));
        Assert.Equal(100.0, (double)speed.ValidateValue(250.5, ""));
        Assert.Equal(0.0, (double)speed.ValidateValue(-3, ""));
        var ex = Assert.Throws<LivelyPropertyException>(() => speed.ValidateValue("75", ""));
        Assert.Contains("speed", ex.Message);
        Assert.Throws<LivelyPropertyException>(() => speed.ValidateValue(JValue.CreateNull(), ""));
        Assert.Throws<LivelyPropertyException>(() => speed.ValidateValue(double.NaN, ""));
        Assert.Throws<LivelyPropertyException>(() => speed.ValidateValue(true, ""));
    }

    [Fact]
    public void Validate_DropdownIndexRange()
    {
        var document = Sample();
        var mode = document.Find("mode")!;

        Assert.Equal(0, (int)mode.ValidateValue(0, ""));
        Assert.Equal(2, (int)mode.ValidateValue(2, ""));
        Assert.Throws<LivelyPropertyException>(() => mode.ValidateValue(3, ""));
        Assert.Throws<LivelyPropertyException>(() => mode.ValidateValue(-1, ""));
        Assert.Throws<LivelyPropertyException>(() => mode.ValidateValue(1.5, ""));
        Assert.Throws<LivelyPropertyException>(() => mode.ValidateValue("1", ""));
        Assert.Equal(3, (int)document.Find("scale")!.ValidateValue(3, ""));
        Assert.Throws<LivelyPropertyException>(() => document.Find("scale")!.ValidateValue(4, ""));
    }

    [Fact]
    public void Validate_ColorFormat()
    {
        var tint = Sample().Find("tint")!;

        Assert.Equal("#00ff7A", (string)tint.ValidateValue("#00ff7A", "")!);
        Assert.Throws<LivelyPropertyException>(() => tint.ValidateValue("00FF7A", ""));
        Assert.Throws<LivelyPropertyException>(() => tint.ValidateValue("#00FF7", ""));
        Assert.Throws<LivelyPropertyException>(() => tint.ValidateValue("#00FF7AFF", ""));
        Assert.Throws<LivelyPropertyException>(() => tint.ValidateValue("#GGGGGG", ""));
        Assert.Throws<LivelyPropertyException>(() => tint.ValidateValue(0xFF8800, ""));
    }

    [Fact]
    public void Validate_CheckboxRequiresBool()
    {
        var glow = Sample().Find("glow")!;

        Assert.False((bool)glow.ValidateValue(false, ""));
        Assert.Throws<LivelyPropertyException>(() => glow.ValidateValue("true", ""));
        Assert.Throws<LivelyPropertyException>(() => glow.ValidateValue(1, ""));
    }

    [Fact]
    public void Validate_TextboxLength()
    {
        var caption = Sample().Find("caption")!;

        Assert.Equal("", (string)caption.ValidateValue("", "")!);
        Assert.Equal(4096, ((string)caption.ValidateValue(new string('x', 4096), "")!).Length);
        Assert.Throws<LivelyPropertyException>(() => caption.ValidateValue(new string('x', 4097), ""));
        Assert.Throws<LivelyPropertyException>(() => caption.ValidateValue(12, ""));
    }

    [Fact]
    public void Validate_FolderDropdownRejectsPathsAndMissingFiles()
    {
        using var temp = WallpaperWithImages();
        temp.WriteFile("jpg", "images", "sub", "one.jpg");
        temp.WriteFile("jpg", "x");
        var bg = Sample().Find("bg")!;

        Assert.Equal("two.png", (string)bg.ValidateValue("two.png", temp.Path)!);
        foreach (var bad in new[] { "../x", "sub/one.jpg", "sub\\one.jpg", "missing.jpg", "skip.txt", "", "..", "." })
        {
            var ex = Assert.Throws<LivelyPropertyException>(() => bg.ValidateValue(bad, temp.Path));
            Assert.Contains("bg", ex.Message);
        }
        Assert.Throws<LivelyPropertyException>(() => bg.ValidateValue(1, temp.Path));
    }

    [Fact]
    public void ListFiles_MatchesFilterCaseInsensitively_SortsNames()
    {
        using var temp = WallpaperWithImages();
        temp.WriteFile("jpg", "images", "Big.JPG");
        temp.WriteFile("jpg", "images", "sub", "deep.jpg");
        temp.WriteFile("jpg", "images", "jpg");
        var bg = Control<FolderDropdownControl>(Sample(), "bg");

        Assert.Equal(["Big.JPG", "one.jpg", "two.png"], bg.ListFiles(temp.Path));

        var all = Control<FolderDropdownControl>(LivelyPropertiesDocument.Parse("""{ "f": { "type": "folderDropdown", "folder": "images/" } }"""), "f");
        Assert.Equal(["Big.JPG", "jpg", "one.jpg", "skip.txt", "two.png"], all.ListFiles(temp.Path));

        var missing = Control<FolderDropdownControl>(LivelyPropertiesDocument.Parse("""{ "f": { "type": "folderDropdown", "folder": "nothing", "filter": "*.jpg" } }"""), "f");
        Assert.Empty(missing.ListFiles(temp.Path));
    }

    [Theory]
    [InlineData("../")]
    [InlineData("..")]
    [InlineData("images/../../elsewhere")]
    [InlineData("/etc")]
    public void ListFiles_FolderOutsideWallpaper_Throws(string folder)
    {
        using var temp = WallpaperWithImages();
        var wallpaper = temp.CreateDirectory("wallpaper");
        temp.WriteFile("jpg", "wallpaper-sibling", "a.jpg");
        var json = new JObject { ["f"] = new JObject { ["type"] = "folderDropdown", ["folder"] = folder, ["filter"] = "*.jpg" } }.ToString();
        var control = Control<FolderDropdownControl>(LivelyPropertiesDocument.Parse(json), "f");

        Assert.Throws<LivelyPropertyException>(() => control.ListFiles(wallpaper));
        Assert.Throws<LivelyPropertyException>(() => control.ValidateValue("a.jpg", wallpaper));
    }

    [Fact]
    public void ListFiles_SiblingWithSamePrefix_IsOutside()
    {
        using var temp = new TempDirectory();
        var wallpaper = temp.CreateDirectory("wall");
        temp.WriteFile("jpg", "wallpaper", "a.jpg");
        var control = Control<FolderDropdownControl>(
            LivelyPropertiesDocument.Parse("""{ "f": { "type": "folderDropdown", "folder": "../wallpaper" } }"""), "f");

        Assert.Throws<LivelyPropertyException>(() => control.ListFiles(wallpaper));
    }

    [Fact]
    public void Validate_LabelIsRejected()
    {
        var document = Sample();
        var info = document.Find("info")!;

        Assert.False(info.IsSettable);
        Assert.Throws<LivelyPropertyException>(() => info.ValidateValue("x", ""));
        Assert.Throws<LivelyPropertyException>(() => document.SetValue("info", "x"));
        Assert.Throws<LivelyPropertyException>(() => document.SetValue("nope", 1));
    }

    [Fact]
    public void Validate_ButtonStoresNothing()
    {
        var document = Sample();
        var shuffle = document.Find("shuffle")!;

        Assert.True(shuffle.IsSettable);
        Assert.False(shuffle.StoresValue);
        Assert.Equal(JTokenType.Null, shuffle.ValidateValue("anything", "").Type);
        document.SetValue("shuffle", shuffle.ValidateValue(true, ""));
        Assert.Equal("Shuffle now", (string)LivelyPropertiesDocument.Parse(document.ToJson()).Find("shuffle")!.CurrentValue!);
    }

    [Fact]
    public void CreateMessage_EachTypeGivesItsLpMessage()
    {
        using var temp = WallpaperWithImages();
        var document = Sample();

        Assert.Equal("""{"Type":12,"Name":"speed","Value":75.0,"Step":1.0}""", Message(document, "speed", 75));
        Assert.Equal("""{"Type":12,"Name":"zoom","Value":3.0,"Step":1.0}""", Message(document, "zoom", 7));
        Assert.Equal("""{"Type":13,"Name":"caption","Value":"hi \"there\""}""", Message(document, "caption", "hi \"there\""));
        Assert.Equal("""{"Type":14,"Name":"mode","Value":2}""", Message(document, "mode", 2));
        Assert.Equal("""{"Type":15,"Name":"bg","Value":"images/two.png"}""", Message(document, "bg", "two.png", temp.Path));
        Assert.Equal("""{"Type":16,"Name":"shuffle","IsDefault":false}""", Message(document, "shuffle", JValue.CreateNull()));
        Assert.Equal("""{"Type":17,"Name":"tint","Value":"#00FF00"}""", Message(document, "tint", "#00FF00"));
        Assert.Equal("""{"Type":18,"Name":"glow","Value":false}""", Message(document, "glow", false));
        Assert.Equal("""{"Type":19,"Name":"scale","Value":3}""", Message(document, "scale", 3));
    }

    [Fact]
    public void CreateMessage_FolderWithBackslashes_UsesForwardSlashes()
    {
        using var temp = WallpaperWithImages();
        var document = LivelyPropertiesDocument.Parse("""{ "f": { "type": "folderDropdown", "folder": "images\\", "filter": "*.png" } }""");

        Assert.Equal("""{"Type":15,"Name":"f","Value":"images/two.png"}""", Message(document, "f", "two.png", temp.Path));
    }

    [Fact]
    public void ResetButtonName_MatchesUpstream()
    {
        Assert.Equal("lively_default_settings_reload", LivelyPropertiesDocument.ResetButtonName);
    }

    [Fact]
    public void SetValue_KeepsUnknownFieldsAndOrder()
    {
        var document = Sample();
        document.SetValue("glow", false);
        document.SetValue("speed", document.Find("speed")!.ValidateValue(80, ""));
        document.SetValue("caption", "2024-01-01T00:00:00");

        Assert.False((bool)document.Find("glow")!.CurrentValue!);
        var back = LivelyPropertiesDocument.Parse(document.ToJson());

        Assert.Equal(Sample().Controls.Select(control => control.Name), back.Controls.Select(control => control.Name));
        Assert.False((bool)back.Find("glow")!.CurrentValue!);
        Assert.Equal(80.0, (double)back.Find("speed")!.CurrentValue!);
        Assert.Equal("2024-01-01T00:00:00", (string)back.Find("caption")!.CurrentValue!);
        var glow = JObject.Parse(document.ToJson())["glow"]!;
        Assert.Equal(1, (int)glow["custom"]!);
        Assert.Equal(["type", "text", "value", "custom"], ((JObject)glow).Properties().Select(property => property.Name));
        Assert.Contains("\n", document.ToJson());
    }

    [Fact]
    public void MergeValues_KeepsValidCustomValuesAndAdoptsNewKeys()
    {
        using var temp = WallpaperWithImages();
        var original = LivelyPropertiesDocument.Parse(
            WallpaperFixture.LivelyPropertiesSample.Replace("\"info\":", "\"extra\": { \"type\": \"checkbox\", \"value\": true },\n  \"info\":"));
        var copy = Sample();
        copy.SetValue("speed", 20.0);
        copy.SetValue("glow", false);
        copy.SetValue("mode", 2);
        copy.SetValue("tint", "#123456");
        copy.SetValue("caption", "custom");
        copy.SetValue("bg", "two.png");
        copy.SetValue("scale", 3);

        var merged = LivelyPropertiesDocument.MergeValues(original, copy, temp.Path);

        Assert.Equal(20.0, (double)merged.Find("speed")!.CurrentValue!);
        Assert.False((bool)merged.Find("glow")!.CurrentValue!);
        Assert.Equal(2, (int)merged.Find("mode")!.CurrentValue!);
        Assert.Equal("#123456", (string)merged.Find("tint")!.CurrentValue!);
        Assert.Equal("custom", (string)merged.Find("caption")!.CurrentValue!);
        Assert.Equal("two.png", (string)merged.Find("bg")!.CurrentValue!);
        Assert.Equal(3, (int)merged.Find("scale")!.CurrentValue!);
        Assert.Equal(1.5, (double)merged.Find("zoom")!.CurrentValue!);
        Assert.True((bool)merged.Find("extra")!.CurrentValue!);
        Assert.Equal(original.Controls.Select(control => control.Name), merged.Controls.Select(control => control.Name));
        // The original document is not modified.
        Assert.Equal(50, (int)original.Find("speed")!.CurrentValue!);
    }

    [Fact]
    public void MergeValues_TypeChangedOrInvalidValue_UsesOriginal()
    {
        using var temp = WallpaperWithImages();
        var original = Sample();
        var copy = LivelyPropertiesDocument.Parse("""
            {
              "speed": { "type": "textbox", "value": "fast" },
              "glow": { "type": "CHECKBOX", "value": false },
              "mode": { "type": "dropdown", "value": 7, "items": [ "a", "b", "c", "d", "e", "f", "g", "h" ] },
              "tint": { "type": "color", "value": "red" },
              "caption": { "type": "textbox" },
              "bg": { "type": "folderDropdown", "value": "skip.txt", "folder": "images", "filter": "*.txt" },
              "zoom": { "type": "slider", "value": 99, "min": 0, "max": 100 },
              "gone": { "type": "slider", "value": 5 }
            }
            """);

        var merged = LivelyPropertiesDocument.MergeValues(original, copy, temp.Path);

        Assert.Equal(50, (double)merged.Find("speed")!.CurrentValue!);
        Assert.False((bool)merged.Find("glow")!.CurrentValue!);
        Assert.Equal(1, (int)merged.Find("mode")!.CurrentValue!);
        Assert.Equal("#FF8800", (string)merged.Find("tint")!.CurrentValue!);
        Assert.Equal("hello", (string)merged.Find("caption")!.CurrentValue!);
        Assert.Equal("one.jpg", (string)merged.Find("bg")!.CurrentValue!);
        // Still a slider: the saved value is clamped into the original's range.
        Assert.Equal(3.0, (double)merged.Find("zoom")!.CurrentValue!);
        Assert.Null(merged.Find("gone"));
    }

    [Fact]
    public void MergeValues_DoesNotTouchButtonsAndLabels()
    {
        var original = Sample();
        var copy = LivelyPropertiesDocument.Parse("""
            {
              "info": { "type": "label", "value": "Old label" },
              "shuffle": { "type": "button", "value": "Old button" }
            }
            """);

        var merged = LivelyPropertiesDocument.MergeValues(original, copy, "/nonexistent");

        Assert.Equal("Sample wallpaper settings", (string)merged.Find("info")!.CurrentValue!);
        Assert.Equal("Shuffle now", (string)merged.Find("shuffle")!.CurrentValue!);
    }
}
