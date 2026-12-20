#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp;

namespace HPD.Media.Rtp.Repair;

/// <summary>
/// Classifies RTP repair operations without exceptions for normal packet flow.
/// </summary>
public enum RtpRepairStatus
{
    /// <summary>The repair operation succeeded.</summary>
    Success = 0,

    /// <summary>The supplied packet or payload is malformed.</summary>
    InvalidPacket = 1,

    /// <summary>The destination buffer is too small.</summary>
    DestinationTooSmall = 2,

    /// <summary>The packet does not match the configured RTX payload type or SSRC.</summary>
    MappingMismatch = 3,

    /// <summary>
    /// The RTX packet carries no payload once its RTP padding is removed: padding or a probe on the RTX stream (RFC 4588 section 4),
    /// which holds no original packet. It is not an error.
    /// </summary>
    PaddingOnly = 4
}

/// <summary>
/// Describes how an RTX stream maps back to its protected media stream.
/// </summary>
public readonly struct RtpRtxRepairMapping
{
    /// <summary>Gets the media stream SSRC.</summary>
    public required uint MediaSsrc { get; init; }

    /// <summary>Gets the RTX stream SSRC.</summary>
    public required uint RtxSsrc { get; init; }

    /// <summary>Gets the media payload type restored after repair.</summary>
    public required byte MediaPayloadType { get; init; }

    /// <summary>Gets the RTX payload type received on the retransmission stream.</summary>
    public required byte RtxPayloadType { get; init; }
}

/// <summary>
/// Represents one RTP repair request derived from RTCP feedback.
/// </summary>
public readonly struct RtpRepairRequest
{
    /// <summary>Gets the media SSRC whose packet is requested.</summary>
    public required uint MediaSsrc { get; init; }

    /// <summary>Gets the missing media RTP sequence number.</summary>
    public required ushort SequenceNumber { get; init; }
}

/// <summary>
/// Receives RTP repair requests without requiring collection allocation.
/// </summary>
public interface IRtpRepairRequestSink
{
    /// <summary>Attempts to accept one RTP repair request.</summary>
    bool TryWrite(in RtpRepairRequest request);
}

