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

    /// <summary>How long storing a token takes; widens the window in which a call run out of order would miss it.</summary>
    public TimeSpan TokenDelay { get; set; }

    /// <summary>The token each <see cref="OpenUiAsync"/> found (and took), in call order.</summary>
    public ConcurrentQueue<string?> OpenedWithToken { get; } = new();

    /// <summary>When set, <see cref="Quit"/> blocks until it is set, as a shutdown that takes a while.</summary>
    public ManualResetEventSlim? QuitGate { get; set; }

    public void ProvideActivationToken(string token)
    {
        Thread.Sleep(TokenDelay);
        Token = token;
    }

    public Task OpenUiAsync()
    {
        Calls.Enqueue("open");
        OpenedWithToken.Enqueue(Token);
        Token = null;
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

    public void Quit()
    {
        Calls.Enqueue("quit");
        QuitGate?.Wait();
    }
}
