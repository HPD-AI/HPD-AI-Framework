#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.Rtcp;

/// <summary>
/// One sub-block of a DLRR report block (RFC 3611 section 4.5): the answer to the receiver reference time report of one
/// receiver.
/// </summary>
public readonly struct RtcpDlrrSubBlock
{
    /// <summary>Gets the SSRC of the receiver whose reference time report this answers.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the last RR timestamp (LRR): the middle 32 bits of the NTP timestamp of the receiver's latest RRTR block, or 0 when none was received.</summary>
    public required uint LastReceiverReport { get; init; }

    /// <summary>Gets the delay since the last RR (DLRR) in 1/65536 s between receiving that RRTR block and sending this block, or 0 when none was received.</summary>
    public required uint DelaySinceLastReceiverReport { get; init; }
}

/// <summary>
/// An RTCP extended report (RFC 3611 section 2, packet type 207) holding the two block types HPD uses for the round trip
/// of a receive-only leg: the receiver reference time report (RRTR, section 4.4) and the DLRR (section 4.5).
/// </summary>
public readonly struct RtcpExtendedReport
{
    /// <summary>Gets the SSRC of the originator of this XR packet.</summary>
    public required uint SenderSsrc { get; init; }

    /// <summary>Gets a value indicating whether the packet carries an RRTR block.</summary>
    public bool HasReceiverReferenceTime { get; init; }

    /// <summary>Gets the 64-bit NTP timestamp of the RRTR block (the wall-clock time the block was sent), when <see cref="HasReceiverReferenceTime"/>.</summary>
    public ulong ReceiverReferenceNtpTimestamp { get; init; }

    /// <summary>Gets the sub-blocks of the DLRR block, one per receiver; empty when the packet carries no DLRR block.</summary>
    public ReadOnlyMemory<RtcpDlrrSubBlock> DelaySinceLastReceiverReports { get; init; }
}

/// <summary>Parses RFC 3611 extended report packets.</summary>
public static class RtcpExtendedReportReader
{
    private const int HeaderLength = 8;
    private const int BlockHeaderLength = 4;
    private const int ReceiverReferenceBlockLength = 12;
    private const int DlrrSubBlockLength = 12;
    private const byte ReceiverReferenceTimeBlockType = 4;
    private const byte DlrrBlockType = 5;

    /// <summary>
    /// Attempts to parse one XR packet (RFC 3611 section 2). Blocks of other types are skipped by their length (section 3). When a
    /// packet holds several RRTR blocks the first counts; the sub-blocks of every DLRR block are listed in order.
    /// </summary>
    /// <param name="packet">The whole XR packet, header included.</param>
    /// <param name="dlrrBuffer">Storage for the DLRR sub-blocks.</param>
    /// <param name="report">The parsed report; its sub-blocks live in <paramref name="dlrrBuffer"/>.</param>
    /// <returns>
    /// <see cref="RtcpPacketStatus.Success"/>; <see cref="RtcpPacketStatus.InvalidPacket"/> for a bad header, length, block length or
    /// padding; <see cref="RtcpPacketStatus.UnsupportedPacketType"/> when the type is not 207; <see cref="RtcpPacketStatus.DestinationTooSmall"/>
    /// when the buffer cannot hold the sub-blocks.
    /// </returns>
    public static RtcpPacketStatus TryParse(ReadOnlySpan<byte> packet, Memory<RtcpDlrrSubBlock> dlrrBuffer, out RtcpExtendedReport report)
    {
        report = default;
        if (packet.Length < HeaderLength || (packet[0] >> 6) != 2)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (packet[1] != (byte)RtcpPacketType.ExtendedReport)
        {
            return RtcpPacketStatus.UnsupportedPacketType;
        }

        if ((BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2)) + 1) * 4 != packet.Length)
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        int end = packet.Length;
        if ((packet[0] & 0x20) != 0)
        {
            int padding = packet[^1];
            if (padding == 0 || padding > packet.Length - HeaderLength)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            end -= padding;
        }

        uint senderSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        bool hasReference = false;
        ulong reference = 0;
        int dlrrCount = 0;
        Span<RtcpDlrrSubBlock> sub = dlrrBuffer.Span;
        int cursor = HeaderLength;
        while (cursor < end)
        {
            if (end - cursor < BlockHeaderLength)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            byte blockType = packet[cursor];
            int blockLength = (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor + 2, 2)) + 1) * 4;
            if (blockLength > end - cursor)
            {
                return RtcpPacketStatus.InvalidPacket;
            }

            if (blockType == ReceiverReferenceTimeBlockType)
            {
                // RFC 3611 section 4.4: the block length is the constant 2 words after the header word.
                if (blockLength != ReceiverReferenceBlockLength)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }

                if (!hasReference)
                {
                    hasReference = true;
                    reference = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(cursor + BlockHeaderLength, 8));
                }
            }
            else if (blockType == DlrrBlockType)
            {
                // Section 4.5: whole 3-word sub-blocks follow the header word.
                int body = blockLength - BlockHeaderLength;
                if (body % DlrrSubBlockLength != 0)
                {
                    return RtcpPacketStatus.InvalidPacket;
                }

                for (int offset = 0; offset < body; offset += DlrrSubBlockLength)
                {
                    if (dlrrCount >= sub.Length)
                    {
                        return RtcpPacketStatus.DestinationTooSmall;
                    }

                    int at = cursor + BlockHeaderLength + offset;
                    sub[dlrrCount++] = new RtcpDlrrSubBlock
                    {
                        Ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(at, 4)),
                        LastReceiverReport = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(at + 4, 4)),
                        DelaySinceLastReceiverReport = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(at + 8, 4))
                    };
                }
            }

            cursor += blockLength;
        }

        report = new RtcpExtendedReport
        {
            SenderSsrc = senderSsrc,
            HasReceiverReferenceTime = hasReference,
            ReceiverReferenceNtpTimestamp = reference,
            DelaySinceLastReceiverReports = dlrrBuffer[..dlrrCount]
        };
        return RtcpPacketStatus.Success;
    }
}

