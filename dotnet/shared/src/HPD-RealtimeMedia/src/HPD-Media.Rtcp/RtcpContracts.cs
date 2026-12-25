#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using HPD.Media.Diagnostics;
using HPD.Media.Rtp;

namespace HPD.Media.Rtcp;

/// <summary>
/// Identifies an RTCP packet type.
/// </summary>
public enum RtcpPacketType
{
    SenderReport = 200,
    ReceiverReport = 201,
    SourceDescription = 202,
    TransportFeedback = 205,
    PayloadFeedback = 206,

    /// <summary>An extended report (RFC 3611 section 2).</summary>
    ExtendedReport = 207
}

/// <summary>
/// Classifies RTCP packet parse and write results without using exceptions for normal packet flow.
/// </summary>
public enum RtcpPacketStatus
{
    Success = 0,
    InvalidPacket = 1,
    DestinationTooSmall = 2,
    UnsupportedPacketType = 3,
    MalformedCompoundPacket = 4
}

/// <summary>
/// Represents one packet inside an RTCP compound packet.
/// </summary>
public readonly ref struct RtcpPacketView
{
    /// <summary>Initializes a new instance of the <see cref="RtcpPacketView"/> struct.</summary>
    public RtcpPacketView(RtcpPacketType packetType, ReadOnlySpan<byte> packet)
    {
        PacketType = packetType;
        Packet = packet;
    }

    /// <summary>Gets the RTCP packet type.</summary>
    public RtcpPacketType PacketType { get; }

    /// <summary>Gets the complete RTCP packet bytes.</summary>
    public ReadOnlySpan<byte> Packet { get; }
}

