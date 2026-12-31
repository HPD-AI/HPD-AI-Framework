#nullable enable

using System.Diagnostics.Metrics;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline;

/// <summary>When a received frame is delivered.</summary>
public sealed record VideoPlayout
{
    private VideoPlayout(bool smoothed) => IsSmoothed = smoothed;

    /// <summary>
    /// Gets playout that decodes and delivers a frame as soon as it may be, for a consumer to which delay has a cost and
    /// smoothness none, such as a model that looks at the picture.
    /// </summary>
    public static VideoPlayout Immediate { get; } = new(false);

    /// <summary>
    /// Gets playout that delivers frames as evenly as their source made them, for a consumer that shows them. The delay
    /// follows the network's jitter between <see cref="MinDelay"/> and <see cref="MaxDelay"/>.
    /// </summary>
    public static VideoPlayout Smoothed { get; } = new(true);

    /// <summary>Gets a value indicating whether frames are held to even out jitter.</summary>
    public bool IsSmoothed { get; }

    /// <summary>Gets the least delay of smoothed playout. The default is zero.</summary>
    public TimeSpan MinDelay { get; init; }

    /// <summary>
    /// Gets the most delay of smoothed playout, which also bounds a larger minimum the peer asks for. The default is 500 ms.
    /// </summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>
/// Configures a <see cref="VideoPipeline"/>: the video concerns of one video section. At least one of <see cref="Sender"/>
/// and <see cref="Receiver"/> is needed; a direction without its own is not there. What belongs to the transport (the
/// path, keying, SSRCs, RTCP and repair) is configured on the <see cref="RtpTransport"/>.
/// </summary>
public sealed class VideoPipelineOptions
{
    /// <summary>
    /// Gets the sender the pipeline sends video on, or null to send none. It needs the send format of <see cref="MediaMap"/>
    /// negotiated (<see cref="RtpTransport.Apply"/>). The pipeline sets its clock, its observer and its allocation
    /// parameters, and does not remove it from its transport.
    /// </summary>
    public RtpSender? Sender { get; init; }

    /// <summary>Gets how the pipeline sends; not read when <see cref="Sender"/> is null.</summary>
    public VideoSendOptions Send { get; init; } = new();

    /// <summary>
    /// Gets a value indicating whether each size of a sender with several is kept from going quiet, for a server that drops a size that
    /// does (LiveKit): each then has at least 15 pictures a second, the last picture sent again when the source is slower or still, and the
    /// smallest alone at least 4. False by default: a still source is then repeated once a second.
    /// </summary>
    public bool KeepSizesAlive { get; init; }

    /// <summary>
    /// Gets the receiver the pipeline reads video from, or null to receive none. It needs the codecs of <see cref="MediaMap"/> negotiated
    /// (<see cref="RtpTransport.Apply"/>). The pipeline is its only reader, sets its
    /// <see cref="RtpReceiver.RepairHorizon"/>, and does not remove it from its transport.
    /// </summary>
    public RtpReceiver? Receiver { get; init; }

    /// <summary>Gets the negotiated video media map.</summary>
    public required RtpVideoMediaMap MediaMap { get; init; }

    /// <summary>Gets the codec factory that creates the encoders and the decoders.</summary>
    public required IVideoCodecFactory Codecs { get; init; }

    /// <summary>
    /// Gets a sink that receives decoded frames with their memory, without a queue. It is called on the decode thread, so
    /// while it runs nothing is decoded. A sink that returns false, or throws, loses the frame. When set,
    /// <see cref="VideoPipeline.InboundVideo"/> is null.
    /// </summary>
    public IOwnedVideoFrameSink? InboundSink { get; init; }

    /// <summary>Gets how many decoded frames <see cref="VideoPipeline.InboundVideo"/> holds before it drops the oldest.</summary>
    public int InboundFrameCapacity { get; init; } = 3;

    /// <summary>Gets when received frames are delivered. The default is <see cref="VideoPlayout.Immediate"/>.</summary>
    public VideoPlayout Playout { get; init; } = VideoPlayout.Immediate;

    /// <summary>
    /// Gets a value indicating whether receiving starts paused, as <see cref="VideoPipeline.SetReceiving"/> pauses it. False by
    /// default.
    /// </summary>
    public bool ReceivePaused { get; init; }

    /// <summary>Gets the most frames a second that are delivered at first, or null for all of them.</summary>
    public double? MaxDeliveredFrameRate { get; init; }

    /// <summary>
    /// Gets the timeline of what the call receives, or null for none. It is one object for every audio and video pipeline of one
    /// call. With it, a received frame's <see cref="VideoFrame.CaptureTime"/> is when it was captured, as time since the call
    /// connected, null until a sender report of its stream arrived; without it, it is null.
    /// </summary>
    public RtpCaptureTimeline? CaptureTimeline { get; init; }

    /// <summary>
    /// Gets what is called when <see cref="VideoPipeline.IsSendPaused"/> may have changed, or null. It runs on a thread of the
    /// transport's, holding no lock of the pipeline's, and must not block.
    /// </summary>
    public Action? SendPausedChanged { get; init; }

    /// <summary>
    /// Gets what is called when receiving cannot go on: no decoder for what the peer sends was ever made, or the receiver
    /// could not be read any more. Null for none. It runs on a thread of the pipeline's, holding no lock of the pipeline's,
    /// and must not block; disposing the pipeline from it does not wait.
    /// </summary>
    public Action? ReceiveFailed { get; init; }

    /// <summary>
    /// Gets what is called when sending cannot go on: no encoder was ever made for the frames written. Null for none. It runs
    /// on the encode thread, holding no lock of the pipeline's, and must not block; disposing the pipeline from it does not
    /// wait.
    /// </summary>
    public Action? SendFailed { get; init; }

    /// <summary>Gets the clock of the pipeline. The default is <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the factory of the pipeline's logger (category <c>HPD.Video.Pipeline.VideoPipeline</c>, event ids 7200-7299), or
    /// null for no logging. A packet or a frame is never logged.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the factory of the <c>HPD.RealtimeMedia</c> meter, or null for a meter shared by the process.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    // No threads: a test calls the halves' steps on its own clock, so a run depends on nothing else.
    internal bool Stepped { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(MediaMap, "options.MediaMap");
        ArgumentNullException.ThrowIfNull(Codecs, "options.Codecs");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (Sender is null && Receiver is null)
        {
            throw new ArgumentException("The pipeline needs a sender, a receiver or both.", "options.Sender");
        }

        if (Sender is not null)
        {
            if (Sender.Kind != RtpMediaKind.Video)
            {
                throw new ArgumentException("A video pipeline sends on a video sender.", "options.Sender");
            }

            ArgumentNullException.ThrowIfNull(Send, "options.Send");
            Send.Validate();
        }

        if (Receiver is null)
        {
            return;
        }

        if (Receiver.Kind != RtpMediaKind.Video)
        {
            throw new ArgumentException("A video pipeline reads a video receiver.", "options.Receiver");
        }

        ArgumentNullException.ThrowIfNull(Playout, "options.Playout");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InboundFrameCapacity, "options.InboundFrameCapacity");
        if (MaxDeliveredFrameRate is { } rate && !(rate > 0 && double.IsFinite(rate)))
        {
            throw new ArgumentOutOfRangeException("options.MaxDeliveredFrameRate", rate, "The frame rate must be above zero.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(Playout.MinDelay, TimeSpan.Zero, "options.Playout.MinDelay");
        ArgumentOutOfRangeException.ThrowIfLessThan(Playout.MaxDelay, Playout.MinDelay, "options.Playout.MaxDelay");
    }
}
