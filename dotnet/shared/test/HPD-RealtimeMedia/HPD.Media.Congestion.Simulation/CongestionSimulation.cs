#nullable enable

using HPD.Media.Congestion;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Video.Pipeline;
using SimTransport = HPD.Media.RtpTransport.RtpTransport;

namespace HPD.Media.Congestion.Simulation;

/// <summary>One sample of the run, taken every 50 ms.</summary>
/// <param name="At">The time since the start of the run.</param>
/// <param name="Target">The sending transport's target in bit/s.</param>
/// <param name="Pacing">The pacing rate in bit/s.</param>
/// <param name="State">The estimate's state.</param>
/// <param name="Limit">What bounds the target.</param>
/// <param name="QueueDelay">The bottleneck queue's delay.</param>
/// <param name="AudioBitrate">The audio rate allocated, in bit/s.</param>
/// <param name="VideoBitrate">The video rate allocated, in bit/s.</param>
/// <param name="LossFraction">The loss fraction the controller's loss estimate used.</param>
public readonly record struct SimulationSample(
    TimeSpan At,
    long Target,
    long Pacing,
    BandwidthState State,
    BandwidthLimit Limit,
    TimeSpan QueueDelay,
    long AudioBitrate,
    long VideoBitrate,
    double LossFraction);

/// <summary>An RTP packet of the sender that the path did not carry.</summary>
/// <param name="At">The time since the start of the run at which it entered the path.</param>
/// <param name="Ssrc">Its SSRC.</param>
/// <param name="QueueDrop">True when the bottleneck queue dropped it, false for random or burst loss.</param>
public readonly record struct SimulationLoss(TimeSpan At, uint Ssrc, bool QueueDrop);

/// <summary>A verdict of the circuit breaker, with the time it was returned.</summary>
/// <param name="At">The time since the start of the run.</param>
/// <param name="Verdict">The verdict.</param>
public readonly record struct BreakerEvent(TimeSpan At, CircuitBreakerVerdict Verdict);

/// <summary>
/// The network simulator of design section 12.2, end to end: two real <see cref="RtpTransport"/> instances on a fake clock, joined by a model of the
/// path (a bottleneck with a drop-tail queue, delay and jitter, random and Gilbert-Elliott loss, a competing AIMD flow, capacity steps, and windows in
/// which feedback or all RTCP is lost on the way back). The sender, <c>A</c>, has an audio sender and a synthetic 30 fps video-kind stream
/// (<c>AddSender</c>) that follow the transport's allocation, paced at the controller's rates, with probe clusters and padding built by the
/// transport; the receiver, <c>B</c>, answers with transport-cc or RFC 8888 feedback, NACKs and receiver reports of its own. Everything runs on a
/// <see cref="TimeProvider"/> that only the simulation moves. With <see cref="SimulationOptions.VideoPipelines"/> the video stream is that of a real
/// <see cref="VideoPipeline"/> at each end, in stepped mode, in place of the synthetic one.
/// </summary>
/// <remarks>
/// <para>
/// <b>Determinism.</b> The simulation moves fake time to the next moment something is due (a timer of a transport, a datagram arriving, a source
/// ticking), lets the egress loops of both transports finish what that moment made them do (it waits until they are parked, on whatever pool thread they
/// run), and only then takes the datagrams they sent. A packet therefore leaves at exactly the fake time its pacer released it at, whatever the speed of the
/// machine, and a run depends only on the seed.
/// </para>
/// <para>
/// <b>Pipelines.</b> Both halves are stepped after everything that happens and at the times their steps ask for, so no wake-up from a pool thread
/// decides when they work, and a keyframe request the transport hands over on the pool is waited for. What is left to chance is the codec's own:
/// a multithreaded encoder need not produce the same bytes twice, and the RTP timestamp offset is random (it changes no decision).
/// </para>
/// <para>
/// <b>No packets are kept.</b> Datagrams are plain RTP (no SRTP): the transports are the real ones, their keying is not under test here.
/// </para>
/// </remarks>
public sealed class CongestionSimulation : IDisposable
{
    /// <summary>The SSRC of the audio sender.</summary>
    public const uint AudioSsrc = 0xA0A0A001;

    /// <summary>The SSRC of the synthetic video-kind sender.</summary>
    public const uint VideoSsrc = 0xA0A0A002;

    private const byte AudioPayloadType = 111;
    private const byte G711PayloadType = 0;
    private const byte VideoPayloadType = 96;
    private const byte VideoRtxPayloadType = 97;
    private const int VideoClockRate = 90_000;