/// <summary>
/// Iterates RTCP compound packets without allocating.
/// </summary>
public ref struct RtcpCompoundPacketEnumerator
{
    private const int HeaderLength = 4;
    private const byte RtcpVersion = 2;

    private ReadOnlySpan<byte> remaining;
    private bool malformed;

    /// <summary>Initializes a new instance of the <see cref="RtcpCompoundPacketEnumerator"/> struct.</summary>
    public RtcpCompoundPacketEnumerator(ReadOnlySpan<byte> compoundPacket)
    {
        remaining = compoundPacket;
        malformed = false;
        Current = default;
    }

    /// <summary>Gets the current RTCP packet view.</summary>
    public RtcpPacketView Current { get; private set; }

    /// <summary>Advances to the next RTCP packet.</summary>
    public bool MoveNext()
    {
        Current = default;

        if (malformed || remaining.IsEmpty)
        {
            return false;
        }

        if (remaining.Length < HeaderLength || (remaining[0] >> 6) != RtcpVersion)
        {
            malformed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        int packetLength = (BinaryPrimitives.ReadUInt16BigEndian(remaining.Slice(2, 2)) + 1) * 4;
        if (packetLength < HeaderLength || packetLength > remaining.Length)
        {
            malformed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        if (!IsPaddingValidForCompoundPacket(remaining[..packetLength], isLastPacket: packetLength == remaining.Length))
        {
            malformed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        var packetType = (RtcpPacketType)remaining[1];
        Current = new RtcpPacketView(packetType, remaining[..packetLength]);
        remaining = remaining[packetLength..];
        return true;
    }

    private static bool IsPaddingValidForCompoundPacket(ReadOnlySpan<byte> packet, bool isLastPacket)
    {
        bool hasPadding = (packet[0] & 0x20) != 0;
        if (!hasPadding)
        {
            return true;
        }

        if (!isLastPacket)
        {
            return false;
        }

        int paddingBytes = packet[^1];
        return paddingBytes > 0 && paddingBytes <= packet.Length - HeaderLength;
    }
}

/// <summary>
/// Represents an RTCP reception report block.
/// </summary>
public readonly struct RtcpReceptionReportBlock
{
    /// <summary>Gets the reported source SSRC.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the fraction lost since the previous report.</summary>
    public required byte FractionLost { get; init; }

    /// <summary>Gets cumulative packets lost.</summary>
    public required int CumulativePacketsLost { get; init; }

    /// <summary>Gets the extended highest sequence number received.</summary>
    public required uint ExtendedHighestSequenceNumberReceived { get; init; }

    /// <summary>Gets interarrival jitter.</summary>
    public required uint InterarrivalJitter { get; init; }

    /// <summary>Gets the compact NTP timestamp from the last sender report.</summary>
    public required uint LastSenderReport { get; init; }

    /// <summary>Gets delay since the last sender report.</summary>
    public required uint DelaySinceLastSenderReport { get; init; }
}

/// <summary>
/// Represents an RTCP Sender Report.
/// </summary>
public readonly struct RtcpSenderReport
{
    /// <summary>Gets the sender SSRC.</summary>
    public required uint SenderSsrc { get; init; }

    /// <summary>Gets the NTP timestamp.</summary>
    public required ulong NtpTimestamp { get; init; }

    /// <summary>Gets the RTP timestamp.</summary>
    public required uint RtpTimestamp { get; init; }

    /// <summary>Gets the sender packet count.</summary>
    public required uint SenderPacketCount { get; init; }

    /// <summary>Gets the sender octet count.</summary>
    public required uint SenderOctetCount { get; init; }

    /// <summary>Gets the reception report blocks the sender includes for sources it receives; empty by default.</summary>
    public ReadOnlyMemory<RtcpReceptionReportBlock> Reports { get; init; }
}

/// <summary>
/// Represents an RTCP Receiver Report.
/// </summary>
public readonly struct RtcpReceiverReport
{
    /// <summary>Gets the reporter SSRC.</summary>
    public required uint ReporterSsrc { get; init; }

    /// <summary>Gets the report blocks.</summary>
    public required ReadOnlyMemory<RtcpReceptionReportBlock> Reports { get; init; }
}

/// <summary>
/// Represents an RTCP SDES item.
/// </summary>
public readonly struct RtcpSdesItem
{
    /// <summary>Gets the item type.</summary>
    public required byte Type { get; init; }

    /// <summary>Gets the UTF-8 item value.</summary>
    public required ReadOnlyMemory<byte> Utf8Value { get; init; }
}

/// <summary>
/// Represents an RTCP SDES chunk.
/// </summary>
public readonly struct RtcpSdesChunk
{
    /// <summary>Gets the chunk SSRC.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the SDES items.</summary>
    public required ReadOnlyMemory<RtcpSdesItem> Items { get; init; }
}

/// <summary>
/// Represents an RTCP Source Description packet.
/// </summary>
public readonly struct RtcpSourceDescription
{
    /// <summary>Gets the source-description chunks.</summary>
    public required ReadOnlyMemory<RtcpSdesChunk> Chunks { get; init; }
}

/// <summary>
/// Represents one RTCP SDES item view over caller-owned bytes.
/// </summary>
public readonly ref struct RtcpSdesItemView
{
    /// <summary>Initializes a new instance of the <see cref="RtcpSdesItemView"/> struct.</summary>
    public RtcpSdesItemView(byte type, ReadOnlySpan<byte> utf8Value)
    {
        Type = type;
        Utf8Value = utf8Value;
    }

    /// <summary>Gets the item type.</summary>
    public byte Type { get; }

    /// <summary>Gets the UTF-8 item value.</summary>
    public ReadOnlySpan<byte> Utf8Value { get; }
}

/// <summary>
/// Iterates RTCP SDES items without allocating.
/// </summary>
public ref struct RtcpSdesItemEnumerator
{
    private ReadOnlySpan<byte> remaining;
    private bool completed;
    private bool malformed;

    /// <summary>Initializes a new instance of the <see cref="RtcpSdesItemEnumerator"/> struct.</summary>
    public RtcpSdesItemEnumerator(ReadOnlySpan<byte> itemData)
    {
        remaining = itemData;
        completed = false;
        malformed = false;
        Current = default;
    }

    /// <summary>Gets the current SDES item view.</summary>
    public RtcpSdesItemView Current { get; private set; }

    /// <summary>Gets a value indicating whether malformed item data was encountered.</summary>
    public bool IsMalformed => malformed;

    /// <summary>Advances to the next SDES item.</summary>
    public bool MoveNext()
    {
        Current = default;
        if (completed || malformed || remaining.IsEmpty)
        {
            return false;
        }

        byte itemType = remaining[0];
        remaining = remaining[1..];
        if (itemType == 0)
        {
            completed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        if (remaining.IsEmpty)
        {
            malformed = true;
            return false;
        }

        int itemLength = remaining[0];
        remaining = remaining[1..];
        if (remaining.Length < itemLength)
        {
            malformed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        Current = new RtcpSdesItemView(itemType, remaining[..itemLength]);
        remaining = remaining[itemLength..];
        return true;
    }
}

/// <summary>
/// Represents one RTCP SDES chunk view over caller-owned bytes.
/// </summary>
public readonly ref struct RtcpSdesChunkView
{
    private readonly ReadOnlySpan<byte> itemData;

    /// <summary>Initializes a new instance of the <see cref="RtcpSdesChunkView"/> struct.</summary>
    public RtcpSdesChunkView(uint ssrc, ReadOnlySpan<byte> itemData)
    {
        Ssrc = ssrc;
        this.itemData = itemData;
    }

    /// <summary>Gets the chunk SSRC.</summary>
    public uint Ssrc { get; }

    /// <summary>Gets a zero-allocation enumerator over SDES items.</summary>
    public RtcpSdesItemEnumerator GetItems() => new(itemData);
}

/// <summary>
/// Iterates RTCP SDES chunks without allocating.
/// </summary>
public ref struct RtcpSdesChunkEnumerator
{
    private ReadOnlySpan<byte> remaining;
    private int chunksRemaining;
    private bool malformed;

    /// <summary>Initializes a new instance of the <see cref="RtcpSdesChunkEnumerator"/> struct.</summary>
    public RtcpSdesChunkEnumerator(ReadOnlySpan<byte> packet)
    {
        malformed = !RtcpPacketReader.TryRemovePadding(ref packet);
        remaining = malformed ? ReadOnlySpan<byte>.Empty : packet[4..];
        chunksRemaining = malformed ? 0 : packet[0] & 0x1F;
        Current = default;
    }

    /// <summary>Gets the current SDES chunk view.</summary>
    public RtcpSdesChunkView Current { get; private set; }

    /// <summary>Gets a value indicating whether malformed chunk data was encountered.</summary>
    public bool IsMalformed => malformed;

    /// <summary>Gets a value indicating whether all declared chunks consumed the packet.</summary>
    public bool IsComplete => !malformed && chunksRemaining == 0 && remaining.IsEmpty;

    /// <summary>Advances to the next SDES chunk.</summary>
    public bool MoveNext()
    {
        Current = default;
        if (malformed || chunksRemaining == 0)
        {
            return false;
        }

        if (remaining.Length < 4)
        {
            malformed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(remaining[..4]);
        int cursor = 4;
        int itemStart = cursor;
        while (true)
        {
            if (cursor >= remaining.Length)
            {
                malformed = true;
                remaining = ReadOnlySpan<byte>.Empty;
                return false;
            }

            byte itemType = remaining[cursor++];
            if (itemType == 0)
            {
                break;
            }

            if (cursor >= remaining.Length)
            {
                malformed = true;
                remaining = ReadOnlySpan<byte>.Empty;
                return false;
            }

            int itemLength = remaining[cursor++];
            if (cursor + itemLength > remaining.Length)
            {
                malformed = true;
                remaining = ReadOnlySpan<byte>.Empty;
                return false;
            }

            cursor += itemLength;
        }

        int paddedLength = RoundUpToWord(cursor);
        if (paddedLength > remaining.Length)
        {
            malformed = true;
            remaining = ReadOnlySpan<byte>.Empty;
            return false;
        }

        for (int i = cursor; i < paddedLength; i++)
        {
            if (remaining[i] != 0)
            {
                malformed = true;
                remaining = ReadOnlySpan<byte>.Empty;
                return false;
            }
        }

        Current = new RtcpSdesChunkView(ssrc, remaining.Slice(itemStart, cursor - itemStart));
        remaining = remaining[paddedLength..];
        chunksRemaining--;
        return true;
    }

    private static int RoundUpToWord(int value)
    {
        return (value + 3) & ~3;
    }
}

/// <summary>
/// Parses RTCP packets from caller-owned spans.
/// </summary>
public static class RtcpPacketReader
{
    private const int HeaderLength = 4;
    private const int SenderReportSenderInfoLength = 24;
    private const int ReceptionReportBlockLength = 24;
    private const byte RtcpVersion = 2;

    /// <summary>
    /// Leaves out a packet's padding (RFC 3550 section 6.4.1): the P bit says it is there, and the last byte how many bytes it
    /// has. Only the last packet of a compound may have it, which <see cref="TryReadCompound"/> checks. The count should be a
    /// multiple of four; browsers send 1 to 3 on transport-wide feedback, so any count is taken.
    /// </summary>
    /// <param name="packet">One whole RTCP packet; without its padding afterwards. Its length field and P bit stay as they came.</param>
    /// <returns>False when the length field is not the packet's length, or the padding count is zero or reaches into the header.</returns>
    public static bool TryRemovePadding(ref ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength || (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2)) + 1) * 4 != packet.Length)
        {
            return false;
        }

        if ((packet[0] & 0x20) == 0)
        {
            return true;
        }

        int padding = packet[^1];
        if (padding == 0 || padding > packet.Length - HeaderLength)
        {
            return false;
        }

        packet = packet[..^padding];
        return true;
    }

    /// <summary>Attempts to create a compound-packet enumerator over caller-owned bytes.</summary>
    public static RtcpPacketStatus TryReadCompound(ReadOnlySpan<byte> packet, out RtcpCompoundPacketEnumerator enumerator)
    {
        enumerator = default;
        if (packet.IsEmpty)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        int cursor = 0;
        while (cursor < packet.Length)
        {
            if (packet.Length - cursor < HeaderLength || (packet[cursor] >> 6) != RtcpVersion)
            {
                return RtcpPacketStatus.MalformedCompoundPacket;
            }

            int packetLength = (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor + 2, 2)) + 1) * 4;
            if (packetLength < HeaderLength || packetLength > packet.Length - cursor)
            {
                return RtcpPacketStatus.MalformedCompoundPacket;
            }

            bool isLastPacket = cursor + packetLength == packet.Length;
            if (!IsPaddingValidForCompoundPacket(packet.Slice(cursor, packetLength), isLastPacket))
            {
                return RtcpPacketStatus.MalformedCompoundPacket;
            }

            cursor += packetLength;
        }

        enumerator = new RtcpCompoundPacketEnumerator(packet);
        return RtcpPacketStatus.Success;
    }

    /// <summary>Attempts to parse an RTCP sender report.</summary>
    public static RtcpPacketStatus TryParseSenderReport(ReadOnlySpan<byte> packet, out RtcpSenderReport senderReport)
    {
        senderReport = default;
        if (packet.Length < HeaderLength + SenderReportSenderInfoLength)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if ((packet[0] >> 6) != RtcpVersion)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (!TryRemovePadding(ref packet))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (packet[1] != (byte)RtcpPacketType.SenderReport)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        int reportCount = packet[0] & 0x1F;
        int expectedLength = HeaderLength + SenderReportSenderInfoLength + (reportCount * ReceptionReportBlockLength);
        if (packet.Length != expectedLength)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        senderReport = new RtcpSenderReport
        {
            SenderSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)),
            NtpTimestamp = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(8, 8)),
            RtpTimestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4)),
            SenderPacketCount = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(20, 4)),
            SenderOctetCount = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(24, 4))
        };
        return RtcpPacketStatus.Success;
    }

    /// <summary>
    /// Attempts to parse an RTCP sender report and its reception report blocks into caller-provided storage.
    /// </summary>
    public static RtcpPacketStatus TryParseSenderReport(
        ReadOnlySpan<byte> packet,
        Memory<RtcpReceptionReportBlock> reportBuffer,
        out RtcpSenderReport senderReport)
    {
        RtcpPacketStatus status = TryParseSenderReport(packet, out senderReport);
        if (status != RtcpPacketStatus.Success)
        {
            return status;
        }

        int reportCount = packet[0] & 0x1F;
        if (reportBuffer.Length < reportCount)
        {
            senderReport = default;
            return RtcpPacketStatus.DestinationTooSmall;
        }

        ReadReportBlocks(packet[(HeaderLength + SenderReportSenderInfoLength)..], reportCount, reportBuffer.Span);
        senderReport = senderReport with { Reports = reportBuffer[..reportCount] };
        return RtcpPacketStatus.Success;
    }

    private static void ReadReportBlocks(ReadOnlySpan<byte> blocks, int count, Span<RtcpReceptionReportBlock> reports)
    {
        int cursor = 0;
        for (int i = 0; i < count; i++)
        {
            reports[i] = new RtcpReceptionReportBlock
            {
                Ssrc = BinaryPrimitives.ReadUInt32BigEndian(blocks.Slice(cursor, 4)),
                FractionLost = blocks[cursor + 4],
                CumulativePacketsLost = ReadInt24BigEndian(blocks.Slice(cursor + 5, 3)),
                ExtendedHighestSequenceNumberReceived = BinaryPrimitives.ReadUInt32BigEndian(blocks.Slice(cursor + 8, 4)),
                InterarrivalJitter = BinaryPrimitives.ReadUInt32BigEndian(blocks.Slice(cursor + 12, 4)),
                LastSenderReport = BinaryPrimitives.ReadUInt32BigEndian(blocks.Slice(cursor + 16, 4)),
                DelaySinceLastSenderReport = BinaryPrimitives.ReadUInt32BigEndian(blocks.Slice(cursor + 20, 4))
            };
            cursor += ReceptionReportBlockLength;
        }
    }

    /// <summary>Attempts to parse an RTCP receiver report into caller-provided report-block storage.</summary>
    public static RtcpPacketStatus TryParseReceiverReport(
        ReadOnlySpan<byte> packet,
        Memory<RtcpReceptionReportBlock> reportBuffer,
        out RtcpReceiverReport receiverReport)
    {
        receiverReport = default;
        if (packet.Length < HeaderLength + 4)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if ((packet[0] >> 6) != RtcpVersion)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (!TryRemovePadding(ref packet))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (packet[1] != (byte)RtcpPacketType.ReceiverReport)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        int reportCount = packet[0] & 0x1F;
        int expectedLength = HeaderLength + 4 + (reportCount * ReceptionReportBlockLength);
        if (packet.Length != expectedLength)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (reportBuffer.Length < reportCount)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        uint reporterSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        ReadReportBlocks(packet[(HeaderLength + 4)..], reportCount, reportBuffer.Span);

        receiverReport = new RtcpReceiverReport
        {
            ReporterSsrc = reporterSsrc,
            Reports = reportBuffer[..reportCount]
        };
        return RtcpPacketStatus.Success;
    }

    /// <summary>Attempts to parse an RTCP source-description packet.</summary>
    public static RtcpPacketStatus TryReadSourceDescription(
        ReadOnlySpan<byte> packet,
        out RtcpSdesChunkEnumerator enumerator)
    {
        enumerator = default;
        if (packet.Length < HeaderLength || (packet[0] >> 6) != RtcpVersion)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        // The enumerator leaves the padding out itself.
        ReadOnlySpan<byte> whole = packet;
        if (!TryRemovePadding(ref packet))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (packet[1] != (byte)RtcpPacketType.SourceDescription)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        if ((packet[0] & 0x1F) == 0)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        var validator = new RtcpSdesChunkEnumerator(whole);
        while (validator.MoveNext())
        {
        }

        if (validator.IsMalformed || !validator.IsComplete)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        enumerator = new RtcpSdesChunkEnumerator(whole);
        return RtcpPacketStatus.Success;
    }

    /// <summary>Attempts to parse an RTCP source-description packet into retained values.</summary>
    public static RtcpPacketStatus TryParseSourceDescription(
        ReadOnlySpan<byte> packet,
        Span<RtcpSdesChunk> chunkBuffer,
        Span<RtcpSdesItem> itemBuffer,
        out RtcpSourceDescription sourceDescription)
    {
        sourceDescription = default;
        if (packet.Length < HeaderLength || (packet[0] >> 6) != RtcpVersion)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (!TryRemovePadding(ref packet))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (packet[1] != (byte)RtcpPacketType.SourceDescription)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        int chunkCount = packet[0] & 0x1F;
        if (chunkCount == 0)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (chunkBuffer.Length < chunkCount)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        int cursor = HeaderLength;
        int itemCount = 0;
        for (int chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            if (cursor + 4 > packet.Length)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            int chunkStart = cursor;
            uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(cursor, 4));
            cursor += 4;
            int firstItemIndex = itemCount;

            while (true)
            {
                if (cursor >= packet.Length)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }

                byte itemType = packet[cursor++];
                if (itemType == 0)
                {
                    break;
                }

                if (cursor >= packet.Length)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }

                int itemLength = packet[cursor++];
                if (cursor + itemLength > packet.Length)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }

                if (itemCount >= itemBuffer.Length)
                {
                    return RtcpPacketStatus.DestinationTooSmall;
                }

                itemBuffer[itemCount++] = new RtcpSdesItem
                {
                    Type = itemType,
                    Utf8Value = packet.Slice(cursor, itemLength).ToArray()
                };
                cursor += itemLength;
            }

            int paddedChunkLength = RoundUpToWord(cursor - chunkStart);
            int paddedChunkEnd = chunkStart + paddedChunkLength;
            if (paddedChunkEnd > packet.Length)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            while (cursor < paddedChunkEnd)
            {
                if (packet[cursor++] != 0)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }
            }

            chunkBuffer[chunkIndex] = new RtcpSdesChunk
            {
                Ssrc = ssrc,
                Items = itemBuffer[firstItemIndex..itemCount].ToArray()
            };
        }

        if (cursor != packet.Length)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        sourceDescription = new RtcpSourceDescription
        {
            Chunks = chunkBuffer[..chunkCount].ToArray()
        };
        return RtcpPacketStatus.Success;
    }

    private static int RoundUpToWord(int value)
    {
        return (value + 3) & ~3;
    }

    private static bool IsPaddingValidForCompoundPacket(ReadOnlySpan<byte> packet, bool isLastPacket)
    {
        bool hasPadding = (packet[0] & 0x20) != 0;
        if (!hasPadding)
        {
            return true;
        }

        if (!isLastPacket)
        {
            return false;
        }

        int paddingBytes = packet[^1];
        return paddingBytes > 0 && paddingBytes <= packet.Length - HeaderLength;
    }

    private static int ReadInt24BigEndian(ReadOnlySpan<byte> source)
    {
        int value = (source[0] << 16) | (source[1] << 8) | source[2];
        return (value & 0x80_0000) == 0 ? value : value | unchecked((int)0xFF00_0000);
    }
}

