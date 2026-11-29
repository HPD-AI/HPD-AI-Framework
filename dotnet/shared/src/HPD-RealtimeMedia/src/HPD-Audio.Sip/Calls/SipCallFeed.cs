#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace HPD.Audio.Sip;

/// <summary>
/// A value with a change feed for any number of readers: each reader starts at the current value, sees every later change,
/// and ends when the feed completes (the call closed). Each reader buffers at most <see cref="Capacity"/> unread values and
/// drops its oldest beyond that.
/// </summary>
internal sealed class SipCallFeed<T>(T initial)
    where T : struct
{
    private const int Capacity = 64;
    private readonly object gate = new();
    private readonly List<Channel<T>> readers = [];
    private T current = initial;
    private bool completed;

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

    /// <summary>Sets the value and tells every reader; does nothing when unchanged or after completion.</summary>
    /// <returns>True when the value changed.</returns>
    public bool Set(T value)
    {
        lock (gate)
        {
            if (completed || EqualityComparer<T>.Default.Equals(current, value))
            {
                return false;
            }

            current = value;
            foreach (Channel<T> reader in readers)
            {
                reader.Writer.TryWrite(value);
            }

            return true;
        }
    }

    /// <summary>Changes the value with <paramref name="update"/> under the feed's lock.</summary>
    public bool Update(Func<T, T> update)
    {
        lock (gate)
        {
            return Set(update(current));
        }
    }

    public void Complete()
    {
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            foreach (Channel<T> reader in readers)
            {
                reader.Writer.TryComplete();
            }

            readers.Clear();
        }
    }

    public async IAsyncEnumerable<T> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Channel<T> channel = Channel.CreateBounded<T>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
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
            await foreach (T value in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return value;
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
