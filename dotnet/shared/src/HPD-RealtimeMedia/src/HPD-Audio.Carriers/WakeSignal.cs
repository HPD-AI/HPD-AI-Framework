#nullable enable

using System.Threading.Tasks.Sources;

namespace HPD.Audio.Carriers;

/// <summary>
/// An allocation-free auto-reset wake-up for one waiting loop: <see cref="Set"/> wakes it at once,
/// and a wait with a timeout also ends when the timeout passes.
/// </summary>
internal sealed class WakeSignal : IValueTaskSource, IDisposable
{
    private readonly object gate = new();
    private readonly ITimer timer;
    private ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = true };
    private bool waiting;
    private bool signaled;

    public WakeSignal(TimeProvider timeProvider)
    {
        timer = timeProvider.CreateTimer(static state => ((WakeSignal)state!).Elapse(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Waits for <see cref="Set"/> or, when given, the timeout. One waiter at a time.</summary>
    public ValueTask WaitAsync(TimeSpan timeout)
    {
        lock (gate)
        {
            if (signaled)
            {
                signaled = false;
                return ValueTask.CompletedTask;
            }

            core.Reset();
            core.RunContinuationsAsynchronously = true;
            waiting = true;
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                timer.Change(timeout, Timeout.InfiniteTimeSpan);
            }

            return new ValueTask(this, core.Version);
        }
    }

    /// <summary>Wakes the waiter, or the next wait when none is waiting.</summary>
    public void Set()
    {
        lock (gate)
        {
            if (!waiting)
            {
                signaled = true;
                return;
            }

            waiting = false;
        }

        // Outside the lock: the waiter cannot wait again before it is woken.
        core.SetResult(true);
    }

    public void Dispose() => timer.Dispose();

    void IValueTaskSource.GetResult(short token) => core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => core.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        core.OnCompleted(continuation, state, token, flags);

    private void Elapse()
    {
        lock (gate)
        {
            // A late tick from an earlier wait only wakes the loop early; it recomputes and waits again.
            if (!waiting)
            {
                return;
            }

            waiting = false;
        }

        // Already on a pool thread: the loop continues here rather than hopping to another one.
        core.RunContinuationsAsynchronously = false;
        core.SetResult(true);
    }
}