/// <summary>
/// Writes RTCP packets to caller-owned storage.
/// </summary>
public static class RtcpPacketWriter
{
    private const int HeaderLength = 4;
    private const int MaximumPacketLength = (ushort.MaxValue + 1) * 4;
    private const int SenderReportFixedLength = 28;
    private const int ReceiverReportFixedLength = 8;
    private const int ReceptionReportBlockLength = 24;
    private const byte RtcpVersion = 2;

    /// <summary>Attempts to write an RTCP sender report with its reception report blocks (at most 31).</summary>
    public static RtcpPacketStatus TryWriteSenderReport(
        in RtcpSenderReport senderReport,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        int reportCount = senderReport.Reports.Length;
        if (reportCount > 31)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        int requiredLength = SenderReportFixedLength + (reportCount * ReceptionReportBlockLength);
        if (destination.Length < requiredLength)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        destination[0] = (byte)((RtcpVersion << 6) | reportCount);
        destination[1] = (byte)RtcpPacketType.SenderReport;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), checked((ushort)((requiredLength / 4) - 1)));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), senderReport.SenderSsrc);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(8, 8), senderReport.NtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(16, 4), senderReport.RtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(20, 4), senderReport.SenderPacketCount);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(24, 4), senderReport.SenderOctetCount);
        if (!TryWriteReportBlocks(senderReport.Reports.Span, destination[SenderReportFixedLength..]))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        bytesWritten = requiredLength;
        return RtcpPacketStatus.Success;
    }

    /// <summary>Writes an RTCP sender report with its reception report blocks to a buffer writer.</summary>
    public static void WriteSenderReport(in RtcpSenderReport senderReport, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        Span<byte> span = destination.GetSpan(SenderReportFixedLength + (senderReport.Reports.Length * ReceptionReportBlockLength));
        RtcpPacketStatus status = TryWriteSenderReport(senderReport, span, out int bytesWritten);
        if (status != RtcpPacketStatus.Success)
        {
            throw new InvalidOperationException($"RTCP sender report write failed with status {status}.");
        }

        destination.Advance(bytesWritten);
    }

    /// <summary>Attempts to write an RTCP receiver report.</summary>
    public static RtcpPacketStatus TryWriteReceiverReport(
        in RtcpReceiverReport receiverReport,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;

        RtcpPacketStatus validationStatus = ValidateReceiverReport(receiverReport, out int requiredLength);
        if (validationStatus != RtcpPacketStatus.Success)
        {
            return validationStatus;
        }

        if (destination.Length < requiredLength)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        destination[0] = (byte)((RtcpVersion << 6) | receiverReport.Reports.Length);
        destination[1] = (byte)RtcpPacketType.ReceiverReport;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), checked((ushort)((requiredLength / 4) - 1)));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), receiverReport.ReporterSsrc);

        if (!TryWriteReportBlocks(receiverReport.Reports.Span, destination[ReceiverReportFixedLength..]))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        bytesWritten = requiredLength;
        return RtcpPacketStatus.Success;
    }

    private static bool TryWriteReportBlocks(ReadOnlySpan<RtcpReceptionReportBlock> reports, Span<byte> destination)
    {
        int cursor = 0;
        foreach (RtcpReceptionReportBlock report in reports)
        {
            if (report.CumulativePacketsLost is < -8_388_608 or > 8_388_607)
            {
                return false;
            }

            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor, 4), report.Ssrc);
            destination[cursor + 4] = report.FractionLost;
            WriteInt24BigEndian(report.CumulativePacketsLost, destination.Slice(cursor + 5, 3));
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor + 8, 4), report.ExtendedHighestSequenceNumberReceived);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor + 12, 4), report.InterarrivalJitter);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor + 16, 4), report.LastSenderReport);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor + 20, 4), report.DelaySinceLastSenderReport);
            cursor += ReceptionReportBlockLength;
        }

        return true;
    }

    /// <summary>Writes an RTCP receiver report to a buffer writer.</summary>
    public static void WriteReceiverReport(in RtcpReceiverReport receiverReport, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        RtcpPacketStatus validationStatus = ValidateReceiverReport(receiverReport, out int requiredLength);
        if (validationStatus != RtcpPacketStatus.Success)
        {
            throw new InvalidOperationException($"RTCP receiver report write failed with status {validationStatus}.");
        }

        Span<byte> span = destination.GetSpan(requiredLength);
        RtcpPacketStatus status = TryWriteReceiverReport(receiverReport, span, out int bytesWritten);
        if (status != RtcpPacketStatus.Success)
        {
            throw new InvalidOperationException($"RTCP receiver report write failed with status {status}.");
        }

        destination.Advance(bytesWritten);
    }

    /// <summary>Attempts to write an RTCP source-description packet.</summary>
    public static RtcpPacketStatus TryWriteSourceDescription(
        in RtcpSourceDescription sourceDescription,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (sourceDescription.Chunks.Length is 0 or > 31)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (!TryCalculateSourceDescriptionLength(sourceDescription.Chunks.Span, out int requiredLength))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (destination.Length < requiredLength)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        destination[..requiredLength].Clear();
        destination[0] = (byte)((RtcpVersion << 6) | sourceDescription.Chunks.Length);
        destination[1] = (byte)RtcpPacketType.SourceDescription;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), checked((ushort)((requiredLength / 4) - 1)));

        int cursor = HeaderLength;
        foreach (RtcpSdesChunk chunk in sourceDescription.Chunks.Span)
        {
            int chunkStart = cursor;
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor, 4), chunk.Ssrc);
            cursor += 4;

            foreach (RtcpSdesItem item in chunk.Items.Span)
            {
                if (item.Type == 0 || item.Utf8Value.Length > byte.MaxValue)
                {
                    bytesWritten = 0;
                    return RtcpPacketStatus.InvalidPacket;
                }

                destination[cursor++] = item.Type;
                destination[cursor++] = checked((byte)item.Utf8Value.Length);
                item.Utf8Value.Span.CopyTo(destination[cursor..]);
                cursor += item.Utf8Value.Length;
            }

            destination[cursor++] = 0;
            cursor = chunkStart + RoundUpToWord(cursor - chunkStart);
        }

        bytesWritten = requiredLength;
        return RtcpPacketStatus.Success;
    }

    /// <summary>Writes an RTCP source-description packet to a buffer writer.</summary>
    public static void WriteSourceDescription(in RtcpSourceDescription sourceDescription, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (sourceDescription.Chunks.Length is 0 or > 31)
        {
            throw new InvalidOperationException($"RTCP source-description write failed with status {RtcpPacketStatus.InvalidPacket}.");
        }

        if (!TryCalculateSourceDescriptionLength(sourceDescription.Chunks.Span, out int requiredLength))
        {
            throw new InvalidOperationException("RTCP source-description length calculation failed.");
        }

        Span<byte> span = destination.GetSpan(requiredLength);
        RtcpPacketStatus status = TryWriteSourceDescription(sourceDescription, span, out int bytesWritten);
        if (status != RtcpPacketStatus.Success)
        {
            throw new InvalidOperationException($"RTCP source-description write failed with status {status}.");
        }

        destination.Advance(bytesWritten);
    }

    private static RtcpPacketStatus ValidateReceiverReport(in RtcpReceiverReport receiverReport, out int requiredLength)
    {
        requiredLength = 0;
        if (receiverReport.Reports.Length > 31)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        foreach (RtcpReceptionReportBlock report in receiverReport.Reports.Span)
        {
            if (report.CumulativePacketsLost is < -8_388_608 or > 8_388_607)
            {
                return RtcpPacketStatus.InvalidPacket;
            }
        }

        requiredLength = ReceiverReportFixedLength + (receiverReport.Reports.Length * ReceptionReportBlockLength);
        return RtcpPacketStatus.Success;
    }

    private static void WriteInt24BigEndian(int value, Span<byte> destination)
    {
        destination[0] = (byte)((value >> 16) & 0xFF);
        destination[1] = (byte)((value >> 8) & 0xFF);
        destination[2] = (byte)(value & 0xFF);
    }

    private static bool TryCalculateSourceDescriptionLength(ReadOnlySpan<RtcpSdesChunk> chunks, out int length)
    {
        length = HeaderLength;
        if (chunks.IsEmpty)
        {
            length = 0;
            return false;
        }

        foreach (RtcpSdesChunk chunk in chunks)
        {
            int chunkLength = 4 + 1;
            foreach (RtcpSdesItem item in chunk.Items.Span)
            {
                if (item.Type == 0 || item.Utf8Value.Length > byte.MaxValue)
                {
                    length = 0;
                    return false;
                }

                chunkLength = checked(chunkLength + 2 + item.Utf8Value.Length);
                if (chunkLength > MaximumPacketLength)
                {
                    length = 0;
                    return false;
                }
            }

            length = checked(length + RoundUpToWord(chunkLength));
            if (length > MaximumPacketLength)
            {
                length = 0;
                return false;
            }
        }

        return length % 4 == 0;
    }

    private static int RoundUpToWord(int value)
    {
        return (value + 3) & ~3;
    }
}

