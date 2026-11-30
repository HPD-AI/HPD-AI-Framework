#nullable enable

using System.Buffers;
using System.Numerics;

namespace HPD.Media.Sctp;

/// <summary>Takes finished packets from the association; called under the association's lock, so it must not block.</summary>
internal interface ISctpPacketSink
{
    void Send(ReadOnlySpan<byte> packet);
}

/// <summary>
/// The TSNs received above the cumulative TSN, as a bitmap over a window of 65536 TSNs (a TSN maps to bit
/// <c>tsn mod 65536</c>); TSNs further ahead are not accepted.
/// </summary>
internal sealed class TsnSet
{
    public const uint Window = 65535;
    private readonly ulong[] bits = new ulong[1024];

    public bool Contains(uint tsn) => (bits[(tsn >> 6) & 1023] & (1UL << (int)(tsn & 63))) != 0;

    public void Add(uint tsn) => bits[(tsn >> 6) & 1023] |= 1UL << (int)(tsn & 63);

    public void Remove(uint tsn) => bits[(tsn >> 6) & 1023] &= ~(1UL << (int)(tsn & 63));

    public void Clear() => Array.Clear(bits);

    /// <summary>Finds the next TSN in the set from <paramref name="from"/> to <paramref name="last"/> inclusive.</summary>
    public bool TryFindNext(uint from, uint last, bool present, out uint found)
    {
        uint tsn = from;
        while (Serial.Le(tsn, last))
        {
            ulong word = bits[(tsn >> 6) & 1023];
            if (!present)
            {
                word = ~word;
            }

            word >>= (int)(tsn & 63);
            if (word != 0)
            {
                uint candidate = tsn + (uint)BitOperations.TrailingZeroCount(word);
                if (Serial.Le(candidate, last))
                {
                    found = candidate;
                    return true;
                }

                break;
            }

            tsn += 64 - (tsn & 63);
        }

        found = 0;
        return false;
    }
}

/// <summary>Where a sent DATA chunk stands.</summary>
internal enum ChunkState : byte
{
    /// <summary>Sent and counted in the flight.</summary>
    Outstanding = 0,

    /// <summary>Reported in a gap block.</summary>
    Acked = 1,

    /// <summary>Waiting to be retransmitted (not in the flight).</summary>
    Marked = 2,

    /// <summary>Abandoned (RFC 3758): finally acked as far as the sender is concerned.</summary>
    Abandoned = 3
}

/// <summary>A DATA chunk sent and not yet cumulatively acknowledged.</summary>
internal struct InflightChunk
{
    public uint Tsn;
    public OutboundMessage Message;
    public int Offset;
    public int Length;
    public ushort StreamId;
    public ushort Ssn;
    public byte Flags;
    public ChunkState State;
    public bool FastRetransmitted;
    public int Transmissions;
    public int Misses;
    public long SentAt;
}

/// <summary>The chunks in flight, in TSN order (consecutive TSNs): a ring of structs that grows by doubling.</summary>
internal sealed class InflightQueue
{
    private InflightChunk[] items = new InflightChunk[64];
    private int head;

    public int Count { get; private set; }

    public ref InflightChunk this[int index] => ref items[(head + index) & (items.Length - 1)];

    public ref InflightChunk Front => ref items[head];

    public void Add(in InflightChunk chunk)
    {
        if (Count == items.Length)
        {
            var grown = new InflightChunk[items.Length * 2];
            for (int i = 0; i < Count; i++)
            {
                grown[i] = this[i];
            }

            items = grown;
            head = 0;
        }

        items[(head + Count) & (items.Length - 1)] = chunk;
        Count++;
    }

    public void RemoveFront()
    {
        items[head] = default;
        head = (head + 1) & (items.Length - 1);
        Count--;
    }

    public void Clear()
    {
        while (Count > 0)
        {
            RemoveFront();
        }

        head = 0;
    }
}

