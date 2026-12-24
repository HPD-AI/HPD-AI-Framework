#nullable enable

using System.Security.Cryptography;
using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline;

/// <summary>
/// The sending half of a video pipeline (design section 6): the newest frame wins, it is scaled to what the bitrate carries,
/// encoded and packetised into the sender. <see cref="Step"/> does the work on the thread that calls it; the sink, the sender's
/// callbacks and <see cref="Update"/> may be called from any thread. The lock is held only for state, never while encoding or
/// calling the transport.
/// </summary>
internal sealed partial class VideoSendHalf : IVideoSink, IVideoPipelineStep, IRtpSenderClock, IRtpSenderObserver
{
    private readonly Lock gate = new();
    private readonly RtpSender sender;
    private readonly IVideoCodecFactory codecs;
    private readonly VideoSendOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Action wake;
    private readonly Func<EncodedVideoFormat, IRtpVideoPacketizer> packetizers;
    private readonly long startedAt;
    private readonly VideoCaptureClock clock;
    private readonly RecyclingVideoFramePool copies = new(maxRetainedPerFormat: 4);

    // The one waiting frame, which is also the frame kept for a still source. It is fresh until it was taken for the first time.
    private OwnedVideoFrame? kept;
    private TimeSpan keptCapture;
    private bool fresh;

    // Whether the waiting frame was already counted against the frame rate, when it has to wait further.
    private bool admitted;
    private long sourceAt;
    private TimeSpan? sourceInterval;
    private TimeSpan lastSourceCapture;

    // What the next frame has to be. A broken stream takes no delta before a keyframe. A forced keyframe is made even while
    // one is queued: a full intra request, or a new configuration.
    private bool broken = true;
    private bool requested;
    private bool forced;

    private RtpVideoMediaMap? pendingMap;
    private RtpVideoMediaMap map;
    private bool closed;
    private bool stepping;
    private TaskCompletionSource? stopped;

