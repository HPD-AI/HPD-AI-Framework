#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// Which extended sequence numbers arrived, and which of them were padding, for the newest <see cref="Window"/> numbers.
/// It outlives the packets themselves: the reference rules
/// ask what was missing or padding since a packet that is long gone.
/// </summary>
internal sealed class SequenceHistory
{
    // Twice the largest ring of packet slots, so every number the assembler still holds is known.
    public const int Window = 4096;

    private readonly ulong[] received = new ulong[Window / 64];
    private readonly ulong[] padding = new ulong[Window / 64];

    // Arrived, and nothing of what it carried was taken: for what it may have said, it is lost.
    private readonly ulong[] unread = new ulong[Window / 64];
    private long newest = long.MinValue;
    private long oldest = long.MaxValue;

    // The newest number that left the window, or was jumped over, lost or unread.
    private long forgottenLoss = long.MinValue;

    public void Clear()
    {
        Array.Clear(received);
        Array.Clear(padding);
        Array.Clear(unread);
        newest = long.MinValue;
        oldest = long.MaxValue;
        forgottenLoss = long.MinValue;
    }

    public void Add(long sequence, bool isPadding)
    {
        if (newest == long.MinValue)
        {
            newest = sequence;
        }
        else if (sequence > newest)
        {
            Forget(sequence - Window);
            if (sequence - newest >= Window)
            {
                Array.Clear(received);
                Array.Clear(padding);
                Array.Clear(unread);
            }
            else
            {
                for (long at = newest + 1; at <= sequence; at++)
                {
                    Reset(at);
                }
            }

            newest = sequence;
        }
        else if (newest - sequence >= Window)
        {
            return;
        }

        oldest = Math.Min(oldest, sequence);
        (int word, ulong bit) = At(sequence);
        received[word] |= bit;
        if (isPadding)
        {
            padding[word] |= bit;
        }
    }

    public bool IsReceived(long sequence) => IsSet(received, sequence);

    public bool IsPadding(long sequence) => IsSet(padding, sequence);

    /// <summary>
    /// Whether fewer than <paramref name="limit"/> numbers between the two are missing. A distance beyond what is remembered
    /// counts as too many.
    /// </summary>
    public bool FewerMissing(long after, long before, int limit)
    {
        long between = before - after - 1;
        if (between < limit)
        {
            return true;
        }

        if (between >= Window)
        {
            return false;
        }

        int missing = 0;
        for (long at = after + 1; at < before; at++)
        {
            if (!IsReceived(at) && ++missing >= limit)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A packet that arrived could not be read, or holds a part of something that was not put together yet.</summary>
    public void MarkUnread(long sequence)
    {
        if (IsReceived(sequence))
        {
            (int word, ulong bit) = At(sequence);
            unread[word] |= bit;
        }
    }

    /// <summary>What the packets from <paramref name="first"/> to <paramref name="last"/> carry was read after all.</summary>
    public void MarkRead(long first, long last)
    {
        for (long at = first; at <= last; at++)
        {
            if (IsReceived(at))
            {
                (int word, ulong bit) = At(at);
                unread[word] &= ~bit;
            }
        }
    }

    /// <summary>
    /// Whether what a packet between the two carried is unknown: it has not arrived, or it was not read. Numbers that left
    /// the window are remembered by the newest of them that was so. Nothing before the first packet counts.
    /// </summary>
    public bool AnyUnknownBetween(long after, long before)
    {
        if (newest == long.MinValue)
        {
            return false;
        }

        if (forgottenLoss > after)
        {
            return true;
        }

        long at = Math.Max(oldest, newest - Window + 1);
        if (after >= at)
        {
            at = after + 1;
        }

        for (; at < before; at++)
        {
            (int word, ulong bit) = At(at);
            if (at > newest || (received[word] & ~unread[word] & bit) == 0)
            {
                return true;
            }

            // A whole word of known numbers at once.
            if ((at & 63) == 0 && at + 63 < before && at + 63 <= newest && (received[word] & ~unread[word]) == ulong.MaxValue)
            {
                at += 63;
            }
        }

        return false;
    }

    /// <summary>Whether nothing between the two is anything but padding (empty when they are neighbours).</summary>
    public bool OnlyPaddingBetween(long after, long before)
    {
        if (before <= after || before - after > Window)
        {
            return false;
        }

        for (long at = after + 1; at < before; at++)
        {
            if (!IsPadding(at))
            {
                return false;
            }
        }

        return true;
    }

    private static (int Word, ulong Bit) At(long sequence)
    {
        int index = (int)(sequence & (Window - 1));
        return (index >> 6, 1UL << (index & 63));
    }

    private bool IsSet(ulong[] bits, long sequence)
    {
        if (newest == long.MinValue || sequence > newest || newest - sequence >= Window)
        {
            return false;
        }

        (int word, ulong bit) = At(sequence);
        return (bits[word] & bit) != 0;
    }

    // The numbers up to and including `leaving` fall out of the window.
    private void Forget(long leaving)
    {
        if (leaving > newest)
        {
            // Jumped over: none of them arrived.
            forgottenLoss = leaving;
            return;
        }

        for (long at = Math.Max(oldest, newest - Window + 1); at <= leaving; at++)
        {
            (int word, ulong bit) = At(at);
            if ((received[word] & ~unread[word] & bit) == 0)
            {
                forgottenLoss = at;
            }
        }
    }

    private void Reset(long sequence)
    {
        (int word, ulong bit) = At(sequence);
        received[word] &= ~bit;
        padding[word] &= ~bit;
        unread[word] &= ~bit;
    }
}
