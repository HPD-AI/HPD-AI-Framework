#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtp;

namespace HPD.Media.RtpTransport;

/// <summary>The fixed fields and section offsets of one RTP packet.</summary>
internal readonly struct RtpWireView
{
    public byte PayloadType { get; init; }

    public bool Marker { get; init; }

    public ushort SequenceNumber { get; init; }

    public uint Timestamp { get; init; }

    public uint Ssrc { get; init; }

    public bool Padding { get; init; }

    public byte CsrcCount { get; init; }

    public ushort ExtensionProfile { get; init; }

    /// <summary>Gets the offset of the extension block (after its four-byte header), or 0 when there is none.</summary>
    public int ExtensionOffset { get; init; }

    public int ExtensionLength { get; init; }

    public int PayloadOffset { get; init; }

    public int PayloadLength { get; init; }

    public RtpHeader ToHeader() => new()
    {
        PayloadType = PayloadType,
        Marker = Marker,
        SequenceNumber = SequenceNumber,
        Timestamp = Timestamp,
        Ssrc = Ssrc,
        Padding = Padding,
        ExtensionProfile = ExtensionProfile,
        CsrcCount = CsrcCount
    };
}

/// <summary>
/// Parses RTP packets for the receive path. Unlike <see cref="RtpPacketReader"/> it validates only the structure of the
/// packet, never the content of the extension block: a block with an unknown or reserved element still belongs to a valid
/// packet, and the reader of the block ignores what it does not know (RFC 8285 section 4.1.2, RFC 8834 section 4.1).
/// </summary>
internal static class RtpWire
{
    public const int FixedHeaderLength = 12;

    public static bool TryParse(ReadOnlySpan<byte> packet, out RtpWireView view)
    {
        view = default;
        if (packet.Length < FixedHeaderLength || (packet[0] >> 6) != 2)
        {
            return false;
        }

        byte first = packet[0];
        bool padding = (first & 0x20) != 0;
        bool extension = (first & 0x10) != 0;
        byte csrcCount = (byte)(first & 0x0F);
        int cursor = FixedHeaderLength + (csrcCount * 4);
        if (packet.Length < cursor)
        {
            return false;
        }

        ushort profile = 0;
        int extensionOffset = 0;
        int extensionLength = 0;
        if (extension)
        {
            if (packet.Length < cursor + 4)
            {
                return false;
            }

            profile = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor, 2));
            extensionLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor + 2, 2)) * 4;
            cursor += 4;
            if (packet.Length < cursor + extensionLength)
            {
                return false;
            }

            extensionOffset = cursor;
            cursor += extensionLength;
        }

        int payloadEnd = packet.Length;
        if (padding)
        {
            int paddingBytes = packet[^1];
            if (paddingBytes == 0 || paddingBytes > payloadEnd - cursor)
            {
                return false;
            }

            payloadEnd -= paddingBytes;
        }

        view = new RtpWireView
        {
            PayloadType = (byte)(packet[1] & 0x7F),
            Marker = (packet[1] & 0x80) != 0,
            SequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2)),
            Timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4)),
            Ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4)),
            Padding = padding,
            CsrcCount = csrcCount,
            ExtensionProfile = profile,
            ExtensionOffset = extensionOffset,
            ExtensionLength = extensionLength,
            PayloadOffset = cursor,
            PayloadLength = payloadEnd - cursor
        };
        return true;
    }

    /// <summary>Reads the audio level from the packet's extension block, when <paramref name="audioLevelId"/> names it.</summary>
    public static RtpAudioLevel ReadAudioLevel(ReadOnlySpan<byte> packet, in RtpWireView view, int audioLevelId)
    {
        if (audioLevelId > 0 &&
            view.ExtensionLength > 0 &&
            RtpHeaderExtensionReader.TryFind(view.ExtensionProfile, packet.Slice(view.ExtensionOffset, view.ExtensionLength), audioLevelId, out ReadOnlySpan<byte> data) &&
            data.Length >= 1)
        {
            return RtpAudioLevel.FromExtensionByte(data[0]);
        }

        return RtpAudioLevel.None;
    }
}