    public VideoSendHalf(
        RtpSender sender,
        RtpVideoMediaMap map,
        IVideoCodecFactory codecs,
        VideoSendOptions options,
        TimeProvider time,
        ILogger logger,
        Action wake,
        Func<EncodedVideoFormat, IRtpVideoPacketizer>? packetizers = null)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(codecs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(wake);
        options.Validate();
        if (sender.Kind != RtpMediaKind.Video)
        {
            throw new ArgumentException("A video pipeline sends on a video sender.", nameof(sender));
        }

        this.sender = sender;
        this.map = map;
        this.codecs = codecs;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.wake = wake;
        this.packetizers = packetizers ?? CreatePacketizer;
        startedAt = time.GetTimestamp();
        clock = new VideoCaptureClock(time, unchecked((uint)RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue)));
        ladder = new VideoSizeLadder(time);
        limitationSince = startedAt;
        packetizer = this.packetizers(map.SendFormat);
        AskAllocation(null);
        sender.SetClock(this);
        sender.SetObserver(this);
    }

    /// <summary>Gets a value indicating whether the allocator gave the sender nothing: rendering is wasted work.</summary>
    public bool IsSendPaused => sender.Allocation is { Paused: true };

    /// <summary>Gets the statistics of the sending side.</summary>
    public VideoSendStatistics Statistics
    {
        get
        {
            long now = time.GetTimestamp();
            lock (gate)
            {
                VideoSendStatistics current = statistics with
                {
                    QualityLimitationReason = limitation,
                };
                return AddLimitationTime(current, limitation, time.GetElapsedTime(limitationSince, now));
            }
        }
    }

    /// <summary>Takes a renegotiated media map; the next step follows it.</summary>
    public void Update(RtpVideoMediaMap next)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (gate)
        {
            pendingMap = next;
        }

        wake();
    }

    /// <summary>Copies a borrowed frame into the waiting frame.</summary>
    public bool TryWrite(in VideoFrame frame)
    {
        Require(frame);
        lock (gate)
        {
            if (closed)
            {
                return false;
            }
        }

        OwnedVideoFrame copy;
        try
        {
            copy = copies.Rent(frame.Format);
        }
        catch (ObjectDisposedException)
        {
            // Disposed since the check above, on another thread.
            return false;
        }

        VideoFrame destination = copy.Frame;
        VideoFrameTransform.Scale(new VideoFrameView(frame), destination);
        var owned = new OwnedVideoFrame
        {
            Frame = new VideoFrame
            {
                Format = destination.Format,
                Y = destination.Y,
                U = destination.U,
                V = destination.V,
                Rotation = frame.Rotation,
                CaptureTime = frame.CaptureTime,
            },
            Lease = copy.Lease,
        };
        if (Accept(owned))
        {
            return true;
        }

        owned.Dispose();
        return false;
    }

    /// <summary>Takes a frame and its lease as the waiting frame, without a copy.</summary>
    public bool TryWrite(in OwnedVideoFrame frame)
    {
        Require(frame.Frame);
        return Accept(frame);
    }

    /// <inheritdoc />
    public bool TryGetRtpTimestamp(DateTimeOffset at, out uint rtpTimestamp)
    {
        lock (gate)
        {
            return clock.TryGetRtpTimestamp(at, out rtpTimestamp);
        }
    }

    void IRtpSenderObserver.SendingStopping()
    {
    }

    void IRtpSenderObserver.KeyFrameRequested(RtpKeyFrameRequest request)
    {
        lock (gate)
        {
            if (request.Kind == RtpKeyFrameRequestKind.FullIntraRequest)
            {
                forced = true;
            }
            else
            {
                requested = true;
            }

            KeyFrameRequestsReceived++;
        }

        wake();
    }

    void IRtpSenderObserver.BitrateAllocated(in RtpSenderAllocation allocation) => wake();

    /// <summary>Gets the keyframe requests the sender has passed on.</summary>
    internal long KeyFrameRequestsReceived { get; private set; }

    /// <summary>Ends sending: later writes are refused, and the encoder and the frames are released once no step runs.</summary>
    public async ValueTask DisposeAsync()
    {
        Task wait = Task.CompletedTask;
        lock (gate)
        {
            if (closed)
            {
                return;
            }

            closed = true;
            if (stepping)
            {
                stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = stopped.Task;
            }
        }

        sender.SetObserver(null);
        sender.SetClock(null);
        await wait.ConfigureAwait(false);
        kept?.Dispose();
        kept = null;
        preparer.Dispose();
        copies.Dispose();
        if (encoder is { } last)
        {
            encoder = null;
            await last.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static IRtpVideoPacketizer CreatePacketizer(EncodedVideoFormat format) => format.Encoding == VideoEncoding.Vp8
        ? new Vp8RtpPacketizer()
        : new H264RtpPacketizer(format.H264!.Value.Mode);

    private static void Require(in VideoFrame frame)
    {
        if (!frame.TryValidate(out string? reason))
        {
            throw new ArgumentException(reason, nameof(frame));
        }
    }

    // True when the frame was taken, also when it is then dropped.
    private bool Accept(in OwnedVideoFrame frame)
    {
        OwnedVideoFrame? dropped;
        long now = time.GetTimestamp();
        TimeSpan capture = frame.Frame.CaptureTime ?? time.GetElapsedTime(startedAt, now);
        lock (gate)
        {
            if (closed)
            {
                return false;
            }

            statistics = statistics with { FramesCaptured = statistics.FramesCaptured + 1 };
            if (!clock.TryAccept(capture, now, out bool restarted))
            {
                statistics = statistics with { FramesSkippedTimestamp = statistics.FramesSkippedTimestamp + 1 };
                dropped = frame;
            }
            else
            {
                if (restarted)
                {
                    ResetPaceLocked();
                }
                else if (statistics.FramesCaptured > 1)
                {
                    sourceInterval = Smooth(sourceInterval, capture - lastSourceCapture);
                }

                dropped = kept;
                if (fresh && kept is not null)
                {
                    statistics = paused
                        ? statistics with { FramesSkippedPaused = statistics.FramesSkippedPaused + 1 }
                        : statistics with { FramesSkippedReplaced = statistics.FramesSkippedReplaced + 1 };
                }

                kept = frame;
                keptCapture = capture;
                lastSourceCapture = capture;
                fresh = true;
                admitted = false;
                sourceAt = now;
            }
        }

        dropped?.Dispose();
        wake();
        return true;
    }

    // An average over the last frames; a pause in the source counts as one second at most.
    private static TimeSpan Smooth(TimeSpan? average, TimeSpan next)
    {
        next = next > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : next;
        return average is { } current ? current + ((next - current) / 10) : next;
    }
}
