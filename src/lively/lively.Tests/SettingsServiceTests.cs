using lively.Core.Settings;
using lively.Models;
using Newtonsoft.Json.Linq;

namespace lively.Tests;

public class SettingsServiceTests
{
    [Fact]
    public void MissingFile_GivesFirstRunDefaultsAndSaves()
    {
        using var tmp = new TempDirectory();
        var path = tmp.Combine("config", "Settings.json");

        var service = new JsonSettingsService(path);

        Assert.True(service.Settings.IsFirstRun);
        Assert.Equal(0, service.Settings.WallpaperVolume);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Replace_SavesAndRaisesChanged()
    {
        using var tmp = new TempDirectory();
        var path = tmp.Combine("Settings.json");
        var service = new JsonSettingsService(path);
        SettingsModel? raised = null;
        service.SettingsChanged += (_, s) => raised = s;

        var updated = new SettingsModel { Language = "de-DE", Startup = true };
        service.Replace(updated);

        Assert.Same(updated, raised);
        Assert.Same(updated, service.Settings);
        var reloaded = new JsonSettingsService(path);
        Assert.Equal("de-DE", reloaded.Settings.Language);
        Assert.True(reloaded.Settings.Startup);
        Assert.False(reloaded.Settings.IsFirstRun);
    }

    [Fact]
    public void NewSettings_HaveAnimatedPreviewsTrayIconAndCloseToTrayOn()
    {
        using var tmp = new TempDirectory();

        var service = new JsonSettingsService(tmp.Combine("Settings.json"));

        Assert.True(service.Settings.AnimatedPreviews);
        Assert.True(service.Settings.ShowTrayIcon);
        Assert.True(service.Settings.CloseToTray);
        var saved = JObject.Parse(File.ReadAllText(tmp.Combine("Settings.json")));
        Assert.True(saved.Value<bool>(nameof(SettingsModel.AnimatedPreviews)));
        Assert.True(saved.Value<bool>(nameof(SettingsModel.ShowTrayIcon)));
        Assert.True(saved.Value<bool>(nameof(SettingsModel.CloseToTray)));
    }

    [Fact]
    public void FileWithoutTheNewSettings_LoadsThemOn()
    {
        using var tmp = new TempDirectory();
        // A Settings.json written before AnimatedPreviews, ShowTrayIcon and CloseToTray existed.
        var path = tmp.WriteFile(
            """{"AppVersion":"1.0.0.0","Language":"en-US","Startup":true,"IsFirstRun":false,"WallpaperVolume":30}""",
            "Settings.json");

        var service = new JsonSettingsService(path);

        Assert.True(service.Settings.AnimatedPreviews);
        Assert.True(service.Settings.ShowTrayIcon);
        Assert.True(service.Settings.CloseToTray);
        Assert.True(service.Settings.Startup);
        Assert.Equal(30, service.Settings.WallpaperVolume);
    }

    [Fact]
    public void FileWithTheNewSettingsOff_KeepsThemOff()
    {
        using var tmp = new TempDirectory();
        var path = tmp.WriteFile("""{"AnimatedPreviews":false,"ShowTrayIcon":false,"CloseToTray":false}""", "Settings.json");

        var service = new JsonSettingsService(path);

        Assert.False(service.Settings.AnimatedPreviews);
        Assert.False(service.Settings.ShowTrayIcon);
        Assert.False(service.Settings.CloseToTray);
    }

    [Fact]
    public void ApplyJson_WithoutTheNewSettings_TurnsThemOn()
    {
        using var tmp = new TempDirectory();
        var service = new JsonSettingsService(tmp.Combine("Settings.json"));
        service.Replace(new SettingsModel { AnimatedPreviews = false, ShowTrayIcon = false, CloseToTray = false });

        // SetSettings replaces the whole object: a missing setting gets its default.
        service.ApplyJson("""{"WallpaperVolume":10}""");

        Assert.True(service.Settings.AnimatedPreviews);
        Assert.True(service.Settings.ShowTrayIcon);
        Assert.True(service.Settings.CloseToTray);
        Assert.Equal(10, service.Settings.WallpaperVolume);
    }

    [Fact]
    public void PowerRules_AreOffInANewFileAnOldFileAndASetSettingsWithoutThem()
    {
        using var tmp = new TempDirectory();
        var service = new JsonSettingsService(tmp.Combine("Settings.json"));
        Assert.False(service.Settings.PauseOnBattery);
        Assert.False(service.Settings.PauseInPowerSaver);
        var saved = JObject.Parse(File.ReadAllText(tmp.Combine("Settings.json")));
        Assert.False(saved.Value<bool>(nameof(SettingsModel.PauseOnBattery)));
        Assert.False(saved.Value<bool>(nameof(SettingsModel.PauseInPowerSaver)));

        // A Settings.json written before the power rules existed.
        var old = new JsonSettingsService(tmp.WriteFile("""{"AnimatedPreviews":true,"ShowTrayIcon":true}""", "Old.json"));
        Assert.False(old.Settings.PauseOnBattery);
        Assert.False(old.Settings.PauseInPowerSaver);

        // On in the file: kept.
        var on = new JsonSettingsService(tmp.WriteFile("""{"PauseOnBattery":true,"PauseInPowerSaver":true}""", "On.json"));
        Assert.True(on.Settings.PauseOnBattery);
        Assert.True(on.Settings.PauseInPowerSaver);

        // SetSettings replaces the whole object: without them they are off.
        on.ApplyJson("""{"WallpaperVolume":10}""");
        Assert.False(on.Settings.PauseOnBattery);
        Assert.False(on.Settings.PauseInPowerSaver);
    }

    [Fact]
    public async Task Replace_RaisesTheEventsInTheOrderOfTheReplacements()
    {
        using var tmp = new TempDirectory();
        var service = new JsonSettingsService(tmp.Combine("Settings.json"));
        var first = new SettingsModel { WallpaperVolume = 1 };
        var second = new SettingsModel { WallpaperVolume = 2 };
        using var inHandler = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var raised = new List<int>();
        service.SettingsChanged += (_, s) =>
        {
            if (s == first)
            {
                inHandler.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
            lock (raised)
            {
                raised.Add(s.WallpaperVolume);
            }
        };

        var replaceFirst = Task.Run(() => service.Replace(first));
        Assert.True(inHandler.Wait(TimeSpan.FromSeconds(10)));
        var replaceSecond = Task.Run(() => service.Replace(second));
        await Task.Delay(100);

        // The second replacement waits for the first one's event; reading the settings does not.
        Assert.False(replaceSecond.IsCompleted);
        Assert.Same(first, service.Settings);
        release.Set();
        await Task.WhenAll(replaceFirst, replaceSecond);
        Assert.Equal([1, 2], raised);
        Assert.Same(second, service.Settings);
    }

    [Fact]
    public void Replace_ThatCannotBeSaved_KeepsTheSettingsAndRaisesNothing()
    {
        using var tmp = new TempDirectory();
        var path = tmp.Combine("Settings.json");
        var service = new JsonSettingsService(path);
        var before = service.Settings;
        var raised = 0;
        service.SettingsChanged += (_, _) => raised++;
        // A folder where the file should be: writing fails.
        File.Delete(path);
        Directory.CreateDirectory(path);

        // IOException or UnauthorizedAccessException, depending on the platform.
        Assert.NotNull(Record.Exception(() => service.Replace(new SettingsModel { WallpaperVolume = 50 })));

        Assert.Same(before, service.Settings);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void CorruptFile_IsBackedUpAndReset()
    {
        using var tmp = new TempDirectory();
        var path = tmp.WriteFile("{ broken", "Settings.json");

        var service = new JsonSettingsService(path);

        Assert.False(service.Settings.IsFirstRun);
        Assert.Equal("{ broken", File.ReadAllText(path + ".bak"));
        Assert.NotNull(JObject.Parse(File.ReadAllText(path)));
    }

    [Fact]
    public void ToJson_ApplyJson_RoundTrip()
    {
        using var tmp = new TempDirectory();
        var service = new JsonSettingsService(tmp.Combine("Settings.json"));
        service.Replace(new SettingsModel { Language = "fr-FR" });
        var json = service.ToJson();

        Assert.DoesNotContain('\n', json);
        var other = new JsonSettingsService(tmp.Combine("Other.json"));
        var changed = 0;
        other.SettingsChanged += (_, _) => changed++;
        other.ApplyJson(json);

        Assert.Equal("fr-FR", other.Settings.Language);
        Assert.Equal(1, changed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ broken")]
    [InlineData("[1, 2]")]
    [InlineData("null")]
    [InlineData("{\"Startup\": \"not a bool\"}")]
    public void ApplyJson_Invalid_ThrowsArgumentExceptionAndKeepsSettings(string json)
    {
        using var tmp = new TempDirectory();
        var service = new JsonSettingsService(tmp.Combine("Settings.json"));
        var before = service.Settings;

        Assert.Throws<ArgumentException>(() => service.ApplyJson(json));
        Assert.Same(before, service.Settings);
    }
}
