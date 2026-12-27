#nullable enable

using System.Threading.Tasks.Sources;

namespace HPD.Media.RtpTransport;

/// <summary>
/// A coalescing wake-up for one waiter, reused for every wait so that a loop that waits for work allocates nothing: a
/// <see cref="Set"/> before the wait makes the next <see cref="WaitAsync"/> complete at once; several sets before it count as one.
/// </summary>
/// <remarks>
/// The waiter's continuation never runs on the thread that calls <see cref="Set"/>: the signal queues itself, as one
/// preallocated <see cref="IThreadPoolWorkItem"/>, and completes the wait on the pool thread. That keeps the producer's
/// call short and, unlike <see cref="ManualResetValueTaskSourceCore{TResult}.RunContinuationsAsynchronously"/>, allocates
/// no work item per wake-up.
/// </remarks>
internal sealed class AsyncSignal : IValueTaskSource, IThreadPoolWorkItem
{
    private readonly object gate = new();
    private ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = false };
    private bool signaled;
    private bool waiting;
    private bool held;

    /// <summary>Gets a value indicating whether the waiter is parked: it waits and no wake-up is pending, so it has nothing to do until the next <see cref="Set"/>.</summary>
    public bool IsWaiting
    {
        get
        {
            lock (gate)
            {
                return waiting && !signaled;
            }
        }
    }

    /// <summary>Waits for the next <see cref="Set"/>. One waiter at a time.</summary>
    public ValueTask WaitAsync()
    {
        lock (gate)
        {
            if (signaled)
            {
                signaled = false;
                return ValueTask.CompletedTask;
            }

            core.Reset();
            waiting = true;
            return new ValueTask(this, core.Version);
        }
    }

    /// <summary>Wakes the waiter, or makes the next wait complete at once.</summary>
    public void Set()
    {
        bool wake = false;
        lock (gate)
        {
            if (waiting && !held)
            {
                waiting = false;
                wake = true;
            }
            else
            {
                signaled = true;
            }
        }

        if (wake)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    /// <summary>
    /// Keeps a parked waiter parked: wake-ups stay pending until <see cref="Release"/>. For the network simulator, which holds the egress loop while one
    /// moment of fake time queues its packets, so that the loop sees them all, whatever the pool threads do.
    /// </summary>
    public void Hold()
    {
        lock (gate)
        {
            held = true;
        }
    }

    /// <summary>Ends a <see cref="Hold"/> and delivers a pending wake-up.</summary>
    public void Release()
    {
        bool wake = false;
        lock (gate)
        {
            held = false;
            if (waiting && signaled)
            {
                waiting = false;
                signaled = false;
                wake = true;
            }
        }

        if (wake)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    void IThreadPoolWorkItem.Execute() => core.SetResult(true);

    public void GetResult(short token) => core.GetResult(token);

    public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        core.OnCompleted(continuation, state, token, flags);
}