/// <summary>
/// Tracks RTP reception state and creates RTCP receiver reports.
/// </summary>
public interface IRtcpReceptionReporter
{
    /// <summary>Observes a received RTP packet.</summary>
    void OnRtpPacket(in RtpPacket packet, uint arrivalTimestampInRtpClock);

    /// <summary>Observes a received RTP packet without requiring retained packet memory.</summary>
    void OnRtpPacket(in RtpPacketView packet, uint arrivalTimestampInRtpClock);

    /// <summary>Observes a received, authenticated RTP packet from its clear-text header fields.</summary>
    void OnRtpPacket(uint ssrc, ushort sequenceNumber, uint rtpTimestamp, uint arrivalTimestampInRtpClock);

    /// <summary>Observes a received RTCP sender report.</summary>
    void OnSenderReport(in RtcpSenderReport senderReport, DateTimeOffset receivedAt);

    /// <summary>Creates a receiver report for a remote RTP source.</summary>
    bool TryCreateReceiverReport(
        uint localSsrc,
        uint remoteSsrc,
        DateTimeOffset now,
        Memory<RtcpReceptionReportBlock> reportBuffer,
        out RtcpReceiverReport receiverReport);
}

/// <summary>
/// Tracks reception statistics for one remote RTP source.
/// </summary>
/// <remarks>
/// <para>
/// The first SSRC observed is the source; packets of other SSRCs are ignored. Sequence numbers are validated as in
/// RFC 3550 appendix A.1: the source is valid after two packets in sequence (the first of them is a probation packet
/// and is not counted), and a receiver report exists only for a valid source. A packet up to 3000 ahead of the
/// highest sequence number (MAX_DROPOUT) advances it, counting a wrap as a new cycle; a packet up to 100 behind it
/// (MAX_MISORDER) is a reordered packet and is counted, and so is one further behind, up to 4096, whose number was skipped
/// and has not arrived: a late original or a resend. Any other packet further away is not counted, and is remembered as the
/// possible first packet of a restarted sequence space. When the next packet continues it, the sender restarted its
/// sequence numbers without changing its SSRC (a sender process restart, a media server switching sources), and the
/// statistics restart as RFC 3550 prescribes: the continuing packet becomes the base sequence number, and the cycle
/// count and the received and expected counts start afresh, so the extended highest sequence number, the cumulative
/// loss, and the fraction lost of later reports describe the new space. A far packet that nothing continues is a
/// stray and changes nothing.
/// </para>
/// <para>
/// Duplicates of one of the 64 most recent sequence numbers are recognized and not counted, so they do not lower
/// the reported loss; RFC 3550's reference algorithm counts them.
/// </para>
/// <para>
/// The interarrival jitter (RFC 3550 section 6.4.1) is updated for every counted packet that is a jitter sample (all of
/// them, unless the overload with <c>updatesJitter</c> says otherwise). Its transit difference is never taken across a
/// restart: the first packet of a restarted space is the reference for the next one, and the accumulated jitter carries on.
/// </para>
/// </remarks>
public sealed class RtcpReceptionReporter : IRtcpReceptionReporter
{
    private const int SequenceModulus = 1 << 16;
    private const double NtpFractionUnitsPerSecond = 65536.0;

