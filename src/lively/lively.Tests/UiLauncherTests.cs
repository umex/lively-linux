using System.Collections.Concurrent;
using lively.Common;
using lively.Core.Tray;
using lively.Core.Wallpapers;
using lively.Tests.Fakes;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>
/// Open Lively from the tray: activating a running UI (a fake under a private name) or starting it, and the notification
/// when it cannot.
/// </summary>
public sealed class UiLauncherTests : IAsyncLifetime
{
    private static readonly PlayerLaunchInfo Ui = new("/opt/lively/lively", []);

    private readonly string uiName = "io.github.lively_linux.Test.U" + Guid.NewGuid().ToString("N");
    private readonly List<DBusConnection> connections = [];
    private readonly ConcurrentQueue<(PlayerLaunchInfo Launch, string? Token)> started = new();
    private readonly ConcurrentQueue<(string Summary, string Body)> notified = new();
    private DBusConnection daemon = null!;

    public async Task InitializeAsync() => daemon = await ConnectAsync();

    public Task DisposeAsync()
    {
        foreach (var c in connections)
        {
            c.Dispose();
        }
        return Task.CompletedTask;
    }

    private async Task<DBusConnection> ConnectAsync()
    {
        var connection = new DBusConnection(DBusAddress.Session!);
        connections.Add(connection);
        await connection.ConnectAsync();
        return connection;
    }

    /// <param name="starts">What the start returns: false for a UI that could not be started.</param>
    /// <param name="notify">The notification; null to record it.</param>
    private UiLauncher Create(Func<PlayerLaunchInfo>? resolve = null, bool starts = true, Func<DBusConnection, string, string, Task>? notify = null) =>
        new(uiName, Constants.DBus.UiObjectPath, resolve ?? (() => Ui), (launch, token) =>
        {
            started.Enqueue((launch, token));
            return Task.FromResult(starts);
        }, notify ?? ((_, summary, body) =>
        {
            notified.Enqueue((summary, body));
            return Task.CompletedTask;
        }));

    [DBusFact]
    public async Task Running_IsActivatedWithTheToken_AndNotStarted()
    {
        var app = new FakeApplication(await ConnectAsync(), uiName);
        await app.StartAsync();

        await Create().OpenAsync(daemon, "token-1");

        var platformData = Assert.Single(app.Activations);
        Assert.Equal("token-1", platformData["activation-token"].GetString());
        Assert.Empty(started);
    }

    [DBusFact]
    public async Task Running_WithoutToken_SendsNoToken()
    {
        var app = new FakeApplication(await ConnectAsync(), uiName);
        await app.StartAsync();

        await Create().OpenAsync(daemon, null);

        Assert.Empty(Assert.Single(app.Activations));
    }

    [DBusFact]
    public async Task NotRunning_IsStartedWithTheToken()
    {
        await Create().OpenAsync(daemon, "token-2");
        await Create().OpenAsync(daemon, "");

        Assert.Equal([(Ui, "token-2"), (Ui, (string?)null)], started);
        Assert.Empty(notified);
    }

    [DBusFact]
    public async Task NotRunning_WithoutTheExecutable_StartsNothing()
    {
        var launcher = Create(() => throw new FileNotFoundException("Executable \"lively\" was not found in /opt/lively."));

        await launcher.OpenAsync(daemon, null);

        Assert.Empty(started);
        var (summary, body) = Assert.Single(notified);
        Assert.Equal("Cannot open Lively", summary);
        Assert.Contains("lively-daemon --install-user", body);
        Assert.Contains("build folder", body);
    }

    [DBusFact]
    public async Task NotRunning_StartFails_Notifies()
    {
        await Create(starts: false).OpenAsync(daemon, "token-3");

        Assert.Equal([(Ui, "token-3")], started);
        var (summary, body) = Assert.Single(notified);
        Assert.Equal("Cannot open Lively", summary);
        Assert.Contains("/opt/lively/lively could not be started", body);
        Assert.Contains("lively-daemon --install-user", body);
    }

    [DBusFact]
    public async Task NotRunning_WithoutTheExecutable_SendsTheNotificationOverTheBus()
    {
        var server = new FakeNotifications(await ConnectAsync(), "io.github.lively_linux.Test.N" + Guid.NewGuid().ToString("N"));
        await server.StartAsync();
        var launcher = Create(() => throw new FileNotFoundException("not found"), notify: new DesktopNotifier(server.BusName).NotifyAsync);

        await launcher.OpenAsync(daemon, null);

        var notification = Assert.Single(server.Notified);
        Assert.Equal("Lively Wallpaper", notification.AppName);
        Assert.Equal("io.github.lively_linux.Lively", notification.AppIcon);
        Assert.Equal("Cannot open Lively", notification.Summary);
        Assert.Contains("lively-daemon --install-user", notification.Body);
        Assert.Equal("io.github.lively_linux.Lively", notification.Hints["desktop-entry"].GetString());
    }

    [DBusFact]
    public async Task Notification_Body_IsEscapedForMarkup()
    {
        var server = new FakeNotifications(await ConnectAsync(), "io.github.lively_linux.Test.N" + Guid.NewGuid().ToString("N"));
        await server.StartAsync();
        var ui = new PlayerLaunchInfo("/opt/a<b>&c/lively", []);
        var launcher = Create(() => ui, starts: false, notify: new DesktopNotifier(server.BusName).NotifyAsync);

        await launcher.OpenAsync(daemon, null);

        var body = Assert.Single(server.Notified).Body;
        Assert.StartsWith("/opt/a&lt;b&gt;&amp;c/lively could not be started. ", body);
        Assert.Contains("(src/lively/lively/bin/Debug/net10.0 or bin/Release/net10.0)", body);
        Assert.Equal("a &amp;lt; &lt;b&gt;", DesktopNotifier.EscapeMarkup("a &lt; <b>"));
    }

    [DBusFact]
    public async Task Notification_WithoutAServer_IsOnlyLogged()
    {
        var notifier = new DesktopNotifier("io.github.lively_linux.Test.None" + Guid.NewGuid().ToString("N"));

        // Returns (ServiceUnknown is caught), and the launcher goes on.
        await notifier.NotifyAsync(daemon, "Summary", "Body");
        await Create(() => throw new FileNotFoundException("not found"), notify: notifier.NotifyAsync).OpenAsync(daemon, null);

        Assert.Empty(started);
    }
}
