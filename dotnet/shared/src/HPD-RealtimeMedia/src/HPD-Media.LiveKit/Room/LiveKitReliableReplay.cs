using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit;

/// <summary>
/// The reliable packets this side sent or queued, oldest first, for a resume to replay (findings 3.5, the JS SDK's
/// <c>DataPacketBuffer</c>). Sent packets are kept up to <see cref="MaxPackets"/> packets and <see cref="MaxBytes"/> bytes,
/// the oldest forgotten first; packets queued while the session is recovered (unsent) are never forgotten, and at most
/// that many wait. Not thread-safe: the engine guards it.
/// </summary>
internal sealed class LiveKitReliableReplay
{
    /// <summary>The most packets kept.</summary>
    public const int MaxPackets = 256;

    /// <summary>The most bytes kept.</summary>
    public const int MaxBytes = 1 << 20;

    private readonly LinkedList<Entry> entries = new();
    private long bytes;
    private int unsentCount;
    private long unsentBytes;

    /// <summary>Gets the packets kept.</summary>
    public int Count => entries.Count;

    /// <summary>Gets the bytes kept.</summary>
    public long Bytes => bytes;

    /// <summary>Gets the packets queued and not sent.</summary>
    public int UnsentCount => unsentCount;

    /// <summary>Gets the sequence numbers kept, oldest first (tests).</summary>
    public IEnumerable<uint> Sequences => entries.Select(static entry => entry.Packet.Sequence);

    /// <summary>Gets a value indicating whether a packet of <paramref name="size"/> bytes may still be queued unsent.</summary>
    public bool CanQueue(int size) => unsentCount < MaxPackets && unsentBytes + size <= MaxBytes;

    /// <summary>Adds a packet handed to the channel, forgetting the oldest sent packets beyond the limits.</summary>
    public void AddSent(DataPacket packet, byte[] encoded)
    {
        Add(new Entry(packet, encoded) { Sent = true });
    }

    /// <summary>Adds a packet queued for the replay.</summary>
    public void AddUnsent(DataPacket packet, byte[] encoded)
    {
        unsentCount++;
        unsentBytes += encoded.Length;
        Add(new Entry(packet, encoded) { Sent = false });
    }

    /// <summary>Forgets a packet whose send was canceled before the channel took it.</summary>
    public void Remove(uint sequence)
    {
        for (LinkedListNode<Entry>? node = entries.Last; node is not null; node = node.Previous)
        {
            if (node.Value.Packet.Sequence == sequence)
            {
                Forget(node);
                return;
            }
        }
    }

    /// <summary>Marks a packet unsent again: its channel closed under the send, so the replay sends it.</summary>
    public void MarkUnsent(uint sequence)
    {
        for (LinkedListNode<Entry>? node = entries.Last; node is not null; node = node.Previous)
        {
            if (node.Value.Packet.Sequence == sequence)
            {
                if (node.Value.Sent)
                {
                    node.Value.Sent = false;
                    unsentCount++;
                    unsentBytes += node.Value.Encoded.Length;
                }

                return;
            }
        }
    }

    /// <summary>Forgets the packets the server confirmed (a sequence at or below <paramref name="lastSequence"/>).</summary>
    public void AcknowledgeThrough(uint lastSequence)
    {
        while (entries.First is { } first && first.Value.Packet.Sequence <= lastSequence)
        {
            Forget(first);
        }
    }

    /// <summary>Takes every packet kept, oldest first, for the replay; they count as sent from now on.</summary>
    public List<(uint Sequence, byte[] Encoded)> TakeForReplay()
    {
        var replay = new List<(uint, byte[])>(entries.Count);
        foreach (Entry entry in entries)
        {
            replay.Add((entry.Packet.Sequence, entry.Encoded));
            entry.Sent = true;
        }

        unsentCount = 0;
        unsentBytes = 0;
        return replay;
    }

