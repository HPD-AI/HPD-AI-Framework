#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// A preallocated work item that delivers a small value to a callback on a pool thread, outside every lock of the caller (design section 10:
/// events go through a coalescing work item, "latest value wins, not run after dispose"). Raising it allocates nothing: the item and its callback
/// are made once, and several raises before it runs deliver one value.
/// </summary>
/// <remarks>The raise is a few atomic operations and one queue to the pool, so it may be called while a lock is held: nothing of the owner's runs inline.</remarks>
internal sealed class RtpCoalescedWorkItem : IThreadPoolWorkItem
{
    private readonly Action<int> run;
    private int queued;
    private int pending;
    private int stopped;

    /// <summary>Creates the item.</summary>
    /// <param name="run">The callback; it is given the value, 0 or more. It runs on a pool thread and must catch its own exceptions.</param>
    public RtpCoalescedWorkItem(Action<int> run) => this.run = run;

    /// <summary>Raises the item with <paramref name="value"/> (0 or more).</summary>
    /// <param name="value">The value to deliver.</param>
    /// <param name="keepStrongest">True to deliver the largest value raised before the item runs; false to deliver the latest.</param>
    public void Raise(int value, bool keepStrongest = false)
    {
        if (Volatile.Read(ref stopped) != 0)
        {
            return;
        }

        int encoded = value + 1;
        if (keepStrongest)
        {
            int seen = Volatile.Read(ref pending);
            while (encoded > seen)
            {
                int previous = Interlocked.CompareExchange(ref pending, encoded, seen);
                if (previous == seen)
                {
                    break;
                }

                seen = previous;
            }
        }
        else
        {
            Volatile.Write(ref pending, encoded);
        }

        if (Interlocked.Exchange(ref queued, 1) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    /// <summary>Gets a value indicating whether nothing raised is waiting to run or running.</summary>
    public bool IsIdle => Volatile.Read(ref pending) == 0 && Volatile.Read(ref queued) == 0;

    /// <summary>Stops the item: a raise after this, and one still queued, do nothing.</summary>
    public void Stop() => Volatile.Write(ref stopped, 1);

    void IThreadPoolWorkItem.Execute()
    {
        // One run at a time: while the callback runs, <c>queued</c> stays set, so a raise only leaves its value, and the loop delivers it after the
        // callback returns. Several raises that come during a callback are delivered as one.
        while (true)
        {
            int encoded = Interlocked.Exchange(ref pending, 0);
            if (encoded != 0 && Volatile.Read(ref stopped) == 0)
            {
                run(encoded - 1);
            }

            // A full fence, not a volatile write: a release store may be passed by the load of <c>pending</c> below, and then a raise that saw
            // <c>queued</c> still set and this run that did not see its value would lose it between them.
            Interlocked.Exchange(ref queued, 0);
            if (Volatile.Read(ref pending) == 0 || Volatile.Read(ref stopped) != 0 || Interlocked.Exchange(ref queued, 1) != 0)
            {
                return;
            }
        }
    }
}
