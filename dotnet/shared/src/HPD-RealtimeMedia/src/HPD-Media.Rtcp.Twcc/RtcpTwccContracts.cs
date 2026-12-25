#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Twcc;

/// <summary>
/// Identifies a TWCC packet status symbol.
/// </summary>
public enum RtcpTwccPacketStatusSymbol
{
    /// <summary>The packet was not received.</summary>
    NotReceived = 0,

    /// <summary>The packet was received with a small positive delta.</summary>
    SmallDelta = 1,

    /// <summary>The packet was received with a large or negative delta.</summary>
    LargeOrNegativeDelta = 2
}

/// <summary>
/// Represents one decoded TWCC packet status.
/// </summary>
public readonly struct RtcpTwccPacketStatus
{
    /// <summary>Gets the packet status symbol.</summary>
    public required RtcpTwccPacketStatusSymbol Symbol { get; init; }

    /// <summary>Gets the received delta in 250 microsecond units, or zero when not received.</summary>
    public short Delta250Microseconds { get; init; }
}

/// <summary>
/// Represents an RTCP transport-wide congestion-control feedback packet.
/// </summary>
public readonly struct RtcpTwccFeedbackPacket
{
    /// <summary>Gets the SSRC of the feedback packet sender.</summary>
    public required uint SenderSsrc { get; init; }

    /// <summary>Gets the SSRC of the media source.</summary>
    public required uint MediaSsrc { get; init; }

    /// <summary>Gets the first RTP transport-wide sequence number represented by this packet.</summary>
    public required ushort BaseSequenceNumber { get; init; }

    /// <summary>Gets the 24-bit reference time value in 64 millisecond units.</summary>
    public required uint ReferenceTime64Milliseconds { get; init; }

    /// <summary>Gets the feedback packet count.</summary>
    public required byte FeedbackPacketCount { get; init; }

    /// <summary>Gets packet statuses in sequence-number order.</summary>
    public required ReadOnlyMemory<RtcpTwccPacketStatus> PacketStatuses { get; init; }
}

/// <summary>
/// Represents one received RTP packet for transport-wide congestion-control feedback construction.
/// </summary>
public readonly struct RtcpTwccReceivedPacket
{
    /// <summary>Gets the transport-wide sequence number.</summary>
    public required ushort SequenceNumber { get; init; }

    /// <summary>Gets the arrival time in 250 microsecond units.</summary>
    public required long ArrivalTime250Microseconds { get; init; }
}

/// <summary>
/// Builds TWCC feedback packets from caller-supplied reception observations without allocating.
/// </summary>
public static class RtcpTwccFeedbackBuilder
{
    private const int ReferenceTimeUnit250Microseconds = 256;

    /// <summary>
    /// Attempts to build a TWCC feedback packet from sequence-sorted received packet observations.
    /// </summary>
    public static RtcpPacketStatus TryBuild(
        uint senderSsrc,
        uint mediaSsrc,
        byte feedbackPacketCount,
        ReadOnlySpan<RtcpTwccReceivedPacket> receivedPackets,
        Memory<RtcpTwccPacketStatus> statusBuffer,
        out RtcpTwccFeedbackPacket feedback)
    {
        feedback = default;
        if (receivedPackets.IsEmpty)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        ushort baseSequenceNumber = receivedPackets[0].SequenceNumber;
        int packetStatusCount = GetSequenceDistanceInclusive(baseSequenceNumber, receivedPackets[^1].SequenceNumber);
        if (packetStatusCount <= 0 || packetStatusCount > ushort.MaxValue || statusBuffer.Length < packetStatusCount)
        {
            return packetStatusCount is <= 0 or > ushort.MaxValue ? RtcpPacketStatus.InvalidPacket : RtcpPacketStatus.DestinationTooSmall;
        }

        Span<RtcpTwccPacketStatus> statuses = statusBuffer.Span[..packetStatusCount];
        statuses.Clear();

        long referenceTime250Microseconds = FloorToReferenceTime(receivedPackets[0].ArrivalTime250Microseconds);
        long previousReceivedArrival = referenceTime250Microseconds;
        int expectedOffset = 0;
        for (int i = 0; i < receivedPackets.Length; i++)
        {
            RtcpTwccReceivedPacket received = receivedPackets[i];
            int offset = GetSequenceDistanceInclusive(baseSequenceNumber, received.SequenceNumber) - 1;
            if (offset < expectedOffset || offset >= packetStatusCount)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            long delta = received.ArrivalTime250Microseconds - previousReceivedArrival;
            if (delta is < short.MinValue or > short.MaxValue)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            statuses[offset] = new RtcpTwccPacketStatus
            {
                Symbol = delta is >= 0 and <= byte.MaxValue
                    ? RtcpTwccPacketStatusSymbol.SmallDelta
                    : RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta,
                Delta250Microseconds = (short)delta
            };
            previousReceivedArrival = received.ArrivalTime250Microseconds;
            expectedOffset = offset + 1;
        }

        long referenceTime64Milliseconds = referenceTime250Microseconds / ReferenceTimeUnit250Microseconds;
        if (referenceTime64Milliseconds is < 0 or > 0x00FF_FFFF)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        feedback = new RtcpTwccFeedbackPacket
        {
            SenderSsrc = senderSsrc,
            MediaSsrc = mediaSsrc,
            BaseSequenceNumber = baseSequenceNumber,
            ReferenceTime64Milliseconds = (uint)referenceTime64Milliseconds,
            FeedbackPacketCount = feedbackPacketCount,
            PacketStatuses = statusBuffer[..packetStatusCount]
        };
        return RtcpPacketStatus.Success;
    }

