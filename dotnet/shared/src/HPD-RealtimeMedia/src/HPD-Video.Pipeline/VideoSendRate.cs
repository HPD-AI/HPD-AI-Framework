#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>The bitrates of the sending side (design section 6.3).</summary>
internal static class VideoSendRate
{
    /// <summary>The least the sender asks of the allocator, which does not enforce it: video pauses before audio suffers.</summary>
    public const long MinBitrate = 30_000;

    /// <summary>
    /// The encoder's rate: the allocation less the packets' overhead and what was resent, at least half the allocation, within
    /// the encoder's range and the maximums.
    /// </summary>
    public static long Encoder(
        long allocation,
        int packetOverheadBytes,
        int maxPayloadSize,
        double frameRate,
        long retransmittedBitrate,
        long encoderMinimum,
        long encoderMaximum,
        long? encodingMaximum,
        long? peerMaximum)
    {
        // The packets per second this rate, frame rate and payload size need: at least one a frame.
        double frameBytes = allocation / 8.0 / frameRate;
        double packets = Math.Max(1, Math.Ceiling(frameBytes / (maxPayloadSize + packetOverheadBytes)));
        long overhead = (long)(packets * frameRate * packetOverheadBytes * 8);
        long rate = Math.Max(allocation - overhead - retransmittedBitrate, allocation / 2);
        rate = Math.Min(rate, Math.Min(encoderMaximum, Math.Min(encodingMaximum ?? long.MaxValue, peerMaximum ?? long.MaxValue)));
        return Math.Max(rate, Math.Min(encoderMinimum, Math.Min(encodingMaximum ?? long.MaxValue, peerMaximum ?? long.MaxValue)));
    }

    /// <summary>The maximum of an encoding that sets none, by the size that may be sent (libwebrtc; the last is HPD's).</summary>
    public static long DefaultMaximum(long pixels) => pixels switch
    {
        <= 320 * 240 => 600_000,
        <= 640 * 480 => 1_700_000,
        <= 960 * 540 => 2_000_000,
        <= 1280 * 720 => 2_500_000,
        _ => 4_000_000,
    };
}
