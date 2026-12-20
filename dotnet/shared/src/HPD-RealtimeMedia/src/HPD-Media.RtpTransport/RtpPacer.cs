#nullable enable

using System.Buffers;

namespace HPD.Media.RtpTransport;

/// <summary>One packet waiting in the pacer: a leased buffer with the plaintext packet, and what the egress writer needs.</summary>
internal struct PacerItem
{
    /// <summary>The leased buffer (<see cref="ArrayPool{T}.Shared"/>, or <see cref="Slab"/> when that is set) that holds the plaintext RTP packet: header and payload, no extension.</summary>
    public byte[] Buffer;

    /// <summary>
    /// The transport's buffer slab the <see cref="Buffer"/> came from (RTX wrapping and padding, design section 10: a buffer rented on one thread and
    /// returned on another spills to the garbage collector under <see cref="ArrayPool{T}.Shared"/>), or null for a shared-pool buffer.
    /// </summary>
    public RtpBufferSlab? Slab;

    public int Length;

    public uint Ssrc;

    public RtpExtensionValues Values;

    public RtpPacketPriority Priority;

    public bool Retransmission;

    /// <summary>The transport values the egress writer puts into the packet: the media identifier and the stream identifier now.</summary>
    public RtpTransportValues Transport;

    /// <summary>
    /// For a resend on the media SSRC: the extension map the original was written with. When set, the writer uses it with
    /// <see cref="Transport"/> and <see cref="Values"/> as stored, so the header is byte for byte the original's (the same SRTP
    /// index, with a changed header, would reuse an AEAD nonce, RFC 7714 section 8.1). Null for every other packet.
    /// </summary>
    public RtpHeaderExtensionMap? PinnedMap;

    /// <summary>
    /// The sender that keeps this packet for resending, which hears the transport values the packet went out with, or null
    /// when the sender keeps nothing.
    /// </summary>
    public RtpSender? Recorder;
}

/// <summary>What <see cref="RtpPacer.TryDequeue"/> decided.</summary>
internal enum PacerOutcome
{
    /// <summary>A packet was dequeued.</summary>
    Released,

    /// <summary>Nothing is queued.</summary>
    Empty,

    /// <summary>Packets are queued, but the budget is spent; try again after the wait.</summary>
    Wait
}

/// <summary>
/// The pacer (design section 3.4): four priority queues in release order (audio, retransmission, video, padding), each
/// bounded by bytes with the oldest packet dropped on overflow, and a leaky bucket that budgets everything but audio.
/// </summary>
/// <remarks>
/// <para>
/// Audio is never budget-limited: an audio packet is released at once, ahead of everything else, and does not draw on the
/// bucket, so audio timing is the same as without a pacer. The other classes draw on a bucket that refills at the target
/// rate up to the burst (<see cref="RtpPacerOptions.MaxBurst"/> of the rate). A packet is released while the bucket is
/// positive and may leave it in debt, which the next packet waits out; that keeps a packet larger than the burst
/// sendable, at the target rate on average.
/// </para>
/// <para>Time is the caller's: <see cref="TryDequeue"/> takes a <see cref="TimeProvider"/> timestamp, so the pacer is deterministic on fake time. Thread-safe.</para>
/// </remarks>
internal sealed class RtpPacer
{
    private const int ClassCount = 4;

    private readonly object gate = new();
    private readonly Queue<PacerItem>[] queues = new Queue<PacerItem>[ClassCount];
    private readonly long[] queuedBytes = new long[ClassCount];
    private readonly int[] limits = new int[ClassCount];
    private readonly long[] dropped = new long[ClassCount];
    private readonly double timestampFrequency;
    private readonly TimeSpan maxBurst;
    private double bytesPerSecond;
    private double capacity;
    private double tokens;
    private long lastRefill;
    private bool started;

    public RtpPacer(RtpPacerOptions options, long timestampFrequency)
    {
        this.timestampFrequency = timestampFrequency;
        maxBurst = options.MaxBurst;
        for (int i = 0; i < ClassCount; i++)
        {
            queues[i] = new Queue<PacerItem>();
            limits[i] = options.QueueBytes((RtpPacketPriority)i);
        }

        ApplyRate(options.InitialRate);
        tokens = capacity;
    }

    /// <summary>Gets the budget rate in bits per second.</summary>
    public long Rate
    {
        get
        {
            lock (gate)
            {
                return (long)(bytesPerSecond * 8);
            }
        }
    }

    /// <summary>Gets the packets dropped from the queue of <paramref name="priority"/> because it was full.</summary>
    public long Dropped(RtpPacketPriority priority)
    {
        lock (gate)
        {
            return dropped[(int)priority];
        }
    }

    /// <summary>Gets the bytes queued in the class <paramref name="priority"/>.</summary>
    public long QueuedBytes(RtpPacketPriority priority)
    {
        lock (gate)
        {
            return queuedBytes[(int)priority];
        }
    }

