#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline;

/// <summary>Why the peer was asked for a keyframe.</summary>
public enum VideoKeyFrameRequestReason
{
    /// <summary>The stream starts, or started again, with a delta frame.</summary>
    StreamStart = 0,

    /// <summary>Missing packets blocked the next frame longer than repair takes.</summary>
    MissingPackets = 1,

    /// <summary>A frame's reference is missing and no packet is.</summary>
    MissingReference = 2,

    /// <summary>A frame names a parameter set that is not known.</summary>
    UnknownParameterSet = 3,

    /// <summary>A frame cannot be what was sent.</summary>
    BrokenFrame = 4,

    /// <summary>Waiting packets or frames were dropped.</summary>
    BufferCleared = 5,

    /// <summary>The transport's repair list overflowed.</summary>
    RepairOverflow = 6,

    /// <summary>The decoder failed.</summary>
    DecodeFailure = 7,

    /// <summary>The decoder fell behind the stream.</summary>
    DecoderBehind = 8,

    /// <summary>The application asked (<see cref="VideoPipeline.RequestKeyFrame"/>).</summary>
    Application = 9,

    /// <summary>Media arrived and nothing was decoded for three seconds.</summary>
    Stalled = 10,
}

/// <summary>
/// What the receiving side of a pipeline has done, taken at one moment. The names and definitions are those of W3C's statistics
/// (<c>RTCInboundRtpStreamStats</c>); a frame is rendered when it is delivered to the sink, since the pipeline does not
/// display.
/// </summary>
public sealed record VideoReceiveStatistics
{
    internal const int ReasonCount = (int)VideoKeyFrameRequestReason.Stalled + 1;

    internal long[] KeyFrameRequestCounts { get; init; } = new long[ReasonCount];

    /// <summary>Gets the whole frames that were put together.</summary>
    public long FramesReceived { get; init; }

    /// <summary>Gets the frames the decoder decoded.</summary>
    public long FramesDecoded { get; init; }

    /// <summary>Gets the keyframes the decoder decoded.</summary>
    public long KeyFramesDecoded { get; init; }

    /// <summary>Gets the frames that were received, or decoded, and not delivered.</summary>
    public long FramesDropped { get; init; }

    /// <summary>Gets the decoded frames that arrived in more than one packet.</summary>
    public long FramesAssembledFromMultiplePackets { get; init; }

    /// <summary>Gets the frames delivered to the sink.</summary>
    public long FramesRendered { get; init; }

    /// <summary>Gets the pauses between delivered frames that were at least max(3 × average, average + 150 ms).</summary>
    public long FreezeCount { get; init; }

    /// <summary>Gets the sum of those pauses.</summary>
    public TimeSpan TotalFreezesDuration { get; init; }

    /// <summary>Gets the time spent in the decoder.</summary>
    public TimeSpan TotalDecodeTime { get; init; }

    /// <summary>Gets the sum of the time between delivered frames.</summary>
    public TimeSpan TotalInterFrameDelay { get; init; }

    /// <summary>Gets the sum of the squares of those times, in seconds squared.</summary>
    public double TotalSquaredInterFrameDelay { get; init; }

    /// <summary>Gets the time from the first packet of each frame to its release to the decoder, summed.</summary>
    public TimeSpan JitterBufferDelay { get; init; }

    /// <summary>Gets the playout delay aimed for at each release, summed; zero for immediate playout.</summary>
    public TimeSpan JitterBufferTargetDelay { get; init; }

    /// <summary>Gets the frames released to the decoder.</summary>
    public long JitterBufferEmittedCount { get; init; }

    /// <summary>Gets the encoding of the stream received now, or null before one.</summary>
    public VideoEncoding? Encoding { get; init; }

    /// <summary>Gets the width of the last decoded picture.</summary>
    public int FrameWidth { get; init; }

    /// <summary>Gets the height of the last decoded picture.</summary>
    public int FrameHeight { get; init; }

    /// <summary>Gets the picture loss indications sent, for every reason.</summary>
    public long KeyFrameRequests
    {
        get
        {
            long total = 0;
            foreach (long count in KeyFrameRequestCounts)
            {
                total += count;
            }

            return total;
        }
    }

    /// <summary>Gets the picture loss indications sent for one reason, the latest that held when each was sent.</summary>
    public long GetKeyFrameRequests(VideoKeyFrameRequestReason reason) =>
        Enum.IsDefined(reason) ? KeyFrameRequestCounts[(int)reason] : throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not defined.");
}
