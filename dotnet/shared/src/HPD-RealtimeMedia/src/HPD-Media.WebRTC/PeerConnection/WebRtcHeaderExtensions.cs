#nullable enable

using System.Buffers.Binary;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

/// <summary>
/// The RTP header extensions a <see cref="WebRtcPeerConnection"/> negotiates for audio (RFC 8285): the RFC 6464 audio
/// level and the RFC 8843 media identifier. Others are neither offered nor accepted.
/// </summary>
public static class WebRtcHeaderExtensions
{
    /// <summary>The URI of the client-to-mixer audio level (RFC 6464).</summary>
    public const string AudioLevelUri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";

    /// <summary>The URI of the media identifier (RFC 8843 section 15.2).</summary>
    public const string MidUri = "urn:ietf:params:rtp-hdrext:sdes:mid";

    /// <summary>The identifier this side offers the audio level on (Chrome's number).</summary>
    public const int OfferedAudioLevelId = 1;

    /// <summary>The identifier this side offers the media identifier on (Chrome's number).</summary>
    public const int OfferedMidId = 4;

    /// <summary>Gets the extensions to offer, in the identifiers above.</summary>
    internal static SdpExtMap[] Offered { get; } =
    [
        new SdpExtMap { Id = OfferedAudioLevelId, Uri = AudioLevelUri },
        new SdpExtMap { Id = OfferedMidId, Uri = MidUri }
    ];

    /// <summary>Finds the identifier a section maps <paramref name="uri"/> to, or 0.</summary>
    internal static int FindId(ReadOnlySpan<SdpExtMap> extMaps, string uri)
    {
        foreach (SdpExtMap map in extMaps)
        {
            if (map.Uri.Equals(uri, StringComparison.Ordinal) && map.Id is >= 1 and <= 255)
            {
                return map.Id;
            }
        }

        return 0;
    }
}

/// <summary>
/// Reads and writes RTP header extension elements (RFC 8285) without allocating: both the one-byte and the two-byte
/// forms on receive, the one-byte form on send.
/// </summary>
internal static class RtpHeaderExtensionCodec
{
    private const ushort OneByteProfile = 0xBEDE;
    private const ushort TwoByteProfileMask = 0xFFF0;
    private const ushort TwoByteProfile = 0x1000;
    private const int FixedHeaderLength = 12;

    /// <summary>The most bytes <see cref="TryWrite"/> adds: the 4-byte block header, a 2-byte level element, a 17-byte mid element, padding.</summary>
    public const int MaximumAddedBytes = 4 + 2 + 17 + 3;

    /// <summary>Finds the data of the extension element <paramref name="id"/> in an RTP packet.</summary>
    public static bool TryFind(ReadOnlySpan<byte> packet, int id, out ReadOnlySpan<byte> data)
    {
        data = default;
        if (id <= 0 || packet.Length < FixedHeaderLength || (packet[0] & 0x10) == 0)
        {
            return false;
        }

        int cursor = FixedHeaderLength + ((packet[0] & 0x0F) * 4);
        if (packet.Length < cursor + 4)
        {
            return false;
        }

        ushort profile = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor, 2));
        int length = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(cursor + 2, 2)) * 4;
        cursor += 4;
        if (packet.Length < cursor + length)
        {
            return false;
        }

        ReadOnlySpan<byte> block = packet.Slice(cursor, length);
        if (profile == OneByteProfile)
        {
            return TryFindOneByte(block, id, out data);
        }

        return (profile & TwoByteProfileMask) == TwoByteProfile && TryFindTwoByte(block, id, out data);
    }

    /// <summary>
    /// Copies a plaintext RTP packet into <paramref name="destination"/> with the audio level and media identifier
    /// elements added in the one-byte form. A packet that already carries extensions is copied unchanged.
    /// </summary>
    /// <param name="packet">The RTP packet.</param>
    /// <param name="audioLevelId">The negotiated audio level identifier (1-14), or 0 to leave it out.</param>
    /// <param name="audioLevel">The level; left out when it has no value.</param>
    /// <param name="midId">The negotiated media identifier extension (1-14), or 0 to leave it out.</param>
    /// <param name="mid">The media identifier in ASCII, 1-16 bytes.</param>
    /// <param name="destination">Where the packet is written.</param>
    /// <param name="written">The bytes written.</param>
    public static bool TryWrite(
        ReadOnlySpan<byte> packet,
        int audioLevelId,
        RtpAudioLevel audioLevel,
        int midId,
        ReadOnlySpan<byte> mid,
        Span<byte> destination,
        out int written)
    {
        written = 0;
        if (packet.Length < FixedHeaderLength)
        {
            return false;
        }

        int headerLength = FixedHeaderLength + ((packet[0] & 0x0F) * 4);
        if (packet.Length < headerLength)
        {
            return false;
        }

        bool level = audioLevelId is >= 1 and <= 14 && audioLevel.HasValue;
        bool withMid = midId is >= 1 and <= 14 && mid.Length is >= 1 and <= 16;
        if ((packet[0] & 0x10) != 0 || (!level && !withMid))
        {
            if (destination.Length < packet.Length)
            {
                return false;
            }

            packet.CopyTo(destination);
            written = packet.Length;
            return true;
        }

        int elements = (level ? 2 : 0) + (withMid ? 1 + mid.Length : 0);
        int padded = (elements + 3) & ~3;
        int total = packet.Length + 4 + padded;
        if (destination.Length < total)
        {
            return false;
        }

        packet[..headerLength].CopyTo(destination);
        destination[0] |= 0x10;
        int cursor = headerLength;
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cursor, 2), OneByteProfile);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(cursor + 2, 2), (ushort)(padded / 4));
        cursor += 4;
        if (level)
        {
            destination[cursor++] = (byte)(audioLevelId << 4);
            destination[cursor++] = audioLevel.ToExtensionByte();
        }

        if (withMid)
        {
            destination[cursor++] = (byte)((midId << 4) | (mid.Length - 1));
            mid.CopyTo(destination[cursor..]);
            cursor += mid.Length;
        }

        while ((cursor - headerLength - 4) < padded)
        {
            destination[cursor++] = 0;
        }

        packet[headerLength..].CopyTo(destination[cursor..]);
        written = total;
        return true;
    }

    private static bool TryFindOneByte(ReadOnlySpan<byte> block, int id, out ReadOnlySpan<byte> data)
    {
        data = default;
        while (!block.IsEmpty)
        {
            byte descriptor = block[0];
            block = block[1..];
            if (descriptor == 0)
            {
                continue;
            }

            int elementId = descriptor >> 4;
            if (elementId == 15)
            {
                return false;
            }

            int length = (descriptor & 0x0F) + 1;
            if (block.Length < length)
            {
                return false;
            }

            if (elementId == id)
            {
                data = block[..length];
                return true;
            }

            block = block[length..];
        }

        return false;
    }

    private static bool TryFindTwoByte(ReadOnlySpan<byte> block, int id, out ReadOnlySpan<byte> data)
    {
        data = default;
        while (!block.IsEmpty)
        {
            byte elementId = block[0];
            if (elementId == 0)
            {
                block = block[1..];
                continue;
            }

            if (block.Length < 2)
            {
                return false;
            }

            int length = block[1];
            block = block[2..];
            if (block.Length < length)
            {
                return false;
            }

            if (elementId == id)
            {
                data = block[..length];
                return true;
            }

            block = block[length..];
        }

        return false;
    }
}
