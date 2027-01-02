#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Pipeline;

/// <summary>The newest picture a pipeline's sending side held when it was disposed.</summary>
/// <param name="Picture">The frame and its lease.</param>
/// <param name="Sent">
/// Whether the pipeline had dealt with it, having sent it or counted it as skipped: send it on with
/// <see cref="VideoPipeline.TrySendAgain"/>. False when it still waited for its first time: write it to
/// <see cref="VideoPipeline.OutboundVideo"/> as any frame.
/// </param>
public readonly record struct VideoHeldPicture(OwnedVideoFrame Picture, bool Sent);

/// <summary>
/// The video of one media section, sent, received or both. Frames written to <see cref="OutboundVideo"/> are encoded to what
/// the bitrate carries and sent. Received packets become whole frames, only frames whose references were decoded reach the
/// decoder, and the pipeline asks the peer for a keyframe by itself while the picture needs one.
/// </summary>
/// <remarks>
/// Each direction in use has a thread of the pipeline's own, which encodes or decodes; a receive loop on the thread pool
/// assembles frames. A direction that is not configured has none of these. All members are safe to call from any thread, the
/// sink's and the codecs' calls included.
/// </remarks>
public sealed class VideoPipeline : IAsyncDisposable
{
    // Long enough to repair a large keyframe while it arrives (design section 5.5).
    private static readonly TimeSpan RepairHorizon = TimeSpan.FromSeconds(3);

    private readonly ILogger logger;
    private readonly RtpReceiver? receiver;
    private readonly BoundedVideoFramePipe? pipe;
    private readonly OutboundSink? outbound;
    private readonly CancellationTokenSource stop = new();
    private readonly Action<RtpKeyFrameReason>? repairFailed;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock updating = new();
    private RtpVideoMediaMap map;
    private volatile VideoPipelineThread? decodeThread;
    private volatile VideoPipelineThread? encodeThread;
    private Task receiveLoop = Task.CompletedTask;
    private int disposed;
    private int receiveWoken;
    private int sendWoken;

    private VideoPipeline(VideoPipelineOptions options)
    {
        receiver = options.Receiver;
        map = options.MediaMap;
        logger = options.LoggerFactory?.CreateLogger<VideoPipeline>() ?? (ILogger)NullLogger.Instance;
        VideoPipelineMetrics metrics = VideoPipelineMetrics.Get(options.MeterFactory);
        if (receiver is not null)
        {
            pipe = options.InboundSink is null ? new BoundedVideoFramePipe(options.InboundFrameCapacity) : null;
            Receive = new VideoReceiveHalf(options, options.InboundSink ?? pipe!, logger, metrics, WakeDecoder);
            repairFailed = _ => Receive.Need(VideoKeyFrameRequestReason.RepairOverflow);
        }

        // Last: making it attaches it to the sender, and nothing after it can fail here.
        if (options.Sender is not null)
        {
            Send = new VideoSendHalf(
                options.Sender, map, options.Codecs, options.Send, options.TimeProvider, logger, metrics, WakeEncoder, options.Stepped,
                pausedChanged: options.SendPausedChanged, failed: options.SendFailed, keepSizesAlive: options.KeepSizesAlive);
            outbound = new OutboundSink(this, Send);
        }
    }

    /// <summary>
    /// Gets the decoded frames, newest kept when the reader falls behind; null when the pipeline does not receive, or
    /// <see cref="VideoPipelineOptions.InboundSink"/> is set. It ends when the pipeline is disposed.
    /// </summary>
    public IVideoSource? InboundVideo => pipe;

    /// <summary>
    /// Gets where the video to send is written, or null when the pipeline does not send. A newer frame replaces one that
    /// waits, so writing never blocks: a borrowed frame is copied, an owned one is taken with its lease when the write returns
    /// true. A write returns false once sending has ended.
    /// </summary>
    /// <remarks>
    /// Disposing it ends sending for good: nothing more is encoded or sent, the frame that waits is released and the encoder
    /// disposed. The pipeline goes on receiving, the sender stays in its transport, and packets already queued still leave.
    /// From the encoder's call the disposal returns at once.
    /// </remarks>
    public IVideoSink? OutboundVideo => outbound;

    /// <summary>
    /// Gets a value indicating whether the bitrate allocator gave the video nothing although it is wanted, so that rendering it
    /// is wasted work. False for an encoding that was turned off (<see cref="RtpEncodingParameters.Active"/>), when the pipeline
    /// does not send or sending has ended, and before the transport's first allocation
    /// (<see cref="RtpSender.Allocation"/> is null then), though frames written meanwhile wait for it. It says nothing about
    /// a sender that cannot send for another reason.
    /// </summary>
    public bool IsSendPaused => Send is { IsStopped: false, IsSendPaused: true };

