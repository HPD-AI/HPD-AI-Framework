#nullable enable

using HPD.Buffers;
using System.Security.Cryptography;
using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline;

/// <summary>
/// The sending half of a video pipeline (design section 6): the newest frame wins, it is scaled to what the bitrate carries,
/// encoded and packetised into the sender. <see cref="Step"/> does the work on the thread that calls it; the writes, the
/// sender's callbacks and <see cref="Update"/> may be called from any thread. The state's lock is never held while encoding
/// or calling the transport; a second lock is held over each <see cref="RtpSender.Send"/>, so that none follows
/// <see cref="Stop"/>.
/// </summary>
internal sealed partial class VideoSendHalf : IVideoFrameSink, IOwnedVideoFrameSink, IVideoPipelineStep, IRtpSenderClock, IRtpSenderObserver
{
    // The longest spacing of two capture times taken as the source's own.
    private static readonly TimeSpan MaxSourceSpacing = TimeSpan.FromSeconds(1);

    private readonly Lock gate = new();
    private readonly Lock sending = new();
    private readonly RtpSender sender;
    private readonly IVideoCodecFactory codecs;
    private readonly VideoSendOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Action wake;
    private readonly Action? pausedChanged;
    private readonly Action? failed;
    private readonly VideoPipelineMetrics metrics;
    private readonly bool stepped;
    private readonly Func<EncodedVideoFormat, IRtpVideoPacketizer> packetizers;
    private readonly bool keepSizesAlive;
    private readonly long startedAt;
    private readonly VideoCaptureClock clock;
    private readonly RecyclingVideoFramePool copies;

    // The one waiting frame, which is also the frame kept for a still source. It is fresh until it was taken for the first time.
    private OwnedVideoFrame? kept;

    // Which picture runs: it changes when the source's picture is forgotten, so that a frame of an earlier one that is in the
    // encoder is neither kept nor taken for the new one's keyframe. The next frame taken after it starts with a keyframe.
    private int picture;
    private int encodingPicture;
    private bool startsPicture;

    // Set before a disposal that takes the waiting frame: closing then holds it for the taker instead of releasing it.
    private bool handOver;
    private VideoHeldPicture? held;
    private Action<OwnedVideoFrame>? sharedWith;

    // What the allocator last made of the sender: sending, held for the bit rate, or wanted by nobody.
    private int allocated;
    private const int Sending = 0;
    private const int HeldForBitrate = 1;
    private const int Unwanted = 2;
    private long keptRtp;
    private TimeSpan keptPace;
    private bool fresh;

    // Whether the waiting frame was already counted against the frame rate, when it has to wait further.
    private bool admitted;
    private long sourceAt;
    private TimeSpan? sourceInterval;
    private TimeSpan? lastSourceCapture;
    private long writtenAt;

    // The source's time for the frame rate and the pace: its own capture spacing while that rises, else the time between writes.
    private TimeSpan pace;

    private RtpVideoMediaMap? pendingMap;
    private RtpVideoMediaMap map;
    // Set under both locks, so either one is enough to read it.
    private volatile bool closed;
    private bool released;
    private volatile bool stepping;

