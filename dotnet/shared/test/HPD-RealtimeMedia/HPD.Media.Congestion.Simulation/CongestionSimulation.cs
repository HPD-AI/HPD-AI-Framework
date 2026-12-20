#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Tests.Shared;

namespace HPD.Media.Congestion.Simulation;

/// <summary>One sample of the run, taken every 50 ms.</summary>
/// <param name="At">The time since the start of the run.</param>
/// <param name="Target">The controller's target in bit/s.</param>
/// <param name="Pacing">The pacing rate in bit/s.</param>
/// <param name="State">The controller's state.</param>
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

/// <summary>A verdict of the circuit breaker, with the time it was returned.</summary>
/// <param name="At">The time since the start of the run.</param>
/// <param name="Verdict">The verdict.</param>
public readonly record struct BreakerEvent(TimeSpan At, CircuitBreakerVerdict Verdict);

/// <summary>
/// A deterministic, fake-time model of the path and the endpoints around the congestion controller (design section 12.2): a bottleneck
/// with a drop-tail queue, delay and jitter, random and Gilbert-Elliott loss, a competing AIMD flow and capacity steps; a sender with
/// an audio source and a synthetic 30 fps stream, paced at the controller's rates, with probe clusters and padding; and a receiver that
/// answers with transport-cc or RFC 8888 feedback and receiver reports. Everything runs on a <see cref="TimeProvider"/> that only the
/// simulation moves.
/// </summary>
/// <remarks>
/// This version drives the controller, the allocator and the breaker directly with synthetic feedback. A later package adds real
/// transports as the endpoints.
/// </remarks>
public sealed class CongestionSimulation
{
    private const int AudioSsrc = 1000;
    private const int VideoSsrc = 2000;
    private const int PacketOverhead = 22;
    private const int MaxPacket = 1200;
    private const long RemoteClockOffsetTicks = 70_000_000;

    private readonly SimulationOptions options;
    private readonly ManualTimeProvider clock = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
    private readonly PriorityQueue<Action, (long Time, long Order)> events = new();
    private readonly Random random;
    private readonly List<SimulationSample> samples = [];
    private readonly List<BreakerEvent> breakerEvents = [];
    private readonly Link link;
    private readonly Dictionary<long, Sent> sent = [];
    private readonly Dictionary<long, long> arrivals = [];
    private readonly Queue<Packet> pacerQueue = new();
    private readonly CompetingFlow? competing;
    private readonly AllocationHandle audioHandle;
    private readonly AllocationHandle videoHandle;
    private readonly bool hasAudio;
    private readonly bool hasVideo;

    private long order;
    private long nextTransportSequence = 1;
    private ushort audioSequence;
    private ushort videoSequence;
    private long nextAllowedUs;
    private long pumpAtUs = long.MaxValue;
    private long audioBitrate;
    private long videoBitrate;
    private long lastLimitsMin = -1;
    private long lastLimitsMax = -1;
    private long lastLimitsPadding = -1;
    private long highestReceived = -1;
    private long nextReportSequence = 1;
    private long lastForwardDelayUs;
    private long forwardOrderUs;
    private long reverseOrderUs;
    private bool gilbertBad;
    private long rateCap = long.MaxValue;
    private bool videoPausedByBreaker;
    private long videoStart;
    private long audioReceivedHighest = -1;
    private long videoReceivedHighest = -1;
    private long audioExpectedAtReport;
    private long videoExpectedAtReport;
    private long audioReceivedAtReport;
    private long videoReceivedAtReport;
    private ushort audioFirstReceived;
    private ushort videoFirstReceived;
    private bool audioSeen;
    private bool videoSeen;
    private long audioReceivedCount;
    private long videoReceivedCount;

