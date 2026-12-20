#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Twcc;

/// <summary>
/// A transport-wide congestion control feedback packet (draft-holmer-rmcat-transport-wide-cc-extensions-01 section 3.1) that
/// passed validation, over the packet's bytes. Its statuses are read one at a time, so no buffer bounds how many a packet holds.
/// </summary>
public readonly ref struct RtcpTwccFeedbackView
{
    private readonly ReadOnlySpan<byte> chunks;
    private readonly ReadOnlySpan<byte> deltas;

    internal RtcpTwccFeedbackView(
        uint senderSsrc,
        uint mediaSsrc,
        ushort baseSequenceNumber,
        int packetStatusCount,
        uint referenceTime,
        byte feedbackPacketCount,
        ReadOnlySpan<byte> chunks,
        ReadOnlySpan<byte> deltas)
    {
        SenderSsrc = senderSsrc;
        MediaSsrc = mediaSsrc;
        BaseSequenceNumber = baseSequenceNumber;
        PacketStatusCount = packetStatusCount;
        ReferenceTime64Milliseconds = referenceTime;
        FeedbackPacketCount = feedbackPacketCount;
        this.chunks = chunks;
        this.deltas = deltas;
    }

    /// <summary>Gets the SSRC of the packet sender.</summary>
    public uint SenderSsrc { get; }

    /// <summary>Gets the SSRC of the media source.</summary>
    public uint MediaSsrc { get; }

    /// <summary>Gets the transport-wide sequence number of the first status.</summary>
    public ushort BaseSequenceNumber { get; }

    /// <summary>Gets the number of packet statuses.</summary>
    public int PacketStatusCount { get; }

    /// <summary>Gets the 24-bit reference time in multiples of 64 ms, as written.</summary>
    public uint ReferenceTime64Milliseconds { get; }

    /// <summary>Gets the reference time as the signed 24-bit integer the draft defines (section 3.1: "Signed integer").</summary>
    public int SignedReferenceTime64Milliseconds => (int)(ReferenceTime64Milliseconds << 8) >> 8;

    /// <summary>Gets the 8-bit feedback packet count.</summary>
    public byte FeedbackPacketCount { get; }

    /// <summary>Gets an enumerator over the statuses, in sequence order, each with its delta when received.</summary>
    public RtcpTwccStatusEnumerator GetEnumerator() => new(chunks, deltas, PacketStatusCount);
}

/// <summary>Iterates the statuses of a validated feedback packet.</summary>
public ref struct RtcpTwccStatusEnumerator
{
    private readonly ReadOnlySpan<byte> chunks;
    private readonly ReadOnlySpan<byte> deltas;
    private readonly int total;
    private int chunkCursor;
    private int deltaCursor;
    private int produced;
    private int runRemaining;
    private int vectorRemaining;
    private int vectorIndex;
    private int vectorBits;
    private bool vectorTwoBit;
    private RtcpTwccPacketStatusSymbol runSymbol;

    internal RtcpTwccStatusEnumerator(ReadOnlySpan<byte> chunks, ReadOnlySpan<byte> deltas, int total)
    {
        this.chunks = chunks;
        this.deltas = deltas;
        this.total = total;
        Current = default;
    }

    /// <summary>Gets the current status: its symbol, and its delta in 250 microsecond units when it was received.</summary>
    public RtcpTwccPacketStatus Current { get; private set; }

    /// <summary>Advances to the next status.</summary>
    public bool MoveNext()
    {
        if (produced >= total)
        {
            Current = default;
            return false;
        }

        RtcpTwccPacketStatusSymbol symbol;
        if (runRemaining > 0)
        {
            symbol = runSymbol;
            runRemaining--;
        }
        else if (vectorRemaining > 0)
        {
            symbol = ReadVectorSymbol();
        }
        else
        {
            // The parse validated that the chunks cover every status.
            ushort chunk = BinaryPrimitives.ReadUInt16BigEndian(chunks.Slice(chunkCursor, 2));
            chunkCursor += 2;
            if ((chunk & 0x8000) == 0)
            {
                runSymbol = (RtcpTwccPacketStatusSymbol)((chunk >> 13) & 0x03);
                runRemaining = (chunk & 0x1FFF) - 1;
                symbol = runSymbol;
            }
            else
            {
                vectorTwoBit = (chunk & 0x4000) != 0;
                vectorBits = chunk;
                vectorIndex = 0;
                vectorRemaining = vectorTwoBit ? 7 : 14;
                symbol = ReadVectorSymbol();
            }
        }

        short delta = 0;
        switch (symbol)
        {
            case RtcpTwccPacketStatusSymbol.SmallDelta:
                delta = deltas[deltaCursor++];
                break;
            case RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta:
                delta = BinaryPrimitives.ReadInt16BigEndian(deltas.Slice(deltaCursor, 2));
                deltaCursor += 2;
                break;
        }

        Current = new RtcpTwccPacketStatus { Symbol = symbol, Delta250Microseconds = delta };
        produced++;
        return true;
    }

    private RtcpTwccPacketStatusSymbol ReadVectorSymbol()
    {
        int shift = vectorTwoBit ? 12 - (vectorIndex * 2) : 13 - vectorIndex;
        RtcpTwccPacketStatusSymbol symbol = vectorTwoBit
            ? (RtcpTwccPacketStatusSymbol)((vectorBits >> shift) & 0x03)
            : ((vectorBits & (1 << shift)) == 0 ? RtcpTwccPacketStatusSymbol.NotReceived : RtcpTwccPacketStatusSymbol.SmallDelta);
        vectorIndex++;
        vectorRemaining--;
        return symbol;
    }

    /// <summary>Returns this enumerator, so a <c>foreach</c> works on a view.</summary>
    public readonly RtcpTwccStatusEnumerator GetEnumerator() => this;
}
