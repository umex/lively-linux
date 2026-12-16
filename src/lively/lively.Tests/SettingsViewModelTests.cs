using System.Collections.Concurrent;
using lively.Ipc;
using lively.Models;
using lively.Services;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

public sealed class SettingsViewModelTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly FakeCoreClient core = new();

    public void Dispose() => tmp.Dispose();

    private async Task<(SettingsViewModel Settings, LibraryViewModel Library)> CreateAsync(TimeSpan? volumeDebounce = null)
    {
        var store = new SettingsStore(core, echoWindow: TimeSpan.Zero);
        var library = new LibraryViewModel(core, [tmp.Path], a => a(), volumeDebounce ?? TimeSpan.Zero, settings: store);
        var vm = new SettingsViewModel(store, library);
        await library.InitializeAsync();
        return (vm, library);
    }

    [Fact]
    public async Task Initialize_LoadsTheSettingsAndEnablesTheControls()
    {
        core.Settings = new SettingsModel
        {
            Startup = true, AnimatedPreviews = false, ShowTrayIcon = false, WallpaperVolume = 35, PauseOnBattery = true, PauseInPowerSaver = true,
        };

        var (vm, _) = await CreateAsync();

        Assert.True(vm.IsCoreAvailable);
        Assert.Null(vm.StatusMessage);
        Assert.True(vm.Startup);
        Assert.False(vm.AnimatedPreviews);
        Assert.False(vm.ShowTrayIcon);
        Assert.Equal(35, vm.WallpaperVolume);
        Assert.True(vm.PauseOnBattery);
        Assert.True(vm.PauseInPowerSaver);
        Assert.Empty(core.Calls);
    }

    [Fact]
    public async Task CreatedAfterTheLoad_TakesTheLoadedSettings()
    {
        core.Settings = new SettingsModel { Startup = true, ShowTrayIcon = false };
        var store = new SettingsStore(core, echoWindow: TimeSpan.Zero);
        var library = new LibraryViewModel(core, [tmp.Path], a => a(), settings: store);
        await library.InitializeAsync();

        var vm = new SettingsViewModel(store, library);

        Assert.True(vm.IsCoreAvailable);
        Assert.True(vm.Startup);
        Assert.False(vm.ShowTrayIcon);
    }

    [Fact]
    public void BeforeTheFirstRead_IsDisabledAndSaysSo()
    {
        var store = new SettingsStore(core, echoWindow: TimeSpan.Zero);
        var vm = new SettingsViewModel(store, new LibraryViewModel(core, [tmp.Path], a => a(), settings: store));

        Assert.False(vm.IsCoreAvailable);
        Assert.Equal("Reading the settings from lively-daemon…", vm.StatusMessage);
        Assert.True(vm.AnimatedPreviews);
        Assert.True(vm.ShowTrayIcon);
        Assert.False(vm.PauseOnBattery);
        Assert.False(vm.PauseInPowerSaver);
    }

    [Fact]
    public async Task WithoutCore_IsDisabledAndSaysSo()
    {
        var store = new SettingsStore(null);
        var library = new LibraryViewModel(null, [tmp.Path], settings: store);
        var vm = new SettingsViewModel(store, library);
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        await library.InitializeAsync();

        Assert.False(vm.IsCoreAvailable);
        Assert.Contains(nameof(SettingsViewModel.IsCoreAvailable), notified);
        Assert.Equal("lively-daemon is not reachable; the settings cannot be changed until it runs again.", vm.StatusMessage);
    }

    [Theory]
    [InlineData(nameof(SettingsViewModel.Startup))]
    [InlineData(nameof(SettingsViewModel.AnimatedPreviews))]
    [InlineData(nameof(SettingsViewModel.ShowTrayIcon))]
    [InlineData(nameof(SettingsViewModel.PauseOnBattery))]
    [InlineData(nameof(SettingsViewModel.PauseInPowerSaver))]
    public async Task Switch_IsWrittenAtOnceKeepingTheOtherSettings(string name)
    {
        core.Settings = new SettingsModel { Language = "de-DE", WallpaperVolume = 25, Startup = false };
        var (vm, _) = await CreateAsync();
        var property = typeof(SettingsViewModel).GetProperty(name)!;
        var typed = typeof(SettingsModel).GetProperty(name)!;
        var value = !(bool)property.GetValue(vm)!;

        property.SetValue(vm, value);
        await vm.WriteTask;

        Assert.Single(core.Calls, x => x.Method == "SetSettings");
        Assert.Equal(value, typed.GetValue(core.Settings));
        Assert.Equal("de-DE", core.Settings.Language);
        Assert.Equal(25, core.Settings.WallpaperVolume);
        Assert.Equal(value, property.GetValue(vm));
    }

    [Fact]
    public async Task AnimatedPreviews_TurnsTheLibraryPreviewsOffAndOn()
    {
        var (vm, library) = await CreateAsync();

        vm.AnimatedPreviews = false;
        await vm.WriteTask;
        Assert.False(library.AnimatedPreviews);

        vm.AnimatedPreviews = true;
        await vm.WriteTask;
        Assert.True(library.AnimatedPreviews);
        Assert.True(core.Settings.AnimatedPreviews);
    }

    [Fact]
    public async Task WallpaperVolume_IsTheLibrarysValue()
    {
        var (vm, library) = await CreateAsync();
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        vm.WallpaperVolume = 60;
        await library.VolumeWriteTask;

        Assert.Equal(60, library.WallpaperVolume);
        Assert.Equal(60, core.Settings.WallpaperVolume);
        Assert.Contains(nameof(SettingsViewModel.WallpaperVolume), notified);

        library.WallpaperVolume = 15;
        Assert.Equal(15, vm.WallpaperVolume);
    }

    [Fact]
    public async Task VolumeSlider_IsDisabledWhileTheLibraryCannotWrite()
    {
        // The library's start failed after the client connected.
        core.GetWallpapersError = new DBusErrorReplyException(CoreErrors.Failed, "starting");
        var (vm, library) = await CreateAsync();
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        Assert.False(library.IsCoreAvailable);
        Assert.False(vm.IsVolumeAvailable);

        core.GetWallpapersError = null;
        core.RaiseAvailableChanged(true);

        Assert.True(library.IsCoreAvailable);
        Assert.True(vm.IsCoreAvailable);
        Assert.True(vm.IsVolumeAvailable);
        Assert.Contains(nameof(SettingsViewModel.IsVolumeAvailable), notified);
    }

    [Fact]
    public async Task SettingsChanged_FromAnotherClient_UpdatesEveryControlWithoutWriting()
    {
        var (vm, library) = await CreateAsync();

        core.RaiseSettingsChanged(new SettingsModel
        {
            Startup = true, AnimatedPreviews = false, ShowTrayIcon = false, WallpaperVolume = 80, PauseOnBattery = true, PauseInPowerSaver = true,
        });

        Assert.True(vm.Startup);
        Assert.False(vm.AnimatedPreviews);
        Assert.False(vm.ShowTrayIcon);
        Assert.True(vm.PauseOnBattery);
        Assert.True(vm.PauseInPowerSaver);
        Assert.Equal(80, vm.WallpaperVolume);
        Assert.False(library.AnimatedPreviews);
        Assert.Equal(80, library.WallpaperVolume);
        Assert.Empty(core.Calls);
    }

    [Fact]
    public async Task SettingsChanged_DuringAWrite_DoesNotFlipTheSwitchBack()
    {
        var (vm, _) = await CreateAsync();
        core.SetSettingsGate = new TaskCompletionSource();
        var startup = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.Startup))
            {
                startup.Add(vm.Startup);
            }
        };

        vm.Startup = true;
        vm.ShowTrayIcon = false; // a second click while the first write runs
        core.RaiseSettingsChanged(new SettingsModel { Startup = false }); // older than the writes
        core.SetSettingsGate.SetResult();
        await vm.WriteTask;

        Assert.Equal([true], startup);
        Assert.True(vm.Startup);
        Assert.False(vm.ShowTrayIcon);
        Assert.True(core.Settings.Startup);
        Assert.False(core.Settings.ShowTrayIcon);
    }

    [Fact]
    public async Task Switch_SetToWhatTheCoreAlreadyHas_StaysWithoutWriting()
    {
        var (vm, _) = await CreateAsync();
        var startup = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.Startup))
            {
                startup.Add(vm.Startup);
            }
        };
        // Another client turned it on; its signal was not applied yet (e.g. within the echo window).
        core.Settings = new SettingsModel { Startup = true };

        vm.Startup = true;
        await vm.WriteTask;

        Assert.Equal([true], startup);
        Assert.True(vm.Startup);
        Assert.DoesNotContain(core.Calls, x => x.Method == "SetSettings");
    }

    [Fact]
    public async Task Switch_WithTheRealEchoWindow_IsNotFlippedByALateEcho()
    {
        // Posts run when the test drains them, as on the UI thread; the daemon signals every write.
        var queued = new ConcurrentQueue<Action>();
        void Drain()
        {
            while (queued.TryDequeue(out var action))
            {
                action();
            }
        }
        core.SignalSetSettings = true;
        var store = new SettingsStore(core, queued.Enqueue);
        var library = new LibraryViewModel(core, [tmp.Path], queued.Enqueue, TimeSpan.Zero, settings: store);
        var vm = new SettingsViewModel(store, library);
        await library.InitializeAsync();
        Drain();
        var startup = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.Startup))
            {
                startup.Add(vm.Startup);
            }
        };
        var getCalls = core.GetSettingsCalls;

        vm.Startup = true;
        await vm.WriteTask;
        // This write's echo, then a late echo of an older write, reach the UI thread after the reply.
        core.RaiseSettingsChanged(new SettingsModel { Startup = false });
        Drain();
        Assert.Equal([true], startup);

        await Wait.UntilAsync(() =>
        {
            Drain();
            return core.GetSettingsCalls > getCalls + 1;
        }, "a read at the end of the echo window");
        Assert.Equal([true], startup);
        Assert.True(vm.Startup);
        Assert.Single(core.Calls, x => x.Method == "SetSettings");
    }

    [Fact]
    public async Task FailedWrite_ShowsTheErrorAndPutsTheSwitchBack()
    {
        var (vm, _) = await CreateAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "daemon is shutting down");

        vm.ShowTrayIcon = false;
        await vm.WriteTask;

        Assert.Equal("Could not change the setting: daemon is shutting down", vm.StatusMessage);
        Assert.True(vm.ShowTrayIcon);
        Assert.True(core.Settings.ShowTrayIcon);

        core.CallError = null;
        vm.ShowTrayIcon = false;
        await vm.WriteTask;
        Assert.Null(vm.StatusMessage);
    }

    [Fact]
    public async Task DaemonGoneAndBack_DisablesThenReadsTheSettingsAgain()
    {
        var (vm, library) = await CreateAsync();

        core.RaiseAvailableChanged(false);
        Assert.False(vm.IsCoreAvailable);
        Assert.Equal("lively-daemon is not reachable; the settings cannot be changed until it runs again.", vm.StatusMessage);

        // Changed while it was gone, e.g. Settings.json edited by hand.
        core.Settings = new SettingsModel { Startup = true, AnimatedPreviews = false, WallpaperVolume = 45 };
        core.RaiseAvailableChanged(true);

        Assert.True(vm.IsCoreAvailable);
        Assert.Null(vm.StatusMessage);
        Assert.True(vm.Startup);
        Assert.False(vm.AnimatedPreviews);
        Assert.Equal(45, vm.WallpaperVolume);
        Assert.False(library.AnimatedPreviews);
        Assert.Empty(core.Calls);
    }
}
