#nullable enable

namespace HPD.Calls;

/// <summary>
/// A snapshot of the counters of one video of a call, as <see cref="CallVideo.Statistics"/> returns them. Counters never
/// go back during a call, whatever is turned off or replaced; sizes, rates and codecs describe the moment.
/// </summary>
public sealed record VideoStatistics
{
    /// <summary>Gets what was received from the peer.</summary>
    public VideoInboundStatistics Inbound { get; init; } = new();

    /// <summary>Gets what was sent to the peer.</summary>
    public VideoOutboundStatistics Outbound { get; init; } = new();
}

/// <summary>What one video of a call received.</summary>
public sealed record VideoInboundStatistics
{
    /// <summary>Gets the frames received.</summary>
    public long Frames { get; init; }

    /// <summary>Gets the frames dropped, on the way or because the reader fell behind.</summary>
    public long DroppedFrames { get; init; }

    /// <summary>Gets the keyframes decoded.</summary>
    public long KeyFrames { get; init; }

    /// <summary>Gets how many times the picture froze (W3C <c>freezeCount</c>).</summary>
    public long FreezeCount { get; init; }

    /// <summary>Gets how long the picture was frozen in all (W3C <c>totalFreezesDuration</c>).</summary>
    public TimeSpan TotalFreezesDuration { get; init; }

    /// <summary>Gets the width of the picture in pixels, or 0 before one.</summary>
    public int Width { get; init; }

    /// <summary>Gets the height of the picture in pixels, or 0 before one.</summary>
    public int Height { get; init; }

    /// <summary>Gets the frames a second, or 0 when not measured.</summary>
    public double FrameRate { get; init; }

    /// <summary>Gets the bit rate received, in bit/s, or null when not measured.</summary>
    public long? Bitrate { get; init; }

    /// <summary>Gets the MIME type of the codec, such as <c>video/VP8</c>, or null before one.</summary>
    public string? Codec { get; init; }
}

/// <summary>What one video of a call sent: the source and its encodings apart, as W3C statistics keep them.</summary>
public sealed record VideoOutboundStatistics
{
    /// <summary>Gets what the application gave to send.</summary>
    public VideoSourceStatistics Source { get; init; } = new();

    /// <summary>Gets the encodings made of the source: one entry for each size it is sent in, smallest first.</summary>
    public IReadOnlyList<VideoEncodingStatistics> Encodings { get; init; } = [new()];
}

/// <summary>The frames an application wrote to <see cref="CallVideo.Outbound"/>.</summary>
public sealed record VideoSourceStatistics
{
    /// <summary>Gets the frames written.</summary>
    public long Frames { get; init; }

    /// <summary>Gets the frames written that were never encoded, such as one a newer frame replaced while it waited.</summary>
    public long SkippedFrames { get; init; }

    /// <summary>Gets the width of the last frame written, or 0 before one.</summary>
    public int Width { get; init; }

    /// <summary>Gets the height of the last frame written, or 0 before one.</summary>
    public int Height { get; init; }

    /// <summary>Gets the frames a second, or 0 when not measured.</summary>
    public double FrameRate { get; init; }
}

/// <summary>What limits the quality of an encoding (W3C <c>qualityLimitationReason</c>).</summary>
public enum VideoQualityLimitation
{
    /// <summary>Nothing.</summary>
    None,

    /// <summary>The processor cannot encode more.</summary>
    Cpu,

    /// <summary>The path cannot carry more.</summary>
    Bandwidth,

    /// <summary>Something else.</summary>
    Other
}

/// <summary>One encoding of a video that is sent.</summary>
public sealed record VideoEncodingStatistics
{
    /// <summary>Gets the RID of the encoding, or null when the video has one encoding.</summary>
    public string? Rid { get; init; }

    /// <summary>Gets the SSRC of the RTP stream, or 0 before there is one.</summary>
    public uint Ssrc { get; init; }

    /// <summary>Gets a value indicating whether the encoding is being sent.</summary>
    public bool Active { get; init; }

    /// <summary>Gets the MIME type of the codec, such as <c>video/VP8</c>, or null before one.</summary>
    public string? Codec { get; init; }

    /// <summary>Gets the scalability mode, such as <c>L1T1</c>, or null when none.</summary>
    public string? ScalabilityMode { get; init; }

    /// <summary>Gets the frames encoded.</summary>
    public long Frames { get; init; }

    /// <summary>Gets the keyframes encoded.</summary>
    public long KeyFrames { get; init; }

    /// <summary>Gets the width encoded, or 0 before a frame.</summary>
    public int Width { get; init; }

    /// <summary>Gets the height encoded, or 0 before a frame.</summary>
    public int Height { get; init; }

    /// <summary>Gets the bit rate sent, in bit/s, or null when not measured.</summary>
    public long? Bitrate { get; init; }

    /// <summary>Gets what limits the quality.</summary>
    public VideoQualityLimitation QualityLimitation { get; init; }
}

/// <summary>Keeps the counters of replaced statistics sources, so that nothing a call reports goes back.</summary>
internal static class VideoStatisticsTotals
{
    /// <summary>The counters of <paramref name="retired"/> added to <paramref name="current"/>; null for no current source.</summary>
    public static VideoStatistics Add(VideoStatistics retired, VideoStatistics? current)
    {
        VideoInboundStatistics before = retired.Inbound;
        VideoInboundStatistics now = current?.Inbound ?? new VideoInboundStatistics();
        var encodings = new List<VideoEncodingStatistics>();
        foreach (VideoEncodingStatistics live in current?.Outbound.Encodings ?? [])
        {
            encodings.Add(live);
        }

        foreach (VideoEncodingStatistics old in retired.Outbound.Encodings)
        {
            // The entry that stands for no encoding yet is no size beside those there are.
            if (old.Rid is null && old.Ssrc == 0 && old.Frames == 0 && encodings.Count != 0)
            {
                continue;
            }

            int at = encodings.FindIndex(entry => entry.Rid == old.Rid);
            if (at < 0)
            {
                // Nothing sends it now: what it was, with its counters, and inactive.
                encodings.Add(old with { Active = false, Bitrate = null, QualityLimitation = VideoQualityLimitation.None });
            }
            else
            {
                encodings[at] = encodings[at] with { Frames = encodings[at].Frames + old.Frames, KeyFrames = encodings[at].KeyFrames + old.KeyFrames };
            }
        }

        return new VideoStatistics
        {
            Inbound = now with
            {
                Frames = now.Frames + before.Frames,
                DroppedFrames = now.DroppedFrames + before.DroppedFrames,
                KeyFrames = now.KeyFrames + before.KeyFrames,
                FreezeCount = now.FreezeCount + before.FreezeCount,
                TotalFreezesDuration = now.TotalFreezesDuration + before.TotalFreezesDuration
            },
            Outbound = new VideoOutboundStatistics
            {
                Source = (current?.Outbound.Source ?? new VideoSourceStatistics()) with
                {
                    SkippedFrames = (current?.Outbound.Source.SkippedFrames ?? 0) + retired.Outbound.Source.SkippedFrames
                },
                Encodings = encodings
            }
        };
    }
}