    // RFC 3550 appendix A.1.
    private const int MaxDropout = 3000;
    private const int MaxMisorder = 100;
    private const int MinSequential = 2;
    private const int NoBadSequence = SequenceModulus + 1;

    // How far behind the highest sequence number a missing packet is still known for late rather than taken for a restart: some 15 s of video at
    // 2.5 Mbit/s, past every resend store.
    private const int HistorySpan = 4096;

    private readonly RealtimeMediaTelemetryEmitters telemetry;
    private readonly bool hasTelemetry;
    private bool hasSource;
    private uint remoteSsrc;
    private int probation;
    private int badSequence = NoBadSequence;
    private long badSequenceTransit;
    private bool badSequenceSamplesJitter;
    private ushort baseSequenceNumber;
    private ushort maxSequenceNumber;
    private uint sequenceCycles;
    // One bit for each of the last HistorySpan sequence numbers, by the number modulo HistorySpan: set when it was received.
    private readonly ulong[] received = new ulong[HistorySpan / 64];
    private uint packetsReceived;
    private uint expectedAtLastReport;
    private uint receivedAtLastReport;
    private bool hasTransit;
    private long previousTransit;
    private double jitter;
    private bool hasLastSenderReport;
    private uint lastSenderReportSsrc;
    private uint lastSenderReport;
    private DateTimeOffset lastSenderReportReceivedAt;

