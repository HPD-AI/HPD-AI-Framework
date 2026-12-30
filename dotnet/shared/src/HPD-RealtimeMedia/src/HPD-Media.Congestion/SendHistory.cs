#nullable enable

namespace HPD.Media.Congestion;

/// <summary>One packet in the send history.</summary>
internal struct SentRecord
{
    public const byte Sent = 1;
    public const byte NotSent = 2;
    public const byte Received = 4;
    public const byte LossCounted = 8;

    public long Sequence;
    public long SendMicroseconds;
    public int Size;

    /// <summary>The bytes sent between the packet before this one and this one whose arrival is never reported.</summary>
    public int UnreportedBytes;
    public uint Ssrc;
    public int ProbeClusterId;

    /// <summary>The loss model's observation a loss of this packet was given to, or zero (design section 4.3).</summary>
    public int LossObservation;
    public ushort RtpSequence;
    public CongestionPacketClass Class;
    public byte Flags;
}

/// <summary>
/// The send history (design section 4.1, "Allocation rules"): a time-and-count ring indexed by transport sequence. It keeps
/// 10 s (libwebrtc keeps 60 s, <c>transport_feedback_adapter.cc:39</c>), starts at 512 entries (an audio call holds about 500)
/// and doubles when an entry younger than 10 s would be overwritten, up to 32 768. Growth is the only allocation.
/// With RFC 8888 matching, a per-SSRC index of the same size finds a record by its RTP sequence number.
/// </summary>
internal sealed class SendHistory
{
    public const long RetentionMicroseconds = 10_000_000L;
    public const int InitialCapacity = 512;
    public const int MaxCapacity = 32_768;
    public const int MaxTrackedSsrcs = 16;

    private readonly bool indexBySsrc;
    private SentRecord[] ring = new SentRecord[InitialCapacity];
    private readonly SsrcIndex[] indexes = new SsrcIndex[MaxTrackedSsrcs];
    private int indexCount;
    private long oldest;
    private long next;
    private bool empty = true;

    public SendHistory(bool indexBySsrc)
    {
        this.indexBySsrc = indexBySsrc;
    }

    private struct SsrcIndex
    {
        public uint Ssrc;
        public long[] Slots;
    }

    public int Capacity => ring.Length;

    public int Count => empty ? 0 : (int)(next - oldest);

    public long NextSequence => next;

    public void Clear()
    {
        Array.Clear(ring);
        for (int i = 0; i < indexCount; i++)
        {
            Array.Clear(indexes[i].Slots);
        }

        empty = true;
        oldest = 0;
        next = 0;
    }

    /// <summary>Appends a packet, filling any skipped numbers as not sent. Returns false for a number at or below the last.</summary>
    public bool TryAdd(in SentRecord record)
    {
        if (empty)
        {
            oldest = record.Sequence;
            next = record.Sequence;
            empty = false;
        }
        else if (record.Sequence < next)
        {
            return false;
        }

        // A long gap (more than the largest ring) restarts the history rather than filling it.
        if (record.Sequence - next >= MaxCapacity)
        {
            Clear();
            empty = false;
            oldest = record.Sequence;
            next = record.Sequence;
        }

        while (next < record.Sequence)
        {
            Append(new SentRecord { Sequence = next, SendMicroseconds = record.SendMicroseconds, Flags = SentRecord.NotSent });
        }

        Append(record);
        return true;
    }

    /// <summary>Marks a number as never sent (a failed send), adding it if it is the next number.</summary>
    public void MarkNotSent(long sequence, long nowMicroseconds)
    {
        if (empty || sequence >= next)
        {
            if (empty)
            {
                // Nothing sent yet: remember nothing. Feedback never reports on this number as sent.
                return;
            }

            TryAdd(new SentRecord { Sequence = sequence, SendMicroseconds = nowMicroseconds, Flags = SentRecord.NotSent });
            return;
        }

        if (sequence >= oldest)
        {
            ref SentRecord record = ref ring[(int)(sequence & (ring.Length - 1))];
            record.Flags = SentRecord.NotSent;
        }
    }

    public ref SentRecord Find(long sequence)
    {
        if (empty || sequence < oldest || sequence >= next)
        {
            return ref System.Runtime.CompilerServices.Unsafe.NullRef<SentRecord>();
        }

        return ref ring[(int)(sequence & (ring.Length - 1))];
    }

    public ref SentRecord Find(uint ssrc, ushort rtpSequence)
    {
        for (int i = 0; i < indexCount; i++)
        {
            if (indexes[i].Ssrc != ssrc)
            {
                continue;
            }

            long[] slots = indexes[i].Slots;
            long stored = slots[rtpSequence & (slots.Length - 1)];
            if (stored != 0)
            {
                ref SentRecord record = ref Find(stored - 1);
                if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref record) && record.Ssrc == ssrc && record.RtpSequence == rtpSequence && (record.Flags & SentRecord.Sent) != 0)
                {
                    return ref record;
                }
            }

            break;
        }

        return ref System.Runtime.CompilerServices.Unsafe.NullRef<SentRecord>();
    }

    private void Append(in SentRecord record)
    {
        long cutoff = record.SendMicroseconds - RetentionMicroseconds;
        while (oldest < next && ring[(int)(oldest & (ring.Length - 1))].SendMicroseconds < cutoff)
        {
            oldest++;
        }

        if (next - oldest >= ring.Length)
        {
            if (ring.Length < MaxCapacity)
            {
                Grow();
            }
            else
            {
                oldest++;
            }
        }

        ring[(int)(next & (ring.Length - 1))] = record;
        if (indexBySsrc && (record.Flags & SentRecord.Sent) != 0)
        {
            AddToIndex(record.Ssrc, record.RtpSequence, record.Sequence);
        }

        next++;
    }

    private void AddToIndex(uint ssrc, ushort rtpSequence, long sequence)
    {
        for (int i = 0; i < indexCount; i++)
        {
            if (indexes[i].Ssrc == ssrc)
            {
                indexes[i].Slots[rtpSequence & (indexes[i].Slots.Length - 1)] = sequence + 1;
                return;
            }
        }

        if (indexCount == MaxTrackedSsrcs)
        {
            return;
        }

        indexes[indexCount] = new SsrcIndex { Ssrc = ssrc, Slots = new long[ring.Length] };
        indexes[indexCount].Slots[rtpSequence & (ring.Length - 1)] = sequence + 1;
        indexCount++;
    }

    private void Grow()
    {
        int capacity = ring.Length * 2;
        var grown = new SentRecord[capacity];
        for (long sequence = oldest; sequence < next; sequence++)
        {
            grown[(int)(sequence & (capacity - 1))] = ring[(int)(sequence & (ring.Length - 1))];
        }

        ring = grown;
        for (int i = 0; i < indexCount; i++)
        {
            indexes[i].Slots = new long[capacity];
        }

        if (indexBySsrc)
        {
            for (long sequence = oldest; sequence < next; sequence++)
            {
                ref SentRecord record = ref ring[(int)(sequence & (capacity - 1))];
                if ((record.Flags & SentRecord.Sent) != 0)
                {
                    for (int i = 0; i < indexCount; i++)
                    {
                        if (indexes[i].Ssrc == record.Ssrc)
                        {
                            indexes[i].Slots[record.RtpSequence & (capacity - 1)] = record.Sequence + 1;
                            break;
                        }
                    }
                }
            }
        }
    }
}