/// <summary>
/// Expands RTCP NACK entries into individual RTP repair requests.
/// </summary>
public static class RtpRepairRequestReader
{
    /// <summary>
    /// Writes one repair request for each sequence number represented by a Generic NACK packet.
    /// </summary>
    public static bool TryWriteRequests(in RtcpNackPacket nack, IRtpRepairRequestSink sink)
    {
        foreach (RtcpNackEntry entry in nack.Entries.Span)
        {
            if (!sink.TryWrite(new RtpRepairRequest
                {
                    MediaSsrc = nack.MediaSsrc,
                    SequenceNumber = entry.PacketId
                }))
            {
                return false;
            }

            for (int bit = 0; bit < 16; bit++)
            {
                if (((entry.LostPacketBitmask >> bit) & 1) == 0)
                {
                    continue;
                }

                if (!sink.TryWrite(new RtpRepairRequest
                    {
                        MediaSsrc = nack.MediaSsrc,
                        SequenceNumber = (ushort)(entry.PacketId + bit + 1)
                    }))
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>
/// Coalesces RTP repair requests into RTCP Generic NACK feedback entries.
/// </summary>
public static class RtpRepairRequestWriter
{
    /// <summary>
    /// Writes sequence-sorted repair requests into caller-provided Generic NACK entry storage.
    /// </summary>
    public static RtpRepairStatus TryWriteNackEntries(
        uint mediaSsrc,
        ReadOnlySpan<RtpRepairRequest> requests,
        Span<RtcpNackEntry> destination,
        out int entriesWritten)
    {
        entriesWritten = 0;
        if (requests.IsEmpty)
        {
            return RtpRepairStatus.Success;
        }

        RtpRepairStatus validationStatus = TryMeasureNackEntries(mediaSsrc, requests, out int requiredEntries);
        if (validationStatus != RtpRepairStatus.Success)
        {
            return validationStatus;
        }

        if (destination.Length < requiredEntries)
        {
            return RtpRepairStatus.DestinationTooSmall;
        }

        ushort packetId = requests[0].SequenceNumber;
        ushort bitmask = 0;
        for (int i = 1; i < requests.Length; i++)
        {
            RtpRepairRequest request = requests[i];
            if (request.MediaSsrc != mediaSsrc)
            {
                entriesWritten = 0;
                return RtpRepairStatus.MappingMismatch;
            }

            int delta = (ushort)(request.SequenceNumber - packetId);
            if (delta == 0 || (delta <= 16 && ((bitmask >> (delta - 1)) & 1) != 0))
            {
                continue;
            }

            if (delta is >= 1 and <= 16)
            {
                bitmask |= (ushort)(1 << (delta - 1));
                continue;
            }

            AppendEntry(packetId, bitmask, destination, ref entriesWritten);

            packetId = request.SequenceNumber;
            bitmask = 0;
        }

        AppendEntry(packetId, bitmask, destination, ref entriesWritten);
        return RtpRepairStatus.Success;
    }

    private static RtpRepairStatus TryMeasureNackEntries(
        uint mediaSsrc,
        ReadOnlySpan<RtpRepairRequest> requests,
        out int requiredEntries)
    {
        requiredEntries = 0;
        if (requests[0].MediaSsrc != mediaSsrc)
        {
            return RtpRepairStatus.MappingMismatch;
        }

        ushort packetId = requests[0].SequenceNumber;
        ushort bitmask = 0;
        for (int i = 1; i < requests.Length; i++)
        {
            RtpRepairRequest request = requests[i];
            if (request.MediaSsrc != mediaSsrc)
            {
                requiredEntries = 0;
                return RtpRepairStatus.MappingMismatch;
            }

            int delta = (ushort)(request.SequenceNumber - packetId);
            if (delta == 0 || (delta <= 16 && ((bitmask >> (delta - 1)) & 1) != 0))
            {
                continue;
            }

            if (delta is >= 1 and <= 16)
            {
                bitmask |= (ushort)(1 << (delta - 1));
                continue;
            }

            if (delta >= 0x8000)
            {
                requiredEntries = 0;
                return RtpRepairStatus.InvalidPacket;
            }

            requiredEntries++;
            packetId = request.SequenceNumber;
            bitmask = 0;
        }

        requiredEntries++;
        return RtpRepairStatus.Success;
    }

    private static void AppendEntry(
        ushort packetId,
        ushort bitmask,
        Span<RtcpNackEntry> destination,
        ref int entriesWritten)
    {
        destination[entriesWritten++] = new RtcpNackEntry
        {
            PacketId = packetId,
            LostPacketBitmask = bitmask
        };
    }
}

/// <summary>
/// Reads and writes RFC 4588 RTX payloads.
/// </summary>
public static class RtpRtxPayload
{
    /// <summary>
    /// Attempts to read the original RTP sequence number and original payload from an RTX payload.
    /// </summary>
    public static RtpRepairStatus TryRead(
        ReadOnlySpan<byte> rtxPayload,
        out ushort originalSequenceNumber,
        out ReadOnlySpan<byte> originalPayload)
    {
        originalSequenceNumber = 0;
        originalPayload = default;
        if (rtxPayload.Length < 2)
        {
            return RtpRepairStatus.InvalidPacket;
        }

        originalSequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(rtxPayload[..2]);
        originalPayload = rtxPayload[2..];
        return RtpRepairStatus.Success;
    }

    /// <summary>
    /// Attempts to write an RTX payload into caller-provided storage.
    /// </summary>
    public static RtpRepairStatus TryWrite(
        ushort originalSequenceNumber,
        ReadOnlySpan<byte> originalPayload,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (destination.Length < 2 || originalPayload.Length > destination.Length - 2)
        {
            return RtpRepairStatus.DestinationTooSmall;
        }

        int requiredLength = 2 + originalPayload.Length;
        BinaryPrimitives.WriteUInt16BigEndian(destination[..2], originalSequenceNumber);
        originalPayload.CopyTo(destination[2..requiredLength]);
        bytesWritten = requiredLength;
        return RtpRepairStatus.Success;
    }
}

/// <summary>
/// Reads the layout of an RTP packet on its wire bytes (RFC 3550 section 5.1): the sizes the RTX forms need, without allocating.
/// </summary>
internal readonly struct RtpWireLayout
{
    private const ushort OneByteProfile = RtpHeaderExtensionEnumerator.OneByteHeaderProfile;

    /// <summary>Gets the length of the fixed header and the CSRC list.</summary>
    public int CsrcEnd { get; init; }

    /// <summary>Gets the length of the whole header: fixed header, CSRC list and extension block.</summary>
    public int HeaderLength { get; init; }

    /// <summary>Gets the length of the payload, after the header and before the padding.</summary>
    public int PayloadLength { get; init; }

    /// <summary>Gets the number of padding bytes at the end, or 0.</summary>
    public int PaddingLength { get; init; }

    /// <summary>
    /// Reads the layout of <paramref name="packet"/>.
    /// </summary>
    /// <param name="packet">The packet's wire bytes.</param>
    /// <param name="layout">The layout.</param>
    /// <returns>False when the packet is malformed: a bad version, a CSRC list or extension block that does not fit, a padding count of 0 or beyond the payload, or a one-byte extension block that is not well formed (RFC 8285 section 4.2).</returns>
    public static bool TryRead(ReadOnlySpan<byte> packet, out RtpWireLayout layout)
    {
        layout = default;
        if (packet.Length < 12 || (packet[0] >> 6) != 2)
        {
            return false;
        }

        bool padded = (packet[0] & 0x20) != 0;
        bool extension = (packet[0] & 0x10) != 0;
        int csrcEnd = 12 + ((packet[0] & 0x0F) * 4);
        if (packet.Length < csrcEnd)
        {
            return false;
        }

        int cursor = csrcEnd;
        if (extension)
        {
            if (packet.Length < cursor + 4)
            {
                return false;
            }

            ushort profile = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor, 2));
            int extensionLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor + 2, 2)) * 4;
            if (packet.Length < cursor + 4 + extensionLength)
            {
                return false;
            }

            if (profile == OneByteProfile && !IsValidOneByteBlock(packet.Slice(cursor + 4, extensionLength)))
            {
                return false;
            }

            cursor += 4 + extensionLength;
        }

        int end = packet.Length;
        int padding = 0;
        if (padded)
        {
            padding = packet[^1];
            if (padding == 0 || padding > end - cursor)
            {
                return false;
            }

            end -= padding;
        }

        layout = new RtpWireLayout { CsrcEnd = csrcEnd, HeaderLength = cursor, PayloadLength = end - cursor, PaddingLength = padding };
        return true;
    }

