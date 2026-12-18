using Avalonia.Controls;
using lively.Models;
using lively.Services;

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
    public void EveryCloseReason_IsCovered()
    {
        Assert.Equal(Enum.GetValues<WindowCloseReason>().Order(), AllReasons.Order());
    }
}