    public VideoSendHalf(
        RtpSender sender,
        RtpVideoMediaMap map,
        IVideoCodecFactory codecs,
        VideoSendOptions options,
        TimeProvider time,
        ILogger logger,
        VideoPipelineMetrics metrics,
        Action wake,
        bool stepped,
        Func<EncodedVideoFormat, IRtpVideoPacketizer>? packetizers = null,
        Action? pausedChanged = null,
        Action? failed = null,
        bool keepSizesAlive = false,
        IByteBufferPool? pictureBuffers = null)
    {
        // The copies of the frames written and each size's pictures come from these buffers: the shared array pool unless a test counts them.
        copies = new RecyclingVideoFramePool(pictureBuffers, maxRetainedPerFormat: 4);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(codecs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(metrics);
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
        this.pausedChanged = pausedChanged;
        this.failed = failed;
        this.metrics = metrics;
        this.stepped = stepped;
        this.packetizers = packetizers ?? CreatePacketizer;
        startedAt = time.GetTimestamp();
        clock = new VideoCaptureClock(sender.TimeProvider, unchecked((uint)RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue)));
        ladder = new VideoSizeLadder(time);
        this.keepSizesAlive = keepSizesAlive;
        layers = new VideoSendLayer[sender.EncodingCount];
        for (int i = 0; i < layers.Length; i++)
        {
            layers[i] = new VideoSendLayer(i, this.packetizers(map.SendFormat), pictureBuffers) { LimitationSince = startedAt };
            layers[i].Statistics.Rid = sender.CurrentEncoding(i).Rid;
        }

        bySize = new int[layers.Length];
        askedEncodings = new RtpLayerBitrates[layers.Length];
        (long least, long aim, long most) = VideoSendSizes.Bitrates(0);
        for (int i = 0; i < askedEncodings.Length; i++)
        {
            askedEncodings[i] = new RtpLayerBitrates(new(i), least, aim, most);
        }

        processor = layers.Length > 1 ? new VideoCpuRule(time, layers.Length) : null;
        AskAllocation(null, null);
        sender.SetClock(this);
        sender.SetObserver(this);
    }

    /// <summary>Gets a value indicating whether <see cref="Step"/> is running.</summary>
    public bool IsStepping => stepping;

    /// <summary>Gets a value indicating whether <see cref="Stop"/> was called.</summary>
    public bool IsStopped => closed;

    /// <summary>
    /// Gets a value indicating whether the allocator gave the sender nothing although its encoding is wanted: rendering is
    /// wasted work. An encoding that was turned off gets nothing too, and says nothing about the link. It is the value of the
    /// last allocation heard, so that every change of what is read here is also told: worked out anew, it could be read while
    /// an encoding comes back and before its share does, and nobody would hear that it was over.
    /// </summary>
    public bool IsSendPaused => Volatile.Read(ref allocated) == HeldForBitrate;

