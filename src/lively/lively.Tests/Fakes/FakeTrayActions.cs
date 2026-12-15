using System.Collections.Concurrent;
using lively.Core.Tray;

namespace lively.Tests.Fakes;

/// <summary>Records what the tray menu and item ask for; <see cref="State"/> is set by the test.</summary>
internal sealed class FakeTrayActions : ITrayActions
{
    public TrayMenuState State { get; set; }

    /// <summary>"open", "pause", "resume", "close-all" and "quit", in call order.</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    public string? Token { get; private set; }

    public void ProvideActivationToken(string token) => Token = token;

    public Task OpenUiAsync()
    {
        Calls.Enqueue("open");
        return Task.CompletedTask;
    }

    public Task SetPausedAsync(bool paused)
    {
        Calls.Enqueue(paused ? "pause" : "resume");
        return Task.CompletedTask;
    }

    public Task CloseAllWallpapersAsync()
    {
        Calls.Enqueue("close-all");
        return Task.CompletedTask;
    }

    public void Quit() => Calls.Enqueue("quit");
}
