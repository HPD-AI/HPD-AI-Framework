#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// The two halves of an RTP video payload format.
/// </summary>
/// <param name="Packetizer">The sending half, new for each stream.</param>
/// <param name="Depacketizer">The receiving half.</param>
public readonly record struct RtpVideoPayloadFormat(IRtpVideoPacketizer Packetizer, IRtpVideoDepacketizer Depacketizer);

/// <summary>
/// Creates the RTP payload format of an encoded video format.
/// </summary>
public static class RtpVideoPayloadFormats
{
    /// <summary>Creates the packetiser and depacketiser of a negotiated format.</summary>
    /// <param name="format">The format; H.264 needs its parameters, whose packetization mode both halves follow.</param>
    /// <exception cref="ArgumentException">The encoding or the packetization mode has no payload format here.</exception>
    public static RtpVideoPayloadFormat Create(in EncodedVideoFormat format)
    {
        switch (format.Encoding)
        {
            case VideoEncoding.Vp8:
                return new(new Vp8RtpPacketizer(), new Vp8RtpDepacketizer());

            case VideoEncoding.H264:
                H264Parameters parameters = format.H264 ??
                    throw new ArgumentException("An H.264 format needs its parameters.", nameof(format));
                return new(new H264RtpPacketizer(parameters.Mode), new H264RtpDepacketizer(parameters.Mode));

            default:
                throw new ArgumentException($"No RTP payload format for encoding {format.Encoding}.", nameof(format));
        }
    }
}