    /// <summary>
    /// Initializes a new instance of the <see cref="RtcpReceptionReporter"/> class.
    /// </summary>
    public RtcpReceptionReporter()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RtcpReceptionReporter"/> class with cached telemetry emitters.
    /// </summary>
    public RtcpReceptionReporter(RealtimeMediaTelemetryEmitters telemetry)
    {
        this.telemetry = telemetry;
        hasTelemetry = true;
    }

    /// <summary>
    /// Gets the packets lost from the current source so far: the packets expected from its sequence numbers less the
    /// packets received (RFC 3550 appendix A.3), never below zero. It is zero until the source is valid.
    /// </summary>
    /// <remarks>Reading it changes nothing; unlike a receiver report, it does not start a new reporting interval.</remarks>
    public long PacketsLost
    {
        get
        {
            if (!hasSource || probation != 0)
            {
                return 0;
            }

            uint expected = sequenceCycles + maxSequenceNumber - baseSequenceNumber + 1;
            return Math.Max(0, (long)expected - packetsReceived);
        }
    }

    /// <inheritdoc />
    public void OnRtpPacket(in RtpPacket packet, uint arrivalTimestampInRtpClock)
    {
        OnRtpPacket(packet.Header.Ssrc, packet.Header.SequenceNumber, packet.Header.Timestamp, arrivalTimestampInRtpClock);
    }

