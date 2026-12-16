using System.Collections.Concurrent;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Power;
using lively.Core.Settings;
using lively.Core.Wallpapers;
using lively.Models;
using lively.Models.Message;
using lively.Tests.Fakes;

namespace lively.Tests;

/// <summary><see cref="PowerPauseRules"/> between the settings, a fake power monitor and the wallpaper service.</summary>
public sealed class PowerPauseRulesTests : IAsyncLifetime
{
    private readonly TempDirectory tmp = new();
    private readonly FakeDisplayManager displays = new("DP-1:1920x1080@0,0");
    private readonly FakeWallpaperPlayerFactory factory = new();
    private readonly FakePowerMonitor power = new();
    private readonly ConcurrentQueue<string[]> raised = new();
    private JsonSettingsService settings = null!;
    private WallpaperService service = null!;
    private PowerPauseRules rules = null!;

    public Task InitializeAsync()
    {
        settings = new JsonSettingsService(tmp.Combine("config", "Settings.json"));
        service = new WallpaperService(displays, factory, new MemoryLayoutStore(), settings);
        service.AutoPauseChanged += (_, reasons) => raised.Enqueue(reasons.ToArray());
        rules = new PowerPauseRules(service, settings, power);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await rules.DisposeAsync();
        await service.ShutdownAsync();
        displays.Dispose();
        tmp.Dispose();
    }

    private void Configure(bool pauseOnBattery, bool pauseInPowerSaver) =>
        settings.Replace(new SettingsModel { PauseOnBattery = pauseOnBattery, PauseInPowerSaver = pauseInPowerSaver });

    private async Task SetPowerAsync(bool onBattery, bool powerSaver)
    {
        power.Set(onBattery, powerSaver);
        await rules.LastUpdate;
    }

    private async Task ConfigureAsync(bool pauseOnBattery, bool pauseInPowerSaver)
    {
        Configure(pauseOnBattery, pauseInPowerSaver);
        await rules.LastUpdate;
    }

    [Theory]
    // PauseOnBattery, PauseInPowerSaver, on battery, power saver, reasons
    [InlineData(false, false, true, true, new string[0])]
    [InlineData(true, false, true, false, new[] { "battery" })]
    [InlineData(true, false, false, true, new string[0])]
    [InlineData(false, true, false, true, new[] { "power-saver" })]
    [InlineData(false, true, true, false, new string[0])]
    [InlineData(true, true, true, true, new[] { "battery", "power-saver" })]
    [InlineData(true, true, false, false, new string[0])]
    public void Reasons_FollowTheSettingsAndTheState(bool onBatterySetting, bool powerSaverSetting, bool onBattery, bool powerSaver, string[] expected)
    {
        var s = new SettingsModel { PauseOnBattery = onBatterySetting, PauseInPowerSaver = powerSaverSetting };

        Assert.Equal(expected, PowerPauseRules.Reasons(s, new PowerState(onBattery, powerSaver)));
    }

    [Fact]
    public async Task Start_AppliesTheStateAtOnce()
    {
        Configure(pauseOnBattery: true, pauseInPowerSaver: false);
        power.Set(onBattery: true, powerSaver: false);

        await rules.StartAsync();

        Assert.Equal(["battery"], service.AutoPauseReasons);
    }

    [Fact]
    public async Task PowerChanges_PauseAndResumeTheWallpapers()
    {
        Configure(pauseOnBattery: true, pauseInPowerSaver: true);
        await rules.StartAsync();
        await service.SetWallpaperAsync(LibraryScanner.ScanFolder(WallpaperFixture.Create(tmp, "rain", "Rain"))!, displays.FindById("DP-1")!);
        var player = factory.Created[0];

        await SetPowerAsync(onBattery: true, powerSaver: false);
        Assert.Equal(["battery"], service.AutoPauseReasons);
        Assert.IsType<LivelySuspendCmd>(Assert.Single(player.SentSnapshot()));

        // Both together, then one after the other ends: paused until the last one is over.
        await SetPowerAsync(onBattery: true, powerSaver: true);
        Assert.Equal(["battery", "power-saver"], service.AutoPauseReasons);
        await SetPowerAsync(onBattery: false, powerSaver: true);
        Assert.Equal(["power-saver"], service.AutoPauseReasons);
        Assert.Single(player.SentSnapshot());

        await SetPowerAsync(onBattery: false, powerSaver: false);
        Assert.Empty(service.AutoPauseReasons);
        Assert.IsType<LivelyResumeCmd>(player.SentSnapshot().Last());
        Assert.False(service.IsPaused);
        Assert.Equal([["battery"], ["battery", "power-saver"], ["power-saver"], []], raised);
    }

    [Fact]
    public async Task SettingSwitched_WhileOnBattery_PausesAndResumesAtOnce()
    {
        await rules.StartAsync();
        await SetPowerAsync(onBattery: true, powerSaver: false);
        Assert.Empty(service.AutoPauseReasons);

        await ConfigureAsync(pauseOnBattery: true, pauseInPowerSaver: false);
        Assert.Equal(["battery"], service.AutoPauseReasons);

        await ConfigureAsync(pauseOnBattery: false, pauseInPowerSaver: false);
        Assert.Empty(service.AutoPauseReasons);
    }

    [Fact]
    public async Task SettingsOff_NothingPauses()
    {
        await rules.StartAsync();

        await SetPowerAsync(onBattery: true, powerSaver: true);

        Assert.Empty(service.AutoPauseReasons);
        Assert.Empty(raised);
    }

    [Fact]
    public async Task Dispose_StopsFollowing()
    {
        Configure(pauseOnBattery: true, pauseInPowerSaver: false);
        await rules.StartAsync();

        await rules.DisposeAsync();
        power.Set(onBattery: true, powerSaver: false);
        await rules.LastUpdate;

        Assert.Empty(service.AutoPauseReasons);
    }

    [Fact]
    public async Task ServiceShutDown_IsNotAnError()
    {
        Configure(pauseOnBattery: true, pauseInPowerSaver: false);
        await rules.StartAsync();
        await service.ShutdownAsync();

        // Logged nowhere and not thrown: the daemon is stopping.
        await SetPowerAsync(onBattery: true, powerSaver: false);
    }
}