    private readonly SimulationOptions options;
    private readonly SimulationClock clock = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    private readonly PriorityQueue<Action, (long Time, long Order)> events = new();
    private readonly Random random;
    private readonly List<SimulationSample> samples = [];
    private readonly List<BreakerEvent> breakerEvents = [];
    private readonly Link link;
    private readonly CompetingFlow? competing;
    private readonly SimulationPath pathA = new();
    private readonly SimulationPath pathB = new();
    private readonly SimTransport sender;
    private readonly SimTransport receiver;
    private readonly RtpSender? audioSender;
    private readonly RtpSender? videoSender;
    private readonly AllocationObserver audioObserver = new();
    private readonly AllocationObserver videoObserver = new();
    private readonly VideoPipeline? sendingPipeline;
    private readonly VideoPipeline? receivingPipeline;

    // The receiving pipelines of the larger sizes, and when each receiving one's next step is due.
    private readonly List<VideoPipeline> largerPipelines = [];
    private readonly List<RtpReceiver> largerReceivers = [];
    private readonly RtpReceiver? videoInbound;
    private readonly List<SimulationLoss> losses = [];
    private long? sendDue;
    private long? receiveDue;
    private int sourceIndex;
    private readonly System.Collections.Concurrent.ConcurrentQueue<RtpTransportAlert> alerts = new();
    private readonly List<(TimeSpan At, byte[] Datagram)> sentDatagrams = [];
    private readonly long audioMaxBitrate;
    private readonly long start;

    private long order;
    private long forwardOrderUs;
    private long reverseOrderUs;
    private bool gilbertBad;
    private long videoFrameIndex;
    private uint audioTimestamp;
    private uint videoTimestamp;
    private CircuitBreakerState lastBreakerState;
    private long deliveredBytes;
    private long mediaPathLosses;
    private long mediaQueueDrops;
    private bool disposed;

    /// <summary>Creates the simulation. Nothing runs until <see cref="RunUntil"/>.</summary>
    /// <param name="options">The scenario.</param>
    public CongestionSimulation(SimulationOptions options)
    {
        this.options = options;
        SimulatedVideoPipelines? pipelines = options.VideoPipelines;
        if (pipelines is not null && !options.Video)
        {
            throw new ArgumentException("Video pipelines need the video stream.", nameof(options));
        }

        random = new Random(options.Seed);
        clock.MoveTo(TimeSpan.FromSeconds(1).Ticks);
        start = Now;
        link = new Link(options.CapacityBitsPerSecond, options.CapacitySteps, options.QueueLimit, options.QueueLimitFollowsCapacity, options.LinkPauses) { Origin = start };

        var transportRandom = new Random(unchecked((options.Seed * 7919) + 13));
        var receiverRandom = new Random(unchecked((options.Seed * 104729) + 29));
        sender = SimTransport.Create(new RtpTransportOptions
        {
            Path = pathA,
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = clock,
            CanonicalName = "simulation-sender",
            RandomSource = () => transportRandom.NextDouble(),
            MeterFactory = options.MeterFactory,
            LoggerFactory = options.LoggerFactory,
            Alert = alert => alerts.Enqueue(alert),
            Pacer = options.PacerMaxQueueTime is { } limit ? new RtpPacerOptions { MaxQueueTime = limit } : new RtpPacerOptions(),
            VideoRetransmission = options.VideoResendAge is { } age ? RtpRetransmissionOptions.VideoDefault with { MaxAge = age } : RtpRetransmissionOptions.VideoDefault,
            Congestion = new RtpCongestionOptions
            {
                FixedRate = options.FixedSendRate,
                CircuitBreaker = new RtpCircuitBreakerOptions { Arming = options.Arming, DisabledForTesting = !options.CircuitBreaker }
            }
        });
        receiver = SimTransport.Create(new RtpTransportOptions
        {
            Path = pathB,
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = clock,
            CanonicalName = "simulation-receiver",
            MeterFactory = options.MeterFactory,
            LoggerFactory = options.LoggerFactory,
            RandomSource = () => receiverRandom.NextDouble(),
            Congestion = new RtpCongestionOptions { CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } }
        });

        RtpRtcpFeedback mechanism = options.Feedback == SimulatedFeedback.TransportCc ? RtpRtcpFeedback.TransportCc : RtpRtcpFeedback.CongestionControlFeedback;
        RtpRtcpFeedback[] Feedback(RtpRtcpFeedback token)
        {
            if (options.Feedback == SimulatedFeedback.None)
            {
                return options.Repair ? [RtpRtcpFeedback.Nack] : [];
            }

            return options.Repair ? [RtpRtcpFeedback.Nack, token] : [token];
        }

