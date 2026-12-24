#nullable enable

using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace HPD.Video.Pipeline;

/// <summary>
/// The pipeline's instruments on the <c>HPD.RealtimeMedia</c> meter (design section 7). No observable gauges, and every tag
/// array is made once, so recording allocates nothing.
/// </summary>
internal sealed class VideoPipelineMetrics
{
    public const string MeterName = "HPD.RealtimeMedia";

    private const string Direction = "hpd.video.direction";

    private static readonly Meter SharedMeter = new(MeterName);
    private static readonly ConditionalWeakTable<Meter, VideoPipelineMetrics> ByMeter = new();

    private static readonly KeyValuePair<string, object?> Receive = new(Direction, "receive");
    private static readonly KeyValuePair<string, object?> Received = new("hpd.video.outcome", "received");
    private static readonly KeyValuePair<string, object?> Decoded = new("hpd.video.outcome", "decoded");
    private static readonly KeyValuePair<string, object?> Rendered = new("hpd.video.outcome", "rendered");
    private static readonly KeyValuePair<string, object?> Dropped = new("hpd.video.outcome", "dropped");

    private static readonly KeyValuePair<string, object?>[] Reasons =
    [
        new("hpd.video.keyframe.reason", "stream_start"),
        new("hpd.video.keyframe.reason", "missing_packets"),
        new("hpd.video.keyframe.reason", "missing_reference"),
        new("hpd.video.keyframe.reason", "unknown_parameter_set"),
        new("hpd.video.keyframe.reason", "broken_frame"),
        new("hpd.video.keyframe.reason", "buffer_cleared"),
        new("hpd.video.keyframe.reason", "repair_overflow"),
        new("hpd.video.keyframe.reason", "decode_failure"),
        new("hpd.video.keyframe.reason", "decoder_behind"),
        new("hpd.video.keyframe.reason", "application"),
        new("hpd.video.keyframe.reason", "stalled")
    ];

    private readonly Counter<long> frames;
    private readonly Counter<long> keyFrameRequests;
    private readonly Histogram<double> freezes;
    private readonly Histogram<double> decodeTimes;

    private VideoPipelineMetrics(Meter meter)
    {
        frames = meter.CreateCounter<long>("hpd.video.frames", "{frame}", "Video frames, by direction and outcome.");
        keyFrameRequests = meter.CreateCounter<long>("hpd.video.keyframe.requests", "{request}", "Keyframe requests, by direction and reason.");
        freezes = meter.CreateHistogram<double>("hpd.video.freeze.duration", "ms", "The length of each freeze of the delivered video.");
        decodeTimes = meter.CreateHistogram<double>("hpd.video.decode.duration", "ms", "The time of each decode call.");
    }

    public static VideoPipelineMetrics Get(IMeterFactory? factory)
    {
        Meter meter = factory?.Create(MeterName) ?? SharedMeter;
        return ByMeter.GetValue(meter, static m => new VideoPipelineMetrics(m));
    }

    public void FramesReceived(long count) => frames.Add(count, Receive, Received);

    public void FrameDecoded() => frames.Add(1, Receive, Decoded);

    public void FrameRendered() => frames.Add(1, Receive, Rendered);

    public void FramesDropped(long count) => frames.Add(count, Receive, Dropped);

    public void KeyFrameRequested(VideoKeyFrameRequestReason reason) => keyFrameRequests.Add(1, Receive, Reasons[(int)reason]);

    public void Freeze(TimeSpan duration) => freezes.Record(duration.TotalMilliseconds);

    public void Decode(TimeSpan duration) => decodeTimes.Record(duration.TotalMilliseconds);
}