    private static bool IsValidOneByteBlock(ReadOnlySpan<byte> block)
    {
        while (!block.IsEmpty)
        {
            byte descriptor = block[0];
            block = block[1..];
            if (descriptor == 0)
            {
                continue;
            }

            if ((descriptor >> 4) == 15)
            {
                return false;
            }

            int length = (descriptor & 0x0F) + 1;
            if (block.Length < length)
            {
                return false;
            }

            block = block[length..];
        }

        return true;
    }
}

/// <summary>
/// Creates RTX packets (RFC 4588 section 4) from original media RTP packets, on wire bytes.
/// </summary>
/// <remarks>
/// <para>
/// The RTX packet keeps the original's marker bit, CSRC list, timestamp and header extension block, takes the RTX payload type, the RTX
/// SSRC and the RTX stream's own sequence number, and carries the original sequence number (OSN) in the first two bytes of its payload.
/// Padding of the original is removed first and is not copied (RFC 4588 section 4: "that padding MUST be removed before constructing
/// the retransmission packet"); the RTX packet carries none.
/// </para>
/// </remarks>
public static class RtpRtxPacketizer
{
    private const byte MaximumRtpPayloadType = 127;

    /// <summary>
    /// Writes the RTX packet of one original packet into <paramref name="destination"/>. The original may carry CSRCs, a header
    /// extension and RTP padding.
    /// </summary>
    /// <param name="original">The original packet's wire bytes.</param>
    /// <param name="mapping">The SSRCs and payload types of the original and RTX streams.</param>
    /// <param name="rtxSequenceNumber">The sequence number of the RTX packet: one above the previous packet of the RTX stream.</param>
    /// <param name="destination">Where the RTX packet is written; it must not overlap <paramref name="original"/>.</param>
    /// <param name="bytesWritten">The bytes written.</param>
    /// <returns><see cref="RtpRepairStatus.Success"/>, or why not: <see cref="RtpRepairStatus.InvalidPacket"/> for a malformed original or mapping, <see cref="RtpRepairStatus.MappingMismatch"/> when the original's SSRC or payload type is not the mapping's, <see cref="RtpRepairStatus.DestinationTooSmall"/>.</returns>
    public static RtpRepairStatus TryPacketize(
        ReadOnlySpan<byte> original,
        in RtpRtxRepairMapping mapping,
        ushort rtxSequenceNumber,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        if (mapping.MediaPayloadType > MaximumRtpPayloadType || mapping.RtxPayloadType > MaximumRtpPayloadType)
        {
            return RtpRepairStatus.InvalidPacket;
        }

        if (!RtpWireLayout.TryRead(original, out RtpWireLayout layout))
        {
            return RtpRepairStatus.InvalidPacket;
        }

        if ((original[1] & 0x7F) != mapping.MediaPayloadType || BinaryPrimitives.ReadUInt32BigEndian(original.Slice(8, 4)) != mapping.MediaSsrc)
        {
            return RtpRepairStatus.MappingMismatch;
        }

        int total = layout.HeaderLength + 2 + layout.PayloadLength;
        if (destination.Length < total)
        {
            return RtpRepairStatus.DestinationTooSmall;
        }

        // The header as the original had it: marker, CSRCs and extension block copied "as is" (RFC 4588 section 4), padding bit cleared.
        original[..layout.HeaderLength].CopyTo(destination);
        destination[0] = (byte)(destination[0] & ~0x20);
        destination[1] = (byte)((original[1] & 0x80) | mapping.RtxPayloadType);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(2, 2), rtxSequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), mapping.RtxSsrc);
        _ = RtpRtxPayload.TryWrite(
            BinaryPrimitives.ReadUInt16BigEndian(original.Slice(2, 2)),
            original.Slice(layout.HeaderLength, layout.PayloadLength),
            destination[layout.HeaderLength..],
            out int payloadBytes);
        bytesWritten = layout.HeaderLength + payloadBytes;
        return RtpRepairStatus.Success;
    }
}

