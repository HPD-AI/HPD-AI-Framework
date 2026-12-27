#nullable enable

using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video;

/// <summary>
/// How long the payload of each packet of a video frame may be.
/// </summary>
/// <remarks>
/// The limits are derived from the capacity of the whole packet (1,200 bytes is the usual one) less the RTP header and the
/// header extensions of a packet in the middle of a frame. The reductions are what the extensions of a packet in another
/// position take on top of that.
/// </remarks>
public readonly record struct RtpVideoPayloadLimits
{
    /// <summary>Gets the longest payload of a packet, payload descriptor or payload header included.</summary>
    public required int MaxPayloadLength { get; init; }

    /// <summary>Gets what the first of several packets of a frame carries less.</summary>
    public int FirstPacketReduction { get; init; }

    /// <summary>Gets what the last of several packets of a frame carries less.</summary>
    public int LastPacketReduction { get; init; }

    /// <summary>Gets what the only packet of a frame carries less.</summary>
    public int SinglePacketReduction { get; init; }

    internal bool IsValid =>
        MaxPayloadLength > 0 && FirstPacketReduction >= 0 && LastPacketReduction >= 0 && SinglePacketReduction >= 0;
}

/// <summary>
/// Splits encoded video frames into RTP payloads. One instance serves one sending stream and owns its per-stream state.
/// It is not safe for concurrent use.
/// </summary>
/// <remarks>
/// A frame that was begun is sent whole: a receiver waits for every packet of it, so a caller drops a frame before
/// <see cref="Begin"/> and never partway through.
/// </remarks>
public interface IRtpVideoPacketizer
{
    /// <summary>
    /// Starts a frame, and gives up what was left of an earlier one. The frame's data is read by <see cref="TryNext"/>, so it
    /// stays valid and unchanged until the last payload is written.
    /// </summary>
    /// <param name="frame">The encoded frame. For H.264 its data is one Annex B access unit.</param>
    /// <param name="limits">The payload lengths the packets allow.</param>
    /// <returns>
    /// <see cref="VideoCodecStatus.Success"/>; <see cref="VideoCodecStatus.UnsupportedFormat"/> for a frame of another
    /// encoding; <see cref="VideoCodecStatus.InvalidInput"/> for data that cannot be sent; or
    /// <see cref="VideoCodecStatus.UnsupportedConfiguration"/> for limits the frame cannot be split under. After a failure
    /// there is nothing to write, and the stream's state is as before.
    /// </returns>
    VideoCodecStatus Begin(in EncodedVideoFrame frame, in RtpVideoPayloadLimits limits);

    /// <summary>Writes the next payload of the frame.</summary>
    /// <param name="payload">Receives the payload; <see cref="RtpVideoPayloadLimits.MaxPayloadLength"/> bytes always suffice.</param>
    /// <param name="length">The bytes written.</param>
    /// <param name="marker">The RTP marker bit of the packet: set on the last one of the frame.</param>
    /// <returns>False when the frame has no more payloads.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="payload"/> is shorter than the next payload. Nothing is consumed.
    /// </exception>
    bool TryNext(Span<byte> payload, out int length, out bool marker);
}

/// <summary>
/// Reads what one RTP video payload says. It keeps nothing between packets, so packets may be parsed in any order and more
/// than once; frame boundaries and loss are for whoever orders the packets to decide.
/// </summary>
public interface IRtpVideoDepacketizer
{
    /// <summary>Reads one payload, without allocating.</summary>
    /// <param name="payload">The RTP payload, without padding.</param>
    /// <param name="marker">The RTP marker bit of the packet.</param>
    /// <param name="info">The packet's facts, which refer to <paramref name="payload"/>.</param>
    /// <returns>False when the payload is truncated or holds something the format does not allow.</returns>
    bool TryParse(ReadOnlySpan<byte> payload, bool marker, out RtpVideoPacketInfo info);
}
