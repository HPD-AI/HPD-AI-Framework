#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// Reads VP8 RTP payloads (RFC 7741). It rejects only truncation: a descriptor or VP8 payload header that the payload does
/// not hold, an empty VP8 payload, or a keyframe without its start code.
/// </summary>
public sealed class Vp8RtpDepacketizer : IRtpVideoDepacketizer
{
    private const int KeyFrameHeaderLength = 10;
    private const int InterFrameHeaderLength = 3;

    // RFC 6386 section 9.1.
    private static ReadOnlySpan<byte> KeyFrameStartCode => [0x9D, 0x01, 0x2A];

    /// <inheritdoc />
    public bool TryParse(ReadOnlySpan<byte> payload, bool marker, out RtpVideoPacketInfo info)
    {
        info = default;
        if (!Vp8RtpDescriptor.TryParse(payload, out Vp8RtpDescriptor descriptor, out int length) || length == payload.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> data = payload[length..];
        bool frameStart = descriptor.StartOfPartition && descriptor.PartitionId == 0;
        bool keyFrame = frameStart && (data[0] & 0x01) == 0;
        int width = 0;
        int height = 0;
        if (keyFrame)
        {
            if (data.Length < KeyFrameHeaderLength || !data.Slice(3, 3).SequenceEqual(KeyFrameStartCode))
            {
                return false;
            }

            // Fourteen bits each, little-endian; the two high bits are a scale the payload format does not apply.
            width = (data[6] | (data[7] << 8)) & 0x3FFF;
            height = (data[8] | (data[9] << 8)) & 0x3FFF;
        }
        else if (frameStart && data.Length < InterFrameHeaderLength)
        {
            return false;
        }

        info = new RtpVideoPacketInfo(payload, length, VideoEncoding.Vp8, data.Length)
        {
            Marker = marker,
            FrameStartCandidate = frameStart,
            IsKeyFrameStart = keyFrame,
            Width = width,
            Height = height,
            Vp8 = descriptor,
        };
        return true;
    }
}