    /// <summary>
    /// Starts over for fresh channels (a full rejoin): sent packets are forgotten (the new participant's server has none
    /// of them, and receivers would not recognize repeats under a new participant id), and the unsent ones are numbered
    /// again from <paramref name="firstSequence"/>.
    /// </summary>
    /// <returns>How many sent packets were forgotten, and the next sequence number.</returns>
    public (int Forgotten, uint NextSequence) Renumber(uint firstSequence)
    {
        int forgotten = 0;
        uint next = firstSequence;
        LinkedListNode<Entry>? node = entries.First;
        while (node is not null)
        {
            LinkedListNode<Entry>? following = node.Next;
            if (node.Value.Sent)
            {
                Forget(node);
                forgotten++;
            }
            else
            {
                Entry entry = node.Value;
                entry.Packet.Sequence = next++;
                byte[] encoded = entry.Packet.ToByteArray();
                bytes += encoded.Length - entry.Encoded.Length;
                unsentBytes += encoded.Length - entry.Encoded.Length;
                entry.Encoded = encoded;
            }

            node = following;
        }

        return (forgotten, next);
    }

    /// <summary>Forgets everything (the membership ended).</summary>
    public void Clear()
    {
        entries.Clear();
        bytes = 0;
        unsentCount = 0;
        unsentBytes = 0;
    }

    private void Add(Entry entry)
    {
        entries.AddLast(entry);
        bytes += entry.Encoded.Length;
        LinkedListNode<Entry>? node = entries.First;
        while ((entries.Count > MaxPackets || bytes > MaxBytes) && node is not null)
        {
            LinkedListNode<Entry>? following = node.Next;
            if (node.Value.Sent && !ReferenceEquals(node.Value, entry))
            {
                Forget(node);
            }

            node = following;
        }
    }

    private void Forget(LinkedListNode<Entry> node)
    {
        bytes -= node.Value.Encoded.Length;
        if (!node.Value.Sent)
        {
            unsentCount--;
            unsentBytes -= node.Value.Encoded.Length;
        }

        entries.Remove(node);
    }

    private sealed class Entry(DataPacket packet, byte[] encoded)
    {
        public DataPacket Packet { get; } = packet;

        public byte[] Encoded { get; set; } = encoded;

        public bool Sent { get; set; }
    }
}

/// <summary>
/// The last reliable sequence received from each publisher (by participant id), so repeats are dropped and a resume reports
/// what arrived (<c>datachannel_receive_states</c>). Holds at most <see cref="Capacity"/> publishers, forgetting the one
/// heard from least recently. Touched only by the engine's loop.
/// </summary>
internal sealed class LiveKitReceiveStates
{
    /// <summary>The most publishers remembered.</summary>
    public const int Capacity = 1024;

    private readonly Dictionary<string, (uint Sequence, long Touched)> last = new(StringComparer.Ordinal);
    private long clock;

    /// <summary>Gets the publishers remembered.</summary>
    public int Count => last.Count;

    /// <summary>Records a reliable packet; returns false when it repeats (or precedes) one already received from the publisher.</summary>
    public bool Accept(string publisherSid, uint sequence)
    {
        if (last.TryGetValue(publisherSid, out (uint Sequence, long Touched) known) && sequence <= known.Sequence)
        {
            return false;
        }

        if (!last.ContainsKey(publisherSid) && last.Count >= Capacity)
        {
            string? oldest = null;
            long oldestTouched = long.MaxValue;
            foreach ((string sid, (uint _, long touched)) in last)
            {
                if (touched < oldestTouched)
                {
                    oldestTouched = touched;
                    oldest = sid;
                }
            }

            last.Remove(oldest!);
        }

        last[publisherSid] = (sequence, ++clock);
        return true;
    }

    /// <summary>Forgets a publisher that left (its participant id is not used again).</summary>
    public void Forget(string publisherSid) => last.Remove(publisherSid);

    /// <summary>Forgets every publisher (fresh channels after a full rejoin).</summary>
    public void Clear() => last.Clear();

    /// <summary>Adds the receive states to a resume's sync state.</summary>
    public void AddTo(SyncState sync)
    {
        foreach ((string sid, (uint sequence, long _)) in last)
        {
            sync.DatachannelReceiveStates.Add(new DataChannelReceiveState { PublisherSid = sid, LastSeq = sequence });
        }
    }
}