    /// <summary>
    /// Gets a value indicating whether any size is to be sent: one that is active and that nothing has turned off. What
    /// <see cref="VideoPipelineOptions.SendPausedChanged"/> tells is also told when this changes.
    /// </summary>
    public bool IsSendWanted => Send is { IsStopped: false, IsWanted: true };

    /// <summary>Gets the media map in force.</summary>
    public RtpVideoMediaMap MediaMap => Volatile.Read(ref map);

    /// <summary>
    /// Gets the RTP packets with media received so far, or 0 when the pipeline does not receive. Padding, such as a server's
    /// bandwidth probes, is not counted. Reading it allocates nothing.
    /// </summary>
    public long ReceivedMediaPackets => Receive?.MediaPackets ?? 0;

    /// <summary>Gets what the pipeline has done.</summary>
    public VideoPipelineStatistics Statistics
    {
        get
        {
            VideoReceiveStatistics? received = Receive?.Statistics();
            if (received is not null && pipe is not null)
            {
                received = received with { FramesDropped = received.FramesDropped + pipe.DroppedFrameCount };
            }

            return new VideoPipelineStatistics { Receive = received, Send = Send?.Statistics };
        }
    }

    internal VideoReceiveHalf? Receive { get; }

    internal VideoSendHalf? Send { get; }

