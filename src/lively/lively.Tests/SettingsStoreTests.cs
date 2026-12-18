using System.Collections.Concurrent;
using lively.Ipc;
using lively.Models;
using lively.Services;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

public sealed class SettingsStoreTests
{
    private readonly FakeCoreClient core = new();

    private SettingsStore CreateStore(TimeSpan? echoWindow = null, Action<Action>? post = null) =>
        new(core, post ?? (a => a()), echoWindow ?? TimeSpan.Zero);

    private static Func<SettingsModel, bool> SetVolume(int volume) => s =>
    {
        if (s.WallpaperVolume == volume)
        {
            return false;
        }
        s.WallpaperVolume = volume;
        return true;
    };

    [Fact]
    public async Task Load_ReadsTheSettingsAndBecomesAvailable()
    {
        core.Settings = new SettingsModel { WallpaperVolume = 30, ShowTrayIcon = false };
        var store = CreateStore();
        var changed = new List<SettingsModel>();
        var availableChanged = 0;
        store.Changed += (_, s) => changed.Add(s);
        store.AvailableChanged += (_, _) => availableChanged++;

        Assert.False(store.IsAvailable);
        Assert.Null(store.Current);
        await store.LoadAsync();

        Assert.True(store.IsAvailable);
        Assert.Equal(1, availableChanged);
        var current = Assert.Single(changed);
        Assert.Same(current, store.Current);
        Assert.Equal(30, current.WallpaperVolume);
        Assert.False(current.ShowTrayIcon);
    }

    [Fact]
    public async Task Load_WithoutCore_Throws()
    {
        var store = new SettingsStore(null);

        await Assert.ThrowsAsync<InvalidOperationException>(store.LoadAsync);
        Assert.False(store.IsAvailable);
    }

    [Fact]
    public async Task Update_WritesTheChangeOverTheCoresCurrentSettings()
    {
        var store = CreateStore();
        await store.LoadAsync();
        // Changed by another client after the load: kept by the read before the write.
        core.Settings = new SettingsModel { Startup = true, Language = "de-DE" };
        SettingsModel? changed = null;
        store.Changed += (_, s) => changed = s;

        Assert.True(await store.UpdateAsync(SetVolume(40)));

        Assert.Equal([("SetSettings", "40", "")], core.Calls);
        Assert.True(core.Settings.Startup);
        Assert.Equal("de-DE", core.Settings.Language);
        Assert.NotNull(changed);
        Assert.Same(changed, store.Current);
        Assert.Equal(40, changed.WallpaperVolume);
        Assert.True(changed.Startup);
    }

    [Fact]
    public async Task Update_ThatChangesNothing_DoesNotWriteButTakesTheRead()
    {
        var store = CreateStore();
        await store.LoadAsync();
        // Another client's change whose signal was not applied.
        core.Settings = new SettingsModel { WallpaperVolume = 40, Startup = true };

        Assert.False(await store.UpdateAsync(SetVolume(40)));

        Assert.Empty(core.Calls);
        Assert.True(store.Current!.Startup);
        Assert.Equal(40, store.Current.WallpaperVolume);
    }

    [Fact]
    public async Task Update_Failure_IsThrownAndKeepsTheSettings()
    {
        var store = CreateStore();
        await store.LoadAsync();
        var before = store.Current;
        core.CallError = new DBusErrorReplyException(CoreErrors.InvalidSettings, "bad");

        await Assert.ThrowsAsync<DBusErrorReplyException>(() => store.UpdateAsync(SetVolume(40)));

        Assert.Same(before, store.Current);
    }

    [Fact]
    public async Task Updates_RunOneAtATimeSoThatNoneUndoesAnother()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.SetSettingsGate = new TaskCompletionSource();

        var volume = store.UpdateAsync(SetVolume(40));
        var startup = store.UpdateAsync(s =>
        {
            s.Startup = true;
            return true;
        });
        Assert.Single(core.Calls); // the second one waits for the first one's write
        core.SetSettingsGate.SetResult();
        await Task.WhenAll(volume, startup);

