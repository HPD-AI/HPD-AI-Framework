#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Pipeline;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.Rtp;

/// <summary>Which video of a call a <see cref="RtpVideoChannel"/> carries.</summary>
public enum RtpVideoRole
{
    /// <summary><see cref="Call.Video"/>: a camera, or an avatar. It gives way first on a bad path.</summary>
    Camera,

    /// <summary><see cref="Call.Screen"/>: a screen share, sent before the camera on a bad path.</summary>
    Screen
}

/// <summary>
/// Joins one <see cref="CallVideo"/> to the video pipelines of the video section that carries it now: one that receives,
/// made when a negotiation first lets the call receive, and one that sends, made with the first frame written while the call
/// can send. It names no signaling: the call kind says what was negotiated (<see cref="UpdateAsync"/>) and when the
/// transport can carry media (<see cref="Start"/>), and disposes it before it disposes the transport.
/// </summary>
/// <remarks>
/// <para>
/// A direction that ends keeps its pipeline idle, so that a camera that comes back is quick. A sender or receiver other than
/// the one before, which is another section, gets new pipelines; the counters of the old ones stay in
/// <see cref="CallVideo.Statistics"/>. A pipeline that fails ends that direction for good, and neither ends the call nor
/// touches its audio.
/// </para>
/// <para>All members may be called from any thread; <see cref="UpdateAsync"/> and disposal one at a time.</para>
/// </remarks>
public sealed class RtpVideoChannel : IAsyncDisposable
{
    private readonly CallVideoRoute route;
    private readonly RtpVideoOptions options;
    private readonly VideoSendOptions send;
    private readonly RtpVideoRole role;
    private readonly RtpVideoBudget budget;
    private readonly RtpCaptureTimeline captureTimeline;
    private readonly TimeProvider time;
    private readonly ILoggerFactory? loggerFactory;
    private readonly CancellationTokenSource stop = new();

    // The channel's state. The route's methods are called under it, so nothing the route calls under its video's lock takes it.
    private readonly Lock gate = new();

    // The counters, which the route reads under its video's lock: the pipelines that count, and what the disposed ones counted.
    private readonly Lock counting = new();
    private readonly List<Counted> counted = [];
    private VideoStatistics retired = new() { Outbound = new VideoOutboundStatistics { Encodings = [] } };
    private Meter inboundBytes;
    private Meter outboundBytes;
    private Meter sourceFrames;
    private Meter decodedFrames;

    private RtpVideoMediaMap? map;
    private RtpSender? sender;
    private RtpReceiver? receiver;
    private Counted? receiving;
    private Counted? sending;
    private bool running;
    private bool receiveFailed;
    private bool sendFailed;
    private bool disposed;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task sendLoop = Task.CompletedTask;
    private Task retiring = Task.CompletedTask;

    /// <summary>Initializes the channel of one video of a call.</summary>
    /// <param name="route">The video's route, from <see cref="Call.SupportVideo"/>.</param>
    /// <param name="options">The call's video options.</param>
    /// <param name="role">Which video it is.</param>
    /// <param name="budget">What the videos of the call share; one per call.</param>
    /// <param name="captureTimeline">The timeline of what the call receives, the one its audio has too.</param>
    /// <param name="time">The clock of the pipelines.</param>
    /// <param name="loggerFactory">The factory of the pipelines' loggers, or null.</param>
    public RtpVideoChannel(
        CallVideoRoute route,
        RtpVideoOptions options,
        RtpVideoRole role,
        RtpVideoBudget budget,
        RtpCaptureTimeline captureTimeline,
        TimeProvider time,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(captureTimeline);
        ArgumentNullException.ThrowIfNull(time);
        this.route = route;
        this.options = options;
        this.role = role;
        this.budget = budget;
        this.captureTimeline = captureTimeline;
        this.time = time;
        this.loggerFactory = loggerFactory;
        send = role == RtpVideoRole.Camera
            ? options.Send
            : options.ScreenSend with { ContentHint = options.ScreenSend.ContentHint ?? VideoContentHint.Detail };
        route.SetStatisticsSource(ReadStatistics);
    }

    /// <summary>
    /// Gets the priority of the video's RTP sender: the camera gives way first, then the screen; audio is above both.
    /// </summary>
    public static RtpPriority PriorityOf(RtpVideoRole role) => role == RtpVideoRole.Camera ? RtpPriority.Low : RtpPriority.Medium;