    private static int GetSequenceDistanceInclusive(ushort first, ushort last)
    {
        return ((last - first) & 0xFFFF) + 1;
    }

    private static long FloorToReferenceTime(long arrivalTime250Microseconds)
    {
        long remainder = arrivalTime250Microseconds % ReferenceTimeUnit250Microseconds;
        if (remainder < 0)
        {
            remainder += ReferenceTimeUnit250Microseconds;
        }

        return arrivalTime250Microseconds - remainder;
    }
}

/// <summary>
/// Parses RTCP TWCC feedback packets into caller-owned status memory.
/// </summary>
public static class RtcpTwccPacketReader
{
    private const int HeaderLength = 4;
    private const int FeedbackHeaderLength = 20;
    private const byte RtcpVersion = 2;
    private const byte TwccFeedbackMessageType = 15;

    /// <summary>
    /// Attempts to read one TWCC feedback packet without a status buffer: the structure is validated up front and the statuses are
    /// read one at a time from the view, so a packet of any status count (up to the 65535 its field holds) is read in place.
    /// </summary>
    /// <param name="packet">The whole RTCP packet.</param>
    /// <param name="view">The packet's fields and statuses, viewing <paramref name="packet"/>.</param>
    public static RtcpPacketStatus TryRead(ReadOnlySpan<byte> packet, out RtcpTwccFeedbackView view)
    {
        view = default;
        if (packet.Length < FeedbackHeaderLength || (packet[0] >> 6) != RtcpVersion)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if ((packet[0] & 0x1F) != TwccFeedbackMessageType || packet[1] != (byte)RtcpPacketType.TransportFeedback)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        int encodedLength = (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2)) + 1) * 4;
        if (encodedLength != packet.Length)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if ((packet[0] & 0x20) != 0)
        {
            // Browsers fill the last word with RTCP padding (RFC 3550 section 6.4.1): the P bit and, in the last byte, how many
            // bytes to leave out. Their count is 1 to 3, not the multiple of four the RFC asks for.
            int padding = packet[^1];
            if (padding == 0 || padding > packet.Length - FeedbackHeaderLength)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            packet = packet[..^padding];
        }

        int packetStatusCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(14, 2));
        if (packetStatusCount == 0)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        // First pass over the chunks: they must cover exactly the status count, and say how many delta bytes follow. Symbols of
        // a vector chunk past the count are padding and must be "not received" (section 3.1.2); symbol 11 is reserved (3.1.1).
        int cursor = FeedbackHeaderLength;
        int statusCount = 0;
        int deltaBytes = 0;
        while (statusCount < packetStatusCount)
        {
            if (cursor + 2 > packet.Length)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            ushort chunk = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor, 2));
            cursor += 2;
            if ((chunk & 0x8000) == 0)
            {
                var symbol = (RtcpTwccPacketStatusSymbol)((chunk >> 13) & 0x03);
                int runLength = chunk & 0x1FFF;
                if (runLength == 0 || !IsKnownSymbol(symbol) || statusCount + runLength > packetStatusCount)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }

                statusCount += runLength;
                deltaBytes += runLength * DeltaLength(symbol);
            }
            else
            {
                bool twoBit = (chunk & 0x4000) != 0;
                int symbolsPerChunk = twoBit ? 7 : 14;
                for (int i = 0; i < symbolsPerChunk; i++)
                {
                    int shift = twoBit ? 12 - (i * 2) : 13 - i;
                    var symbol = twoBit
                        ? (RtcpTwccPacketStatusSymbol)((chunk >> shift) & 0x03)
                        : ((chunk & (1 << shift)) == 0 ? RtcpTwccPacketStatusSymbol.NotReceived : RtcpTwccPacketStatusSymbol.SmallDelta);
                    if (!IsKnownSymbol(symbol))
                    {
                        return RtcpPacketStatus.InvalidPacket;
                    }

                    if (statusCount >= packetStatusCount)
                    {
                        if (symbol != RtcpTwccPacketStatusSymbol.NotReceived)
                        {
                            return RtcpPacketStatus.InvalidPacket;
                        }

                        continue;
                    }

                    statusCount++;
                    deltaBytes += DeltaLength(symbol);
                }
            }
        }

        int chunksEnd = cursor;
        if (chunksEnd + deltaBytes > packet.Length || packet.Length - (chunksEnd + deltaBytes) > 3)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        for (int i = chunksEnd + deltaBytes; i < packet.Length; i++)
        {
            if (packet[i] != 0)
            {
                return RtcpPacketStatus.InvalidPacket;
            }
        }

        view = new RtcpTwccFeedbackView(
            BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4)),
            BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(12, 2)),
            packetStatusCount,
            (uint)((packet[16] << 16) | (packet[17] << 8) | packet[18]),
            packet[19],
            packet[FeedbackHeaderLength..chunksEnd],
            packet.Slice(chunksEnd, deltaBytes));
        return RtcpPacketStatus.Success;
    }

    /// <summary>
    /// Attempts to parse one TWCC feedback packet into caller-owned status memory.
    /// </summary>
    public static RtcpPacketStatus TryParse(
        ReadOnlySpan<byte> packet,
        Memory<RtcpTwccPacketStatus> statusBuffer,
        out RtcpTwccFeedbackPacket feedback)
    {
        feedback = default;
        RtcpPacketStatus status = TryRead(packet, out RtcpTwccFeedbackView view);
        if (status != RtcpPacketStatus.Success)
        {
            return status;
        }

        if (statusBuffer.Length < view.PacketStatusCount)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        Span<RtcpTwccPacketStatus> statuses = statusBuffer.Span;
        int index = 0;
        foreach (RtcpTwccPacketStatus one in view)
        {
            statuses[index++] = one;
        }

        feedback = new RtcpTwccFeedbackPacket
        {
            SenderSsrc = view.SenderSsrc,
            MediaSsrc = view.MediaSsrc,
            BaseSequenceNumber = view.BaseSequenceNumber,
            ReferenceTime64Milliseconds = view.ReferenceTime64Milliseconds,
            FeedbackPacketCount = view.FeedbackPacketCount,
            PacketStatuses = statusBuffer[..view.PacketStatusCount]
        };
        return RtcpPacketStatus.Success;
    }

    private static int DeltaLength(RtcpTwccPacketStatusSymbol symbol) => symbol switch
    {
        RtcpTwccPacketStatusSymbol.SmallDelta => 1,
        RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta => 2,
        _ => 0
    };

    private static bool IsKnownSymbol(RtcpTwccPacketStatusSymbol symbol)
    {
        return symbol is RtcpTwccPacketStatusSymbol.NotReceived
            or RtcpTwccPacketStatusSymbol.SmallDelta
            or RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta;
    }
}