    /// <summary>Checks how a pipeline would send, for a caller that takes the options before it can start one.</summary>
    /// <param name="options">The options.</param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public static void Validate(VideoSendOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
    }

    /// <summary>Starts the pipeline.</summary>
    /// <param name="options">The options; they are validated up front.</param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public static VideoPipeline Start(VideoPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var pipeline = new VideoPipeline(options);
        TimeSpan horizon = options.Receiver?.RepairHorizon ?? default;
        try
        {
            pipeline.Activate(options);
        }
        catch
        {
            // Nothing stays attached to the sender or the receiver, and no thread stays.
            pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (options.Receiver is { } attached)
            {
                attached.RepairHorizon = horizon;
            }

            throw;
        }

        return pipeline;
    }

    /// <summary>
    /// Takes the media map of a renegotiation, for both directions. A stream whose format the new map keeps goes on; another
    /// starts again. The transport's own state (<see cref="RtpTransport.Apply"/>) is the caller's to update.
    /// </summary>
    public void Update(RtpVideoMediaMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        // Two updates at once leave both directions with the same map.
        lock (updating)
        {
            Volatile.Write(ref this.map, map);
            Receive?.Update(map);
            Send?.Update(map);
        }
    }

    /// <summary>
    /// Says what the application wants of the received picture now. Paused, nothing is decoded and the peer is asked for no
    /// keyframe, and the pause counts as no freeze and no dropped frame; on resume a keyframe is asked for at once. Telling the
    /// peer to send less is the caller's, through its signaling.
    /// </summary>
    /// <param name="paused">Whether no picture is wanted.</param>
    /// <param name="maxFrameRate">The most frames a second to deliver, or null for all: the others are dropped after decoding.</param>
    /// <param name="inboundSink">
    /// The sink to deliver to from now on, or null to keep the one in use. Another one than before says that the receiver
    /// paused in between: nothing received until now is delivered to it.
    /// </param>
    /// <exception cref="InvalidOperationException">The pipeline does not receive.</exception>
    public void SetReceiving(bool paused, double? maxFrameRate = null, IOwnedVideoFrameSink? inboundSink = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Receive is null)
        {
            throw new InvalidOperationException("The pipeline does not receive.");
        }

        if (maxFrameRate is { } rate && !(rate > 0 && double.IsFinite(rate)))
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameRate), rate, "The frame rate must be above zero.");
        }

        Receive.SetReceiving(paused, maxFrameRate, inboundSink);
    }

    /// <summary>
    /// Asks the peer for a keyframe, for an application that lost its place. The request is repeated until a keyframe is
    /// decoded.
    /// </summary>
    /// <exception cref="InvalidOperationException">The pipeline does not receive.</exception>
    public void RequestKeyFrame()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Receive is null)
        {
            throw new InvalidOperationException("The pipeline does not receive, so there is no peer's picture to ask for.");
        }

        Receive.Need(VideoKeyFrameRequestReason.Application);
    }

    /// <summary>
    /// Makes the next frame sent a keyframe, for an application whose viewer starts anew: the frame written next, or else the
    /// newest one that is kept.
    /// </summary>
    /// <exception cref="InvalidOperationException">The pipeline does not send.</exception>
    public void ForceKeyFrame()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Send is null)
        {
            throw new InvalidOperationException("The pipeline does not send, so it makes no keyframes.");
        }

        Send.ForceKeyFrame();
    }

    /// <summary>
    /// Drops what the sending side holds of the source's picture, which it would otherwise encode, or repeat while the source
    /// stands still: nothing more of it is sent, and the frame written next is a keyframe. What is queued on the sender already
    /// leaves. Does nothing on a pipeline that has stopped sending.
    /// </summary>
    /// <exception cref="InvalidOperationException">The pipeline does not send.</exception>
    public void ForgetPicture()
    {
        if (Send is null)
        {
            throw new InvalidOperationException("The pipeline does not send.");
        }

        Send.ForgetPicture();
    }

    /// <summary>
    /// Sends a picture that another pipeline of the same source already sent or passed over, as
    /// <see cref="DisposeTakingPictureAsync"/> gave it: as a keyframe, with the timestamp of a repeat, and counted neither as a
    /// captured frame nor as a skipped one. A frame that was written before it and still waits wins, and this one is disposed.
    /// </summary>
    /// <param name="picture">The picture; the pipeline's to dispose when taken.</param>
    /// <returns>False when the pipeline has stopped sending; the picture then stays the caller's.</returns>
    /// <exception cref="InvalidOperationException">The pipeline does not send.</exception>
    public bool TrySendAgain(in OwnedVideoFrame picture)
    {
        if (Send is null)
        {
            throw new InvalidOperationException("The pipeline does not send.");
        }

        return Send.TrySendAgain(picture);
    }

    /// <summary>
    /// Gives a copy of the source's picture to another pipeline that sends the same source beside this one, for
    /// <see cref="TrySendAgain"/>: a source that stands still would write it nothing. It is given once, from the encode thread, as soon as
    /// the pipeline has a picture; never when it is disposed before.
    /// </summary>
    /// <param name="receiver">Takes the copy, which is its to dispose. It must not block.</param>
    /// <exception cref="InvalidOperationException">The pipeline does not send.</exception>
    public void SharePicture(Action<OwnedVideoFrame> receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        if (Send is null)
        {
            throw new InvalidOperationException("The pipeline does not send.");
        }

        Send.SharePicture(receiver);
    }

    /// <summary>
    /// Disposes the pipeline as <see cref="DisposeAsync"/> does, and gives the newest picture its sending side still held, for
    /// a pipeline that takes its place: a still picture is then not lost with the sender. Not for the pipeline's own threads.
    /// </summary>
    /// <returns>The picture, the caller's to dispose, or null when none was held.</returns>
    public async ValueTask<VideoHeldPicture?> DisposeTakingPictureAsync()
    {
        Send?.HoldPicture();
        await DisposeAsync().ConfigureAwait(false);
        return Send?.TakeHeld();
    }

    /// <summary>
    /// Stops the pipeline and completes <see cref="InboundVideo"/>. Once it has returned, nothing more is sent on the sender,
    /// which has no observer or clock of the pipeline any more, and, when the returned task has completed, no sink or codec is
    /// called and the codecs are disposed. The sender, the receiver and their transport are not disposed.
    /// </summary>
    /// <remarks>
    /// The pipeline's own threads do not wait for each other both ways, so that neither can block the other. Called from the
    /// encoder, the task has completed at once: a sink call under way may still be ending. Called from the sink, it completes
    /// when the encode thread has ended, and the decode thread ends after the sink's call.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        // In stepped mode there are no threads, and the thread that is stepping is the caller.
        bool fromEncoder = encodeThread?.IsCurrent ?? Send is { IsStepping: true };
        bool fromSink = decodeThread?.IsCurrent ?? Receive is { IsStepping: true };
        // Every caller, not only the first: none returns while a send or a new sink call can still follow.
        Send?.Stop();
        Receive?.Stop();
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Shutdown();
            _ = FinishAsync();
        }

        if (fromEncoder)
        {
            return ValueTask.CompletedTask;
        }

        if (fromSink)
        {
            return encodeThread is { } encoding ? new ValueTask(encoding.Ended) : ValueTask.CompletedTask;
        }

        return new ValueTask(ended.Task);
    }

    /// <summary>Stepped mode: whether the receive half asked for a step since the last call.</summary>
    internal bool TakeReceiveWake() => Interlocked.Exchange(ref receiveWoken, 0) != 0;

    /// <summary>Stepped mode: whether the send half asked for a step since the last call.</summary>
    internal bool TakeSendWake() => Interlocked.Exchange(ref sendWoken, 0) != 0;

    private void WakeDecoder()
    {
        if (decodeThread is { } thread)
        {
            thread.Signal();
        }
        else
        {
            Volatile.Write(ref receiveWoken, 1);
        }
    }

    private void WakeEncoder()
    {
        if (encodeThread is { } thread)
        {
            thread.Signal();
        }
        else
        {
            Volatile.Write(ref sendWoken, 1);
        }
    }

    private void Activate(VideoPipelineOptions options)
    {
        if (receiver is not null)
        {
            VideoPipelineLog.ReceiveStarted(logger, options.Playout.IsSmoothed ? "smoothed" : "immediate");
            receiver.RepairHorizon = RepairHorizon;
            receiver.KeyFrameNeeded += repairFailed;
        }

        if (Send is not null)
        {
            VideoPipelineLog.SendStarted(logger);
        }

        if (options.Stepped)
        {
            return;
        }

        // A thread is known before it starts, so that no wake is lost, and forgotten again when it does not start.
        if (Receive is { } receiving)
        {
            var thread = new VideoPipelineThread(
                receiving,
                options.TimeProvider,
                "HPD video decode",
                receiving.Close,
                exception => VideoPipelineLog.ReceiveFailed(logger, exception.GetType().Name));
            decodeThread = thread;
            try
            {
                thread.Start();
            }
            catch
            {
                decodeThread = null;
                throw;
            }

            receiveLoop = Task.Run(() => ReceiveAsync(receiving, options.ReceiveFailed, stop.Token));
        }

        if (Send is { } sendHalf)
        {
            var thread = new VideoPipelineThread(
                sendHalf,
                options.TimeProvider,
                "HPD video encode",
                sendHalf.Close,
                exception => VideoPipelineLog.SendFailed(logger, exception.GetType().Name));
            encodeThread = thread;
            try
            {
                thread.Start();
            }
            catch
            {
                encodeThread = null;
                throw;
            }
        }
    }

    // Ends both directions, once, after they were stopped; what a thread owns, it releases itself.
    private void Shutdown()
    {
        if (receiver is not null)
        {
            receiver.KeyFrameNeeded -= repairFailed;
        }

        stop.Cancel();
        if (decodeThread is { } decoding)
        {
            decoding.Stop();
        }
        else if (Receive is { IsStepping: false })
        {
            Receive.Close();
        }

        if (encodeThread is { } encoding)
        {
            encoding.Stop();
        }
        else if (Send is { IsStepping: false })
        {
            Send.Close();
        }
    }

    // The disposal of OutboundVideo.
    private ValueTask StopSendingAsync(VideoSendHalf half)
    {
        bool fromEncoder = encodeThread?.IsCurrent ?? half.IsStepping;
        half.Stop();
        if (encodeThread is not { } encoding)
        {
            if (!half.IsStepping)
            {
                half.Close();
            }

            return ValueTask.CompletedTask;
        }

        encoding.Stop();
        return fromEncoder ? ValueTask.CompletedTask : new ValueTask(encoding.Ended);
    }

    private async Task ReceiveAsync(VideoReceiveHalf receiving, Action? failed, CancellationToken cancellationToken)
    {
        try
        {
            while (await receiver!.ReadAsync(cancellationToken).ConfigureAwait(false) is { } next)
            {
                using RtpIncomingPacket packet = next;
                try
                {
                    receiving.OnPacket(packet);
                }
                catch (Exception exception)
                {
                    VideoPipelineLog.ReceiveFailed(logger, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            VideoPipelineLog.ReceiveFailed(logger, exception.GetType().Name);
            failed?.Invoke();
        }
    }

    private async Task FinishAsync()
    {
        try
        {
            await receiveLoop.ConfigureAwait(false);
            if (decodeThread is { } decoding)
            {
                await decoding.Ended.ConfigureAwait(false);
            }

            if (encodeThread is { } encoding)
            {
                await encoding.Ended.ConfigureAwait(false);
            }

            // What was delivered can still be read; then the reader sees the end.
            pipe?.Complete();
            stop.Dispose();
        }
        finally
        {
            ended.SetResult();
        }
    }

    private sealed class OutboundSink(VideoPipeline owner, VideoSendHalf half) : IVideoSink
    {
        public bool TryWrite(in VideoFrame frame) => half.TryWrite(frame);

        public bool TryWrite(in OwnedVideoFrame frame) => half.TryWrite(frame);

        public ValueTask DisposeAsync() => owner.StopSendingAsync(half);
    }
}