/// <summary>A message queued or partly sent: a pooled copy of its bytes and its reliability.</summary>
internal sealed class OutboundMessage
{
    public byte[] Buffer = [];
    public int Length;
    public int Offset;
    public uint Ppid;
    public ushort StreamId;
    public ushort Ssn;
    public bool Unordered;
    public int? MaxRetransmits;
    public long ExpiresAt;
    public bool Abandoned;
    public int Outstanding;
    public DataChannel? Channel;

    public bool HasLifetime => ExpiresAt != 0;

    public int Remaining => Length - Offset;

    public void Reset()
    {
        if (Buffer.Length != 0)
        {
            ArrayPool<byte>.Shared.Return(Buffer);
        }

        Buffer = [];
        Length = 0;
        Offset = 0;
        Ppid = 0;
        StreamId = 0;
        Ssn = 0;
        Unordered = false;
        MaxRetransmits = null;
        ExpiresAt = 0;
        Abandoned = false;
        Outstanding = 0;
        Channel = null;
    }
}

/// <summary>An outgoing stream: its queue of unsent messages, next SSN, and reset state.</summary>
internal sealed class OutboundStream(ushort id)
{
    public ushort Id { get; } = id;

    public Queue<OutboundMessage> Queue { get; } = new();

    public ushort NextSsn;

    /// <summary>Gets or sets a value indicating whether an outgoing reset of the stream is waiting or in flight; no SSN is assigned meanwhile.</summary>
    public bool ResetPending;

    public bool Scheduled;
}

/// <summary>A fragment held for reassembly, in a pooled buffer.</summary>
internal struct StoredFragment
{
    public byte[] Buffer;
    public int Length;
    public uint Ppid;
    public ushort StreamId;
    public ushort Ssn;
    public byte Flags;
}

/// <summary>A complete ordered message waiting for an earlier SSN, or for a deferred stream reset.</summary>
internal readonly struct WaitingMessage(uint firstTsn, uint ppid, byte[]? data, int length)
{
    public uint FirstTsn { get; } = firstTsn;

    public uint Ppid { get; } = ppid;

    /// <summary>Gets the bytes, or null for a message dropped as too large (its SSN still counts).</summary>
    public byte[]? Data { get; } = data;

    public int Length { get; } = length;
}

/// <summary>An incoming stream: the next SSN expected, ordered messages waiting, and messages held for a deferred reset.</summary>
internal sealed class InboundStream
{
    public ushort NextSsn;

    public Dictionary<ushort, WaitingMessage> Waiting { get; } = [];

    public List<(ushort Ssn, WaitingMessage Message)> Held { get; } = [];

    /// <summary>Gets or sets the sender's last assigned TSN of a deferred reset of this stream, or null.</summary>
    public uint? DeferredResetTsn;
}

/// <summary>A deferred outgoing-reset request of the peer (RFC 6525 section 5.2.2 E2).</summary>
internal sealed record DeferredReset(uint RequestSeq, uint LastTsn, ushort[] Streams);

/// <summary>Control chunks waiting for the next packet, encoded in one reusable buffer.</summary>
internal sealed class ControlQueue
{
    private const int Capacity = 16384;
    private readonly byte[] buffer = new byte[Capacity];
    private readonly List<(int Offset, int Length)> chunks = [];
    private int used;
    private int next;

    public bool IsEmpty => next >= chunks.Count;

    public bool TryAdd(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length > Capacity - used)
        {
            return false;
        }

        chunk.CopyTo(buffer.AsSpan(used));
        chunks.Add((used, chunk.Length));
        used += chunk.Length;
        return true;
    }

    public ReadOnlySpan<byte> Peek() => buffer.AsSpan(chunks[next].Offset, chunks[next].Length);

    public void Pop()
    {
        next++;
        if (next >= chunks.Count)
        {
            Clear();
        }
    }

    public void Clear()
    {
        chunks.Clear();
        used = 0;
        next = 0;
    }
}