        RtpRtcpFeedback[] audioFeedback = options.AudioFeedback ? Feedback(mechanism) : [];
        RtpCodecParameters audioCodec = options.Audio == SimulatedAudio.G711
            ? new RtpCodecParameters { PayloadType = G711PayloadType, MimeType = "audio/PCMU", ClockRate = 8000, Channels = 1, RtcpFeedback = audioFeedback }
            : new RtpCodecParameters { PayloadType = AudioPayloadType, MimeType = "audio/opus", ClockRate = 48000, Channels = 2, SdpFmtpLine = "minptime=10;useinbandfec=1", RtcpFeedback = audioFeedback };
        var videoCodec = new RtpCodecParameters { PayloadType = VideoPayloadType, MimeType = "video/VP8", ClockRate = VideoClockRate, RtcpFeedback = Feedback(mechanism) };
        var rtxCodec = new RtpCodecParameters { PayloadType = VideoRtxPayloadType, MimeType = "video/rtx", ClockRate = VideoClockRate, SdpFmtpLine = $"apt={VideoPayloadType}" };
        int sizes = 1 + (pipelines?.LargerSizeSinks.Count ?? 0);
        List<RtpHeaderExtension> extensions = sizes == 1 ? [new RtpHeaderExtension { Id = 4, Uri = RtpHeaderExtension.MidUri }] : [];
        if (options.Feedback == SimulatedFeedback.TransportCc)
        {
            extensions.Add(new RtpHeaderExtension { Id = 3, Uri = RtpHeaderExtension.TransportSequenceNumberUri });
        }

        bool hasAudio = options.Audio != SimulatedAudio.None;
        List<RtpSenderParameters> senderParameters = [];
        List<RtpReceiverParameters> receiverParameters = [];
        RtpReceiver? audioReceiver = null;
        RtpReceiver? videoReceiver = null;
        audioMaxBitrate = options.Audio == SimulatedAudio.G711 ? 64_000 : 32_000;
        if (hasAudio)
        {
            long min = options.Audio == SimulatedAudio.G711 ? 64_000 : 6_000;
            audioSender = sender.AddSender(new RtpSenderInit
            {
                Kind = RtpMediaKind.Audio,
                Ssrc = AudioSsrc,
                Encodings = [new RtpEncodingParameters { MaxBitrate = (int)audioMaxBitrate, Priority = RtpPriority.High }],
                Allocation = new RtpAllocationParameters { MinBitrate = min, PriorityBitrate = min, EnforceMinimum = true, Elastic = false }
            });
            audioSender.SetNextSequenceNumberForTesting(1000);
            audioSender.SetObserver(audioObserver);
            senderParameters.Add(new RtpSenderParameters { Sender = audioSender, Codec = audioCodec, Mid = "0" });
            audioReceiver = receiver.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
            receiverParameters.Add(new RtpReceiverParameters { Receiver = audioReceiver, Codecs = [audioCodec], Mid = "0", RemoteSources = [new RtpRemoteSource(AudioSsrc)] });
        }

        RtpVideoMediaMap? sendingMap = null;
        RtpVideoMediaMap? receivingMap = null;
        if (options.Video)
        {
            videoSender = sender.AddSender(new RtpSenderInit
            {
                Kind = RtpMediaKind.Video,
                Ssrc = VideoSsrc,

                // A pipeline sets the sender's allocation itself, and its encoding has no maximum of its own, so the maximum follows the picture.
                Encodings = sizes == 1
                    ? [new RtpEncodingParameters { MaxBitrate = pipelines is null ? (int)options.VideoMaxBitrate : null, Priority = RtpPriority.Low }]
                    : [.. Enumerable.Range(0, sizes).Select(static i => new RtpEncodingParameters { Rid = "q" + i, Priority = RtpPriority.Low })],
                Allocation = pipelines is null
                    ? new RtpAllocationParameters { MinBitrate = options.VideoMinBitrate, PriorityBitrate = options.VideoMinBitrate, EnforceMinimum = false, Elastic = true }
                    : null
            });
            videoReceiver = receiver.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
            if (pipelines is null)
            {
                videoSender.SetObserver(videoObserver);
                senderParameters.Add(new RtpSenderParameters { Sender = videoSender, Codec = videoCodec, Mid = "1", Rtx = options.Repair ? new RtpRtxParameters(VideoRtxPayloadType) : null });
            }
            else
            {
                RtpCodecParameters negotiated = videoCodec with
                {
                    MimeType = pipelines.MimeType,
                    SdpFmtpLine = pipelines.FmtpLine,
                    RtcpFeedback = [.. Feedback(mechanism), RtpRtcpFeedback.PictureLossIndication]
                };
                RtpVideoMediaMapSide side = new() { Codecs = options.Repair ? [negotiated, rtxCodec] : [negotiated] };
                sendingMap = Negotiate(side, RtpVideoNegotiationRole.Offerer, SdpMediaDirection.SendOnly);
                receivingMap = Negotiate(side, RtpVideoNegotiationRole.Answerer, SdpMediaDirection.RecvOnly);
                senderParameters.Add(sendingMap.CreateTransportParameters(videoSender, null).Senders[0] with { Mid = "1" });
            }
        }

