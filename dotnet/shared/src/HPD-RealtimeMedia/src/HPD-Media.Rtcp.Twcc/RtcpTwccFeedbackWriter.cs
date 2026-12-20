#nullable enable

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Twcc;

/// <summary>The result of adding one packet status to an <see cref="RtcpTwccFeedbackWriter"/>.</summary>
public enum RtcpTwccAddResult
{
    /// <summary>The status was added.</summary>
    Added = 0,

    /// <summary>The packet would exceed the destination (the size the caller chose): finish it and start a new one.</summary>
    PacketFull = 1,

    /// <summary>
    /// The receive delta is beyond even the 16-bit signed range, +/-8191.75 ms: "a new feedback message must be used"
    /// (draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1.5), with a reference time rebased to this packet.
    /// </summary>
    DeltaOutOfRange = 2,

    /// <summary>The packet already holds the 65535 statuses its 16-bit count can say.</summary>
    StatusCountExceeded = 3
}

/// <summary>
/// Writes one transport-wide congestion control feedback packet (draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1)
/// into caller-owned storage, one packet status at a time, so the caller decides where a packet ends: at a size it chooses
/// (<see cref="RtcpTwccAddResult.PacketFull"/>), or where the receive delta overflows (<see cref="RtcpTwccAddResult.DeltaOutOfRange"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Chunks.</b> Statuses are grouped as they are added, with both chunk kinds of section 3.1.2: a run-length chunk for a run of one
/// symbol (up to 8191), a one-bit status vector of 14 statuses when none has a large delta, and a two-bit vector of 7 otherwise. The
/// last chunk is padded with "not received" symbols the packet status count excludes. Symbol 11 ("reserved", section 3.1.1) is never
/// written: every received packet carries a delta.
/// </para>
/// <para>
/// <b>Deltas.</b> A delta of 0 to 255 (0 to 63.75 ms) is written as a small delta, any other delta in the signed 16-bit range
/// (-8192.0 to 8191.75 ms) as a large one. The first delta is relative to the reference time, which the caller chose as a multiple of
/// 64 ms at or before the first received packet's arrival.
/// </para>
/// <para>The writer needs a scratch span as large as the destination, for the deltas that follow all chunks on the wire.</para>
/// </remarks>
public ref struct RtcpTwccFeedbackWriter
{
    /// <summary>The 16-bit packet status count (section 3.1) bounds a packet at this many statuses.</summary>
    public const int MaximumStatusCount = ushort.MaxValue;

    private const int HeaderLength = 20;
    private const int MaximumRunLength = 0x1FFF;
    private const int OneBitCapacity = 14;
    private const int TwoBitCapacity = 7;

    private readonly Span<byte> destination;
    private readonly Span<byte> deltas;
    private readonly uint senderSsrc;
    private readonly uint mediaSsrc;
    private readonly ushort baseSequenceNumber;
    private readonly uint referenceTime;
    private readonly byte feedbackPacketCount;
    private SymbolBuffer symbols;
    private int pendingCount;
    private byte pendingFirst;
    private bool pendingAllSame;
    private bool pendingHasLarge;
    private int chunkBytes;
    private int deltaBytes;
    private int statusCount;
    private int emittedChunks;

    [InlineArray(OneBitCapacity)]
    private struct SymbolBuffer
    {
        private byte element0;
    }

    private RtcpTwccFeedbackWriter(
        Span<byte> destination,
        Span<byte> deltas,
        uint senderSsrc,
        uint mediaSsrc,
        ushort baseSequenceNumber,
        uint referenceTime,
        byte feedbackPacketCount)
    {
        this.destination = destination;
        this.deltas = deltas;
        this.senderSsrc = senderSsrc;
        this.mediaSsrc = mediaSsrc;
        this.baseSequenceNumber = baseSequenceNumber;
        this.referenceTime = referenceTime;
        this.feedbackPacketCount = feedbackPacketCount;
        symbols = default;
        pendingAllSame = true;
    }

    /// <summary>Gets the number of statuses added.</summary>
    public readonly int StatusCount => statusCount;

    /// <summary>Gets the length the packet has if <see cref="TryFinish"/> is called now, padded to a 32-bit boundary.</summary>
    public readonly int Length => Padded(HeaderLength + chunkBytes + (pendingCount > 0 ? 2 : 0) + deltaBytes);

    /// <summary>Starts a packet.</summary>
    /// <param name="destination">Where the packet is written. Its length is the largest the packet may have.</param>
    /// <param name="deltaScratch">Scratch storage for the deltas, at least as long as <paramref name="destination"/>.</param>
    /// <param name="senderSsrc">The SSRC of the packet sender.</param>
    /// <param name="mediaSsrc">The SSRC of the media source (the draft leaves its choice open).</param>
    /// <param name="baseSequenceNumber">The transport-wide sequence number of the first status.</param>
    /// <param name="referenceTime64Milliseconds">The 24-bit reference time in multiples of 64 ms; the first delta is relative to it. Bits above 24 are an error.</param>
    /// <param name="feedbackPacketCount">The 8-bit feedback packet count.</param>
    /// <param name="writer">The writer.</param>
    /// <returns><see cref="RtcpPacketStatus.Success"/>; <see cref="RtcpPacketStatus.DestinationTooSmall"/> when the destination cannot hold a header and one chunk; <see cref="RtcpPacketStatus.InvalidPacket"/> for a reference time above 24 bits or a short scratch.</returns>
    public static RtcpPacketStatus TryBegin(
        Span<byte> destination,
        Span<byte> deltaScratch,
        uint senderSsrc,
        uint mediaSsrc,
        ushort baseSequenceNumber,
        uint referenceTime64Milliseconds,
        byte feedbackPacketCount,
        out RtcpTwccFeedbackWriter writer)
    {
        writer = default;
        if (referenceTime64Milliseconds > 0x00FF_FFFF || deltaScratch.Length < destination.Length)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (destination.Length < HeaderLength + 4)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        writer = new RtcpTwccFeedbackWriter(destination, deltaScratch, senderSsrc, mediaSsrc, baseSequenceNumber, referenceTime64Milliseconds, feedbackPacketCount);
        return RtcpPacketStatus.Success;
    }

    /// <summary>
    /// Starts a packet whose deltas wait in the tail of the destination itself, which is possible when the destination holds at least
    /// what run-length chunks alone would need (the most any chunking needs). The caller has measured <paramref name="totalDeltaBytes"/>.
    /// </summary>
    internal static RtcpPacketStatus TryBeginWithTailScratch(
        Span<byte> destination,
        int totalDeltaBytes,
        uint senderSsrc,
        uint mediaSsrc,
        ushort baseSequenceNumber,
        uint referenceTime64Milliseconds,
        byte feedbackPacketCount,
        out RtcpTwccFeedbackWriter writer)
    {
        writer = default;
        if (referenceTime64Milliseconds > 0x00FF_FFFF)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (destination.Length < HeaderLength + 4 + totalDeltaBytes)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        writer = new RtcpTwccFeedbackWriter(
            destination,
            destination[(destination.Length - totalDeltaBytes)..],
            senderSsrc,
            mediaSsrc,
            baseSequenceNumber,
            referenceTime64Milliseconds,
            feedbackPacketCount);
        return RtcpPacketStatus.Success;
    }

    /// <summary>Adds the status of a packet that was not received.</summary>
    public RtcpTwccAddResult TryAddNotReceived() => TryAdd((byte)RtcpTwccPacketStatusSymbol.NotReceived, 0, 0);

    /// <summary>Adds the status of a received packet with its receive delta from the previous received packet (the reference time for the first).</summary>
    /// <param name="delta250Microseconds">The delta in units of 250 microseconds.</param>
    public RtcpTwccAddResult TryAddReceived(int delta250Microseconds)
    {
        if (delta250Microseconds is < short.MinValue or > short.MaxValue)
        {
            return RtcpTwccAddResult.DeltaOutOfRange;
        }

        return delta250Microseconds is >= 0 and <= byte.MaxValue
            ? TryAdd((byte)RtcpTwccPacketStatusSymbol.SmallDelta, 1, delta250Microseconds)
            : TryAdd((byte)RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta, 2, delta250Microseconds);
    }

    /// <summary>Closes the packet: writes the last chunk, the deltas, the padding and the header.</summary>
    /// <param name="bytesWritten">The packet's length.</param>
    /// <returns><see cref="RtcpPacketStatus.Success"/>, or <see cref="RtcpPacketStatus.InvalidPacket"/> when no status was added.</returns>
    public RtcpPacketStatus TryFinish(out int bytesWritten)
    {
        bytesWritten = 0;
        if (statusCount == 0)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        int chunksEnd = HeaderLength + chunkBytes;
        if (pendingCount > 0)
        {
            WriteChunk(EncodeLast(), ref chunksEnd);
        }

        deltas[..deltaBytes].CopyTo(destination[chunksEnd..]);
        int length = Padded(chunksEnd + deltaBytes);
        destination[(chunksEnd + deltaBytes)..length].Clear();
        destination[0] = (2 << 6) | 15;
        destination[1] = (byte)RtcpPacketType.TransportFeedback;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), (ushort)((length / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), senderSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), mediaSsrc);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(12, 2), baseSequenceNumber);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(14, 2), (ushort)statusCount);
        destination[16] = (byte)(referenceTime >> 16);
        destination[17] = (byte)(referenceTime >> 8);
        destination[18] = (byte)referenceTime;
        destination[19] = feedbackPacketCount;
        bytesWritten = length;
        return RtcpPacketStatus.Success;
    }

    private static int Padded(int length) => (length + 3) & ~3;

    private RtcpTwccAddResult TryAdd(byte symbol, int deltaLength, int delta)
    {
        if (statusCount >= MaximumStatusCount)
        {
            return RtcpTwccAddResult.StatusCountExceeded;
        }

        bool emit = pendingCount > 0 && !CanAdd(symbol);
        int chunks = emittedChunks + (emit ? 1 : 0) + 1;
        if (Padded(HeaderLength + (chunks * 2) + deltaBytes + deltaLength) > destination.Length)
        {
            return RtcpTwccAddResult.PacketFull;
        }

        if (emit)
        {
            int cursor = HeaderLength + chunkBytes;
            WriteChunk(EmitFull(), ref cursor);
        }

        PushSymbol(symbol);
        if (deltaLength == 1)
        {
            deltas[deltaBytes++] = (byte)delta;
        }
        else if (deltaLength == 2)
        {
            BinaryPrimitives.WriteInt16BigEndian(deltas.Slice(deltaBytes, 2), (short)delta);
            deltaBytes += 2;
        }

        statusCount++;
        return RtcpTwccAddResult.Added;
    }

    /// <summary>
    /// Whether the pending chunk can take another symbol: any of the first 7; up to 14 when none is large and this one is not
    /// (a one-bit vector); or one more of the same symbol while the whole chunk is one run.
    /// </summary>
    private readonly bool CanAdd(byte symbol)
    {
        if (pendingCount < TwoBitCapacity)
        {
            return true;
        }

        if (pendingCount < OneBitCapacity && !pendingHasLarge && symbol != (byte)RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta)
        {
            return true;
        }

        return pendingAllSame && pendingCount < MaximumRunLength && pendingFirst == symbol;
    }

    private void PushSymbol(byte symbol)
    {
        if (pendingCount == 0)
        {
            pendingFirst = symbol;
            pendingAllSame = true;
            pendingHasLarge = false;
        }

        if (pendingCount < OneBitCapacity)
        {
            symbols[pendingCount] = symbol;
        }

        pendingAllSame &= symbol == pendingFirst;
        pendingHasLarge |= symbol == (byte)RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta;
        pendingCount++;
    }

    /// <summary>
    /// Emits a full chunk from the pending symbols when the next one does not fit: the run, a full one-bit vector, a full two-bit
    /// vector, or the first seven symbols as a two-bit vector (the rest stay pending).
    /// </summary>
    private ushort EmitFull()
    {
        if (pendingAllSame)
        {
            ushort run = (ushort)((pendingFirst << 13) | pendingCount);
            ResetPending();
            return run;
        }

        if (pendingCount == OneBitCapacity)
        {
            ushort vector = EncodeOneBit();
            ResetPending();
            return vector;
        }

        ushort two = EncodeTwoBit(TwoBitCapacity);
        int remaining = pendingCount - TwoBitCapacity;
        for (int i = 0; i < remaining; i++)
        {
            symbols[i] = symbols[TwoBitCapacity + i];
        }

        pendingCount = remaining;
        pendingFirst = remaining > 0 ? symbols[0] : (byte)0;
        pendingAllSame = true;
        pendingHasLarge = false;
        for (int i = 0; i < remaining; i++)
        {
            pendingAllSame &= symbols[i] == pendingFirst;
            pendingHasLarge |= symbols[i] == (byte)RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta;
        }

        return two;
    }

    private ushort EncodeLast()
    {
        if (pendingAllSame)
        {
            return (ushort)((pendingFirst << 13) | pendingCount);
        }

        return pendingCount <= TwoBitCapacity ? EncodeTwoBit(pendingCount) : EncodeOneBit();
    }

    private readonly ushort EncodeOneBit()
    {
        int chunk = 0x8000;
        for (int i = 0; i < OneBitCapacity && i < pendingCount; i++)
        {
            if (symbols[i] != 0)
            {
                chunk |= 1 << (13 - i);
            }
        }

        return (ushort)chunk;
    }

    private readonly ushort EncodeTwoBit(int count)
    {
        int chunk = 0xC000;
        for (int i = 0; i < count; i++)
        {
            chunk |= symbols[i] << (12 - (2 * i));
        }

        return (ushort)chunk;
    }

    private void ResetPending()
    {
        pendingCount = 0;
        pendingFirst = 0;
        pendingAllSame = true;
        pendingHasLarge = false;
    }

    private void WriteChunk(ushort chunk, ref int cursor)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cursor, 2), chunk);
        cursor += 2;
        if (cursor - HeaderLength > chunkBytes)
        {
            chunkBytes = cursor - HeaderLength;
            emittedChunks = chunkBytes / 2;
        }
    }
}