    /// <summary>Creates the simulation. Nothing runs until <see cref="RunUntil"/>.</summary>
    /// <param name="options">The scenario.</param>
    public CongestionSimulation(SimulationOptions options)
    {
        this.options = options;
        random = new Random(options.Seed);
        clock.Advance(TimeSpan.FromSeconds(1));
        link = new Link(options.CapacityBitsPerSecond, options.CapacitySteps, options.QueueLimit);
        hasAudio = options.Audio != SimulatedAudio.None;
        hasVideo = options.Video;

        Controller = new CongestionController(new CongestionControllerOptions
        {
            TimeProvider = clock,
            Matching = options.Feedback == SimulatedFeedback.TransportCc ? CongestionPacketMatching.TransportSequence : CongestionPacketMatching.SsrcAndRtpSequence,
            PeriodicAlrProbing = options.PeriodicAlrProbing,
        });
        Allocator = new BitrateAllocator();
        Breaker = new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { TimeProvider = clock, Arming = options.Arming });

        if (hasAudio)
        {
            long min = options.Audio == SimulatedAudio.G711 ? 64_000 : 6_000;
            long max = options.Audio == SimulatedAudio.G711 ? 64_000 : 32_000;
            audioHandle = Allocator.Register(new AllocationConfig
            {
                Kind = AllocationKind.Audio,
                Priority = AllocationPriority.High,
                EnforceMinimum = true,
                PriorityBitrate = min,
                Elastic = false,
                Encodings = new[] { new EncodingRange(min, max) },
            });
            audioBitrate = max;
        }

        if (hasVideo && options.OpenLoopVideoBitrate == 0)
        {
            videoHandle = Allocator.Register(new AllocationConfig
            {
                Kind = AllocationKind.Video,
                Priority = AllocationPriority.Low,
                EnforceMinimum = false,
                PriorityBitrate = options.VideoMinBitrate,
                Elastic = true,
                Encodings = new[] { new EncodingRange(options.VideoMinBitrate, options.VideoMaxBitrate) },
            });
        }

        if (options.OpenLoopVideoBitrate > 0)
        {
            videoBitrate = options.OpenLoopVideoBitrate;
        }

        Breaker.SetMinimumSendRate(Allocator.Limits.MinAllocatableBitrate);
        PublishLimits();

        if (options.CompetingFlow)
        {
            competing = new CompetingFlow(this);
        }

        videoStart = Now;
        link.Origin = videoStart;
        if (!options.ClosedLoop)
        {
            audioBitrate = options.Audio == SimulatedAudio.G711 ? 64_000 : 32_000;
            videoBitrate = options.OpenLoopVideoBitrate > 0 ? options.OpenLoopVideoBitrate : options.VideoMaxBitrate;
        }

        long start = Now;
        Schedule(start, ProcessTick);
        if (hasAudio)
        {
            Schedule(start, AudioTick);
        }

        if (hasVideo)
        {
            Schedule(start, VideoTick);
        }

