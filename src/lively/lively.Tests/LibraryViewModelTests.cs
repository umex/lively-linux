using System.Collections.Concurrent;
using lively.Ipc;
using lively.Models;
using lively.Services;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

public sealed class LibraryViewModelTests : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly FakeCoreClient core = new()
    {
        Displays =
        [
            new DisplayMonitor { Id = "DP-1", Width = 1920, Height = 1080 },
            new DisplayMonitor { Id = "DP-2", Width = 2560, Height = 1440, X = 1920, IsPrimary = true },
        ],
    };

    public void Dispose() => tmp.Dispose();

    private async Task<LibraryViewModel> CreateConnectedAsync()
    {
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => a());
        await vm.InitializeAsync();
        return vm;
    }

    [Fact]
    public void AddWallpaper_InsertsInTitleOrder()
    {
        using var other = new TempDirectory();
        WallpaperFixture.Create(tmp, "1", "Aurora");
        WallpaperFixture.Create(tmp, "2", "Waves");
        var vm = new LibraryViewModel([tmp.Path]);

        vm.AddWallpaper(WallpaperFixture.Create(other, "new", "Rain"));

        Assert.Equal(["Aurora", "Rain", "Waves"], vm.LibraryItems.Select(x => x.Title));
    }

    [Fact]
    public void SelectedItem_StoresValueAndNotifies()
    {
        WallpaperFixture.Create(tmp, "1", "Rain");
        var vm = new LibraryViewModel([tmp.Path]);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.SelectedItem = vm.LibraryItems[0];

        Assert.Same(vm.LibraryItems[0], vm.SelectedItem);
        Assert.Equal([nameof(LibraryViewModel.SelectedItem), nameof(LibraryViewModel.HasSelection),
            nameof(LibraryViewModel.CanExportOrDeleteSelected)], changed);
    }

    [Fact]
    public void AnimatedPreviews_AreOnByDefaultAndNotify()
    {
        var vm = new LibraryViewModel([tmp.Path]);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(vm.AnimatedPreviews);
        vm.AnimatedPreviews = false;

        Assert.False(vm.AnimatedPreviews);
        Assert.Equal([nameof(LibraryViewModel.AnimatedPreviews)], changed);
    }

    [Fact]
    public async Task Initialize_LoadsDisplaysAndSelectsThePrimary()
    {
        core.Running.Add(new RunningWallpaper("DP-1", "/somewhere"));

        var vm = await CreateConnectedAsync();

        Assert.True(core.Connected);
        Assert.True(vm.IsCoreAvailable);
        Assert.Equal(["DP-1", "DP-2", DisplayMonitor.SpanId], vm.Displays.Select(x => x.Id));
        Assert.Equal("DP-2", vm.SelectedDisplay?.Id);
        Assert.Equal("/somewhere", vm.RunningWallpapers["DP-1"]);
        Assert.Equal("Running: \"/somewhere\" on DP-1", vm.StatusMessage);
    }

    [Fact]
    public async Task Initialize_WithoutCore_IsUnavailable()
    {
        var vm = new LibraryViewModel(null, [tmp.Path]);

        await vm.InitializeAsync();

        Assert.False(vm.IsCoreAvailable);
        Assert.Contains("not reachable", vm.StatusMessage);
    }

    [Fact]
    public async Task DaemonGoneAndBack_DisablesThenReadsEverythingAgain()
    {
        var vm = await CreateConnectedAsync();

        core.RaiseAvailableChanged(false);
        Assert.False(vm.IsCoreAvailable);
        Assert.Equal("lively-daemon stopped; wallpapers cannot be set until it runs again.", vm.StatusMessage);

        // The restarted daemon restored a wallpaper and has another volume.
        core.Running.Add(new RunningWallpaper("DP-1", "/somewhere"));
        core.Settings.WallpaperVolume = 35;
        core.RaiseAvailableChanged(true);
        await Wait.UntilAsync(() => vm.IsCoreAvailable, "the library to be read again");

        Assert.Equal("/somewhere", vm.RunningWallpapers["DP-1"]);
        Assert.Equal(35, vm.WallpaperVolume);
        Assert.Empty(core.Calls);
    }

    [Fact]
    public async Task InitializeFailedButDaemonCameBack_BecomesAvailable()
    {
        // A call fails after the client connected, e.g. while the daemon is starting.
        core.GetWallpapersError = new DBusErrorReplyException(CoreErrors.Failed, "starting");
        core.Running.Add(new RunningWallpaper("DP-1", "/somewhere"));
        var vm = await CreateConnectedAsync();
        Assert.False(vm.IsCoreAvailable);

        core.GetWallpapersError = null;
        core.RaiseAvailableChanged(true);
        await Wait.UntilAsync(() => vm.IsCoreAvailable, "the library to be read again");

        Assert.Equal("/somewhere", vm.RunningWallpapers["DP-1"]);
    }

    [Fact]
    public async Task SetWallpaper_SendsFolderAndSelectedDisplay()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = vm.Displays[0];
        var item = vm.LibraryItems[0];

        await vm.SetWallpaperCommand.ExecuteAsync(item);

        Assert.Equal([("SetWallpaper", item.LivelyInfoFolderPath, "DP-1")], core.Calls);
        Assert.Contains("running on DP-1", vm.StatusMessage);
    }

    [Fact]
    public async Task SetWallpaper_WithoutSelectedDisplay_SendsEmptyId()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = null;
        vm.SelectedItem = vm.LibraryItems[0];

        await vm.SetWallpaperCommand.ExecuteAsync(null);

        Assert.Equal([("SetWallpaper", vm.LibraryItems[0].LivelyInfoFolderPath, "")], core.Calls);
    }

    [Fact]
    public async Task SetWallpaper_WithoutItem_DoesNotCallTheCore()
    {
        var vm = await CreateConnectedAsync();

        await vm.SetWallpaperCommand.ExecuteAsync(null);

        Assert.Empty(core.Calls);
        Assert.Equal("Select a wallpaper first.", vm.StatusMessage);
    }

    [Fact]
    public async Task SetWallpaper_ClientError_GoesToStatusMessage()
    {
        var vm = await CreateConnectedAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.PlayerFailed, "player did not load");

        await vm.SetWallpaperCommand.ExecuteAsync(vm.LibraryItems[0]);

        Assert.Equal("Could not set \"Rain\": player did not load", vm.StatusMessage);
    }

    [Fact]
    public async Task CloseWallpaper_AndCloseAll()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = vm.Displays[0];

        await vm.CloseWallpaperCommand.ExecuteAsync(null);
        await vm.CloseAllWallpapersCommand.ExecuteAsync(null);

        Assert.Equal([("CloseWallpaper", "DP-1", ""), ("CloseAllWallpapers", "", "")], core.Calls);
    }

    [Fact]
    public async Task CoreEvents_UpdateTheViewModelThroughPost()
    {
        var posted = 0;
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => { posted++; a(); });
        await vm.InitializeAsync();

        var rain = vm.LibraryItems[0].LivelyInfoFolderPath;
        core.RaiseWallpaperChanged("DP-2", rain);
        Assert.Equal(rain, vm.RunningWallpapers["DP-2"]);
        Assert.Equal("\"Rain\" is running on DP-2.", vm.StatusMessage);
        core.RaiseWallpaperChanged("DP-2", null);
        Assert.False(vm.RunningWallpapers.ContainsKey("DP-2"));
        Assert.Equal("Wallpaper closed on DP-2.", vm.StatusMessage);
        core.RaiseError("DP-2", "player crashed");
        Assert.Equal("Error on DP-2: player crashed", vm.StatusMessage);
        // Three events, the two WallpaperChanged also posted by the properties panel.
        Assert.Equal(5, posted);
    }

    [Fact]
    public async Task Initialize_ReadsThePausedState()
    {
        core.Paused = true;

        var vm = await CreateConnectedAsync();

        Assert.True(vm.IsPaused);
        Assert.Equal("Resume", vm.PauseButtonText);
    }

    [Fact]
    public async Task AutoPauseNote_IsReadAtStartAndFollowsTheSignal()
    {
        core.AutoPause = ["battery"];

        var vm = await CreateConnectedAsync();

        Assert.Equal("Paused while on battery", vm.AutoPauseNote);
        Assert.False(vm.IsPaused);
        Assert.Equal("Pause", vm.PauseButtonText);

        core.RaiseAutoPauseChanged("battery", "power-saver");
        Assert.Equal("Paused while on battery and in power-saver mode", vm.AutoPauseNote);
        core.RaiseAutoPauseChanged("power-saver");
        Assert.Equal("Paused while in power-saver mode", vm.AutoPauseNote);
        core.RaiseAutoPauseChanged();
        Assert.Null(vm.AutoPauseNote);
    }

    [Fact]
    public async Task AutoPauseNote_DaemonGoneAndBack_IsClearedThenReadAgain()
    {
        var vm = await CreateConnectedAsync();
        core.RaiseAutoPauseChanged("power-saver");

        core.RaiseAvailableChanged(false);
        Assert.Null(vm.AutoPauseNote);

        core.AutoPause = ["battery"];
        core.RaiseAvailableChanged(true);
        await Wait.UntilAsync(() => vm.IsCoreAvailable, "the library to be read again");
        Assert.Equal("Paused while on battery", vm.AutoPauseNote);
    }

    [Fact]
    public async Task AutoPauseNote_OlderDaemonWithoutGetAutoPause_IsNoNoteAndNoFailure()
    {
        core.GetAutoPauseError = new DBusErrorReplyException("org.freedesktop.DBus.Error.UnknownMethod", "No such method");

        var vm = await CreateConnectedAsync();

        Assert.True(vm.IsCoreAvailable);
        Assert.Null(vm.AutoPauseNote);
    }

    [Fact]
    public async Task TogglePause_CallsCoreAndFollowsSignal()
    {
        var posted = 0;
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => { posted++; a(); });
        await vm.InitializeAsync();
        Assert.False(vm.IsPaused);
        Assert.Equal("Pause", vm.PauseButtonText);
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        await vm.TogglePauseCommand.ExecuteAsync(null);

        Assert.Equal([("SetPaused", "True", "")], core.Calls);
        Assert.False(vm.IsPaused); // follows the signal, not the call

        core.RaisePausedChanged(true);

        Assert.Equal(1, posted);
        Assert.True(vm.IsPaused);
        Assert.Equal("Resume", vm.PauseButtonText);
        Assert.Contains(nameof(LibraryViewModel.PauseButtonText), notified);

        await vm.TogglePauseCommand.ExecuteAsync(null);

        Assert.Equal(("SetPaused", "False", ""), core.Calls[^1]);
    }

    [Fact]
    public async Task TogglePause_ClientError_GoesToStatusMessage()
    {
        var vm = await CreateConnectedAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "daemon is shutting down");

        await vm.TogglePauseCommand.ExecuteAsync(null);

        Assert.Equal("Could not pause the wallpapers: daemon is shutting down", vm.StatusMessage);
        Assert.False(vm.IsPaused);
    }

    private async Task<LibraryViewModel> CreateConnectedAsync(TimeSpan volumeDebounce)
    {
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => a(), volumeDebounce);
        await vm.InitializeAsync();
        return vm;
    }

    [Theory]
    [InlineData(0, true, "Unmute")]
    [InlineData(35, false, "Mute")]
    public async Task Initialize_ReadsTheVolumeWithoutWritingIt(int volume, bool muted, string buttonText)
    {
        core.Settings.WallpaperVolume = volume;

        var vm = await CreateConnectedAsync(TimeSpan.Zero);
        await vm.VolumeWriteTask;

        Assert.Equal(volume, vm.WallpaperVolume);
        Assert.Equal(muted, vm.IsMuted);
        Assert.Equal(buttonText, vm.MuteButtonText);
        Assert.Empty(core.Calls);
    }

    [Fact]
    public async Task WallpaperVolume_IsWrittenOnceAfterTheDebounceAndKeepsTheOtherSettings()
    {
        core.Settings = new SettingsModel { Language = "de-DE", Startup = true, IsFirstRun = true, WallpaperVolume = 0 };
        var vm = await CreateConnectedAsync(TimeSpan.FromMilliseconds(200));
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        // A drag: many values in a row.
        for (var v = 1; v <= 60; v++)
        {
            vm.WallpaperVolume = v;
        }

        Assert.Empty(core.Calls);
        Assert.False(vm.IsMuted);
        Assert.Equal("Mute", vm.MuteButtonText);
        Assert.Contains(nameof(LibraryViewModel.MuteButtonText), notified);

        await vm.VolumeWriteTask;

        Assert.Equal([("SetSettings", "60", "")], core.Calls);
        Assert.Equal(60, core.Settings.WallpaperVolume);
        Assert.Equal("de-DE", core.Settings.Language);
        Assert.True(core.Settings.Startup);
        Assert.True(core.Settings.IsFirstRun);
    }

    [Fact]
    public async Task WallpaperVolume_IsClampedAndAnUnchangedValueIsNotWritten()
    {
        core.Settings.WallpaperVolume = 100;
        var vm = await CreateConnectedAsync(TimeSpan.Zero);

        vm.WallpaperVolume = 150;
        await vm.VolumeWriteTask;
        vm.WallpaperVolume = -5;
        await vm.VolumeWriteTask;

        Assert.Equal(0, vm.WallpaperVolume);
        Assert.Equal([("SetSettings", "0", "")], core.Calls);
    }

    [Fact]
    public async Task ToggleMute_WritesAtOnceAndRestoresTheLastVolume()
    {
        core.Settings.WallpaperVolume = 40;
        // A debounce far longer than the test: the toggle must not wait for it.
        var vm = await CreateConnectedAsync(TimeSpan.FromMinutes(5));

        await vm.ToggleMuteCommand.ExecuteAsync(null);

        Assert.Equal(0, vm.WallpaperVolume);
        Assert.True(vm.IsMuted);
        Assert.Equal("Unmute", vm.MuteButtonText);
        Assert.Equal([("SetSettings", "0", "")], core.Calls);

        await vm.ToggleMuteCommand.ExecuteAsync(null);

        Assert.Equal(40, vm.WallpaperVolume);
        Assert.Equal(("SetSettings", "40", ""), core.Calls[^1]);
    }

    [Fact]
    public async Task ToggleMute_FromAMutedStart_UsesTheDefaultVolume()
    {
        var vm = await CreateConnectedAsync(TimeSpan.FromMinutes(5));

        await vm.ToggleMuteCommand.ExecuteAsync(null);

        Assert.Equal(LibraryViewModel.DefaultUnmuteVolume, vm.WallpaperVolume);
        Assert.Equal([("SetSettings", "50", "")], core.Calls);
    }

    [Fact]
    public async Task ToggleMute_ReplacesAPendingSliderWrite()
    {
        core.Settings.WallpaperVolume = 20;
        var vm = await CreateConnectedAsync(TimeSpan.FromMinutes(5));
        vm.WallpaperVolume = 70;
        var pending = vm.VolumeWriteTask;

        await vm.ToggleMuteCommand.ExecuteAsync(null);
        await pending;

        Assert.Equal([("SetSettings", "0", "")], core.Calls);
        await vm.ToggleMuteCommand.ExecuteAsync(null);
        Assert.Equal(70, vm.WallpaperVolume);
    }

    [Fact]
    public async Task WallpaperVolume_ClientError_GoesToStatusMessageAndTheSliderBack()
    {
        core.Settings.WallpaperVolume = 20;
        var vm = await CreateConnectedAsync(TimeSpan.Zero);
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "daemon is shutting down");

        vm.WallpaperVolume = 30;
        await vm.VolumeWriteTask;

        Assert.Equal("Could not change the volume: daemon is shutting down", vm.StatusMessage);
        Assert.Equal(20, vm.WallpaperVolume);
        Assert.Equal(20, core.Settings.WallpaperVolume);
    }

    [Fact]
    public async Task WallpaperVolume_FailedWrite_DoesNotUndoANewerChange()
    {
        core.Settings.WallpaperVolume = 20;
        var vm = await CreateConnectedAsync(TimeSpan.Zero);
        core.SetSettingsGate = new TaskCompletionSource();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "busy");

        vm.WallpaperVolume = 30; // fails once the gate opens
        var failing = vm.VolumeWriteTask;
        vm.WallpaperVolume = 40; // waits behind it, and will succeed
        core.CallError = null;
        core.SetSettingsGate.SetResult();
        await failing;

        Assert.Equal(40, vm.WallpaperVolume);
        await vm.VolumeWriteTask;
        Assert.Equal(40, core.Settings.WallpaperVolume);
        Assert.Equal(40, vm.WallpaperVolume);
    }

    /// <summary>Connected, with a settings store that applies signals at once (no echo window).</summary>
    private async Task<LibraryViewModel> CreateFollowingSettingsAsync(TimeSpan volumeDebounce)
    {
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => a(), volumeDebounce,
            settings: new SettingsStore(core, echoWindow: TimeSpan.Zero));
        await vm.InitializeAsync();
        return vm;
    }

    [Fact]
    public async Task Initialize_TakesAnimatedPreviewsFromTheSettings()
    {
        core.Settings.AnimatedPreviews = false;

        var vm = await CreateFollowingSettingsAsync(TimeSpan.Zero);

        Assert.False(vm.AnimatedPreviews);
        Assert.Empty(core.Calls);
    }

    [Fact]
    public async Task SettingsChanged_SetsTheVolumeAndAnimatedPreviewsWithoutWriting()
    {
        var vm = await CreateFollowingSettingsAsync(TimeSpan.Zero);

        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 65, AnimatedPreviews = false });
        await vm.VolumeWriteTask;

        Assert.Equal(65, vm.WallpaperVolume);
        Assert.False(vm.IsMuted);
        Assert.False(vm.AnimatedPreviews);
        Assert.Empty(core.Calls);

        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 0, AnimatedPreviews = true });

        Assert.True(vm.IsMuted);
        Assert.True(vm.AnimatedPreviews);
        // Unmute restores the volume the core had before.
        await vm.ToggleMuteCommand.ExecuteAsync(null);
        Assert.Equal(65, vm.WallpaperVolume);
    }

    [Fact]
    public async Task SettingsChanged_DoesNotReplaceAVolumeWaitingForTheDebounce()
    {
        core.Settings.WallpaperVolume = 20;
        var vm = await CreateFollowingSettingsAsync(TimeSpan.FromMilliseconds(100));

        vm.WallpaperVolume = 70;
        // Another client's change arrives during the debounce: its other settings apply, its volume does not.
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 20, AnimatedPreviews = false });
        Assert.Equal(70, vm.WallpaperVolume);
        Assert.False(vm.AnimatedPreviews);
        await vm.VolumeWriteTask;

        Assert.Equal([("SetSettings", "70", "")], core.Calls);
        Assert.Equal(70, core.Settings.WallpaperVolume);
        Assert.Equal(70, vm.WallpaperVolume);
    }

    [Fact]
    public async Task SettingsChanged_DuringAVolumeWrite_DoesNotMoveTheSlider()
    {
        var vm = await CreateFollowingSettingsAsync(TimeSpan.Zero);
        core.SetSettingsGate = new TaskCompletionSource();
        var values = new List<int>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.WallpaperVolume))
            {
                values.Add(vm.WallpaperVolume);
            }
        };

        vm.WallpaperVolume = 30;
        // The echo of an earlier write, then the one of this write, both before the reply.
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 10 });
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 30 });
        core.SetSettingsGate.SetResult();
        await vm.VolumeWriteTask;

        Assert.Equal([30], values);
        Assert.Equal(30, core.Settings.WallpaperVolume);
    }

    [Fact]
    public async Task WallpaperVolume_WithTheRealEchoWindow_IsNotMovedByALateEcho()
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
        var vm = new LibraryViewModel(core, [tmp.Path], queued.Enqueue, TimeSpan.Zero, settings: new SettingsStore(core, queued.Enqueue));
        await vm.InitializeAsync();
        Drain();
        var values = new List<int>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.WallpaperVolume))
            {
                values.Add(vm.WallpaperVolume);
            }
        };
        var getCalls = core.GetSettingsCalls;

        vm.WallpaperVolume = 30;
        await vm.VolumeWriteTask;
        // This write's echo, then a late echo of an older write, reach the UI thread after the reply.
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 10 });
        Drain();
        Assert.Equal([30], values);

        await Wait.UntilAsync(() =>
        {
            Drain();
            return core.GetSettingsCalls > getCalls + 1;
        }, "a read at the end of the echo window");
        Assert.Equal([30], values);
        Assert.Equal(30, core.Settings.WallpaperVolume);
    }

    [Fact]
    public async Task WallpaperVolume_WithoutCore_IsNotWritten()
    {
        var vm = new LibraryViewModel(null, [tmp.Path], volumeDebounce: TimeSpan.Zero);
        await vm.InitializeAsync();

        vm.WallpaperVolume = 30;
        await vm.ToggleMuteCommand.ExecuteAsync(null);

        Assert.True(vm.VolumeWriteTask.IsCompleted);
        Assert.Equal(0, vm.WallpaperVolume);
        Assert.Equal(0, core.GetSettingsCalls);
    }

    [Fact]
    public async Task ImportFiles_Video_CallsImportVideoAndAddsTheItem()
    {
        using var library = new TempDirectory();
        WallpaperFixture.Create(tmp, "waves", "Waves");
        var vm = await CreateConnectedAsync();
        core.ImportResultFolder = WallpaperFixture.Create(library, "storm", "Storm");
        var statuses = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.StatusMessage))
            {
                statuses.Add(vm.StatusMessage);
            }
        };

        await vm.ImportFilesAsync(["/videos/storm.mp4"]);

        Assert.Equal([("ImportVideo", "/videos/storm.mp4", "")], core.Calls);
        Assert.Equal(["Rain", "Storm", "Waves"], vm.LibraryItems.Select(x => x.Title));
        Assert.Same(vm.LibraryItems[1], vm.SelectedItem);
        Assert.Equal(["Importing storm.mp4…", "Imported 1 wallpaper(s)."], statuses);
    }

    [Theory]
    [InlineData("/pages/aurora.html")]
    [InlineData("/pages/OLD.HTM")]
    public async Task ImportFiles_HtmlFile_CallsImportWeb(string path)
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        core.ImportResultFolder = WallpaperFixture.Create(library, "aurora", "Aurora", Common.WallpaperType.web);

        await vm.ImportFilesAsync([path]);

        Assert.Equal([("ImportWeb", path, "")], core.Calls);
        Assert.Equal("Aurora", vm.SelectedItem?.Title);
        Assert.Equal("Imported 1 wallpaper(s).", vm.StatusMessage);
    }

    [Fact]
    public async Task ImportFiles_Folder_CallsImportWeb()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        var site = tmp.CreateDirectory("pages", "site");
        core.ImportResultFolder = WallpaperFixture.Create(library, "site", "Site", Common.WallpaperType.web);
        var statuses = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.StatusMessage))
            {
                statuses.Add(vm.StatusMessage);
            }
        };

        await vm.ImportFilesAsync([site + "/"]);

        Assert.Equal([("ImportWeb", site + "/", "")], core.Calls);
        Assert.Equal("Importing site…", statuses[0]);
        Assert.Equal("Site", vm.SelectedItem?.Title);
    }

    [Fact]
    public async Task ImportFiles_WebAddress_CallsAddUrlWithoutShowingIt()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        core.ImportResultFolder = WallpaperFixture.Create(library, "site", "example.com", Common.WallpaperType.url);
        var statuses = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.StatusMessage))
            {
                statuses.Add(vm.StatusMessage);
            }
        };

        await vm.ImportFilesAsync(["https://example.com/"]);

        Assert.Equal([("AddUrl", "https://example.com/", "")], core.Calls);
        Assert.Equal(["Importing the web address…", "Imported 1 wallpaper(s)."], statuses);
        Assert.Equal("example.com", vm.SelectedItem?.Title);
    }

    [Fact]
    public async Task ImportFiles_MixedList_RoutesEachAndSelectsTheLast()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        var site = tmp.CreateDirectory("pages", "site");
        var folders = new Queue<string>([
            WallpaperFixture.Create(library, "storm", "Storm"),
            WallpaperFixture.Create(library, "aurora", "Aurora", Common.WallpaperType.web),
            WallpaperFixture.Create(library, "site", "Site", Common.WallpaperType.web),
        ]);
        vm.PropertyChanged += (_, e) =>
        {
            // The fake returns ImportResultFolder: hand out the next folder per call.
            if (e.PropertyName == nameof(LibraryViewModel.StatusMessage) && vm.StatusMessage!.StartsWith("Importing", StringComparison.Ordinal))
            {
                core.ImportResultFolder = folders.Dequeue();
            }
        };

        await vm.ImportFilesAsync(["/videos/storm.mkv", "/pages/aurora.html", site]);

        Assert.Equal([("ImportVideo", "/videos/storm.mkv", ""), ("ImportWeb", "/pages/aurora.html", ""), ("ImportWeb", site, "")], core.Calls);
        Assert.Equal(["Aurora", "Rain", "Site", "Storm"], vm.LibraryItems.Select(x => x.Title));
        Assert.Equal("Site", vm.SelectedItem?.Title);
        Assert.Equal("Imported 3 wallpaper(s).", vm.StatusMessage);
    }

    [Fact]
    public async Task ImportFiles_ErrorGoesToStatusMessage()
    {
        var vm = await CreateConnectedAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.ImportFailed, "\"a.mp4\" has no video stream.");

        await vm.ImportFilesAsync(["/videos/a.mp4", "/pages/b.html"]);

        // The second file is still tried after the first failed.
        Assert.Equal([("ImportVideo", "/videos/a.mp4", ""), ("ImportWeb", "/pages/b.html", "")], core.Calls);
        Assert.Equal("Could not import b.html: \"a.mp4\" has no video stream.", vm.StatusMessage);
        Assert.Equal(["Rain"], vm.LibraryItems.Select(x => x.Title));
    }

    [Fact]
    public async Task ImportFiles_SomeFailed_SummarisesBoth()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        core.ImportResultFolder = WallpaperFixture.Create(library, "storm", "Storm");
        var site = tmp.CreateDirectory("site");
        var calls = 0;
        vm.PropertyChanged += (_, e) =>
        {
            // Let the first of the two imports succeed.
            if (e.PropertyName == nameof(LibraryViewModel.StatusMessage) && vm.StatusMessage!.StartsWith("Importing", StringComparison.Ordinal))
            {
                core.CallError = calls++ == 0 ? null : new DBusErrorReplyException(CoreErrors.ImportFailed, "\"site\" has no HTML file (.html or .htm) at its top level.");
            }
        };

        await vm.ImportFilesAsync(["/videos/storm.mp4", site]);

        Assert.Equal("Imported 1 of 2 wallpaper(s). Could not import site: \"site\" has no HTML file (.html or .htm) at its top level.", vm.StatusMessage);
    }

    [Fact]
    public async Task ImportFiles_WithoutCore_ReportsUnavailable()
    {
        var vm = new LibraryViewModel(null, [tmp.Path]);

        await vm.ImportFilesAsync(["/videos/a.mp4"]);

        Assert.Equal("lively-daemon is not reachable.", vm.StatusMessage);
    }

    [Fact]
    public async Task AddUrl_AddsAndSelectsTheTileAndClearsTheText()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        core.ImportResultFolder = WallpaperFixture.Create(library, "example-com", "example.com/aquarium", Common.WallpaperType.url);
        var added = 0;
        vm.UrlAdded += (_, _) => added++;
        vm.UrlText = "  https://example.com/aquarium ";

        await vm.AddUrlCommand.ExecuteAsync(null);

        Assert.Equal([("AddUrl", "https://example.com/aquarium", "")], core.Calls);
        Assert.Equal(["example.com/aquarium", "Rain"], vm.LibraryItems.Select(x => x.Title));
        Assert.Same(vm.LibraryItems[0], vm.SelectedItem);
        Assert.Equal("", vm.UrlText);
        Assert.Equal("Added \"example.com/aquarium\".", vm.StatusMessage);
        Assert.Equal(1, added);
    }

    [Fact]
    public async Task AddUrl_Failure_KeepsTheTextAndReportsTheError()
    {
        var vm = await CreateConnectedAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.ImportFailed,
            "\"ftp://example.com\" is not a web address; it must start with http:// or https://.");
        var added = 0;
        vm.UrlAdded += (_, _) => added++;
        vm.UrlText = "ftp://example.com";

        await vm.AddUrlCommand.ExecuteAsync(null);

        Assert.Equal("ftp://example.com", vm.UrlText);
        Assert.Equal("Could not add the web address: \"ftp://example.com\" is not a web address; it must start with http:// or https://.", vm.StatusMessage);
        Assert.Equal(0, added);
        Assert.Equal(["Rain"], vm.LibraryItems.Select(x => x.Title));
    }

    [Fact]
    public async Task AddUrl_EmptyText_DoesNotCallTheCore()
    {
        var vm = await CreateConnectedAsync();
        vm.UrlText = "   ";

        await vm.AddUrlCommand.ExecuteAsync(null);

        Assert.Empty(core.Calls);
        Assert.Equal("Enter a web address starting with http:// or https://.", vm.StatusMessage);
    }

    [Fact]
    public async Task AddUrl_WithoutCore_ReportsUnavailable()
    {
        var vm = new LibraryViewModel(null, [tmp.Path]) { UrlText = "https://example.com" };

        await vm.AddUrlCommand.ExecuteAsync(null);

        Assert.Equal("lively-daemon is not reachable.", vm.StatusMessage);
        Assert.Equal("https://example.com", vm.UrlText);
        Assert.False(vm.IsCoreAvailable);
    }

    [Fact]
    public async Task WallpaperUpdated_ReplacesTheTileAndKeepsTheSelection()
    {
        WallpaperFixture.Create(tmp, "waves", "Waves");
        var vm = await CreateConnectedAsync();
        var rain = vm.LibraryItems.Single(x => x.Title == "Rain");
        vm.SelectedItem = rain;
        var folder = rain.LivelyInfoFolderPath;
        File.WriteAllText(Path.Combine(folder, "thumbnail.jpg"), "jpeg");
        var info = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(folder, "LivelyInfo.json")));
        info["Thumbnail"] = "thumbnail.jpg";
        File.WriteAllText(Path.Combine(folder, "LivelyInfo.json"), info.ToString());

        core.RaiseWallpaperUpdated(folder);

        var tile = vm.LibraryItems[0];
        Assert.NotSame(rain, tile);
        Assert.Equal(["Rain", "Waves"], vm.LibraryItems.Select(x => x.Title));
        Assert.Equal(Path.Combine(folder, "thumbnail.jpg"), tile.ImagePath);
        Assert.Same(tile, vm.SelectedItem);
    }

    [Fact]
    public async Task WallpaperUpdated_OfAnUnselectedTile_KeepsTheSelection()
    {
        WallpaperFixture.Create(tmp, "waves", "Waves");
        var vm = await CreateConnectedAsync();
        var waves = vm.LibraryItems[1];
        vm.SelectedItem = vm.LibraryItems[0];

        core.RaiseWallpaperUpdated(waves.LivelyInfoFolderPath + "/");

        Assert.NotSame(waves, vm.LibraryItems[1]);
        Assert.Same(vm.LibraryItems[0], vm.SelectedItem);
    }

    [Fact]
    public async Task WallpaperUpdated_UnknownOrUnreadableFolder_IsIgnored()
    {
        var vm = await CreateConnectedAsync();
        var before = vm.LibraryItems.ToList();
        using var other = new TempDirectory();
        var elsewhere = WallpaperFixture.Create(other, "storm", "Storm");

        core.RaiseWallpaperUpdated(elsewhere);
        File.Delete(Path.Combine(before[0].LivelyInfoFolderPath, "LivelyInfo.json"));
        core.RaiseWallpaperUpdated(before[0].LivelyInfoFolderPath);

        Assert.Equal(before, vm.LibraryItems);
    }

    [Fact]
    public async Task DisplaysChanged_ReloadsAndKeepsTheSelection()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = vm.Displays[0];

        core.Displays = [new DisplayMonitor { Id = "HDMI-A-1", IsPrimary = true }, new DisplayMonitor { Id = "DP-1" }];
        core.RaiseDisplaysChanged();

        await Wait.UntilAsync(() => vm.Displays.Count == 3 && vm.Displays[0].Id == "HDMI-A-1", "displays reloaded");
        Assert.Equal("DP-1", vm.SelectedDisplay?.Id);

        core.Displays = [new DisplayMonitor { Id = "HDMI-A-1", IsPrimary = true }];
        core.RaiseDisplaysChanged();

        await Wait.UntilAsync(() => vm.Displays.Count == 2, "displays reloaded");
        Assert.Equal("HDMI-A-1", vm.SelectedDisplay?.Id);
    }

    [Fact]
    public async Task Displays_EndWithSpanEntry()
    {
        var vm = await CreateConnectedAsync();

        Assert.Equal(3, vm.Displays.Count);
        var span = Assert.IsType<SpanDisplay>(vm.Displays[^1]);
        Assert.Equal(DisplayMonitor.SpanId, span.Id);
        Assert.Equal((0, 0, 4480, 1440), (span.X, span.Y, span.Width, span.Height));
        Assert.Equal("All displays (span, 4480x1440)", span.DisplayName);
        Assert.False(span.IsPrimary);
        Assert.Equal("DP-2", vm.SelectedDisplay?.Id);
    }

    [Fact]
    public async Task Displays_WithoutDisplays_HaveNoSpanEntry()
    {
        core.Displays = [];

        var vm = await CreateConnectedAsync();

        Assert.Empty(vm.Displays);
        Assert.Null(vm.SelectedDisplay);
    }

    [Fact]
    public async Task SetWallpaper_OnSpan_CallsCoreWithSpanId()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == DisplayMonitor.SpanId);
        var item = vm.LibraryItems[0];

        await vm.SetWallpaperCommand.ExecuteAsync(item);

        Assert.Equal([("SetWallpaper", item.LivelyInfoFolderPath, DisplayMonitor.SpanId)], core.Calls);
        Assert.Equal("\"Rain\" is running on all displays (span).", vm.StatusMessage);
    }

    [Fact]
    public async Task CloseWallpaper_OnSpan_CallsCoreWithSpanId()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == DisplayMonitor.SpanId);

        await vm.CloseWallpaperCommand.ExecuteAsync(null);

        Assert.Equal([("CloseWallpaper", DisplayMonitor.SpanId, "")], core.Calls);
        Assert.Equal("Wallpaper closed on all displays (span).", vm.StatusMessage);
    }

    [Fact]
    public async Task WallpaperChanged_OnSpan_UpdatesRunningAndStatus()
    {
        var (vm, props, _) = await CreateWithPropertiesAsync();
        core.Properties[DisplayMonitor.SpanId] = core.Properties["DP-1"];
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == DisplayMonitor.SpanId);
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(props));
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null));

        core.RaiseWallpaperChanged(DisplayMonitor.SpanId, props.LivelyInfoFolderPath);

        Assert.Equal(props.LivelyInfoFolderPath, vm.RunningWallpapers[DisplayMonitor.SpanId]);
        Assert.Equal("\"Props\" is running on all displays (span).", vm.StatusMessage);
        Assert.True(vm.CustomiseSelectedCommand.CanExecute(props));
        Assert.True(vm.CustomiseRunningCommand.CanExecute(null));

        await vm.CustomiseRunningCommand.ExecuteAsync(null);

        Assert.True(vm.Properties!.IsOpen, vm.Properties.StatusMessage);
        Assert.Equal(DisplayMonitor.SpanId, vm.Properties.DisplayId);
        Assert.Contains(("GetWallpaperProperties", DisplayMonitor.SpanId, ""), core.Calls);

        core.RaiseWallpaperChanged(DisplayMonitor.SpanId, null);

        Assert.False(vm.RunningWallpapers.ContainsKey(DisplayMonitor.SpanId));
        Assert.Equal("Wallpaper closed on all displays (span).", vm.StatusMessage);
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null));
        Assert.False(vm.Properties.IsOpen);
    }

    [Fact]
    public async Task DisplaysChanged_KeepsSpanSelected()
    {
        var vm = await CreateConnectedAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == DisplayMonitor.SpanId);

        core.Displays =
        [
            new DisplayMonitor { Id = "HDMI-A-1", Width = 1920, Height = 1080, IsPrimary = true },
            new DisplayMonitor { Id = "DP-1", Width = 3840, Height = 2160, X = 1920, Scale = 2 },
        ];
        core.RaiseDisplaysChanged();

        await Wait.UntilAsync(() => vm.Displays.Count == 3 && vm.Displays[0].Id == "HDMI-A-1", "displays reloaded");
        Assert.Same(vm.Displays[^1], vm.SelectedDisplay);
        Assert.Equal(DisplayMonitor.SpanId, vm.SelectedDisplay?.Id);
        Assert.Equal((3840, 1080), (vm.SelectedDisplay!.Width, vm.SelectedDisplay.Height));
        Assert.Equal("All displays (span, 3840x1080)", vm.SelectedDisplay.DisplayName);
    }

    private async Task<(LibraryViewModel Vm, LibraryModel Props, LibraryModel Rain)> CreateWithPropertiesAsync()
    {
        WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props");
        var vm = await CreateConnectedAsync();
        var props = vm.LibraryItems.Single(x => x.Title == "Props");
        var rain = vm.LibraryItems.Single(x => x.Title == "Rain");
        core.Properties["DP-1"] = WallpaperFixture.LivelyPropertiesSample;
        return (vm, props, rain);
    }

    [Fact]
    public async Task CustomiseSelected_EnabledOnlyWhenTileRunsOnSelectedDisplayWithProperties()
    {
        var (vm, props, rain) = await CreateWithPropertiesAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == "DP-1");

        Assert.False(vm.CustomiseSelectedCommand.CanExecute(props)); // not running

        core.RaiseWallpaperChanged("DP-1", props.LivelyInfoFolderPath);
        core.RaiseWallpaperChanged("DP-2", rain.LivelyInfoFolderPath);

        Assert.True(vm.CustomiseSelectedCommand.CanExecute(props));
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(null)); // nothing selected
        vm.SelectedItem = props;
        Assert.True(vm.CustomiseSelectedCommand.CanExecute(null));

        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == "DP-2");
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(props)); // runs elsewhere
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(rain)); // runs here, without LivelyProperties.json

        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == "DP-1");
        await vm.CustomiseSelectedCommand.ExecuteAsync(props);

        Assert.NotNull(vm.Properties);
        Assert.True(vm.Properties.IsOpen, vm.Properties.StatusMessage);
        Assert.Equal(("DP-1", props.LivelyInfoFolderPath, "Props"), (vm.Properties.DisplayId, vm.Properties.WallpaperFolder, vm.Properties.Title));
        Assert.Equal(["one.jpg", "two.png"], Assert.IsType<FolderDropdownItem>(vm.Properties.Items.Single(x => x.Name == "bg")).Files);
    }

    [Fact]
    public async Task CustomiseSelected_UsesPrimaryWhenNoDisplaySelected()
    {
        var (vm, props, _) = await CreateWithPropertiesAsync();
        vm.SelectedDisplay = null;
        core.Properties["DP-2"] = core.Properties["DP-1"];

        core.RaiseWallpaperChanged("DP-1", props.LivelyInfoFolderPath);
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(props)); // DP-2 is the primary

        core.RaiseWallpaperChanged("DP-2", props.LivelyInfoFolderPath);
        Assert.True(vm.CustomiseSelectedCommand.CanExecute(props));

        await vm.CustomiseSelectedCommand.ExecuteAsync(props);

        Assert.Equal("DP-2", vm.Properties!.DisplayId);
        Assert.True(vm.Properties.IsOpen);
        Assert.Contains(("GetWallpaperProperties", "DP-2", ""), core.Calls);
    }

    [Fact]
    public async Task CustomiseSelected_ReadError_GoesToStatusMessage()
    {
        var (vm, props, _) = await CreateWithPropertiesAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == "DP-1");
        core.Properties.Remove("DP-1");
        core.RaiseWallpaperChanged("DP-1", props.LivelyInfoFolderPath);

        await vm.CustomiseSelectedCommand.ExecuteAsync(props);

        Assert.False(vm.Properties!.IsOpen);
        Assert.Contains("Could not read the properties", vm.StatusMessage);
    }

    [Fact]
    public async Task CustomiseRunning_OpensPanelForRunningWallpaper()
    {
        var (vm, props, rain) = await CreateWithPropertiesAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == "DP-1");
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null)); // nothing runs

        core.RaiseWallpaperChanged("DP-1", rain.LivelyInfoFolderPath);
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null)); // no LivelyProperties.json

        core.RaiseWallpaperChanged("DP-1", props.LivelyInfoFolderPath);
        Assert.True(vm.CustomiseRunningCommand.CanExecute(null));

        await vm.CustomiseRunningCommand.ExecuteAsync(null);

        Assert.True(vm.Properties!.IsOpen, vm.Properties.StatusMessage);
        Assert.Equal("Props", vm.Properties.Title);
        Assert.NotEmpty(vm.Properties.Items);
    }

    [Fact]
    public async Task WallpaperChanged_UpdatesCanExecute()
    {
        var (vm, props, rain) = await CreateWithPropertiesAsync();
        vm.SelectedDisplay = vm.Displays.Single(x => x.Id == "DP-1");
        vm.SelectedItem = props;
        var selectedChanged = 0;
        var runningChanged = 0;
        vm.CustomiseSelectedCommand.CanExecuteChanged += (_, _) => selectedChanged++;
        vm.CustomiseRunningCommand.CanExecuteChanged += (_, _) => runningChanged++;

        core.RaiseWallpaperChanged("DP-1", props.LivelyInfoFolderPath);

        Assert.True(selectedChanged > 0);
        Assert.True(runningChanged > 0);
        Assert.True(vm.CustomiseSelectedCommand.CanExecute(null));
        Assert.True(vm.CustomiseRunningCommand.CanExecute(null));

        await vm.CustomiseRunningCommand.ExecuteAsync(null);
        selectedChanged = 0;
        core.RaiseWallpaperChanged("DP-1", rain.LivelyInfoFolderPath);

        Assert.True(selectedChanged > 0);
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(null));
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null));
        Assert.False(vm.Properties!.IsOpen); // the panel of the replaced wallpaper closed

        core.RaiseWallpaperChanged("DP-1", null);
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null));
    }

    [Fact]
    public void WithoutCore_CustomiseIsDisabled()
    {
        WallpaperFixture.CreateLivelyProperties(tmp, "props", "Props");
        var vm = new LibraryViewModel(null, [tmp.Path]);

        Assert.Null(vm.Properties);
        Assert.False(vm.CustomiseSelectedCommand.CanExecute(vm.LibraryItems[0]));
        Assert.False(vm.CustomiseRunningCommand.CanExecute(null));
    }

    #region library actions

    /// <summary>Records the paths it is asked to show.</summary>
    private sealed class FakeFileManager : lively.Services.IFileManager
    {
        public List<string> Shown { get; } = [];

        public Exception? Error { get; set; }

        public Task ShowItemAsync(string path)
        {
            Shown.Add(path);
            return Error != null ? Task.FromException(Error) : Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("/downloads/fluid.zip")]
    [InlineData("/downloads/OLD.ZIP")]
    public async Task ImportFiles_Zip_CallsImportPackage(string path)
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        core.ImportResultFolder = WallpaperFixture.Create(library, "fluid", "Fluid", Common.WallpaperType.web);

        await vm.ImportFilesAsync([path]);

        Assert.Equal([("ImportPackage", path, "")], core.Calls);
        Assert.Equal("Fluid", vm.SelectedItem?.Title);
        Assert.Equal("Imported 1 wallpaper(s).", vm.StatusMessage);
    }

    [Fact]
    public async Task ImportFiles_FolderNamedZip_IsAPageFolder()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        var folder = tmp.CreateDirectory("pages", "site.zip");
        core.ImportResultFolder = WallpaperFixture.Create(library, "site", "Site", Common.WallpaperType.web);

        await vm.ImportFilesAsync([folder]);

        Assert.Equal([("ImportWeb", folder, "")], core.Calls);
    }

    [Fact]
    public async Task ImportDropped_RoutesFilesPackagesFoldersAndAddresses()
    {
        using var library = new TempDirectory();
        var vm = await CreateConnectedAsync();
        var site = tmp.CreateDirectory("pages", "site");
        core.ImportResultFolder = WallpaperFixture.Create(library, "dropped", "Dropped");
        var targets = Helpers.FileUris.DropTargets(["/videos/a.mp4", "/downloads/b.zip", site], "https://example.com/\nfile:///pages/c.html");

        await vm.ImportDroppedAsync(targets);

        Assert.Equal([("ImportVideo", "/videos/a.mp4", ""), ("ImportPackage", "/downloads/b.zip", ""), ("ImportWeb", site, ""),
            ("AddUrl", "https://example.com/", ""), ("ImportWeb", "/pages/c.html", "")], core.Calls);
        Assert.Equal("Imported 5 wallpaper(s).", vm.StatusMessage);
    }

    [Fact]
    public async Task ImportDropped_Nothing_SaysWhatCanBeDropped()
    {
        var vm = await CreateConnectedAsync();

        await vm.ImportDroppedAsync([]);

        Assert.Empty(core.Calls);
        Assert.StartsWith("Nothing to import: drop", vm.StatusMessage);
    }

    [Fact]
    public async Task HasSelection_FollowsSelectedItem()
    {
        var vm = await CreateConnectedAsync();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(vm.HasSelection);

        vm.SelectedItem = vm.LibraryItems[0];

        Assert.True(vm.HasSelection);
        Assert.Contains(nameof(LibraryViewModel.HasSelection), changed);
        vm.SelectedItem = null;
        Assert.False(vm.HasSelection);
    }

    [Fact]
    public async Task CanExportOrDeleteSelected_NeedsASelectionAndTheCore()
    {
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => a());
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.SelectedItem = vm.LibraryItems[0];
        Assert.True(vm.HasSelection);
        Assert.False(vm.CanExportOrDeleteSelected);

        await vm.InitializeAsync();
        Assert.True(vm.CanExportOrDeleteSelected);
        Assert.Equal(2, changed.Count(x => x == nameof(LibraryViewModel.CanExportOrDeleteSelected)));

        vm.SetCoreUnavailable("gone");
        Assert.False(vm.CanExportOrDeleteSelected);
        vm.SelectedItem = null;
        Assert.False(vm.CanExportOrDeleteSelected);
    }

    [Fact]
    public async Task DeleteWallpaper_AsksTheCore_AndTheTileGoesOnWallpaperDeleted()
    {
        WallpaperFixture.Create(tmp, "waves", "Waves");
        var vm = await CreateConnectedAsync();
        var rain = vm.LibraryItems[0];
        vm.SelectedItem = rain;

        await vm.DeleteWallpaperCommand.ExecuteAsync(null);

        Assert.Equal([("DeleteWallpaper", rain.LivelyInfoFolderPath, "")], core.Calls);
        Assert.Equal("Deleted \"Rain\".", vm.StatusMessage);
        // The tile stays until the core reports the folder deleted.
        Assert.Equal(["Rain", "Waves"], vm.LibraryItems.Select(x => x.Title));

        core.RaiseWallpaperDeleted(rain.LivelyInfoFolderPath + "/");

        Assert.Equal(["Waves"], vm.LibraryItems.Select(x => x.Title));
        Assert.Null(vm.SelectedItem);
        Assert.False(vm.HasSelection);
    }

    [Fact]
    public async Task WallpaperDeleted_OfAnUnselectedOrUnknownTile_KeepsTheSelection()
    {
        WallpaperFixture.Create(tmp, "waves", "Waves");
        var vm = await CreateConnectedAsync();
        vm.SelectedItem = vm.LibraryItems[0];

        core.RaiseWallpaperDeleted(tmp.Combine("unknown"));
        core.RaiseWallpaperDeleted(vm.LibraryItems[1].LivelyInfoFolderPath);

        Assert.Equal(["Rain"], vm.LibraryItems.Select(x => x.Title));
        Assert.Same(vm.LibraryItems[0], vm.SelectedItem);
    }

    [Fact]
    public async Task DeleteWallpaper_ErrorGoesToStatusMessage()
    {
        var vm = await CreateConnectedAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.WallpaperNotFound, "\"/x\" is not a wallpaper folder of the library.");

        await vm.DeleteWallpaperCommand.ExecuteAsync(vm.LibraryItems[0]);

        Assert.Equal("Could not delete \"Rain\": \"/x\" is not a wallpaper folder of the library.", vm.StatusMessage);
        Assert.Single(vm.LibraryItems);
    }

    [Fact]
    public async Task DeleteWallpaper_WithoutItem_DoesNotCallTheCore()
    {
        var vm = await CreateConnectedAsync();

        await vm.DeleteWallpaperCommand.ExecuteAsync(null);

        Assert.Empty(core.Calls);
        Assert.Equal("Select a wallpaper first.", vm.StatusMessage);
    }

    [Fact]
    public async Task ExportWallpaper_SendsFolderAndPath()
    {
        var vm = await CreateConnectedAsync();
        var item = vm.LibraryItems[0];

        await vm.ExportWallpaperAsync(item, "/home/someone/rain.zip");

        Assert.Equal([("ExportWallpaper", item.LivelyInfoFolderPath, "/home/someone/rain.zip")], core.Calls);
        Assert.Equal("Exported \"Rain\" to /home/someone/rain.zip.", vm.StatusMessage);
        Assert.Equal("rain.zip", LibraryViewModel.ExportFileName(item));
    }

    [Fact]
    public async Task ExportWallpaper_ErrorGoesToStatusMessage()
    {
        var vm = await CreateConnectedAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "The folder \"/nope\" does not exist.");

        await vm.ExportWallpaperAsync(vm.LibraryItems[0], "/nope/rain.zip");

        Assert.Equal("Could not export \"Rain\": The folder \"/nope\" does not exist.", vm.StatusMessage);
    }

    [Fact]
    public async Task OpenFileLocation_ShowsTheFolder_OrTheFileOfAnAbsolutePathWallpaper()
    {
        var video = tmp.WriteFile("v", "videos", "clip.mp4");
        var absolute = tmp.CreateDirectory("clip");
        Common.Helpers.Storage.JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(absolute, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = "Clip",
            Type = Common.WallpaperType.video,
            FileName = video,
            IsAbsolutePath = true,
        });
        var rain = WallpaperFixture.Create(tmp, "rain", "Rain");
        var files = new FakeFileManager();
        var vm = new LibraryViewModel(core, [tmp.Path], a => a(), fileManager: files);
        await vm.InitializeAsync();
        vm.SelectedItem = vm.LibraryItems.Single(x => x.Title == "Clip");

        await vm.OpenFileLocationCommand.ExecuteAsync(null);
        await vm.OpenFileLocationCommand.ExecuteAsync(vm.LibraryItems.Single(x => x.Title == "Rain"));

        Assert.Equal([video, rain], files.Shown);
    }

    [Fact]
    public async Task OpenFileLocation_Failure_GoesToStatusMessage()
    {
        var files = new FakeFileManager { Error = new InvalidOperationException("xdg-open could not be started.") };
        WallpaperFixture.Create(tmp, "rain", "Rain");
        var vm = new LibraryViewModel(core, [tmp.Path], a => a(), fileManager: files);

        await vm.OpenFileLocationCommand.ExecuteAsync(vm.LibraryItems[0]);

        Assert.Equal("Could not open the file manager: xdg-open could not be started.", vm.StatusMessage);
    }

    [Fact]
    public void WallpaperDetails_ShowTheLivelyInfoFields()
    {
        var folder = tmp.CreateDirectory("fluid");
        File.WriteAllText(Path.Combine(folder, "index.html"), "");
        Common.Helpers.Storage.JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(folder, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = "Fluid",
            Desc = "WebGL fluid simulation",
            Author = "Pavel Dobryakov",
            License = "MIT",
            Contact = " ",
            Type = Common.WallpaperType.web,
            FileName = "index.html",
        });

        var details = WallpaperDetails.From(Core.Library.LibraryScanner.ScanFolder(folder)!);

        Assert.Equal(("Fluid", "Pavel Dobryakov", "WebGL fluid simulation", "MIT", "—", "Webpage (web)", folder),
            (details.Title, details.Author, details.Description, details.License, details.Contact, details.Type, details.Folder));
    }

    #endregion
}
