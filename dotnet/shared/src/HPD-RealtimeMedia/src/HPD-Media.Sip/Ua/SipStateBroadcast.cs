#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace HPD.Media.Sip;

/// <summary>
/// A broadcast of state changes: every reader starts at the current state and then sees each change in
/// order. Readers have unbounded queues because state changes are rare and few; a reader that stops reading only holds
/// its own queue. Completion ends every reader after the last state.
/// </summary>
internal sealed class SipStateBroadcast<T>
    where T : struct
{
    private readonly object gate = new();
    private readonly List<Channel<T>> readers = [];
    private T current;
    private bool completed;

    public SipStateBroadcast(T initial)
    {
        current = initial;
    }

    /// <summary>Gets the current state.</summary>
    public T Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>Sets the state and tells every reader; returns the previous state, or null when it did not change.</summary>
    public T? Set(T value)
    {
        Channel<T>[] snapshot;
        T previous;
        lock (gate)
        {
            if (EqualityComparer<T>.Default.Equals(current, value) || completed)
            {
                return null;
            }

            previous = current;
            current = value;
            snapshot = [.. readers];
        }

        foreach (Channel<T> reader in snapshot)
        {
            reader.Writer.TryWrite(value);
        }

        return previous;
    }

    /// <summary>Ends every reader after the states already queued.</summary>
    public void Complete()
    {
        Channel<T>[] snapshot;
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            snapshot = [.. readers];
            readers.Clear();
        }

        foreach (Channel<T> reader in snapshot)
        {
            reader.Writer.TryComplete();
        }
    }

    /// <summary>Reads the current state, then every change, until <see cref="Complete"/> or cancellation.</summary>
    public async IAsyncEnumerable<T> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        lock (gate)
        {
            channel.Writer.TryWrite(current);
            if (completed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                readers.Add(channel);
            }
        }

        try
        {
            await foreach (T state in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return state;
            }
        }
        finally
        {
            lock (gate)
            {
                readers.Remove(channel);
            }
        }
    }
}