        // The sender has a receiver of its own so that it reads the receiver's reports, as an endpoint does.
        RtpReceiver senderReceiver = sender.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        sender.Apply(new RtpTransportParameters
        {
            HeaderExtensions = extensions,
            Senders = senderParameters,
            Receivers = [new RtpReceiverParameters { Receiver = senderReceiver, Codecs = [audioCodec], Mid = "2" }]
        });

        if (videoReceiver is not null && videoSender is not null)
        {
            uint rtxSsrc = videoSender.GetParameters().Encodings[0].RtxSsrc ?? 0;
            RtpReceiverParameters video = receivingMap is null
                ? new RtpReceiverParameters { Receiver = videoReceiver, Codecs = [videoCodec, rtxCodec] }
                : receivingMap.CreateTransportParameters(null, videoReceiver).Receivers[0];
            receiverParameters.Add(video with { Mid = sizes == 1 ? "1" : null, RemoteSources = [new RtpRemoteSource(videoSender.GetParameters().Encodings[0].Ssrc ?? VideoSsrc, rtxSsrc)] });
            for (int i = 1; i < sizes; i++)
            {
                RtpEncodingParameters encoding = videoSender.GetParameters().Encodings[i];
                RtpReceiver larger = receiver.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
                largerReceivers.Add(larger);
                receiverParameters.Add(receivingMap!.CreateTransportParameters(null, larger).Receivers[0] with
                {
                    Mid = null,
                    RemoteSources = [new RtpRemoteSource(encoding.Ssrc!.Value, encoding.RtxSsrc ?? 0)]
                });
            }
        }

        receiver.Apply(new RtpTransportParameters { HeaderExtensions = extensions, Receivers = receiverParameters });