    /// <inheritdoc />
    public void OnRtpPacket(in RtpPacketView packet, uint arrivalTimestampInRtpClock)
    {
        OnRtpPacket(packet.Header.Ssrc, packet.Header.SequenceNumber, packet.Header.Timestamp, arrivalTimestampInRtpClock);
    }

    /// <inheritdoc />
    public void OnSenderReport(in RtcpSenderReport senderReport, DateTimeOffset receivedAt)
    {
        if (hasSource && senderReport.SenderSsrc != remoteSsrc)
        {
            return;
        }

        hasLastSenderReport = true;
        lastSenderReportSsrc = senderReport.SenderSsrc;
        lastSenderReport = CompactNtp(senderReport.NtpTimestamp);
        lastSenderReportReceivedAt = receivedAt;
    }

    /// <inheritdoc />
    /// <remarks>Returns false until the source is valid: two packets in sequence (RFC 3550 appendix A.1).</remarks>
    public bool TryCreateReceiverReport(
        uint localSsrc,
        uint remoteSsrc,
        DateTimeOffset now,
        Memory<RtcpReceptionReportBlock> reportBuffer,
        out RtcpReceiverReport receiverReport)
    {
        receiverReport = default;
        if (!hasSource || probation != 0 || remoteSsrc != this.remoteSsrc || reportBuffer.IsEmpty)
        {
            return false;
        }

        // RFC 3550 appendix A.3.
        uint extendedHighest = sequenceCycles + maxSequenceNumber;
        uint expected = extendedHighest - baseSequenceNumber + 1;
        uint expectedInterval = expected - expectedAtLastReport;
        uint receivedInterval = packetsReceived - receivedAtLastReport;
        long lostInterval = (long)expectedInterval - receivedInterval;

        // The 24-bit cumulative count clamps instead of wrapping.
        int cumulativeLost = (int)Math.Clamp((long)expected - packetsReceived, -8_388_608, 8_388_607);
        byte fractionLost = 0;
        if (expectedInterval != 0 && lostInterval > 0)
        {
            fractionLost = (byte)Math.Min(255, (lostInterval << 8) / expectedInterval);
        }

        var block = new RtcpReceptionReportBlock
        {
            Ssrc = remoteSsrc,
            FractionLost = fractionLost,
            CumulativePacketsLost = cumulativeLost,
            ExtendedHighestSequenceNumberReceived = extendedHighest,
            InterarrivalJitter = (uint)jitter,
            LastSenderReport = GetLastSenderReport(remoteSsrc),
            DelaySinceLastSenderReport = CalculateDelaySinceLastSenderReport(remoteSsrc, now)
        };

        reportBuffer.Span[0] = block;
        receiverReport = new RtcpReceiverReport
        {
            ReporterSsrc = localSsrc,
            Reports = reportBuffer[..1]
        };

        expectedAtLastReport = expected;
        receivedAtLastReport = packetsReceived;
        EmitJitter(localSsrc, remoteSsrc, block.InterarrivalJitter);
        return true;
    }

    /// <inheritdoc />
    public void OnRtpPacket(uint ssrc, ushort sequenceNumber, uint rtpTimestamp, uint arrivalTimestampInRtpClock) =>
        OnRtpPacket(ssrc, sequenceNumber, rtpTimestamp, arrivalTimestampInRtpClock, updatesJitter: true);

