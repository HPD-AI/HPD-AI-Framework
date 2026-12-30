#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>
/// The retransmission budget of a transport (design section 3.5, decision R14): resends and RTX packets together may carry at most
/// <c>target rate x 500 ms</c> of bytes in any sliding 500 ms window, so a NACK storm cannot starve the media. An HPD policy: the pinned libwebrtc
/// has the hook but no limiter (<c>rtp_sender.cc:261,331</c>), and pion's responder limits the same way.
/// </summary>
/// <remarks>The window is 25 bins of 20 ms. The lock is a leaf: nothing is called while it is held, and it is taken under a sender's lock.</remarks>
internal sealed class RtpRetransmissionBudget
{
    /// <summary>The length of the sliding window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(500);

    private const int BinCount = 25;

    private readonly object gate = new();
    private readonly long[] bins = new long[BinCount];
    private readonly long binTicks;
    private long currentBin = long.MinValue;
    private long total;

    /// <summary>Creates the budget.</summary>
    /// <param name="timestampFrequency">The clock's ticks per second.</param>
    public RtpRetransmissionBudget(long timestampFrequency) => binTicks = Math.Max(1, (long)(Window.TotalSeconds * timestampFrequency) / BinCount);

    /// <summary>Gets the bytes the window holds now.</summary>
    public long UsedBytes
    {
        get
        {
            lock (gate)
            {
                return total;
            }
        }
    }

    /// <summary>Takes <paramref name="bytes"/> from the budget when the window has room for them.</summary>
    /// <param name="bytes">The size of the resend.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    /// <param name="bitsPerSecond">The target rate the budget is a share of.</param>
    /// <returns>False when the resend would take the window over <c>rate x 500 ms</c>.</returns>
    public bool TryUse(int bytes, long now, long bitsPerSecond)
    {
        long limit = (long)(bitsPerSecond / 8.0 * Window.TotalSeconds);
        lock (gate)
        {
            Advance(now);
            if (total + bytes > limit)
            {
                return false;
            }

            bins[(int)(currentBin % BinCount)] += bytes;
            total += bytes;
            return true;
        }
    }

    /// <summary>
    /// Starts the window anew. For a sender that turns one of its encodings off: what was resent of it, at the rate before, would otherwise leave
    /// the sizes that stay on without resends for the length of the window, just when the rate fell and their losses are asked for.
    /// </summary>
    public void Reset()
    {
        lock (gate)
        {
            Array.Clear(bins);
            total = 0;
        }
    }

    private void Advance(long now)
    {
        long bin = now / binTicks;
        if (currentBin == long.MinValue)
        {
            currentBin = bin;
            return;
        }

        if (bin <= currentBin)
        {
            return;
        }

        long steps = Math.Min(bin - currentBin, BinCount);
        for (long i = 1; i <= steps; i++)
        {
            int index = (int)((currentBin + i) % BinCount);
            total -= bins[index];
            bins[index] = 0;
        }

        currentBin = bin;
    }
}