/// <summary>Writes RFC 3611 extended report packets.</summary>
public static class RtcpExtendedReportWriter
{
    private const int HeaderLength = 8;
    private const int BlockHeaderLength = 4;
    private const int ReceiverReferenceBlockLength = 12;
    private const int DlrrSubBlockLength = 12;
    private const int MaximumPacketLength = (ushort.MaxValue + 1) * 4;

    /// <summary>Gets the bytes <see cref="TryWrite"/> writes for a report.</summary>
    /// <param name="hasReceiverReferenceTime">Whether an RRTR block is written.</param>
    /// <param name="dlrrSubBlocks">The number of DLRR sub-blocks; 0 writes no DLRR block.</param>
    public static int LengthOf(bool hasReceiverReferenceTime, int dlrrSubBlocks) =>
        HeaderLength + (hasReceiverReferenceTime ? ReceiverReferenceBlockLength : 0) + (dlrrSubBlocks > 0 ? BlockHeaderLength + (dlrrSubBlocks * DlrrSubBlockLength) : 0);

    /// <summary>
    /// Attempts to write an XR packet: the RRTR block first when present, then one DLRR block with a sub-block for each entry
    /// (RFC 3611 sections 4.4 and 4.5). The reserved fields are zero (section 3).
    /// </summary>
    /// <param name="report">The report.</param>
    /// <param name="destination">Where the packet is written.</param>
    /// <param name="bytesWritten">The packet's length.</param>
    /// <returns>
    /// <see cref="RtcpPacketStatus.Success"/>; <see cref="RtcpPacketStatus.InvalidPacket"/> when a length field cannot hold the blocks;
    /// <see cref="RtcpPacketStatus.DestinationTooSmall"/>.
    /// </returns>
    public static RtcpPacketStatus TryWrite(in RtcpExtendedReport report, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        ReadOnlySpan<RtcpDlrrSubBlock> sub = report.DelaySinceLastReceiverReports.Span;
        int length = LengthOf(report.HasReceiverReferenceTime, sub.Length);
        if (length > MaximumPacketLength || (sub.Length > 0 && ((sub.Length * 3) > ushort.MaxValue)))
        {
            return RtcpPacketStatus.InvalidPacket;
        }

        if (destination.Length < length)
        {
            return RtcpPacketStatus.DestinationTooSmall;
        }

        destination[0] = 0x80;
        destination[1] = (byte)RtcpPacketType.ExtendedReport;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), (ushort)((length / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), report.SenderSsrc);
        int cursor = HeaderLength;
        if (report.HasReceiverReferenceTime)
        {
            destination[cursor] = 4;
            destination[cursor + 1] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cursor + 2, 2), 2);
            BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(cursor + 4, 8), report.ReceiverReferenceNtpTimestamp);
            cursor += ReceiverReferenceBlockLength;
        }

        if (sub.Length > 0)
        {
            destination[cursor] = 5;
            destination[cursor + 1] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cursor + 2, 2), (ushort)(sub.Length * 3));
            cursor += BlockHeaderLength;
            foreach (RtcpDlrrSubBlock block in sub)
            {
                BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor, 4), block.Ssrc);
                BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor + 4, 4), block.LastReceiverReport);
                BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(cursor + 8, 4), block.DelaySinceLastReceiverReport);
                cursor += DlrrSubBlockLength;
            }
        }

        bytesWritten = length;
        return RtcpPacketStatus.Success;
    }
}