    /// <summary>Gets a value indicating whether any size is active and not turned off.</summary>
    public bool IsWanted
    {
        get
        {
            for (int i = 0; i < layers.Length; i++)
            {
                if (sender.CurrentEncoding(i).Active && !sender.IsSuspended(new(i)))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Gets the statistics of the sending side.</summary>
    public VideoSendStatistics Statistics
    {
        get
        {
            long now = time.GetTimestamp();
            RtpSenderAllocation? allocation = sender.Allocation;
            var encodings = new VideoSendEncodingStatistics[layers.Length];
            for (int i = 0; i < layers.Length; i++)
            {
                VideoSendLayer layer = layers[i];
                bool active = allocation is { } given && i < given.EncodingCount && !given.GetLayer(new(i)).Paused &&
                    sender.CurrentEncoding(i).Active && !sender.IsSuspended(new(i));
                lock (gate)
                {
                    VideoSendEncodingStatistics current = layer.Statistics with { Active = active, QualityLimitationReason = layer.Limitation };
                    AddLimitationTime(current, layer.Limitation, time.GetElapsedTime(layer.LimitationSince, now));
                    encodings[i] = current;
                }
            }

            lock (gate)
            {
                return statistics with { Encodings = encodings };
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

        OwnedVideoFrame owned;
        try
        {
            owned = Copy(frame);
        }
        catch (ObjectDisposedException)
        {
            // Disposed since the check above, on another thread.
            return false;
        }

        if (Accept(owned))
        {
            return true;
        }

        owned.Dispose();
        return false;
    }

    private OwnedVideoFrame Copy(in VideoFrame frame)
    {
        OwnedVideoFrame copy = copies.Rent(frame.Format);
        VideoFrame destination = copy.Frame;
        VideoFrameTransform.Scale(new VideoFrameView(frame), destination);
        return new OwnedVideoFrame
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
    }

    /// <summary>Takes a frame and its lease as the waiting frame, without a copy.</summary>
    public bool TryWrite(in OwnedVideoFrame frame)
    {
        Require(frame.Frame);
        return Accept(frame);
    }

    /// <summary>
    /// Takes a picture that another pipeline of the same source already dealt with, to be sent as a repeat is: a keyframe, at
    /// the timeline's present, and counted neither as captured nor, when a newer frame replaces it, as skipped.
    /// </summary>
    public bool TrySendAgain(in OwnedVideoFrame frame)
    {
        Require(frame.Frame);
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (closed)
            {
                return false;
            }

            if (kept is null)
            {
                kept = frame;

                // No capture time of its own, as with a repeat: the next written frame maps its source anew.
                keptRtp = clock.Map(null);
                keptPace = pace;
                lastSourceCapture = null;
                writtenAt = now;
                fresh = false;
                admitted = false;

                // Long enough ago that the keyframe does not wait for a new frame.
                sourceAt = now - Ticks(KeyFrameFromKeptAfter);
                repeatAt = now;
                wake();
                return true;
            }
        }

        // A newer frame waits already, and an older one never follows it.
        frame.Dispose();
        return true;
    }

    /// <summary>
    /// Forgets the source's picture: the waiting frame, which a still source would have repeated, is disposed, and the next
    /// frame written is encoded as a keyframe of every size.
    /// </summary>
    public void ForgetPicture()
    {
        OwnedVideoFrame? dropped;
        lock (gate)
        {
            dropped = kept;
            kept = null;
            fresh = false;
            admitted = false;
            frameRateLimit.Reset();
            picture++;
            startsPicture = true;
        }

        dropped?.Dispose();
    }

    /// <summary>
    /// Gives a copy of the source's picture, as soon as there is one, to another pipeline of the same source. It is called once, from the
    /// stepping thread; the copy is the receiver's.
    /// </summary>
    public void SharePicture(Action<OwnedVideoFrame> receiver)
    {
        lock (gate)
        {
            sharedWith = receiver;
        }

        wake();
    }

    // While it is encoded the picture is out, and there is none to copy: the next step has it.
    private void ShareWaiting()
    {
        Action<OwnedVideoFrame> receiver;
        OwnedVideoFrame copy;
        lock (gate)
        {
            if (sharedWith is null || kept is not { } waiting || closed)
            {
                return;
            }

            receiver = sharedWith;
            sharedWith = null;

            // Under the lock, since a newer frame releases this one.
            copy = Copy(waiting.Frame);
        }

        receiver(copy);
    }

    /// <summary>Says that <see cref="TakeHeld"/> will take the waiting frame once this is closed.</summary>
    public void HoldPicture()
    {
        lock (gate)
        {
            handOver = true;
        }
    }

    /// <summary>Gives what closing held, once; the caller's to dispose.</summary>
    public VideoHeldPicture? TakeHeld()
    {
        lock (gate)
        {
            VideoHeldPicture? taken = held;
            held = null;
            return taken;
        }
    }

    /// <inheritdoc />
    public bool TryGetRtpTimestamp(long timestamp, out uint rtpTimestamp)
    {
        lock (gate)
        {
            return clock.TryGetRtpTimestamp(timestamp, out rtpTimestamp);
        }
    }

    void IRtpSenderObserver.SendingStopping()
    {
    }

    void IRtpSenderObserver.SendingReleased() => ForceKeyFrame();

    void IRtpSenderObserver.KeyFrameRequested(RtpKeyFrameRequest request)
    {
        lock (gate)
        {
            if (request.Kind == RtpKeyFrameRequestKind.FullIntraRequest)
            {
                layers[request.Encoding].Forced = true;
            }
            else
            {
                layers[request.Encoding].Requested = true;
            }

            KeyFrameRequestsReceived++;
        }

        metrics.KeyFrameRequestReceived(request.Kind == RtpKeyFrameRequestKind.FullIntraRequest);
        wake();
    }

    void IRtpSenderObserver.BitrateAllocated(in RtpSenderAllocation allocation)
    {
        wake();
        int now = !allocation.Paused ? Sending : IsWanted ? HeldForBitrate : Unwanted;
        if (Interlocked.Exchange(ref allocated, now) != now)
        {
            pausedChanged?.Invoke();
        }
    }

    /// <summary>Makes the next frame encoded a keyframe of every size: the frame that is written next, or else the one that is kept.</summary>
    public void ForceKeyFrame()
    {
        lock (gate)
        {
            foreach (VideoSendLayer layer in layers)
            {
                layer.Forced = true;
            }
        }

        wake();
    }

    /// <summary>Gets the keyframe requests the sender has passed on.</summary>
    internal long KeyFrameRequestsReceived { get; private set; }

    /// <summary>
    /// Ends sending, for good: later writes are refused, the sender has no observer and no clock of this any more, and no
    /// <see cref="RtpSender.Send"/> follows the return. It may be called from any thread, more than once.
    /// </summary>
    public void Stop()
    {
        lock (sending)
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
            }

            sender.SetObserver(null);
            sender.SetClock(null);
        }
    }

    /// <summary>
    /// Releases the frames and the encoder. It runs on the stepping thread after its last step, or where no step can run any
    /// more, after <see cref="Stop"/>.
    /// </summary>
    public void Close()
    {
        OwnedVideoFrame? waiting;
        long captured;
        long sent;
        lock (gate)
        {
            if (released)
            {
                return;
            }

            released = true;
            waiting = kept;
            kept = null;
            if (handOver && waiting is { } picture)
            {
                held = new VideoHeldPicture(picture, Sent: !fresh);
                waiting = null;
            }
            captured = statistics.FramesCaptured;
            sent = 0;
            foreach (VideoSendLayer layer in layers)
            {
                sent += layer.Statistics.FramesSent;
            }
        }

        waiting?.Dispose();
        foreach (VideoSendLayer layer in layers)
        {
            layer.Preparer.Dispose();

            // The reasons this half holds sizes off for are its own, and end with it.
            if (layer.OffForProcessor)
            {
                sender.SetSuspended(new(layer.Index), RtpSuspendReason.Processor, false);
            }

            if (layer.OffTooSmall)
            {
                sender.SetSuspended(new(layer.Index), RtpSuspendReason.SourceTooSmall, false);
            }
        }

        copies.Dispose();
        VideoPipelineLog.SendStopped(logger, captured, sent);
        ReleaseEncoders();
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

    // True when the frame was taken.
    private bool Accept(in OwnedVideoFrame frame)
    {
        OwnedVideoFrame? dropped;
        bool skipped = false;
        long now = time.GetTimestamp();
        TimeSpan? capture = frame.Frame.CaptureTime;
        lock (gate)
        {
            if (closed)
            {
                return false;
            }

            statistics.FramesCaptured++;
            long rtp = clock.Map(capture);
            if (statistics.FramesCaptured > 1)
            {
                TimeSpan step = capture - lastSourceCapture is { } spacing && spacing > TimeSpan.Zero && spacing <= MaxSourceSpacing
                    ? spacing
                    : time.GetElapsedTime(writtenAt, now);
                pace += step;
                sourceInterval = Smooth(sourceInterval, step);
            }

            if (startsPicture)
            {
                // Here and not as the picture is forgotten: an encode that ran then would have taken the keyframe for itself.
                startsPicture = false;
                foreach (VideoSendLayer layer in layers)
                {
                    layer.Broken = true;
                    layer.Forced = true;
                }
            }

            dropped = kept;
            if (fresh && kept is not null)
            {
                skipped = true;
                if (paused)
                {
                    statistics.FramesSkippedPaused++;
                }
                else
                {
                    statistics.FramesSkippedReplaced++;
                }
            }

            kept = frame;
            keptRtp = rtp;
            keptPace = pace;
            lastSourceCapture = capture;
            writtenAt = now;
            fresh = true;
            admitted = false;
            sourceAt = now;
        }

        metrics.FrameCaptured();
        if (skipped)
        {
            metrics.SendDropped();
        }

        dropped?.Dispose();
        wake();
        return true;
    }

    // An average over the last frames; a pause in the source counts as one second at most.
    private static TimeSpan Smooth(TimeSpan? average, TimeSpan next)
    {
        next = next > MaxSourceSpacing ? MaxSourceSpacing : next;
        return average is { } current ? current + ((next - current) / 10) : next;
    }
}