        Assert.Equal(40, core.Settings.WallpaperVolume);
        Assert.True(core.Settings.Startup);
        Assert.Equal(40, store.Current!.WallpaperVolume);
        Assert.True(store.Current.Startup);
    }

    [Fact]
    public async Task Signal_WhileIdle_IsApplied()
    {
        var store = CreateStore();
        await store.LoadAsync();
        var getCalls = core.GetSettingsCalls;
        var changed = new List<SettingsModel>();
        store.Changed += (_, s) => changed.Add(s);

        core.RaiseSettingsChanged(new SettingsModel { AnimatedPreviews = false, WallpaperVolume = 70 });

        var current = Assert.Single(changed);
        Assert.False(current.AnimatedPreviews);
        Assert.Equal(70, current.WallpaperVolume);
        Assert.Same(current, store.Current);
        Assert.Equal(getCalls, core.GetSettingsCalls);
    }

    [Fact]
    public async Task EchoOfTheOwnWrite_IsDroppedWithoutReadingAgain()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.SetSettingsGate = new TaskCompletionSource();
        var update = store.UpdateAsync(SetVolume(40));
        var getCalls = core.GetSettingsCalls;
        var changed = new List<int>();
        store.Changed += (_, s) => changed.Add(s.WallpaperVolume);

        // The daemon signals the write before it replies.
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 40 });
        core.SetSettingsGate.SetResult();
        await update;

        Assert.Equal([40], changed);
        Assert.Equal(getCalls, core.GetSettingsCalls);
    }

    [Fact]
    public async Task SameJsonAgainAfterTheEcho_IsAnotherWriteAndIsReadAgain()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.SetSettingsGate = new TaskCompletionSource();
        var update = store.UpdateAsync(SetVolume(40));
        var getCalls = core.GetSettingsCalls;

        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 40 }); // the echo
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 40 }); // another client wrote the same
        core.SetSettingsGate.SetResult();
        await update;

        Assert.Equal(getCalls + 1, core.GetSettingsCalls);
    }

    [Fact]
    public async Task SignalWithTheJsonOfAFailedWrite_IsNotTakenForItsEcho()
    {
        var queued = new ConcurrentQueue<Action>();
        void Drain()
        {
            while (queued.TryDequeue(out var action))
            {
                action();
            }
        }
        var store = CreateStore(TimeSpan.FromMilliseconds(300), queued.Enqueue);
        await store.LoadAsync();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "daemon is shutting down");
        await Assert.ThrowsAsync<DBusErrorReplyException>(() => store.UpdateAsync(SetVolume(40)));
        core.CallError = null;
        var getCalls = core.GetSettingsCalls;

        // Within the window after the failed write: another client wrote what the failed write had.
        core.Settings = new SettingsModel { WallpaperVolume = 40 };
        core.RaiseSettingsChanged(core.Settings);
        Drain();

        await Wait.UntilAsync(() =>
        {
            Drain();
            return core.GetSettingsCalls > getCalls;
        }, "a read at the end of the echo window");
        Assert.Equal(40, store.Current!.WallpaperVolume);
    }

    [Fact]
    public async Task OtherSignal_DuringAWrite_IsNotAppliedButReadAfterIt()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.SetSettingsGate = new TaskCompletionSource();
        var update = store.UpdateAsync(SetVolume(40));
        var changed = new List<(int Volume, bool Tray)>();
        store.Changed += (_, s) => changed.Add((s.WallpaperVolume, s.ShowTrayIcon));

        // Another client's change (older than the write here, as the daemon orders them).
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 10 });
        Assert.Empty(changed);
        core.SetSettingsGate.SetResult();
        await update;

        // The write, then a read of what the core has now.
        Assert.Equal([(40, true), (40, true)], changed);
        Assert.Equal(40, store.Current!.WallpaperVolume);
    }

    [Fact]
    public async Task SignalDuringARead_IsReadAgainAfterTheReadIsApplied()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.Settings = new SettingsModel { WallpaperVolume = 10 };
        var reply = new TaskCompletionSource();
        core.NextGetSettingsGate = reply;
        var changed = new List<int>();
        store.Changed += (_, s) => changed.Add(s.WallpaperVolume);

        var load = store.LoadAsync(); // has read 10, the reply is on its way
        core.Settings = new SettingsModel { WallpaperVolume = 20 };
        core.RaiseSettingsChanged(core.Settings);
        Assert.Empty(changed);
        reply.SetResult();
        await load;

        // The older read first, then the read it caused: the core's value stays.
        Assert.Equal([10, 20], changed);
        Assert.Equal(20, store.Current!.WallpaperVolume);
    }

    [Fact]
    public async Task Signal_WithinTheEchoWindow_IsReadAgainWhenTheWindowEnds()
    {
        // Posts run when the test drains them, as on the UI thread.
        var queued = new ConcurrentQueue<Action>();
        void Drain()
        {
            while (queued.TryDequeue(out var action))
            {
                action();
            }
        }
        var store = CreateStore(TimeSpan.FromMilliseconds(300), queued.Enqueue);
        await store.LoadAsync();
        await store.UpdateAsync(SetVolume(40));
        var changed = new List<int>();
        store.Changed += (_, s) => changed.Add(s.WallpaperVolume);

        // A late echo of an older write, posted to the UI thread after the reply.
        core.RaiseSettingsChanged(new SettingsModel { WallpaperVolume = 25 });
        Drain();
        Assert.Empty(changed);

        await Wait.UntilAsync(() =>
        {
            Drain();
            return changed.Count > 0;
        }, "a read at the end of the echo window");
        Assert.Equal([40], changed);
    }

    [Fact]
    public async Task CoreGoneAndBack_IsUnavailableThenReadsAgain()
    {
        var store = CreateStore();
        await store.LoadAsync();
        var availability = new List<bool>();
        store.AvailableChanged += (_, _) => availability.Add(store.IsAvailable);

        core.RaiseAvailableChanged(false);
        Assert.False(store.IsAvailable);
        // The restarted daemon read a changed Settings.json.
        core.Settings = new SettingsModel { Startup = true, WallpaperVolume = 15 };
        core.RaiseAvailableChanged(true);

        Assert.Equal([false, true], availability);
        Assert.True(store.Current!.Startup);
        Assert.Equal(15, store.Current.WallpaperVolume);
    }

    [Fact]
    public void SetUnavailable_BeforeTheFirstRead_EndsConnecting()
    {
        var store = CreateStore();
        var raised = 0;
        store.AvailableChanged += (_, _) => raised++;

        Assert.True(store.IsConnecting);
        store.SetUnavailable();

        Assert.False(store.IsConnecting);
        Assert.False(store.IsAvailable);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task SetUnavailable_RaisesAvailableChanged()
    {
        var store = CreateStore();
        await store.LoadAsync();
        var raised = 0;
        store.AvailableChanged += (_, _) => raised++;

        store.SetUnavailable();
        store.SetUnavailable();

        Assert.False(store.IsAvailable);
        Assert.Equal(1, raised);
    }

    private static Func<SettingsModel, bool> SetCloseToTray(bool value) => s =>
    {
        if (s.CloseToTray == value)
        {
            return false;
        }
        s.CloseToTray = value;
        return true;
    };

    [Fact]
    public async Task Intended_HasAPendingWrite_UntilItIsWritten()
    {
        var store = CreateStore();
        await store.LoadAsync();
        Assert.Same(store.Current, store.Intended);
        Assert.False(store.HasPendingWrites);
        core.SetSettingsGate = new TaskCompletionSource();

        var update = store.UpdateAsync(SetCloseToTray(false));

        Assert.True(store.HasPendingWrites);
        Assert.True(store.Current!.CloseToTray);
        Assert.False(store.Intended!.CloseToTray);
        // A copy: the change is not in the store's settings before the core has it.
        Assert.NotSame(store.Current, store.Intended);
        var writes = store.WaitForWritesAsync();
        Assert.False(writes.IsCompleted);

        core.SetSettingsGate.SetResult();
        await writes.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(update.IsCompletedSuccessfully);
        Assert.False(store.HasPendingWrites);
        Assert.False(store.Current.CloseToTray);
        Assert.Same(store.Current, store.Intended);
    }

    [Fact]
    public async Task Intended_HasWritesThatWait_InOrder()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.SetSettingsGate = new TaskCompletionSource();

        var first = store.UpdateAsync(SetVolume(10));
        var second = store.UpdateAsync(SetVolume(20));
        var third = store.UpdateAsync(SetCloseToTray(false));

        Assert.Equal(20, store.Intended!.WallpaperVolume);
        Assert.False(store.Intended.CloseToTray);
        Assert.Equal(0, store.Current!.WallpaperVolume);
        core.SetSettingsGate.SetResult();
        await store.WaitForWritesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(first.IsCompletedSuccessfully && second.IsCompletedSuccessfully && third.IsCompletedSuccessfully);
        Assert.Equal(20, store.Current.WallpaperVolume);
        Assert.False(store.Current.CloseToTray);
    }

    [Fact]
    public async Task Intended_AfterAFailedWrite_IsTheCoresValue_AndTheWaitDoesNotThrow()
    {
        var store = CreateStore();
        await store.LoadAsync();
        core.SetSettingsGate = new TaskCompletionSource();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "daemon is shutting down");

        var update = store.UpdateAsync(SetCloseToTray(false));
        Assert.False(store.Intended!.CloseToTray);
        var writes = store.WaitForWritesAsync();
        core.SetSettingsGate.SetResult();

        await writes.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<DBusErrorReplyException>(() => update);
        Assert.False(store.HasPendingWrites);
        Assert.True(store.Intended!.CloseToTray);
        Assert.Same(store.Current, store.Intended);
    }

    [Fact]
    public async Task WaitForWrites_DoesNotWaitForWritesAskedLater()
    {
        var store = CreateStore();
        await store.LoadAsync();
        Assert.True(store.WaitForWritesAsync().IsCompleted);
        var firstGate = new TaskCompletionSource();
        core.SetSettingsGate = firstGate;
        var first = store.UpdateAsync(SetVolume(10));
        var writes = store.WaitForWritesAsync();
        // Asked for after the wait; it runs after the first one, and its read is held.
        var secondGate = new TaskCompletionSource();
        core.NextGetSettingsGate = secondGate;
        var second = store.UpdateAsync(SetVolume(20));

        firstGate.SetResult();
        await writes.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(first.IsCompletedSuccessfully);
        Assert.False(second.IsCompleted);
        Assert.True(store.HasPendingWrites);
        Assert.Equal(20, store.Intended!.WallpaperVolume);
        secondGate.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