        if (pipelines is not null)
        {
            videoInbound = videoReceiver;
            sendingPipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = videoSender,
                KeepSizesAlive = pipelines.KeepSizesAlive,
                MediaMap = sendingMap!,
                Codecs = pipelines.Codecs,
                TimeProvider = clock,
                LoggerFactory = options.LoggerFactory,
                MeterFactory = options.MeterFactory,
                Stepped = true
            });
            receivingPipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Receiver = videoReceiver,
                MediaMap = receivingMap!,
                Codecs = pipelines.Codecs,
                InboundSink = pipelines.Sink,
                TimeProvider = clock,
                LoggerFactory = options.LoggerFactory,
                MeterFactory = options.MeterFactory,
                Stepped = true
            });
            for (int i = 0; i < largerReceivers.Count; i++)
            {
                largerPipelines.Add(VideoPipeline.Start(new VideoPipelineOptions
                {
                    Receiver = largerReceivers[i],
                    MediaMap = receivingMap!,
                    Codecs = pipelines.Codecs,
                    InboundSink = pipelines.LargerSizeSinks[i],
                    TimeProvider = clock,
                    LoggerFactory = options.LoggerFactory,
                    MeterFactory = options.MeterFactory,
                    Stepped = true
                }));
            }
        }

        if (options.CompetingFlow)
        {
            competing = new CompetingFlow(this);
        }

        long begin = Now;
        if (audioSender is not null)
        {
            Schedule(begin, AudioTick);
        }

        if (videoSender is not null)
        {
            Schedule(begin, pipelines is null ? VideoTick : SourceTick);
        }

        Schedule(begin, SampleTick);
        competing?.Start();
    }

    /// <summary>Gets the clock the simulation moves.</summary>
    public TimeProvider TimeProvider => clock;

    /// <summary>Gets the sending transport.</summary>
    public SimTransport Sender => sender;

    /// <summary>Gets the receiving transport.</summary>
    public SimTransport Receiver => receiver;

    /// <summary>Gets the sending transport's audio sender, or null.</summary>
    public RtpSender? AudioSender => audioSender;

    /// <summary>Gets the sending transport's video sender, or null.</summary>
    public RtpSender? VideoSender => videoSender;

    /// <summary>Gets the pipeline that sends on <see cref="VideoSender"/>, or null without <see cref="SimulationOptions.VideoPipelines"/>.</summary>
    public VideoPipeline? SendingPipeline => sendingPipeline;

    /// <summary>Gets the pipeline that receives the video, or null without <see cref="SimulationOptions.VideoPipelines"/>.</summary>
    public VideoPipeline? ReceivingPipeline => receivingPipeline;

    /// <summary>Gets the sender's RTP packets the path dropped or lost, in the order they entered it.</summary>
    public IReadOnlyList<SimulationLoss> Losses => losses;

    /// <summary>Gets the congestion controller of the sending transport.</summary>
    public CongestionController Controller => sender.Controller!;

    /// <summary>Gets the bitrate allocator of the sending transport.</summary>
    public BitrateAllocator Allocator => sender.Allocator;

    /// <summary>Gets the circuit breaker of the sending transport, or null when it is off.</summary>
    public RtcpCircuitBreaker? Breaker => sender.Breaker;

    /// <summary>Gets the round trip time of the sending transport's own measurement (SR and RR), or zero when none was made.</summary>
    public TimeSpan MeasuredRoundTrip => sender.MeasuredRoundTrip;

    /// <summary>Gets the alerts the sending transport raised, in order (they are raised on a pool thread, so a test waits for the one it expects).</summary>
    public IReadOnlyList<RtpTransportAlert> Alerts => [.. alerts];

    /// <summary>Gets every datagram the sender sent with the time it was sent, when <see cref="SimulationOptions.CaptureSent"/> is set.</summary>
    public IReadOnlyList<(TimeSpan At, byte[] Datagram)> SentDatagrams => sentDatagrams;

    /// <summary>Gets the samples taken so far.</summary>
    public IReadOnlyList<SimulationSample> Samples => samples;

    /// <summary>Gets the circuit breaker's actions other than <see cref="CircuitBreakerAction.None"/>, as the sending transport took them.</summary>
    public IReadOnlyList<BreakerEvent> BreakerEvents => breakerEvents;

    /// <summary>Gets a value indicating whether the breaker stopped the sending transport's RTP.</summary>
    public bool Stopped => sender.RtpStopped;

    /// <summary>Gets the bytes of the sender delivered by the bottleneck: RTP of every kind, padding and probes included.</summary>
    public long SenderBytesDelivered => deliveredBytes;

    /// <summary>Gets the bytes of the competing flow delivered.</summary>
    public long CompetingBytesDelivered => competing?.DeliveredBytes ?? 0;

    /// <summary>Gets the padding packets the sender transport built, probe packets excluded.</summary>
    public long PaddingPacketsSent => sender.Statistics.PaddingPacketsSent - sender.ProbePacketsSent;

    /// <summary>Gets the probe packets the sender transport built.</summary>
    public long ProbePacketsSent => sender.ProbePacketsSent;

    /// <summary>Gets the RTP packets lost in the path after the queue (random and burst loss).</summary>
    public long PathLosses => mediaPathLosses;

    /// <summary>Gets the RTP packets the bottleneck queue dropped.</summary>
    public long QueueDrops => mediaQueueDrops;

    /// <summary>Gets the media packets the sender transport sent: audio and video, repairs, padding and probes excluded.</summary>
    public long MediaPacketsSent => sender.Statistics.SentRtpPackets;

    /// <summary>Gets the time since the start of the run.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks((Now - start) * 10);

    internal long Now => clock.GetTimestamp() / 10;

    internal SimulationOptions Options => options;

    internal Link Bottleneck => link;

    internal long OneWayDelayUs => (long)options.OneWayDelay.TotalMilliseconds * 1000;

    /// <summary>Runs the simulation until <paramref name="until"/> has passed since the start.</summary>
    /// <param name="until">The time since the start.</param>
    public void RunUntil(TimeSpan until)
    {
        long endTicks = (start * 10) + until.Ticks;
        while (true)
        {
            long nextEvent = events.TryPeek(out _, out (long Time, long Order) head) ? head.Time * 10 : long.MaxValue;
            long nextTimer = clock.NextDue ?? long.MaxValue;
            long next = Math.Min(nextEvent, nextTimer);
            next = Math.Min(next, Math.Min(sendDue ?? long.MaxValue, receiveDue ?? long.MaxValue));
            if (next > endTicks)
            {
                break;
            }

            clock.MoveTo(next);
            if (sendDue <= next || receiveDue <= next)
            {
                Step();
            }

            // One callback at a time, and the egress loops parked after each: what a transport does at one fake instant then does not depend on
            // whether its pool thread ran before or after the next thing the simulation does (a rate change, a packet queued).
            while (true)
            {
                Hold();
                bool fired = clock.FireOneDue();
                Release();
                if (!fired)
                {
                    break;
                }

                Step();
            }

            while (events.TryPeek(out _, out (long Time, long Order) due) && due.Time * 10 <= clock.GetTimestamp())
            {
                events.TryDequeue(out Action? action, out _);
                Hold();
                action!();
                Release();
                Step();
            }
        }

        clock.MoveTo(endTicks);
        Step();
    }

    private void Step()
    {
        Settle();
        Collect();
        StepPipelines();
        PollBreaker();
    }

    // Every step a half says is due now is run, with what it queued on its way before the next.
    private void StepPipelines()
    {
        if (sendingPipeline is null || receivingPipeline is null)
        {
            return;
        }

        for (int round = 0; ; round++)
        {
            if (round == 1000)
            {
                throw new InvalidOperationException("A pipeline step is due again and again at one instant.");
            }

            long now = clock.GetTimestamp();
            Hold();
            sendDue = sendingPipeline.Send!.Step();
            Release();
            Settle();
            Collect();
            Hold();
            receiveDue = receivingPipeline.Receive!.Step();
            Release();
            Settle();
            Collect();
            foreach (VideoPipeline larger in largerPipelines)
            {
                Hold();
                long? due = larger.Receive!.Step();
                Release();
                Settle();
                Collect();
                receiveDue = receiveDue is { } first && due is { } other ? Math.Min(first, other) : receiveDue ?? due;
            }

            if (!(sendDue <= now) && !(receiveDue <= now))
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        sendingPipeline?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        receivingPipeline?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        foreach (VideoPipeline larger in largerPipelines)
        {
            larger.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        sender.DisposeAsync().AsTask().GetAwaiter().GetResult();
        receiver.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal void Schedule(long timeUs, Action action) => events.Enqueue(action, (timeUs, order++));

    // ---- time --------------------------------------------------------------------------------------------------------------

    // One action of the simulation at a time: the egress loops stay parked while it queues what it queues, and then see all of it. A loop that woke at
    // the first packet would send it before a more urgent one that the same action queues second, and the path's losses would fall on other packets.
    private void Hold()
    {
        sender.HoldEgress();
        receiver.HoldEgress();
    }

    private void Release()
    {
        sender.ReleaseEgress();
        receiver.ReleaseEgress();
    }

    /// <summary>Waits until both egress loops are parked: nothing either transport has queued could be sent at this fake time.</summary>
    private void Settle()
    {
        var spin = new SpinWait();
        long started = Environment.TickCount64;
        while (!(sender.EgressIdle && receiver.EgressIdle))
        {
            spin.SpinOnce(sleep1Threshold: -1);
            if (Environment.TickCount64 - started > 20_000)
            {
                throw new TimeoutException("An egress loop did not park.");
            }
        }
    }

    private void Collect()
    {
        foreach (byte[] datagram in pathA.Drain())
        {
            if (options.CaptureSent)
            {
                sentDatagrams.Add((Elapsed, datagram));
            }

            Forward(datagram);
        }

        foreach (byte[] datagram in pathB.Drain())
        {
            Reverse(datagram);
        }
    }

    private void PollBreaker()
    {
        if (sender.Breaker is not { } breaker)
        {
            return;
        }

        // The state moves normal -> reduced (a cut), reduced -> normal (the cut was lifted) and to stopped (RTP ended); each move is one event.
        CircuitBreakerState state = breaker.State;
        if (state == lastBreakerState)
        {
            return;
        }

        RtpCircuitBreakerTrip? trip = sender.CircuitBreakerTrip;
        if (state == CircuitBreakerState.Normal)
        {
            breakerEvents.Add(new BreakerEvent(Elapsed, new CircuitBreakerVerdict { Action = CircuitBreakerAction.Resume }));
        }
        else if (trip is { } taken)
        {
            breakerEvents.Add(new BreakerEvent(Elapsed, new CircuitBreakerVerdict
            {
                Action = taken.Action,
                Reason = taken.Reason,
                TriggeringInterval = taken.TriggeringInterval,
                ReducedBitrate = taken.ReducedBitrate
            }));
        }

        lastBreakerState = state;
    }

    // ---- sources -----------------------------------------------------------------------------------------------------------

    private long AudioRate()
    {
        if (!options.ClosedLoop || audioSender?.Allocation is not { } allocation)
        {
            return audioMaxBitrate;
        }

        return allocation.Paused ? 0 : allocation.Bitrate;
    }

    private long VideoRate()
    {
        if (options.OpenLoopVideoBitrate > 0)
        {
            return options.OpenLoopVideoBitrate;
        }

        if (!options.ClosedLoop)
        {
            return options.VideoMaxBitrate;
        }

        return videoSender?.Allocation is { } allocation ? (allocation.Paused ? 0 : allocation.Bitrate) : options.VideoMinBitrate;
    }

    private void AudioTick()
    {
        long rate = AudioRate();
        if (!Stopped && rate > 0)
        {
            int clockRate = options.Audio == SimulatedAudio.G711 ? 8000 : 48000;
            int payload = options.Audio == SimulatedAudio.G711 ? 160 : (int)Math.Max(10, rate / 400);
            audioTimestamp += (uint)(clockRate / 50);
            try
            {
                audioSender!.Send(0, new RtpOutgoingPayload { Payload = new byte[payload], Timestamp = audioTimestamp, Priority = RtpPacketPriority.Audio });
            }
            catch (ObjectDisposedException)
            {
                // A test removed the sender: the source has nothing to send on.
            }
        }

        Schedule(Now + 20_000, AudioTick);
    }

    private void VideoTick()
    {
        long rate = VideoRate();
        if (!Stopped && rate > 0 && !(options.DropFramesAbove is { } limit && videoSender!.QueuedDuration(0) > limit))
        {
            int frameBytes = (int)(rate / 8 / 30);
            int maxPayload = videoSender!.MaxPayloadSize;
            int packets = Math.Max(1, (frameBytes + maxPayload - 1) / maxPayload);
            int each = Math.Max(frameBytes / packets, 1);
            videoTimestamp += VideoClockRate / 30;
            try
            {
                for (int i = 0; i < packets; i++)
                {
                    videoSender.Send(0, new RtpOutgoingPayload
                    {
                        Payload = new byte[each],
                        Timestamp = videoTimestamp,
                        Marker = i == packets - 1,
                        Priority = RtpPacketPriority.Video
                    });
                }
            }
            catch (ObjectDisposedException)
            {
                // A test removed the sender: the source has nothing to send on.
            }
        }

        videoFrameIndex++;
        Schedule(start + (videoFrameIndex * 1_000_000 / 30), VideoTick);
    }

    private void SourceTick()
    {
        options.VideoPipelines!.Source(sendingPipeline!.OutboundVideo!, sourceIndex++);
        Schedule(start + (sourceIndex * 1_000_000L / 30), SourceTick);
    }

    private static RtpVideoMediaMap Negotiate(RtpVideoMediaMapSide side, RtpVideoNegotiationRole role, SdpMediaDirection direction)
    {
        RtpVideoMediaMapStatus status = RtpVideoMediaMap.TryCreate(side, side, role, direction, "1", 1, null, out RtpVideoMediaMap? map, out string? reason);
        return status == RtpVideoMediaMapStatus.Success ? map! : throw new ArgumentException($"The video codec cannot be negotiated: {status}, {reason}", "options");
    }

    // ---- the path ----------------------------------------------------------------------------------------------------------

    private static bool IsRtcp(byte[] datagram) => datagram.Length >= 2 && datagram[1] is >= 192 and <= 223;

    private void Forward(byte[] datagram)
    {
        long now = Now;
        long departure = now;
        if (!(options.RtcpBypassesQueue && IsRtcp(datagram)) && !link.TryEnqueue(now, datagram.Length, out departure))
        {
            if (!IsRtcp(datagram))
            {
                mediaQueueDrops++;
                losses.Add(new SimulationLoss(Elapsed, Ssrc(datagram), QueueDrop: true));
            }

            return;
        }

        if (!IsRtcp(datagram) && LossDecision())
        {
            mediaPathLosses++;
            losses.Add(new SimulationLoss(Elapsed, Ssrc(datagram), QueueDrop: false));
            return;
        }

        long deliver = departure + OneWayDelayUs + Jitter();
        deliver = Link.AfterPause(Math.Max(deliver, forwardOrderUs), start, options.ReceiverPauses);
        forwardOrderUs = deliver;
        int size = datagram.Length;
        Schedule(deliver, () =>
        {
            deliveredBytes += size;
            receiver.ProcessDatagram(datagram, datagram.Length);
            DeliverVideo();
        });
    }

    private void Reverse(byte[] datagram)
    {
        if (IsRtcp(datagram) && (InBlackout(options.RtcpBlackouts) || (IsCongestionFeedback(datagram) && InBlackout(options.FeedbackBlackouts))))
        {
            return;
        }

        long deliver = Now + OneWayDelayUs + Jitter();
        deliver = Math.Max(deliver, reverseOrderUs);
        reverseOrderUs = deliver;
        Schedule(deliver, () =>
        {
            sender.ProcessDatagram(datagram, datagram.Length);
            if (sendingPipeline is not null)
            {
                AwaitKeyFrameRequests();
            }
        });
    }

    // The receive loop's part of the pipeline, on this thread: what the datagram put into the receiver's queue. A read with a canceled token takes a
    // queued packet and otherwise fails at once.
    private void DeliverVideo()
    {
        if (videoInbound is null)
        {
            return;
        }

        Deliver(videoInbound, receivingPipeline!);
        for (int i = 0; i < largerReceivers.Count; i++)
        {
            Deliver(largerReceivers[i], largerPipelines[i]);
        }
    }

    private static void Deliver(RtpReceiver inbound, VideoPipeline pipeline)
    {
        while (true)
        {
            ValueTask<RtpIncomingPacket?> read = inbound.ReadAsync(new CancellationToken(canceled: true));
            if (!read.IsCompletedSuccessfully)
            {
                _ = read.AsTask().Exception;
                return;
            }

            if (read.Result is not { } next)
            {
                return;
            }

            using RtpIncomingPacket packet = next;
            pipeline.Receive!.OnPacket(packet);
        }
    }

    // The sender hands a served request to its observer on the pool; the step that follows has to know of it.
    private void AwaitKeyFrameRequests()
    {
        long started = Environment.TickCount64;
        while (sendingPipeline!.Send!.KeyFrameRequestsReceived < KeyFrameRequestsServed())
        {
            Thread.Yield();
            if (Environment.TickCount64 - started > 20_000)
            {
                throw new TimeoutException("A keyframe request did not reach the sending pipeline.");
            }
        }
    }

    private long KeyFrameRequestsServed()
    {
        long served = 0;
        for (int i = 0; i < videoSender!.EncodingCount; i++)
        {
            served += videoSender.GetStatistics(i).KeyFrameRequestsServed;
        }

        return served;
    }

    private static uint Ssrc(byte[] datagram) =>
        datagram.Length >= 12 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(8, 4)) : 0;

    private long Jitter() => options.Jitter > TimeSpan.Zero ? (long)(random.NextDouble() * options.Jitter.TotalMilliseconds * 1000) : 0;

    /// <summary>Whether a compound has transport-cc (RTPFB 15) or RFC 8888 (RTPFB 11) feedback in it.</summary>
    private static bool IsCongestionFeedback(byte[] datagram)
    {
        int cursor = 0;
        while (cursor + 4 <= datagram.Length)
        {
            int length = ((datagram[cursor + 2] << 8) | datagram[cursor + 3]) + 1;
            int format = datagram[cursor] & 0x1F;
            if (datagram[cursor + 1] == 205 && format is 15 or 11)
            {
                return true;
            }

            cursor += length * 4;
        }

        return false;
    }

    private bool LossDecision()
    {
        if (options.GoodToBad > 0)
        {
            gilbertBad = gilbertBad ? random.NextDouble() >= options.BadToGood : random.NextDouble() < options.GoodToBad;
            if (gilbertBad && random.NextDouble() < options.BadStateLoss)
            {
                return true;
            }
        }

        return options.RandomLoss > 0 && random.NextDouble() < options.RandomLoss;
    }

    private bool InBlackout(IReadOnlyList<Blackout> windows)
    {
        TimeSpan elapsed = Elapsed;
        foreach (Blackout window in windows)
        {
            if (elapsed >= window.Start && elapsed < window.End)
            {
                return true;
            }
        }

        return false;
    }

    private void SampleTick()
    {
        RtpBandwidthEstimate estimate = sender.Bandwidth;
        samples.Add(new SimulationSample(
            Elapsed,
            estimate.TargetBitrate,
            estimate.PacingBitrate,
            estimate.State,
            estimate.Limit,
            link.QueueDelay(Now),
            audioSender is null ? 0 : AudioRate(),
            videoSender is null ? 0 : VideoRate(),
            estimate.LossFraction));
        Schedule(Now + 50_000, SampleTick);
    }

    /// <summary>Counts what the transport delivers to a sender's observer (the callback path is the pool's, so the simulation reads the allocation itself).</summary>
    private sealed class AllocationObserver : IRtpSenderObserver
    {
        private long delivered;

        public long Delivered => Interlocked.Read(ref delivered);

        public void SendingStopping()
        {
        }

        public void BitrateAllocated(in RtpSenderAllocation allocation) => Interlocked.Increment(ref delivered);
    }

    /// <summary>Gets how many allocation callbacks the audio sender's observer heard.</summary>
    public long AudioAllocationCallbacks => audioObserver.Delivered;

    /// <summary>Gets how many allocation callbacks the video sender's observer heard.</summary>
    public long VideoAllocationCallbacks => videoObserver.Delivered;
}