/// <summary>
/// Repairs RFC 4588 RTX packets back into media RTP packets, on wire bytes.
/// </summary>
/// <remarks>
/// <para>
/// The repaired packet takes the media SSRC and payload type, the sequence number from the OSN, and keeps the RTX packet's marker bit,
/// timestamp (the original's, RFC 4588 section 4), CSRCs and header extension. RTP padding of the RTX packet is removed.
/// </para>
/// <para>
/// A packet whose payload is empty once the padding is removed is a padding-only packet: RFC 4588 section 4 allows an RTX packet to be
/// padded as any RTP packet is, and probes and padding use the RTX stream. It carries no original, so it is not an error
/// (<see cref="RtpRepairStatus.PaddingOnly"/>). A payload of one byte cannot hold the OSN and is malformed.
/// </para>
/// </remarks>
public static class RtpRtxRepairer
{
    private const byte MaximumRtpPayloadType = 127;

    /// <summary>
    /// Restores one RTX packet to its media form in <paramref name="destination"/>.
    /// </summary>
    /// <param name="rtx">The RTX packet's wire bytes.</param>
    /// <param name="mapping">The SSRCs and payload types of the original and RTX streams.</param>
    /// <param name="destination">Where the media packet is written; it must not overlap <paramref name="rtx"/>.</param>
    /// <param name="bytesWritten">The bytes written.</param>
    /// <returns>The status: <see cref="RtpRepairStatus.PaddingOnly"/> for a padding-only packet, <see cref="RtpRepairStatus.MappingMismatch"/> when the packet is not on the mapping's SSRC and payload type.</returns>
    public static RtpRepairStatus TryRepair(
        ReadOnlySpan<byte> rtx,
        in RtpRtxRepairMapping mapping,
        Span<byte> destination,
        out int bytesWritten)
    {
        bytesWritten = 0;
        RtpRepairStatus status = Check(rtx, mapping, out RtpWireLayout layout, out ushort osn);
        if (status != RtpRepairStatus.Success)
        {
            return status;
        }

        int total = layout.HeaderLength + layout.PayloadLength - 2;
        if (destination.Length < total)
        {
            return RtpRepairStatus.DestinationTooSmall;
        }

        rtx[..layout.HeaderLength].CopyTo(destination);
        rtx.Slice(layout.HeaderLength + 2, layout.PayloadLength - 2).CopyTo(destination[layout.HeaderLength..]);
        Restore(destination, mapping, osn);
        bytesWritten = total;
        return RtpRepairStatus.Success;
    }

