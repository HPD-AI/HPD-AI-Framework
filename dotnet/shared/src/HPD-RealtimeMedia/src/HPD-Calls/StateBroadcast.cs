#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace HPD.Calls;

/// <summary>
/// The current value of one piece of a call's state and its changes, for any number of readers: each starts at the
/// current value and sees every change until the stream is completed.
/// </summary>
internal sealed class StateBroadcast<T>(Call call, T initial, bool completed = false)
    where T : struct, IEquatable<T>
{
    private readonly Lock gate = new();
    private readonly List<Channel<T>> readers = [];
    private T current = initial;
    private bool completed = completed;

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

    public void Set(T next)
    {
        lock (gate)
        {
            if (completed || current.Equals(next))
            {
                return;
            }

            current = next;
            foreach (Channel<T> reader in readers)
            {
                reader.Writer.TryWrite(next);
            }
        }
    }

    /// <summary>Lets a stream that was made completed take values: for a capability turned on before anything read it.</summary>
    public void Open()
    {
        lock (gate)
        {
            completed = false;
        }
    }

    public void Complete()
    {
        lock (gate)
        {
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
        Channel<T> channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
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
            while (true)
            {
                T value;
                try
                {
                    if (!await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && call.End is not null)
                {
                    // The host cancels a handler's token when its call ends; the states end with the call.
                    yield break;
                }

                while (channel.Reader.TryRead(out value))
                {
                    yield return value;
                }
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