    /// <summary>Gets the packets queued in the class <paramref name="priority"/>.</summary>
    public int QueuedPackets(RtpPacketPriority priority)
    {
        lock (gate)
        {
            return queues[(int)priority].Count;
        }
    }

    /// <summary>Sets the budget rate in bits per second, as a congestion controller does from V-S2 on (internal until then).</summary>
    public void SetTargetRate(long bitsPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bitsPerSecond, 8_000L);
        lock (gate)
        {
            ApplyRate(bitsPerSecond);
            tokens = Math.Min(tokens, capacity);
        }
    }

    /// <summary>
    /// Queues a packet in its class. When the class's queue is full the oldest packets are dropped and counted until it fits;
    /// a packet larger than the whole queue is dropped itself.
    /// </summary>
    /// <param name="item">The packet.</param>
    /// <param name="droppedBytes">The bytes of the packets dropped, the new one included when it was dropped.</param>
    /// <param name="accepted">False when the packet itself was dropped.</param>
    /// <returns>How many packets were dropped, the new one included.</returns>
    public int Enqueue(in PacerItem item, out long droppedBytes, out bool accepted)
    {
        int index = (int)item.Priority;
        int droppedNow = 0;
        droppedBytes = 0;
        accepted = true;
        lock (gate)
        {
            Queue<PacerItem> queue = queues[index];
            if (item.Length > limits[index])
            {
                accepted = false;
                droppedBytes = item.Length;
                ReturnBuffer(item);
                dropped[index]++;
                return 1;
            }

            while (queue.Count > 0 && queuedBytes[index] + item.Length > limits[index])
            {
                PacerItem oldest = queue.Dequeue();
                queuedBytes[index] -= oldest.Length;
                droppedBytes += oldest.Length;
                ReturnBuffer(oldest);
                dropped[index]++;
                droppedNow++;
            }

            queue.Enqueue(item);
            queuedBytes[index] += item.Length;
        }

        return droppedNow;
    }

    /// <summary>Releases the next packet that may go out at <paramref name="now"/>, or says how long to wait.</summary>
    /// <param name="now">The time, in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="item">The released packet.</param>
    /// <param name="waitTicks">When the outcome is <see cref="PacerOutcome.Wait"/>, the ticks until the budget allows the next packet.</param>
    public PacerOutcome TryDequeue(long now, out PacerItem item, out long waitTicks)
    {
        waitTicks = 0;
        lock (gate)
        {
            Queue<PacerItem> audio = queues[(int)RtpPacketPriority.Audio];
            if (audio.Count > 0)
            {
                item = audio.Dequeue();
                queuedBytes[(int)RtpPacketPriority.Audio] -= item.Length;
                return PacerOutcome.Released;
            }

            int next = -1;
            for (int i = (int)RtpPacketPriority.Retransmission; i < ClassCount; i++)
            {
                if (queues[i].Count > 0)
                {
                    next = i;
                    break;
                }
            }

            if (next < 0)
            {
                item = default;
                return PacerOutcome.Empty;
            }

            Refill(now);
            if (tokens <= 0)
            {
                item = default;
                waitTicks = Math.Max(1, (long)Math.Ceiling(-tokens / bytesPerSecond * timestampFrequency) + 1);
                return PacerOutcome.Wait;
            }

            item = queues[next].Dequeue();
            queuedBytes[next] -= item.Length;
            tokens -= item.Length;
            return PacerOutcome.Released;
        }
    }

    /// <summary>Drops everything queued outside the audio class, as when the transport ends.</summary>
    /// <returns>How many packets were dropped.</returns>
    public int ClearNonAudio()
    {
        int count = 0;
        lock (gate)
        {
            for (int i = (int)RtpPacketPriority.Retransmission; i < ClassCount; i++)
            {
                while (queues[i].TryDequeue(out PacerItem item))
                {
                    ReturnBuffer(item);
                    count++;
                }

                queuedBytes[i] = 0;
            }
        }

        return count;
    }

    /// <summary>Drops everything queued.</summary>
    public void Clear()
    {
        lock (gate)
        {
            for (int i = 0; i < ClassCount; i++)
            {
                while (queues[i].TryDequeue(out PacerItem item))
                {
                    ReturnBuffer(item);
                }

                queuedBytes[i] = 0;
            }
        }
    }

    internal static void ReturnBuffer(in PacerItem item)
    {
        if (item.Slab is { } slab)
        {
            slab.Return(item.Buffer);
        }
        else
        {
            ArrayPool<byte>.Shared.Return(item.Buffer);
        }
    }

    private void ApplyRate(long bitsPerSecond)
    {
        bytesPerSecond = bitsPerSecond / 8.0;
        capacity = bytesPerSecond * maxBurst.TotalSeconds;
    }

    private void Refill(long now)
    {
        if (!started)
        {
            started = true;
            lastRefill = now;
            return;
        }

        if (now > lastRefill)
        {
            tokens = Math.Min(capacity, tokens + ((now - lastRefill) / timestampFrequency * bytesPerSecond));
            lastRefill = now;
        }
    }
}