    /// <summary>
    /// Restores one RTX packet to its media form where it is, without a second buffer: the header moves forward over the two OSN bytes.
    /// </summary>
    /// <param name="packet">The RTX packet's wire bytes. On success the media packet is <c>packet.Slice(offset, length)</c>; the bytes before <paramref name="offset"/> are undefined.</param>
    /// <param name="mapping">The SSRCs and payload types of the original and RTX streams.</param>
    /// <param name="offset">Where the media packet starts: 2.</param>
    /// <param name="length">The media packet's length.</param>
    /// <param name="originalSequenceNumber">The OSN, which is the media packet's sequence number.</param>
    /// <returns>The status, as <see cref="TryRepair"/> gives it. On any status other than <see cref="RtpRepairStatus.Success"/> the packet is unchanged.</returns>
    public static RtpRepairStatus TryRepairInPlace(
        Span<byte> packet,
        in RtpRtxRepairMapping mapping,
        out int offset,
        out int length,
        out ushort originalSequenceNumber)
    {
        offset = 0;
        length = 0;
        RtpRepairStatus status = Check(packet, mapping, out RtpWireLayout layout, out originalSequenceNumber);
        if (status != RtpRepairStatus.Success)
        {
            return status;
        }

        // [header][OSN][payload][padding] becomes [two spare bytes][header][payload]: the header moves over the OSN; the padding is cut.
        packet[..layout.HeaderLength].CopyTo(packet[2..]);
        offset = 2;
        length = layout.HeaderLength + layout.PayloadLength - 2;
        Restore(packet.Slice(2, length), mapping, originalSequenceNumber);
        return RtpRepairStatus.Success;
    }

    private static RtpRepairStatus Check(ReadOnlySpan<byte> rtx, in RtpRtxRepairMapping mapping, out RtpWireLayout layout, out ushort osn)
    {
        osn = 0;
        layout = default;
        if (mapping.MediaPayloadType > MaximumRtpPayloadType || mapping.RtxPayloadType > MaximumRtpPayloadType)
        {
            return RtpRepairStatus.InvalidPacket;
        }

        if (!RtpWireLayout.TryRead(rtx, out layout))
        {
            return RtpRepairStatus.InvalidPacket;
        }

        if ((rtx[1] & 0x7F) != mapping.RtxPayloadType || BinaryPrimitives.ReadUInt32BigEndian(rtx.Slice(8, 4)) != mapping.RtxSsrc)
        {
            return RtpRepairStatus.MappingMismatch;
        }

        if (layout.PayloadLength == 0)
        {
            return RtpRepairStatus.PaddingOnly;
        }

        return RtpRtxPayload.TryRead(rtx.Slice(layout.HeaderLength, layout.PayloadLength), out osn, out _);
    }

    /// <summary>Rewrites the header of a repaired packet (already moved to the front of <paramref name="packet"/>, padding bit still as the RTX packet had it).</summary>
    private static void Restore(Span<byte> packet, in RtpRtxRepairMapping mapping, ushort osn)
    {
        packet[0] = (byte)(packet[0] & ~0x20);
        packet[1] = (byte)((packet[1] & 0x80) | mapping.MediaPayloadType);
        BinaryPrimitives.WriteUInt16BigEndian(packet.Slice(2, 2), osn);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(8, 4), mapping.MediaSsrc);
    }
}
