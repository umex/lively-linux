using Avalonia.Controls;
using lively.Ipc;
using lively.Models;
using lively.Services;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

public class CloseBehaviorTests
{
    private static readonly WindowCloseReason[] AllReasons =
    [
        WindowCloseReason.Undefined,
        WindowCloseReason.WindowClosing,
        WindowCloseReason.OwnerWindowClosing,
        WindowCloseReason.ApplicationShutdown,
        WindowCloseReason.OSShutdown,
    ];

    public static TheoryData<WindowCloseReason> Reasons() => new(AllReasons);

    [Theory]
    [MemberData(nameof(Reasons))]
    public void OnlyTheUsersClose_WithCloseToTrayOff_QuitsTheDaemon(WindowCloseReason reason)
    {
        var expected = reason == WindowCloseReason.WindowClosing;

        Assert.Equal(expected, CloseBehavior.QuitsDaemon(reason, true, new SettingsModel { CloseToTray = false }));
        // Close to system tray on (the default): never.
        Assert.False(CloseBehavior.QuitsDaemon(reason, true, new SettingsModel { CloseToTray = true }));
        Assert.False(CloseBehavior.QuitsDaemon(reason, true, new SettingsModel()));
        // lively-daemon not reachable: its settings are the last ones read, or none.
        Assert.False(CloseBehavior.QuitsDaemon(reason, false, new SettingsModel { CloseToTray = false }));
        Assert.False(CloseBehavior.QuitsDaemon(reason, false, null));
        // Settings unknown.
        Assert.False(CloseBehavior.QuitsDaemon(reason, true, null));
    }

    [Fact]
    public async Task TheStoresPendingWrite_Counts_UnlessItFails()
    {
        var core = new FakeCoreClient();
        var store = new SettingsStore(core, a => a(), TimeSpan.Zero);
        Assert.False(CloseBehavior.QuitsDaemon(WindowCloseReason.WindowClosing, store)); // not read yet
        await store.LoadAsync();
        Assert.False(CloseBehavior.QuitsDaemon(WindowCloseReason.WindowClosing, store));

        // The switch flipped, its write not answered yet.
        core.SetSettingsGate = new TaskCompletionSource();
        var off = store.UpdateAsync(s => { s.CloseToTray = false; return true; });
        Assert.True(CloseBehavior.QuitsDaemon(WindowCloseReason.WindowClosing, store));
        Assert.False(CloseBehavior.QuitsDaemon(WindowCloseReason.ApplicationShutdown, store));
        core.SetSettingsGate.SetResult();
        await off;
        Assert.True(CloseBehavior.QuitsDaemon(WindowCloseReason.WindowClosing, store));

        // Flipped back, and the write fails: the core's value, off, counts.
        core.SetSettingsGate = new TaskCompletionSource();
        core.CallError = new DBusErrorReplyException(CoreErrors.Failed, "failed");
        var on = store.UpdateAsync(s => { s.CloseToTray = true; return true; });
        Assert.False(CloseBehavior.QuitsDaemon(WindowCloseReason.WindowClosing, store));
        core.SetSettingsGate.SetResult();
        await Assert.ThrowsAsync<DBusErrorReplyException>(() => on);
        Assert.True(CloseBehavior.QuitsDaemon(WindowCloseReason.WindowClosing, store));
    }

    [Fact]
    public void EveryCloseReason_IsCovered()
    {
        Assert.Equal(Enum.GetValues<WindowCloseReason>().Order(), AllReasons.Order());
    }
}