/// <summary>
/// Writes RTCP TWCC feedback packets to caller-owned storage.
/// </summary>
public static class RtcpTwccPacketWriter
{
    private const int FeedbackHeaderLength = 20;
    private const int MaximumRunLength = 0x1FFF;
    private const byte RtcpVersion = 2;
    private const byte TwccFeedbackMessageType = 15;

    /// <summary>
    /// Attempts to write one TWCC feedback packet from complete statuses, with the chunk kinds <see cref="RtcpTwccFeedbackWriter"/>
    /// chooses (run-length and status vectors). A caller that must split a packet at a size or a delta overflow drives the
    /// writer itself.
    /// </summary>
    public static RtcpPacketStatus TryWrite(
        in RtcpTwccFeedbackPacket feedback,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        RtcpPacketStatus validationStatus = ValidateFeedback(feedback, out int paddedLength, out int deltaLength);
        if (validationStatus != RtcpPacketStatus.Success)
        {
            return validationStatus;
        }

        // paddedLength is what run-length chunks alone would need, the most any chunking needs, so the deltas can wait in the tail
        // of the destination until the chunks end: no scratch storage and no allocation.
        if (destination.Length < paddedLength)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        RtcpPacketStatus begin = RtcpTwccFeedbackWriter.TryBeginWithTailScratch(
            destination,
            deltaLength,
            feedback.SenderSsrc,
            feedback.MediaSsrc,
            feedback.BaseSequenceNumber,
            feedback.ReferenceTime64Milliseconds,
            feedback.FeedbackPacketCount,
            out RtcpTwccFeedbackWriter writer);
        if (begin != RtcpPacketStatus.Success)
        {
            return begin;
        }

        foreach (RtcpTwccPacketStatus status in feedback.PacketStatuses.Span)
        {
            RtcpTwccAddResult added = status.Symbol == RtcpTwccPacketStatusSymbol.NotReceived
                ? writer.TryAddNotReceived()
                : writer.TryAddReceived(status.Delta250Microseconds);
            if (added != RtcpTwccAddResult.Added)
            {
                return RtcpPacketStatus.InvalidPacket;
            }
        }

        return writer.TryFinish(out bytesWritten);
    }

