#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Pipeline;

/// <summary>
/// The video of one media section, received: packets become whole frames, only frames whose references were decoded reach
/// the decoder, and the pipeline asks the peer for a keyframe by itself while the picture needs one.
/// </summary>
/// <remarks>
/// A receive loop on the thread pool assembles frames; a thread of the pipeline's own decodes and delivers them. All members
/// are safe to call from any thread, the sink's calls included.
/// </remarks>
public sealed class VideoPipeline : IAsyncDisposable
{
    // Long enough to repair a large keyframe while it arrives (design section 5.5).
    private static readonly TimeSpan RepairHorizon = TimeSpan.FromSeconds(3);

    private readonly RtpReceiver receiver;
    private readonly ILogger logger;
    private readonly BoundedVideoFramePipe? pipe;
    private readonly CancellationTokenSource stop = new();
    private readonly Action<RtpKeyFrameReason> repairFailed;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private VideoPipelineThread? decodeThread;
    private Task receiveLoop = Task.CompletedTask;
    private int disposed;
    private int woken;

    private VideoPipeline(VideoPipelineOptions options)
    {
        receiver = options.Receiver!;
        logger = options.LoggerFactory?.CreateLogger<VideoPipeline>() ?? (ILogger)NullLogger.Instance;
        VideoPipelineMetrics metrics = VideoPipelineMetrics.Get(options.MeterFactory);
        pipe = options.InboundSink is null ? new BoundedVideoFramePipe(options.InboundFrameCapacity) : null;
        Receive = new VideoReceiveHalf(options, options.InboundSink ?? pipe!, logger, metrics, WakeDecoder);
        repairFailed = _ => Receive.Need(VideoKeyFrameRequestReason.RepairOverflow);
    }

    /// <summary>
    /// Gets the decoded frames, newest kept when the reader falls behind; null when
    /// <see cref="VideoPipelineOptions.InboundSink"/> is set. It ends when the pipeline is disposed.
    /// </summary>
    public IVideoSource? InboundVideo => pipe;

    /// <summary>Gets the media map in force.</summary>
    public RtpVideoMediaMap MediaMap => Receive.MediaMap;

    /// <summary>Gets what the pipeline has done.</summary>
    public VideoPipelineStatistics Statistics
    {
        get
        {
            VideoPipelineStatistics statistics = Receive.Statistics();
            return pipe is null ? statistics : statistics with { FramesDropped = statistics.FramesDropped + pipe.DroppedFrameCount };
        }
    }

    internal VideoReceiveHalf Receive { get; }

    /// <summary>Starts the pipeline.</summary>
    /// <param name="options">The options; they are validated up front.</param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public static VideoPipeline Start(VideoPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var pipeline = new VideoPipeline(options);
        pipeline.Activate(options);
        return pipeline;
    }

    /// <summary>
    /// Takes the media map of a renegotiation. A stream whose format the new map keeps goes on; another starts again with
    /// the next packet. The transport's own state (<see cref="RtpTransport.Apply"/>) is the caller's to update.
    /// </summary>
    public void Update(RtpVideoMediaMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Receive.Update(map);
    }

    /// <summary>
    /// Asks the peer for a keyframe, for an application that lost its place. The request is repeated until a keyframe is
    /// decoded.
    /// </summary>
    public void RequestKeyFrame()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        Receive.Need(VideoKeyFrameRequestReason.Application);
    }

    /// <summary>
    /// Stops the pipeline and completes <see cref="InboundVideo"/>; no sink is called after it returns. Called from the sink,
    /// it returns at once, and the decode thread ends after the sink's call. The receiver and its transport are not disposed.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        // The thread that would have to end first is the caller's own.
        bool fromOwnThread = decodeThread?.IsCurrent ?? Receive.IsStepping;
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Receive.Stop();
            receiver.KeyFrameNeeded -= repairFailed;
            stop.Cancel();
            if (decodeThread is null)
            {
                if (!Receive.IsStepping)
                {
                    Receive.Close();
                }
            }
            else
            {
                decodeThread.Stop();
            }

            _ = FinishAsync();
        }

        return fromOwnThread ? ValueTask.CompletedTask : new ValueTask(ended.Task);
    }

    /// <summary>Stepped mode: whether the receive half asked for a step since the last call.</summary>
    internal bool TakeWake() => Interlocked.Exchange(ref woken, 0) != 0;

    private void WakeDecoder()
    {
        if (decodeThread is { } thread)
        {
            thread.Signal();
        }
        else
        {
            Volatile.Write(ref woken, 1);
        }
    }

    private void Activate(VideoPipelineOptions options)
    {
        receiver.RepairHorizon = RepairHorizon;
        receiver.KeyFrameNeeded += repairFailed;
        VideoPipelineLog.ReceiveStarted(logger, options.Playout.IsSmoothed ? "smoothed" : "immediate");
        if (options.Stepped)
        {
            return;
        }

        decodeThread = new VideoPipelineThread(
            Receive,
            options.TimeProvider,
            "HPD video decode",
            Receive.Close,
            exception => VideoPipelineLog.ReceiveFailed(logger, exception.GetType().Name));
        decodeThread.Start();
        receiveLoop = Task.Run(() => ReceiveAsync(stop.Token));
    }

    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await receiver.ReadAsync(cancellationToken).ConfigureAwait(false) is { } next)
            {
                using RtpIncomingPacket packet = next;
                try
                {
                    Receive.OnPacket(packet);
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
        }
    }

    private async Task FinishAsync()
    {
        try
        {
            await receiveLoop.ConfigureAwait(false);
            if (decodeThread is { } thread)
            {
                await thread.Ended.ConfigureAwait(false);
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
}