    /// <summary>
    /// Takes what a negotiation says now: the media map of the section, and its sender and receiver, whose negotiated state is
    /// already applied to the transport; all null when no section carries the video.
    /// </summary>
    /// <returns>A task that completes when the pipelines this replaced are disposed.</returns>
    public Task UpdateAsync(RtpVideoMediaMap? map, RtpSender? sender, RtpReceiver? receiver)
    {
        lock (gate)
        {
            if (disposed)
            {
                return Task.CompletedTask;
            }

            if (!ReferenceEquals(sender, this.sender))
            {
                DropSendingLocked();
                this.sender = sender;
                if (sender is not null)
                {
                    RtpSendParameters parameters = sender.GetParameters();
                    sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Priority = PriorityOf(role) }] });
                }
            }

            if (!ReferenceEquals(receiver, this.receiver))
            {
                DropReceivingLocked();
                this.receiver = receiver;
            }

            this.map = map;
            if (map is not null)
            {
                receiving?.Pipeline.Update(map);
                sending?.Pipeline.Update(map);
            }

            ApplyLocked();
            return retiring;
        }
    }

    /// <summary>Lets the pipelines run: the transport has its keys and its path.</summary>
    public void Start()
    {
        lock (gate)
        {
            if (disposed || running)
            {
                return;
            }

            running = true;
            ApplyLocked();
            sendLoop = Task.Run(() => SendAsync(stop.Token));
        }
    }

    /// <summary>Disposes the pipelines, which keep their counters in <see cref="CallVideo.Statistics"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        Task loop;
        Task disposing;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            DropSendingLocked();
            DropReceivingLocked();
            loop = sendLoop;
            disposing = retiring;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        await disposing.ConfigureAwait(false);
        stop.Dispose();
    }

    // What the state is now, and the receiving pipeline it needs. Called with the gate held.
    private void ApplyLocked()
    {
        bool canReceive = map is { CanReceive: true } && receiver is not null && !receiveFailed;

        // Told before the pipeline starts, so that the video takes its first frame.
        PublishLocked();
        if (canReceive && running && receiving is null)
        {
            StartReceivingLocked();
        }

        if (sending is { } video && map is { CanSend: true })
        {
            budget.Start(this, sender!, Weight);
        }
        else
        {
            budget.Stop(this);
        }

        changed.TrySetResult();
        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private int Weight => role == RtpVideoRole.Camera ? 1 : 2;

    private void PublishLocked()
    {
        bool canSend = map is { CanSend: true } && sender is not null && !sendFailed;
        route.SetState(new CallVideoState
        {
            CanReceive = map is { CanReceive: true } && receiver is not null && !receiveFailed,
            CanSend = canSend,
            IsSendPaused = !running || (sending?.Pipeline.IsSendPaused ?? false),
        });
    }

    private void StartReceivingLocked()
    {
        var next = new Counted(receiver, null);
        VideoPipeline pipeline;
        try
        {
            pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Receiver = receiver,
                MediaMap = map!,
                Codecs = options.Codecs,
                InboundSink = route.InboundSink,
                Playout = options.Playout,
                CaptureTimeline = captureTimeline,
                ReceiveFailed = () => _ = Task.Run(() => Fail(next, sendingSide: false)),
                TimeProvider = time,
                LoggerFactory = loggerFactory,
            });
        }
        catch (Exception)
        {
            // The pipeline has said why in its log, or the options did not fit the section: the direction is over.
            receiveFailed = true;
            route.FailReceive();
            return;
        }

        next.Pipeline = pipeline;
        receiving = next;
        lock (counting)
        {
            counted.Add(next);
        }

        route.AttachReceiver(pipeline.RequestKeyFrame);
    }

    private void StartSendingLocked()
    {
        var next = new Counted(null, sender);
        VideoPipeline pipeline;
        try
        {
            pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = sender,
                Send = send,
                MediaMap = map!,
                Codecs = options.Codecs,
                SendPausedChanged = OnSendPausedChanged,
                SendFailed = () => _ = Task.Run(() => Fail(next, sendingSide: true)),
                TimeProvider = time,
                LoggerFactory = loggerFactory,
            });
        }
        catch (Exception)
        {
            sendFailed = true;
            route.FailSend();
            return;
        }

        next.Pipeline = pipeline;
        sending = next;
        lock (counting)
        {
            counted.Add(next);
        }

        budget.Start(this, sender!, Weight);
        route.AttachSender(pipeline.OutboundVideo, pipeline.ForceKeyFrame);
        PublishLocked();
    }

    private void OnSendPausedChanged()
    {
        lock (gate)
        {
            if (!disposed)
            {
                PublishLocked();
            }
        }
    }

    private void Fail(Counted failed, bool sendingSide)
    {
        lock (gate)
        {
            if (disposed || !ReferenceEquals(sendingSide ? sending : receiving, failed))
            {
                return;
            }

            if (sendingSide)
            {
                sendFailed = true;
                DropSendingLocked();
                route.FailSend();
            }
            else
            {
                receiveFailed = true;
                DropReceivingLocked();
                route.FailReceive();
            }

            ApplyLocked();
        }
    }

    // The first picture written while the call can send starts the sending pipeline: a call that never writes video has no encoder.
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await route.WaitForFrameToSendAsync(cancellationToken).ConfigureAwait(false))
            {
                Task wait;
                lock (gate)
                {
                    if (disposed || sendFailed)
                    {
                        return;
                    }

                    wait = changed.Task;
                    if (sending is null && sender is not null && map is { CanSend: true })
                    {
                        StartSendingLocked();
                        continue;
                    }
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void DropSendingLocked()
    {
        if (sending is { } old)
        {
            sending = null;
            budget.Stop(this);
            route.AttachSender(null, null);
            Retire(old);
        }
    }

    private void DropReceivingLocked()
    {
        if (receiving is { } old)
        {
            receiving = null;
            route.AttachReceiver(null);
            Retire(old);
        }
    }

    // Disposed outside every lock; its counters go on being read until they are final and added to the retired ones.
    private void Retire(Counted old)
    {
        Task before = retiring;
        retiring = Task.Run(async () =>
        {
            await before.ConfigureAwait(false);
            await old.Pipeline.DisposeAsync().ConfigureAwait(false);
            lock (counting)
            {
                retired = Add(retired, Read(old), live: false);
                counted.Remove(old);
            }
        });
    }

    private VideoStatistics ReadStatistics()
    {
        lock (counting)
        {
            VideoStatistics total = retired;
            foreach (Counted one in counted)
            {
                total = Add(total, Read(one), live: true);
            }

            long now = time.GetTimestamp();
            VideoInboundStatistics inbound = total.Inbound;
            VideoEncodingStatistics? encoding = total.Outbound.Encodings.Count > 0 ? total.Outbound.Encodings[0] : null;
            long bytesReceived = 0;
            long octetsSent = 0;
            long decoded = 0;
            long captured = 0;
            foreach (Counted one in counted)
            {
                VideoPipelineStatistics statistics = one.Pipeline.Statistics;
                decoded += statistics.Receive?.FramesDecoded ?? 0;
                captured += statistics.Send?.FramesCaptured ?? 0;
                bytesReceived += one.Receiver?.Statistics.BytesReceived ?? 0;
                octetsSent += one.Sender?.GetStatistics(0).OctetCount ?? 0;
            }

            double? incoming = inboundBytes.Sample(bytesReceived, now, time);
            double? outgoing = outboundBytes.Sample(octetsSent, now, time);
            return total with
            {
                Inbound = inbound with
                {
                    FrameRate = decodedFrames.Sample(decoded, now, time) ?? 0,
                    Bitrate = incoming is { } arriving ? (long)(arriving * 8) : null,
                },
                Outbound = new VideoOutboundStatistics
                {
                    Source = total.Outbound.Source with { FrameRate = sourceFrames.Sample(captured, now, time) ?? 0 },
                    Encodings = encoding is null
                        ? []
                        : [encoding with { Bitrate = encoding.Active && outgoing is { } leaving ? (long)(leaving * 8) : null }],
                },
            };
        }
    }

    private VideoStatistics Read(Counted one)
    {
        VideoPipelineStatistics statistics = one.Pipeline.Statistics;
        var result = new VideoStatistics { Outbound = new VideoOutboundStatistics { Encodings = [] } };
        if (statistics.Receive is { } inbound)
        {
            result = result with
            {
                Inbound = new VideoInboundStatistics
                {
                    Frames = inbound.FramesReceived,
                    DroppedFrames = inbound.FramesDropped,
                    KeyFrames = inbound.KeyFramesDecoded,
                    FreezeCount = inbound.FreezeCount,
                    TotalFreezesDuration = inbound.TotalFreezesDuration,
                    Width = inbound.FrameWidth,
                    Height = inbound.FrameHeight,
                    Codec = MimeType(inbound.Encoding),
                },
            };
        }

        if (statistics.Send is { } outbound)
        {
            result = result with
            {
                Outbound = new VideoOutboundStatistics
                {
                    Source = new VideoSourceStatistics
                    {
                        SkippedFrames = outbound.FramesSkippedReplaced + outbound.FramesSkippedPaused + outbound.FramesSkippedQueue +
                            outbound.FramesSkippedFrameRate + outbound.FramesSkippedEncoder,
                    },
                    Encodings =
                    [
                        new VideoEncodingStatistics
                        {
                            Ssrc = one.Sender!.CurrentEncoding(0).Ssrc!.Value,
                            Active = one.Pipeline.MediaMap.CanSend && !one.Pipeline.IsSendPaused,
                            Codec = MimeType(one.Pipeline.MediaMap.SendFormat.Encoding),
                            Frames = outbound.FramesEncoded,
                            KeyFrames = outbound.KeyFramesEncoded,
                            Width = outbound.FrameWidth,
                            Height = outbound.FrameHeight,
                            QualityLimitation = outbound.QualityLimitationReason switch
                            {
                                VideoQualityLimitationReason.Cpu => VideoQualityLimitation.Cpu,
                                VideoQualityLimitationReason.Bandwidth => VideoQualityLimitation.Bandwidth,
                                VideoQualityLimitationReason.Other => VideoQualityLimitation.Other,
                                _ => VideoQualityLimitation.None,
                            },
                        },
                    ],
                },
            };
        }

        return result;
    }

    // Counters add up; what describes a moment is that of what runs, and of the last to run when nothing does.
    private static VideoStatistics Add(VideoStatistics total, VideoStatistics next, bool live)
    {
        VideoInboundStatistics before = total.Inbound;
        VideoInboundStatistics now = next.Inbound;
        VideoInboundStatistics moment = now.Width != 0 || now.Codec is not null ? now : before;
        VideoEncodingStatistics? earlier = total.Outbound.Encodings.Count > 0 ? total.Outbound.Encodings[0] : null;
        VideoEncodingStatistics? later = next.Outbound.Encodings.Count > 0 ? next.Outbound.Encodings[0] : null;
        VideoEncodingStatistics? encoding = later ?? earlier;
        if (encoding is not null)
        {
            encoding = encoding with
            {
                Active = live && encoding.Active,
                Frames = (earlier?.Frames ?? 0) + (later?.Frames ?? 0),
                KeyFrames = (earlier?.KeyFrames ?? 0) + (later?.KeyFrames ?? 0),
                QualityLimitation = live ? encoding.QualityLimitation : VideoQualityLimitation.None,
            };
        }

        return new VideoStatistics
        {
            Inbound = new VideoInboundStatistics
            {
                Frames = before.Frames + now.Frames,
                DroppedFrames = before.DroppedFrames + now.DroppedFrames,
                KeyFrames = before.KeyFrames + now.KeyFrames,
                FreezeCount = before.FreezeCount + now.FreezeCount,
                TotalFreezesDuration = before.TotalFreezesDuration + now.TotalFreezesDuration,
                Width = moment.Width,
                Height = moment.Height,
                Codec = moment.Codec,
            },
            Outbound = new VideoOutboundStatistics
            {
                Source = new VideoSourceStatistics { SkippedFrames = total.Outbound.Source.SkippedFrames + next.Outbound.Source.SkippedFrames },
                Encodings = encoding is null ? [] : [encoding],
            },
        };
    }

    private static string? MimeType(VideoEncoding? encoding) => encoding switch
    {
        VideoEncoding.Vp8 => "video/VP8",
        VideoEncoding.H264 => "video/H264",
        _ => null,
    };

    // One pipeline and what carries it, whose counters it shares.
    private sealed class Counted(RtpReceiver? receiver, RtpSender? sender)
    {
        public VideoPipeline Pipeline { get; set; } = null!;

        public RtpReceiver? Receiver { get; } = receiver;

        public RtpSender? Sender { get; } = sender;
    }

    // A count's rate over at least a second, measured when the statistics are read.
    private struct Meter
    {
        private long at;
        private long last;
        private double? rate;

        public double? Sample(long total, long now, TimeProvider time)
        {
            if (at == 0)
            {
                (at, last) = (now, total);
                return rate;
            }

            TimeSpan elapsed = time.GetElapsedTime(at, now);
            if (elapsed >= TimeSpan.FromSeconds(1))
            {
                rate = Math.Max(0, total - last) / elapsed.TotalSeconds;
                (at, last) = (now, total);
            }

            return rate;
        }
    }
}