        Schedule(start + (long)options.FeedbackInterval.TotalMilliseconds * 1000, FeedbackTick);
        Schedule(start + (long)options.ReportInterval.TotalMilliseconds * 1000, ReportTick);
        Schedule(start, SampleTick);
        Schedule(start, PaddingTick);
        competing?.Start();
    }

    /// <summary>Gets the clock the simulation moves.</summary>
    public TimeProvider TimeProvider => clock;

    /// <summary>Gets the controller under test.</summary>
    public CongestionController Controller { get; }

    /// <summary>Gets the allocator under test.</summary>
    public BitrateAllocator Allocator { get; }

    /// <summary>Gets the circuit breaker under test.</summary>
    public RtcpCircuitBreaker Breaker { get; }

    /// <summary>Gets the samples taken so far.</summary>
    public IReadOnlyList<SimulationSample> Samples => samples;

    /// <summary>Gets the circuit breaker's verdicts other than <see cref="CircuitBreakerAction.None"/>.</summary>
    public IReadOnlyList<BreakerEvent> BreakerEvents => breakerEvents;

    /// <summary>Gets a value indicating whether the breaker stopped the sender.</summary>
    public bool Stopped { get; private set; }

    /// <summary>Gets the media packets of the sender delivered by the bottleneck, in bytes (the audio and the video, not padding).</summary>
    public long MediaBytesDelivered { get; private set; }

    /// <summary>Gets every byte of the sender delivered by the bottleneck, padding and probes included.</summary>
    public long SenderBytesDelivered { get; private set; }

    /// <summary>Gets the bytes of the competing flow delivered.</summary>
    public long CompetingBytesDelivered => competing?.DeliveredBytes ?? 0;

    /// <summary>Gets the padding packets sent, probe packets excluded.</summary>
    public long PaddingPacketsSent { get; private set; }

    /// <summary>Gets the probe packets sent.</summary>
    public long ProbePacketsSent { get; private set; }

    /// <summary>Gets the media packets lost in the path after the queue (random and burst loss).</summary>
    public long PathLosses { get; private set; }

    /// <summary>Gets the media packets the bottleneck queue dropped.</summary>
    public long QueueDrops { get; private set; }

    /// <summary>Gets the media packets sent.</summary>
    public long MediaPacketsSent { get; private set; }

    /// <summary>Gets the time since the start of the run.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks((Now - videoStart) * 10);

    internal long Now => clock.GetTimestamp() / 10;

    internal long NowTicks => clock.GetTimestamp();

    internal SimulationOptions Options => options;

    internal Random Random => random;

    internal Link Bottleneck => link;

    internal long OneWayDelayUs => (long)options.OneWayDelay.TotalMilliseconds * 1000;

    /// <summary>Runs the simulation until <paramref name="until"/> has passed since the start.</summary>
    /// <param name="until">The time since the start.</param>
    public void RunUntil(TimeSpan until)
    {
        long end = videoStart + until.Ticks / 10;
        while (events.TryPeek(out _, out (long Time, long Order) next) && next.Time <= end)
        {
            events.TryDequeue(out Action? action, out (long Time, long Order) when);
            long delta = when.Time - Now;
            if (delta > 0)
            {
                clock.Advance(TimeSpan.FromTicks(delta * 10));
            }

            action!();
        }

        long remaining = end - Now;
        if (remaining > 0)
        {
            clock.Advance(TimeSpan.FromTicks(remaining * 10));
        }
    }

    internal void Schedule(long timeUs, Action action) => events.Enqueue(action, (timeUs, order++));

    // ---- sender ----------------------------------------------------------------------------------------------------------

    private void ProcessTick()
    {
        CongestionUpdate update = Controller.Process(NowTicks);
        long target = update.TargetBitrate;
        if (rateCap != long.MaxValue)
        {
            target = Math.Min(target, rateCap);
        }

        if (options.ClosedLoop)
        {
            if (Allocator.SenderCount > 0)
            {
                int count = Allocator.EncodingCount;
                Span<EncodingAllocation> result = count <= 8 ? stackalloc EncodingAllocation[8] : new EncodingAllocation[count];
                Allocator.Allocate(target, result);
                for (int i = 0; i < count; i++)
                {
                    if (hasAudio && result[i].Handle == audioHandle)
                    {
                        audioBitrate = result[i].Bitrate;
                    }
                    else if (hasVideo && options.OpenLoopVideoBitrate == 0 && result[i].Handle == videoHandle)
                    {
                        videoBitrate = result[i].Bitrate;
                    }
                }
            }
        }

        PublishLimits();
        for (int i = 0; i < update.ProbeClusterCount; i++)
        {
            StartCluster(update.GetProbeCluster(i));
        }

        pacingRate = Math.Max(update.PacingBitrate, 1000);
        paddingRate = update.PaddingBitrate;
        if (options.CircuitBreaker)
        {
            CircuitBreakerVerdict verdict = Breaker.Process(NowTicks);
            HandleVerdict(verdict);
        }

        Schedule(Now + 25_000, ProcessTick);
    }

    private long probeFreeAt;
    private long pacingRate = 300_000;
    private long paddingRate;

    private void PublishLimits()
    {
        AllocationLimits limits = Allocator.Limits;
        if (limits.MinAllocatableBitrate == lastLimitsMin && limits.MaxAllocatableBitrate == lastLimitsMax && limits.MaxPaddingBitrate == lastLimitsPadding)
        {
            return;
        }

        lastLimitsMin = limits.MinAllocatableBitrate;
        lastLimitsMax = limits.MaxAllocatableBitrate;
        lastLimitsPadding = limits.MaxPaddingBitrate;
        Controller.OnAllocationLimits(limits);
        Breaker.SetMinimumSendRate(limits.MinAllocatableBitrate);
    }

    private void HandleVerdict(CircuitBreakerVerdict verdict)
    {
        if (verdict.Action == CircuitBreakerAction.None)
        {
            return;
        }

        breakerEvents.Add(new BreakerEvent(Elapsed, verdict));
        switch (verdict.Action)
        {
            case CircuitBreakerAction.Stop:
                Stopped = true;
                pacerQueue.Clear();
                break;
            case CircuitBreakerAction.ReduceRate:
                rateCap = verdict.ReducedBitrate;
                videoPausedByBreaker = true;
                break;
            case CircuitBreakerAction.Resume:
                rateCap = long.MaxValue;
                videoPausedByBreaker = false;
                break;
        }
    }

    private void AudioTick()
    {
        if (!Stopped && audioBitrate > 0)
        {
            int wire = (int)(audioBitrate / 50 / 8);
            wire = Math.Max(wire, 10) + PacketOverhead;
            Enqueue(new Packet { Size = wire, Ssrc = AudioSsrc, Class = CongestionPacketClass.Audio, StartsFrame = true });
        }

        Schedule(Now + 20_000, AudioTick);
    }

    private long videoFrameIndex;

    private void VideoTick()
    {
        if (!Stopped && videoBitrate > 0 && !videoPausedByBreaker)
        {
            int frameBytes = (int)(videoBitrate / 8 / 30);
            int packets = Math.Max(1, (frameBytes + MaxPacket - 1) / MaxPacket);
            int each = Math.Max(frameBytes / packets, PacketOverhead + 1);
            for (int i = 0; i < packets; i++)
            {
                Enqueue(new Packet { Size = each, Ssrc = VideoSsrc, Class = CongestionPacketClass.Video, StartsFrame = i == 0 });
            }
        }

        videoFrameIndex++;
        Schedule(videoStart + videoFrameIndex * 1_000_000 / 30, VideoTick);
    }

    private void Enqueue(Packet packet)
    {
        if (packet.Class == CongestionPacketClass.Audio || options.OpenLoopVideoBitrate > 0 && packet.Ssrc == VideoSsrc)
        {
            // Audio is released at once and its bytes count against the budget; the open-loop source bypasses the pacer.
            long step = packet.Size * 8_000_000L / pacingRate;
            nextAllowedUs = Math.Max(nextAllowedUs, Now - 5_000) + step;
            Transmit(packet);
            return;
        }

        pacerQueue.Enqueue(packet);
        Pump();
    }

    private void Pump()
    {
        if (Stopped)
        {
            return;
        }

        if (Now < probeFreeAt)
        {
            // While a probe cluster runs the pacer sends only the cluster: media waits behind it.
            if (pacerQueue.Count > 0 && pumpAtUs != probeFreeAt)
            {
                pumpAtUs = probeFreeAt;
                long resume = probeFreeAt;
                Schedule(resume, () =>
                {
                    if (pumpAtUs == resume)
                    {
                        pumpAtUs = long.MaxValue;
                    }

                    Pump();
                });
            }

            return;
        }

        while (pacerQueue.Count > 0 && Now >= nextAllowedUs)
        {
            Packet packet = pacerQueue.Dequeue();
            nextAllowedUs = Math.Max(nextAllowedUs, Now - 5_000) + packet.Size * 8_000_000L / pacingRate;
            Transmit(packet);
        }

        if (pacerQueue.Count > 0 && pumpAtUs != nextAllowedUs)
        {
            pumpAtUs = nextAllowedUs;
            long at = nextAllowedUs;
            Schedule(at, () =>
            {
                if (pumpAtUs == at)
                {
                    pumpAtUs = long.MaxValue;
                }

                Pump();
            });
        }
    }

    private void PaddingTick()
    {
        if (!Stopped && paddingRate > 0 && pacerQueue.Count == 0)
        {
            int bytes = (int)(paddingRate * 5 / 8000);
            while (bytes >= 100)
            {
                int size = Math.Min(bytes, MaxPacket);
                bytes -= size;
                PaddingPacketsSent++;
                Transmit(new Packet { Size = size, Ssrc = VideoSsrc, Class = CongestionPacketClass.Padding, StartsFrame = false });
            }
        }

        Schedule(Now + 5_000, PaddingTick);
    }

    private void StartCluster(ProbeClusterConfig cluster)
    {
        int packets = Math.Max(cluster.MinPacketCount, (cluster.MinBytes + MaxPacket - 1) / MaxPacket);
        long interval = MaxPacket * 8_000_000L / cluster.TargetBitrate;

        // The pacer sends one cluster after the other.
        long at = Math.Max(Now, probeFreeAt);
        probeFreeAt = at + packets * interval + 2_000;
        for (int i = 0; i < packets; i++)
        {
            long time = at + i * interval;
            Schedule(time, () =>
            {
                if (Stopped)
                {
                    return;
                }

                ProbePacketsSent++;
                Transmit(new Packet { Size = MaxPacket, Ssrc = VideoSsrc, Class = CongestionPacketClass.Padding, StartsFrame = false, ProbeClusterId = cluster.Id });
            });
        }
    }

    private void Transmit(Packet packet)
    {
        if (Stopped)
        {
            return;
        }

        long sequence = nextTransportSequence++;
        ushort rtpSequence = packet.Ssrc == AudioSsrc ? audioSequence++ : videoSequence++;
        long now = Now;
        Controller.OnPacketSent(new SentPacketInfo
        {
            TransportSequence = sequence,
            Ssrc = (uint)packet.Ssrc,
            RtpSequence = rtpSequence,
            SendTicks = NowTicks,
            SizeBytes = packet.Size,
            Class = packet.Class,
            ProbeClusterId = packet.ProbeClusterId,
        });
        if (options.CircuitBreaker)
        {
            Breaker.OnPacketSent(NowTicks, (uint)packet.Ssrc, packet.Size, packet.StartsFrame);
        }

        sent[sequence] = new Sent((uint)packet.Ssrc, rtpSequence, packet.Size, now, packet.Class);
        if (packet.Class != CongestionPacketClass.Padding)
        {
            MediaPacketsSent++;
        }

        if (!link.TryEnqueue(now, packet.Size, out long departure))
        {
            if (packet.Class != CongestionPacketClass.Padding)
            {
                QueueDrops++;
            }

            return;
        }

        if (LossDecision())
        {
            PathLosses++;
            return;
        }

        long deliver = departure + OneWayDelayUs + (options.Jitter > TimeSpan.Zero ? (long)(random.NextDouble() * options.Jitter.TotalMilliseconds * 1000) : 0);
        deliver = Math.Max(deliver, forwardOrderUs);
        forwardOrderUs = deliver;
        int size = packet.Size;
        Schedule(deliver, () => OnForwardArrival(sequence, size, packet.Class, deliver - now));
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

    // ---- receiver --------------------------------------------------------------------------------------------------------

    private void OnForwardArrival(long sequence, int size, CongestionPacketClass packetClass, long forwardDelayUs)
    {
        arrivals[sequence] = Now;
        highestReceived = Math.Max(highestReceived, sequence);
        lastForwardDelayUs = forwardDelayUs;
        SenderBytesDelivered += size;
        if (packetClass != CongestionPacketClass.Padding)
        {
            MediaBytesDelivered += size;
        }

        Sent info = sent[sequence];
        if (info.Ssrc == AudioSsrc)
        {
            audioSeen = true;
            audioReceivedHighest = Math.Max(audioReceivedHighest, info.RtpSequence);
            audioReceivedCount++;
        }
        else if (info.Ssrc == VideoSsrc && packetClass != CongestionPacketClass.Padding)
        {
            videoSeen = true;
            videoReceivedHighest = Math.Max(videoReceivedHighest, info.RtpSequence);
            videoReceivedCount++;
        }
    }

    private void FeedbackTick()
    {
        if (highestReceived >= nextReportSequence)
        {
            int count = (int)(highestReceived - nextReportSequence + 1);
            var observations = new PacketObservation[count];
            for (int i = 0; i < count; i++)
            {
                long sequence = nextReportSequence + i;
                Sent info = sent[sequence];
                bool received = arrivals.TryGetValue(sequence, out long arrival);
                observations[i] = new PacketObservation
                {
                    TransportSequence = sequence,
                    Ssrc = info.Ssrc,
                    RtpSequence = info.RtpSequence,
                    Received = received,
                    ArrivalTicks = received ? arrival * 10 + RemoteClockOffsetTicks : 0,
                };
            }

            nextReportSequence = highestReceived + 1;
            if (!InBlackout(options.FeedbackBlackouts) && !InBlackout(options.RtcpBlackouts))
            {
                DeliverReverse(40 + count * 2, () =>
                {
                    Controller.OnTransportFeedback(observations, NowTicks);
                    if (options.CircuitBreaker)
                    {
                        Breaker.OnRtcpReceived(NowTicks, 40 + count * 2);
                    }
                });
            }
        }

        Schedule(Now + (long)options.FeedbackInterval.TotalMilliseconds * 1000, FeedbackTick);
    }

    private void ReportTick()
    {
        if (!InBlackout(options.RtcpBlackouts))
        {
            long forwardDelay = lastForwardDelayUs;
            int blocks = (audioSeen ? 1 : 0) + (videoSeen ? 1 : 0);
            if (blocks > 0)
            {
                var reports = new List<ReportBlockObservation>();
                if (audioSeen)
                {
                    reports.Add(MakeBlock(AudioSsrc, audioReceivedHighest, audioReceivedCount, ref audioExpectedAtReport, ref audioReceivedAtReport, ref audioFirstReceived, blocks));
                }

                if (videoSeen)
                {
                    reports.Add(MakeBlock(VideoSsrc, videoReceivedHighest, videoReceivedCount, ref videoExpectedAtReport, ref videoReceivedAtReport, ref videoFirstReceived, blocks));
                }

                DeliverReverse(8 + 24 * blocks, () =>
                {
                    TimeSpan rtt = TimeSpan.FromTicks((forwardDelay + OneWayDelayUs) * 10);
                    if (options.CircuitBreaker)
                    {
                        Breaker.OnRtcpReceived(NowTicks, 8 + 24 * blocks);
                    }

                    foreach (ReportBlockObservation template in reports)
                    {
                        var block = new ReportBlockObservation
                        {
                            ReceiveTicks = NowTicks,
                            Ssrc = template.Ssrc,
                            FractionLost = template.FractionLost,
                            ExtendedHighestSequence = template.ExtendedHighestSequence,
                            RoundTripTime = rtt,
                            BlocksInReport = template.BlocksInReport,
                        };
                        if (options.CircuitBreaker)
                        {
                            HandleVerdict(Breaker.OnReportBlock(block));
                        }
                    }

                    Controller.OnRoundTripTime(rtt);
                });
            }
        }

        Schedule(Now + (long)options.ReportInterval.TotalMilliseconds * 1000, ReportTick);
    }

    private ReportBlockObservation MakeBlock(int ssrc, long highest, long receivedCount, ref long expectedAtReport, ref long receivedAtReport, ref ushort first, int blocks)
    {
        long expected = highest + 1;
        long expectedDelta = expected - expectedAtReport;
        long receivedDelta = receivedCount - receivedAtReport;
        long lost = Math.Max(expectedDelta - receivedDelta, 0);
        byte fraction = expectedDelta <= 0 ? (byte)0 : (byte)Math.Min(255, lost * 256 / expectedDelta);
        expectedAtReport = expected;
        receivedAtReport = receivedCount;
        return new ReportBlockObservation
        {
            ReceiveTicks = 0,
            Ssrc = (uint)ssrc,
            FractionLost = fraction,
            ExtendedHighestSequence = (uint)highest,
            BlocksInReport = blocks,
        };
    }

    private void DeliverReverse(int size, Action delivered)
    {
        _ = size;
        long deliver = Now + OneWayDelayUs + (options.Jitter > TimeSpan.Zero ? (long)(random.NextDouble() * options.Jitter.TotalMilliseconds * 1000) : 0);
        deliver = Math.Max(deliver, reverseOrderUs);
        reverseOrderUs = deliver;
        Schedule(deliver, delivered);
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
        CongestionState state = Controller.State;
        samples.Add(new SimulationSample(
            Elapsed,
            state.TargetBitrate,
            state.PacingBitrate,
            state.State,
            state.Limit,
            link.QueueDelay(Now),
            audioBitrate,
            videoBitrate,
            state.LossFraction));
        Schedule(Now + 50_000, SampleTick);
    }

    private struct Packet
    {
        public int Size;
        public int Ssrc;
        public CongestionPacketClass Class;
        public bool StartsFrame;
        public int ProbeClusterId;
    }

    private readonly record struct Sent(uint Ssrc, ushort RtpSequence, int Size, long SendUs, CongestionPacketClass Class);
}