    /// <summary>
    /// Observes a received, authenticated RTP packet that may not be a jitter sample: with <paramref name="updatesJitter"/>
    /// false (an RFC 4733 event, which repeats one timestamp for the whole event, or comfort noise, which is sparse) the
    /// packet counts for the sequence, loss, and restart statistics only, and the jitter's transit reference stays the
    /// latest sample's. A restart detected on any packet still ends the old space's reference.
    /// </summary>
    /// <param name="ssrc">The packet's SSRC.</param>
    /// <param name="sequenceNumber">The packet's sequence number.</param>
    /// <param name="rtpTimestamp">The packet's RTP timestamp.</param>
    /// <param name="arrivalTimestampInRtpClock">The arrival time in units of the packet's RTP clock.</param>
    /// <param name="updatesJitter">True when the packet's timestamp advances with the media and its transit is a jitter sample.</param>
    public void OnRtpPacket(uint ssrc, ushort sequenceNumber, uint rtpTimestamp, uint arrivalTimestampInRtpClock, bool updatesJitter)
    {
        long transit = (long)arrivalTimestampInRtpClock - rtpTimestamp;
        if (!hasSource)
        {
            // RFC 3550 appendix A.1: a new source starts on probation; max_seq = seq - 1 makes this packet the
            // first of the sequential run.
            hasSource = true;
            remoteSsrc = ssrc;
            InitSequence(sequenceNumber);
            maxSequenceNumber = unchecked((ushort)(sequenceNumber - 1));
            probation = MinSequential;
        }
        else if (ssrc != remoteSsrc)
        {
            return;
        }

        if (probation != 0)
        {
            // The source is not valid until MIN_SEQUENTIAL packets arrive in sequence. The probation packets are
            // not counted; the transit of the latest is the reference for the first counted one.
            if (sequenceNumber == unchecked((ushort)(maxSequenceNumber + 1)))
            {
                probation--;
                maxSequenceNumber = sequenceNumber;
                if (probation == 0)
                {
                    InitSequence(sequenceNumber);
                    Count(transit, updatesJitter);
                    return;
                }
            }
            else
            {
                probation = MinSequential - 1;
                maxSequenceNumber = sequenceNumber;
                hasTransit = false;
            }

            if (updatesJitter)
            {
                previousTransit = transit;
                hasTransit = true;
            }

            return;
        }

        int delta = (ushort)(sequenceNumber - maxSequenceNumber);
        if (delta == 0)
        {
            // A duplicate of the highest sequence number.
            return;
        }

        if (delta < MaxDropout)
        {
            // In order, with a permissible gap.
            if (sequenceNumber < maxSequenceNumber)
            {
                sequenceCycles += SequenceModulus;
            }

            for (int skipped = 1; skipped < delta; skipped++)
            {
                int at = unchecked((ushort)(maxSequenceNumber + skipped)) % HistorySpan;
                received[at >> 6] &= ~(1UL << at);
            }

            MarkReceived(sequenceNumber);
            maxSequenceNumber = sequenceNumber;
        }
        else if (delta <= SequenceModulus - MaxMisorder && IsMissing(sequenceNumber))
        {
            // Far behind, but a number that was skipped and never arrived: a late original or a plain resend (RFC 4585), which at a video packet
            // rate comes more than MAX_MISORDER late. It counts, and it is not the start of a restarted sequence space: A.1 would take two of them
            // with consecutive numbers, however far apart they arrive, for a restart.
            MarkReceived(sequenceNumber);
        }
        else if (delta <= SequenceModulus - MaxMisorder)
        {
            // A very large jump. Two sequential packets restart the sequence space: the sender restarted without
            // telling us; otherwise it is a stray packet.
            if (sequenceNumber == badSequence)
            {
                // The old space's transit is not comparable with the new one's: the held packet's is the reference,
                // or none when it was not a jitter sample.
                bool heldSample = badSequenceSamplesJitter;
                InitSequence(sequenceNumber);
                previousTransit = badSequenceTransit;
                hasTransit = heldSample;
            }
            else
            {
                badSequence = (sequenceNumber + 1) & (SequenceModulus - 1);
                badSequenceTransit = transit;
                badSequenceSamplesJitter = updatesJitter;
                return;
            }
        }
        else
        {
            // A reordered packet up to MAX_MISORDER behind the highest; a duplicate is not counted.
            if (WasReceived(sequenceNumber))
            {
                return;
            }

            MarkReceived(sequenceNumber);
        }

        Count(transit, updatesJitter);
    }

    /// <summary>
    /// Starts the interarrival jitter afresh: the estimate returns to zero and the next jitter sample is the transit
    /// reference, as when the sender's media clock rate changes (transits in different clocks are not comparable). The
    /// sequence and loss statistics are unchanged.
    /// </summary>
    public void ResetJitter()
    {
        hasTransit = false;
        jitter = 0;
    }

    /// <summary>RFC 3550 appendix A.1 <c>init_seq</c>: the statistics start afresh at <paramref name="sequenceNumber"/>.</summary>
    private void InitSequence(ushort sequenceNumber)
    {
        baseSequenceNumber = sequenceNumber;
        maxSequenceNumber = sequenceNumber;
        badSequence = NoBadSequence;
        sequenceCycles = 0;
        packetsReceived = 0;
        expectedAtLastReport = 0;
        receivedAtLastReport = 0;
        Array.Clear(received);
        MarkReceived(sequenceNumber);
    }

    private bool WasReceived(ushort sequenceNumber)
    {
        int at = sequenceNumber % HistorySpan;
        return (received[at >> 6] & (1UL << at)) != 0;
    }

    private void MarkReceived(ushort sequenceNumber)
    {
        int at = sequenceNumber % HistorySpan;
        received[at >> 6] |= 1UL << at;
    }

    // A number of the current sequence space, behind the highest and recent enough to be remembered, that was not received.
    private bool IsMissing(ushort sequenceNumber)
    {
        int age = (ushort)(maxSequenceNumber - sequenceNumber);
        return age < HistorySpan && age < sequenceCycles + maxSequenceNumber - baseSequenceNumber && !WasReceived(sequenceNumber);
    }

    /// <summary>Counts a valid packet and, for a jitter sample, updates the interarrival jitter (RFC 3550 section 6.4.1).</summary>
    private void Count(long transit, bool updatesJitter)
    {
        packetsReceived++;
        if (!updatesJitter)
        {
            return;
        }

        if (hasTransit)
        {
            long difference = Math.Abs(transit - previousTransit);
            jitter += (difference - jitter) / 16.0;
        }

        previousTransit = transit;
        hasTransit = true;
    }

    private uint GetLastSenderReport(uint reportRemoteSsrc)
    {
        return hasLastSenderReport && lastSenderReportSsrc == reportRemoteSsrc
            ? lastSenderReport
            : 0;
    }

    private uint CalculateDelaySinceLastSenderReport(uint reportRemoteSsrc, DateTimeOffset now)
    {
        if (!hasLastSenderReport || lastSenderReportSsrc != reportRemoteSsrc || lastSenderReport == 0)
        {
            return 0;
        }

        TimeSpan delay = now - lastSenderReportReceivedAt;
        if (delay <= TimeSpan.Zero)
        {
            return 0;
        }

        double units = delay.TotalSeconds * NtpFractionUnitsPerSecond;
        return units >= uint.MaxValue ? uint.MaxValue : (uint)units;
    }

    private static uint CompactNtp(ulong ntpTimestamp)
    {
        return (uint)((ntpTimestamp >> 16) & 0xFFFFFFFF);
    }

    private void EmitJitter(uint reporterSsrc, uint remoteSsrc, uint interarrivalJitter)
    {
        if (!hasTelemetry)
        {
            return;
        }

        _ = telemetry.RtcpJitter.Emit(new RtcpJitterSample
        {
            ReporterSsrc = reporterSsrc,
            RemoteSsrc = remoteSsrc,
            InterarrivalJitter = interarrivalJitter
        });
    }
}
