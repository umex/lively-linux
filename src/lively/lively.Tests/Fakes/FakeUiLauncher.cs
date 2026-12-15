using System.Collections.Concurrent;
using lively.Core.Tray;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>Records <see cref="IUiLauncher.OpenAsync"/> calls.</summary>
internal sealed class FakeUiLauncher : IUiLauncher
{
    /// <summary>The activation token of every call.</summary>
    public ConcurrentQueue<string?> Opened { get; } = new();

    public Task OpenAsync(DBusConnection connection, string? activationToken)
    {
        Opened.Enqueue(activationToken);
        return Task.CompletedTask;
    }
}