/// <summary>The bottleneck: a drop-tail queue served at the capacity in force when a packet reaches the head.</summary>
internal sealed class Link
{
    private readonly CapacityStep[] steps;
    private readonly long initialCapacity;
    private readonly long limitBytes;
    private readonly Queue<(long Departure, int Size)> queue = new();
    private long queuedBytes;
    private long busyUntil;

    public Link(long capacity, IReadOnlyList<CapacityStep> capacitySteps, TimeSpan queueLimit)
    {
        initialCapacity = capacity;
        steps = [.. capacitySteps];
        limitBytes = (long)(capacity / 8.0 * queueLimit.TotalSeconds);
    }

    /// <summary>Gets the time the simulation started, in microseconds; capacity steps count from it.</summary>
    public long Origin { get; set; }

    public long CapacityAt(long nowUs)
    {
        long capacity = initialCapacity;
        foreach (CapacityStep step in steps)
        {
            if (nowUs - Origin >= step.At.Ticks / 10)
            {
                capacity = step.BitsPerSecond;
            }
        }

        return capacity;
    }

    public bool TryEnqueue(long nowUs, int size, out long departure)
    {
        while (queue.Count > 0 && queue.Peek().Departure <= nowUs)
        {
            queuedBytes -= queue.Dequeue().Size;
        }

        if (queuedBytes + size > limitBytes)
        {
            departure = 0;
            return false;
        }

        long start = Math.Max(nowUs, busyUntil);
        long capacity = Math.Max(CapacityAt(start), 1);
        departure = start + size * 8_000_000L / capacity;
        busyUntil = departure;
        queue.Enqueue((departure, size));
        queuedBytes += size;
        return true;
    }

