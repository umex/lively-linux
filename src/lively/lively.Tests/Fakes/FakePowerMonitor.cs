using lively.Core.Power;

namespace lively.Tests.Fakes;

/// <summary>An <see cref="IPowerMonitor"/> whose state the test sets; <see cref="Set"/> raises Changed on a change.</summary>
internal sealed class FakePowerMonitor : IPowerMonitor
{
    private volatile PowerState state = new(false, false);

    public PowerState State => state;

    public event EventHandler<PowerState>? Changed;

    public Task StartAsync() => Task.CompletedTask;

    public void Set(bool onBattery, bool powerSaver)
    {
        var next = new PowerState(onBattery, powerSaver);
        if (next == state)
        {
            return;
        }
        state = next;
        Changed?.Invoke(this, next);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