    /// <summary>
    /// Writes one TWCC feedback packet to a caller-provided buffer writer.
    /// </summary>
    public static void Write(in RtcpTwccFeedbackPacket feedback, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        RtcpPacketStatus validationStatus = ValidateFeedback(feedback, out int paddedLength, out _);
        if (validationStatus != RtcpPacketStatus.Success)
        {
            throw new InvalidOperationException($"RTCP TWCC write failed with status {validationStatus}.");
        }

        Span<byte> span = destination.GetSpan(paddedLength);
        RtcpPacketStatus status = TryWrite(feedback, span, out int bytesWritten);
        if (status != RtcpPacketStatus.Success)
        {
            throw new InvalidOperationException($"RTCP TWCC write failed with status {status}.");
        }

        destination.Advance(bytesWritten);
    }

    private static RtcpPacketStatus ValidateFeedback(in RtcpTwccFeedbackPacket feedback, out int paddedLength, out int deltaLength)
    {
        paddedLength = 0;
        deltaLength = 0;
        if (feedback.PacketStatuses.IsEmpty ||
            feedback.PacketStatuses.Length > ushort.MaxValue ||
            feedback.ReferenceTime64Milliseconds > 0x00FF_FFFF)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (!TryMeasure(feedback.PacketStatuses.Span, out int chunkCount, out deltaLength))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        int unpaddedLength = checked(FeedbackHeaderLength + (chunkCount * 2) + deltaLength);
        paddedLength = RoundUpToWord(unpaddedLength);
        return RtcpPacketStatus.Success;
    }

    private static bool TryMeasure(ReadOnlySpan<RtcpTwccPacketStatus> statuses, out int chunkCount, out int deltaLength)
    {
        chunkCount = 0;
        deltaLength = 0;

        foreach (RtcpTwccPacketStatus status in statuses)
        {
            switch (status.Symbol)
            {
                case RtcpTwccPacketStatusSymbol.NotReceived:
                    break;
                case RtcpTwccPacketStatusSymbol.SmallDelta:
                    if (status.Delta250Microseconds is < 0 or > byte.MaxValue)
                    {
                        return false;
                    }

                    deltaLength++;
                    break;
                case RtcpTwccPacketStatusSymbol.LargeOrNegativeDelta:
                    deltaLength += 2;
                    break;
                default:
                    return false;
            }
        }

        for (int i = 0; i < statuses.Length;)
        {
            RtcpTwccPacketStatusSymbol symbol = statuses[i].Symbol;
            int runLength = 1;
            while (i + runLength < statuses.Length && statuses[i + runLength].Symbol == symbol && runLength < MaximumRunLength)
            {
                runLength++;
            }

            chunkCount++;
            i += runLength;
        }

        return true;
    }

    private static int RoundUpToWord(int length)
    {
        return (length + 3) & ~3;
    }
}