    public TimeSpan QueueDelay(long nowUs)
    {
        while (queue.Count > 0 && queue.Peek().Departure <= nowUs)
        {
            queuedBytes -= queue.Dequeue().Size;
        }

        return TimeSpan.FromTicks(Math.Max(busyUntil - nowUs, 0) * 10);
    }
}

/// <summary>A greedy Reno-style flow that shares the bottleneck: slow start, then additive increase and halving on loss.</summary>
internal sealed class CompetingFlow
{
    private const int PacketSize = 1200;

    private readonly CongestionSimulation simulation;
    private double congestionWindow = 10;
    private double slowStartThreshold = 1000;
    private int inFlight;
    private long lastReduction = long.MinValue;
    private long forwardOrder;

    public CompetingFlow(CongestionSimulation simulation)
    {
        this.simulation = simulation;
    }

    public long DeliveredBytes { get; private set; }

    public void Start() => simulation.Schedule(simulation.Now, TrySend);

    private void TrySend()
    {
        while (inFlight < (int)congestionWindow)
        {
            long now = simulation.Now;
            inFlight++;
            if (!simulation.Bottleneck.TryEnqueue(now, PacketSize, out long departure))
            {
                // The sender learns of the loss about one round trip later.
                simulation.Schedule(now + 2 * simulation.OneWayDelayUs + 50_000, OnLoss);
                continue;
            }

            long arrival = Math.Max(departure + simulation.OneWayDelayUs, forwardOrder);
            forwardOrder = arrival;
            long ack = arrival + simulation.OneWayDelayUs;
            simulation.Schedule(arrival, () => DeliveredBytes += PacketSize);
            simulation.Schedule(ack, OnAck);
        }
    }

    private void OnAck()
    {
        inFlight--;
        congestionWindow += congestionWindow < slowStartThreshold ? 1.0 : 1.0 / congestionWindow;
        TrySend();
    }

    private void OnLoss()
    {
        inFlight--;
        long now = simulation.Now;
        if (lastReduction == long.MinValue || now - lastReduction > 4 * simulation.OneWayDelayUs)
        {
            slowStartThreshold = Math.Max(congestionWindow / 2, 2);
            congestionWindow = slowStartThreshold;
            lastReduction = now;
        }

        TrySend();
    }
}
