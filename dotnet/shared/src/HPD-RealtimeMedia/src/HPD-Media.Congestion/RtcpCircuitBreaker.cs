#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Congestion;

/// <summary>When the circuit breaker starts to apply (design section 4.5, R11).</summary>
public enum CircuitBreakerArming : byte
{
    /// <summary>From the first media packet sent. WebRTC and LiveKit use it: RFC 8834 section 7.1 requires the breaker and RTCP is signaled.</summary>
    FirstMediaPacket = 0,

    /// <summary>From the first RTCP report block about a stream the sender sends. SIP uses it (design section 13.1): many SIP endpoints send no RTCP, which RFC 8083 section 4 allows to stand aside from.</summary>
    FirstReport = 1,
}

/// <summary>Which breaker tripped.</summary>
public enum CircuitBreakerReason : byte
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>RFC 8083 section 4.1: no RTCP of any kind from the peer for 3 x Td.</summary>
    RtcpTimeout = 1,

    /// <summary>RFC 8083 section 4.2: <c>MEDIA_TIMEOUT</c> consecutive reports with a non-increasing extended highest sequence number.</summary>
    MediaTimeout = 2,

    /// <summary>RFC 8083 section 4.3: the send rate exceeds ten times the TCP throughput the reported loss and round-trip time allow.</summary>
    Congestion = 3,
}

/// <summary>What the sender does on a verdict.</summary>
public enum CircuitBreakerAction : byte
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>The congestion breaker tripped and a tenfold reduction is possible: cut the send rate to <see cref="CircuitBreakerVerdict.ReducedBitrate"/> and pause non-audio encodings (RFC 8083 section 4.3).</summary>
    ReduceRate = 1,

    /// <summary>The reduced rate resolved the congestion: the cut may be lifted gradually.</summary>
    Resume = 2,

    /// <summary>Cease transmission (RFC 8083 section 4.5).</summary>
    Stop = 3,
}

/// <summary>The breaker's phase.</summary>
public enum CircuitBreakerState : byte
{
    /// <summary>Not armed yet, or armed and nothing tripped.</summary>
    Normal = 0,

    /// <summary>The rate was cut after a congestion trip; a second trip after another <c>CB_INTERVAL</c> stops.</summary>
    Reduced = 1,

    /// <summary>The breaker stopped transmission. This is final for the transport (design section 4.5).</summary>
    Stopped = 2,
}

/// <summary>A breaker's decision, returned on the call that causes it.</summary>
public readonly struct CircuitBreakerVerdict
{
    /// <summary>Gets what to do.</summary>
    public CircuitBreakerAction Action { get; init; }

    /// <summary>Gets which breaker tripped; <see cref="CircuitBreakerReason.None"/> for <see cref="CircuitBreakerAction.Resume"/>.</summary>
    public CircuitBreakerReason Reason { get; init; }

    /// <summary>Gets the triggering interval: the RFC 8083 section 4.5 rate limit for restarting a flow on the same 5-tuple lasts at least this long.</summary>
    public TimeSpan TriggeringInterval { get; init; }

    /// <summary>Gets the rate to cut to for <see cref="CircuitBreakerAction.ReduceRate"/>, in bit/s: a tenth of the send rate.</summary>
    public long ReducedBitrate { get; init; }

    /// <summary>Gets the SSRC whose reports tripped the breaker, or zero for the RTCP timeout.</summary>
    public uint Ssrc { get; init; }
}

/// <summary>An RTCP report block about a stream the sender sends, as the circuit breaker reads it (RFC 3550 section 6.4.1).</summary>
public readonly struct ReportBlockObservation
{
    /// <summary>Gets the time the report arrived, as a <see cref="TimeProvider.GetTimestamp"/> value.</summary>
    public required long ReceiveTicks { get; init; }

    /// <summary>Gets the SSRC the block reports on: one the sender sends, its RTX SSRC included.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the fraction lost field, in 1/256.</summary>
    public required byte FractionLost { get; init; }

    /// <summary>Gets the extended highest sequence number received.</summary>
    public required uint ExtendedHighestSequence { get; init; }

    /// <summary>Gets the round-trip time the block gives (RFC 3550 section 6.4.1, from LSR and DLSR), or zero when it gives none.</summary>
    public TimeSpan RoundTripTime { get; init; }

    /// <summary>Gets the number of report blocks in the report; with it the breaker estimates the receiver's reporting interval <c>Tdr</c> (RFC 8083 section 3).</summary>
    public int BlocksInReport { get; init; }

    /// <summary>Gets a value indicating whether the report is a sender report, so the receiver sends too.</summary>
    public bool FromSenderReport { get; init; }
}

/// <summary>Configures an <see cref="RtcpCircuitBreaker"/>.</summary>
public sealed record RtcpCircuitBreakerOptions
{
    /// <summary>Gets the time source. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets when the breaker applies. <see cref="CircuitBreakerArming.FirstMediaPacket"/> by default.</summary>
    public CircuitBreakerArming Arming { get; init; } = CircuitBreakerArming.FirstMediaPacket;

    /// <summary>
    /// Gets the frame group size <c>G</c> (RFC 8083 section 3): the number of frames coded together at one rate setting, 1 when the
    /// codec can change its rate on every frame (audio). 1 by default.
    /// </summary>
    public int FrameGroupSize { get; init; } = 1;

    /// <summary>Gets the non-reporting threshold <c>k</c> (RFC 8083 section 4.2); 5 by default, the recommended value.</summary>
    public int NonReportingThreshold { get; init; } = 5;

    /// <summary>Gets the RTCP bandwidth in bit/s from which <c>Td</c> is computed (RFC 3550 section 6.3.1); 50 kbit/s by default, 5% of a 1 Mbit/s session.</summary>
    public int RtcpBandwidth { get; init; } = 50_000;

    /// <summary>Gets <c>T_rr_interval</c> (RFC 4585 section 3.4) when it is used to reduce regular reports, or zero; at most 4 s (RFC 8083 section 4.1).</summary>
    public TimeSpan ReportMinimumInterval { get; init; }

    /// <summary>Gets the logger for trips, or null.</summary>
    public ILogger? Logger { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (!Enum.IsDefined(Arming))
        {
            throw new ArgumentOutOfRangeException("options.Arming");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(FrameGroupSize, 1, "options.FrameGroupSize");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(FrameGroupSize, RtcpCircuitBreaker.MaxFrameGroupSize, "options.FrameGroupSize");
        ArgumentOutOfRangeException.ThrowIfLessThan(NonReportingThreshold, 1, "options.NonReportingThreshold");
        ArgumentOutOfRangeException.ThrowIfLessThan(RtcpBandwidth, 1000, "options.RtcpBandwidth");
        ArgumentOutOfRangeException.ThrowIfLessThan(ReportMinimumInterval, TimeSpan.Zero, "options.ReportMinimumInterval");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ReportMinimumInterval, TimeSpan.FromSeconds(4), "options.ReportMinimumInterval");
    }
}

/// <summary>
/// The RTP circuit breakers of RFC 8083 for the RTP/AVP profile and, with reduced-size RTCP, the AVPF rules of section 5: the RTCP
/// timeout (section 4.1), the media timeout (section 4.2) and the congestion breaker (section 4.3). Media usability (section 4.4) is the
/// application's. It is pure computation over time-stamped events.
/// </summary>
/// <remarks>
/// <para>
/// <b>Inputs.</b> The transport reports each RTP packet sent (<see cref="OnPacketSent"/>), each RTCP packet received from the peer of any
/// kind (<see cref="OnRtcpReceived"/>), each report block about a stream it sends (<see cref="OnReportBlock"/>), what its congestion
/// feedback says of the path if it has any (<see cref="OnTransportFeedback"/>), and calls <see cref="Process"/> from a timer for the
/// time-driven checks.
/// </para>
/// <para>
/// <b>Cut, then stop.</b> On a congestion trip the breaker answers <see cref="CircuitBreakerAction.ReduceRate"/> only if the send rate can
/// fall tenfold while staying at or above the enforced minimum (<see cref="SetMinimumSendRate"/>); otherwise it answers
/// <see cref="CircuitBreakerAction.Stop"/> at once (RFC 8083 section 4.3: the reduction is a MAY, applicable only if a tenfold reduction is
/// possible). A second trip after another <c>CB_INTERVAL</c> reports stops.
/// </para>
/// <para>The breaker holds one leaf lock and never calls out while holding it.</para>
/// </remarks>
public sealed class RtcpCircuitBreaker
{
    /// <summary>The largest frame group size accepted.</summary>
    public const int MaxFrameGroupSize = 64;

    /// <summary>The most streams the breaker tracks.</summary>
    public const int MaxStreams = 8;

    // RFC 8083 section 4.1: three deterministic intervals.
    private const double RtcpTimeoutIntervals = 3.0;

    // RFC 3550 section 6.3.3: avg_rtcp_size = (1/16) * size + (15/16) * avg_rtcp_size.
    private const double AverageSizeWeight = 1.0 / 16.0;

    // RFC 8083 section 3: Tr = 0.8 * Tr + 0.2 * Tr_new.
    private const double RttOldWeight = 0.8;

    // design section 4.5: congestion feedback this recent says what the path is like now.
    private const long FreshFeedbackMicroseconds = 1_000_000;

    // How long a congestion trip waits before the feedback confirms or drops it.
    private const long ConfirmTripMicroseconds = 2_000_000;

    // How long the feedback must speak against a cut, without a break, to end it.
    private const long EndCutMicroseconds = 2_000_000;

    private const int RecordCapacity = 256;
    private const int FrameIntervalBuckets = 11;

    private readonly object gate = new();
    private readonly RtcpCircuitBreakerOptions options;
    private readonly TimeScale scale;
    private readonly ILogger? logger;
    private readonly Stream[] streams = new Stream[MaxStreams];
    private int streamCount;

    private bool armed;
    private long armedAt;
    private long lastRtcp;
    private long lastMedia = long.MinValue;
    private long mediaEpoch = long.MinValue;
    private double averageRtcpSize = 100;
    private double roundTripSeconds;
    private bool haveRoundTrip;
    private double receiverIntervalSeconds;
    private int peerMembers = 1;
    private bool peerSends;
    private long minimumSendRate;
    private CircuitBreakerState state;

    // The newest congestion feedback.
    private long feedbackAt = long.MinValue / 2;
    private double feedbackLoss;
    private double feedbackRoundTripSeconds;

    // A congestion trip that waits to be confirmed, or null, and since when.
    private Stream? tripStream;
    private long trippedAt;

    // While the rate is cut: the stream that tripped, its rate before the cut in bytes per second, and the last time the cut was
    // still called for.
    private Stream? cutStream;
    private long rateBeforeCut;
    private long cutNeededAt;

    private bool armedLogPending;
    private bool held;
    private long lastNow;

    // What the whole transport sends, for the tenfold-cut check. It does not depend on which streams have reports.
    private SentRate transportSent;

    /// <summary>Initializes the breaker.</summary>
    /// <param name="options">The options; validated here.</param>
    public RtcpCircuitBreaker(RtcpCircuitBreakerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        scale = new TimeScale(options.TimeProvider);
        logger = options.Logger;
        lastNow = scale.ToMicroseconds(options.TimeProvider.GetTimestamp());
        receiverIntervalSeconds = DeterministicInterval(weSent: false, initial: false);
    }

    private sealed class Stream
    {
        public uint Ssrc;
        public bool HasBaseline;
        public uint LastExtendedHighest;
        public long LastReportTime;
        public long PacketsSinceReport;
        public SentRate Sent;
        public long LastPacketTime = long.MinValue;
        public long MaxGapSinceReport;
        public int MediaConsecutive;
        public int MediaLimit;
        public long BlocksReceived;
        public readonly Record[] Records = new Record[RecordCapacity];
        public int RecordHead;
        public int RecordCount;
        public Frame[] Frames = [];
        public int FrameHead;
        public int FrameCount;
        public long FrameBytes;
        public long FramePackets;
        public long LastFrameStart = long.MinValue;
        public readonly long[] IntervalBucketSecond = new long[FrameIntervalBuckets];
        public readonly long[] IntervalBucketMax = new long[FrameIntervalBuckets];
    }

    private struct Record
    {
        public long Duration;
        public double Fraction;
        public bool SendingEnough;
    }

    /// <summary>The bytes sent in the current second and the one before it.</summary>
    private struct SentRate
    {
        private long second;
        private long bytes;
        private long bytesBefore;

        public void Add(long time, int size)
        {
            long now = time / 1_000_000;
            if (now != second)
            {
                bytesBefore = now == second + 1 ? bytes : 0;
                bytes = 0;
                second = now;
            }

            bytes += size;
        }

        /// <summary>The bytes sent in the last whole second.</summary>
        public readonly long BytesPerSecond(long time) => (time / 1_000_000 - second) switch
        {
            0 => bytesBefore,
            1 => bytes,
            _ => 0,
        };
    }

    private struct Frame
    {
        public long Bytes;
        public int Packets;
    }

    /// <summary>Gets the breaker's phase.</summary>
    public CircuitBreakerState State
    {
        get
        {
            lock (gate)
            {
                return state;
            }
        }
    }

    /// <summary>Gets a value indicating whether the breaker applies yet (see <see cref="RtcpCircuitBreakerOptions.Arming"/>).</summary>
    public bool Armed
    {
        get
        {
            lock (gate)
            {
                return armed;
            }
        }
    }

    /// <summary>
    /// Sets the sum of the enforced minimum rates in bit/s (<see cref="AllocationLimits.MinAllocatableBitrate"/>). A tenfold cut is
    /// possible only while a tenth of the send rate stays at or above it.
    /// </summary>
    /// <param name="bitsPerSecond">The minimum send rate.</param>
    public void SetMinimumSendRate(long bitsPerSecond)
    {
        lock (gate)
        {
            minimumSendRate = Math.Max(bitsPerSecond, 0);
        }
    }

    /// <summary>The deterministic RTCP interval <c>Td</c> in seconds (RFC 3550 section 6.3.1, with the fixed <c>Tmin</c> of 5 s), as the sender computes it now.</summary>
    public TimeSpan DeterministicRtcpInterval
    {
        get
        {
            lock (gate)
            {
                return TimeSpan.FromSeconds(DeterministicInterval(weSent: true, initial: false));
            }
        }
    }

    /// <summary>Records a media packet sent on <paramref name="ssrc"/> (design section 4.5).</summary>
    /// <param name="ticks">The send time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <param name="ssrc">The SSRC.</param>
    /// <param name="sizeBytes">The RTP packet size in bytes.</param>
    /// <param name="startsFrame">Whether the packet starts a media frame; padding and repair packets do not.</param>
    public void OnPacketSent(long ticks, uint ssrc, int sizeBytes, bool startsFrame)
    {
        bool logArmed;
        lock (gate)
        {
            long time = scale.ToMicroseconds(ticks);
            Advance(time);
            Stream? stream = GetOrAddStream(ssrc);
            if (lastMedia == long.MinValue || time - lastMedia > TimeoutMicroseconds(DeterministicInterval(weSent: true, initial: false)))
            {
                // Sending resumes after a pause: the RTCP timeout counts from here.
                mediaEpoch = time;
            }

            lastMedia = time;
            transportSent.Add(time, sizeBytes);
            if (options.Arming == CircuitBreakerArming.FirstMediaPacket && !armed)
            {
                Arm(time);
            }

            if (stream is not null)
            {
                if (stream.LastPacketTime != long.MinValue)
                {
                    stream.MaxGapSinceReport = Math.Max(stream.MaxGapSinceReport, time - stream.LastPacketTime);
                }

                stream.LastPacketTime = time;
                stream.PacketsSinceReport++;
                stream.Sent.Add(time, sizeBytes);
                TrackFrame(stream, time, sizeBytes, startsFrame);
                if (stream.MediaLimit == 0)
                {
                    stream.MediaLimit = MediaTimeout(stream);
                }
            }

            logArmed = TakeArmedLog();
        }

        if (logArmed && logger is not null)
        {
            CongestionLog.BreakerArmed(logger, options.Arming);
        }
    }

    private bool TakeArmedLog()
    {
        bool pending = armedLogPending;
        armedLogPending = false;
        return pending;
    }

    /// <summary>
    /// Records an RTCP packet received from the peer, of any kind: sender or receiver report, feedback, or any other packet. It resets the
    /// RTCP timeout (RFC 8083 sections 4.1 and 5: reduced-size feedback counts) and updates the average RTCP packet size.
    /// </summary>
    /// <param name="ticks">The receive time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <param name="sizeBytes">The size of the RTCP packet in bytes.</param>
    public void OnRtcpReceived(long ticks, int sizeBytes)
    {
        lock (gate)
        {
            long time = scale.ToMicroseconds(ticks);
            Advance(time);
            lastRtcp = Math.Max(lastRtcp, time);
            if (sizeBytes > 0)
            {
                averageRtcpSize += (sizeBytes - averageRtcpSize) * AverageSizeWeight;
            }
        }
    }

    /// <summary>
    /// The peer stopped being sent to on <paramref name="ssrc"/> (a sender stopped): its media-timeout breaker is cancelled (RFC 8083
    /// section 4.2), and so is a congestion trip of it that waits to be confirmed.
    /// </summary>
    /// <param name="ssrc">The SSRC.</param>
    public void OnSendingStopped(uint ssrc)
    {
        lock (gate)
        {
            Stream? stream = FindStream(ssrc);
            if (stream is not null)
            {
                stream.MediaConsecutive = 0;
                stream.PacketsSinceReport = 0;
                stream.MaxGapSinceReport = 0;
                stream.LastPacketTime = long.MinValue;
                if (tripStream == stream)
                {
                    tripStream = null;
                }
            }
        }
    }

    /// <summary>
    /// The sender stops all sending on purpose, such as while the path is silent: until <see cref="OnSendingReleased"/> no
    /// timeout runs, and reports and feedback are not judged.
    /// </summary>
    /// <param name="ticks">The time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    public void OnSendingHeld(long ticks)
    {
        lock (gate)
        {
            Advance(scale.ToMicroseconds(ticks));
            held = true;
            tripStream = null;
        }
    }

    /// <summary>
    /// Sending goes on after <see cref="OnSendingHeld"/>. The RTCP timeout counts from the next media packet, and what was
    /// gathered from reports before is dropped: a stream's next report block only starts its counts anew, since it would
    /// report the whole silence as loss. A cut that holds stays, and a stopped breaker stays stopped.
    /// </summary>
    /// <param name="ticks">The time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    public void OnSendingReleased(long ticks)
    {
        lock (gate)
        {
            if (!held)
            {
                return;
            }

            Advance(scale.ToMicroseconds(ticks));
            held = false;
            lastMedia = long.MinValue;
            feedbackAt = long.MinValue / 2;
            cutNeededAt = lastNow;
            ClearRecords();
            for (int i = 0; i < streamCount; i++)
            {
                Stream stream = streams[i];
                stream.HasBaseline = false;
                stream.PacketsSinceReport = 0;
                stream.MaxGapSinceReport = 0;
                stream.MediaConsecutive = 0;
                stream.MediaLimit = 0;
                stream.LastPacketTime = long.MinValue;
                stream.LastFrameStart = long.MinValue;
                Array.Clear(stream.IntervalBucketSecond);
                Array.Clear(stream.IntervalBucketMax);
            }
        }
    }

    /// <summary>
    /// Records what the transport's congestion feedback says of the path now (design section 4.5). A report covers several seconds, so
    /// it can arrive after the path has recovered. While the feedback is no older than a second, a congestion trip therefore waits 2 s
    /// and holds only if the stream's rate then is still too high for this loss and round-trip time; and a cut ends once, for 2 s
    /// without a break, the rate before it would not have tripped. <see cref="Process"/> decides both. Without feedback the reports
    /// decide alone, as in RFC 8083. The RTCP and media timeouts do not use it.
    /// </summary>
    /// <param name="ticks">The time the feedback arrived, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <param name="lossFraction">The share of bytes lost in the last second, between 0 and 1.</param>
    /// <param name="roundTripTime">The round-trip time of this feedback; with zero or less the call is ignored.</param>
    public void OnTransportFeedback(long ticks, double lossFraction, TimeSpan roundTripTime)
    {
        if (roundTripTime <= TimeSpan.Zero)
        {
            return;
        }

        lock (gate)
        {
            long time = scale.ToMicroseconds(ticks);
            Advance(time);
            if (held)
            {
                return;
            }

            feedbackAt = time;
            feedbackLoss = lossFraction;
            feedbackRoundTripSeconds = roundTripTime.TotalSeconds;
        }
    }

    /// <summary>Processes a report block about one of the sender's streams (RFC 8083 sections 4.2 and 4.3). Blocks about other SSRCs are ignored.</summary>
    /// <param name="block">The block.</param>
    /// <returns>The verdict this block causes, usually <see cref="CircuitBreakerAction.None"/>.</returns>
    public CircuitBreakerVerdict OnReportBlock(in ReportBlockObservation block)
    {
        CircuitBreakerVerdict verdict;
        bool logArmed;
        lock (gate)
        {
            long time = scale.ToMicroseconds(block.ReceiveTicks);
            Advance(time);
            verdict = ProcessBlock(block, time);
            logArmed = TakeArmedLog();
        }

        if (logArmed && logger is not null)
        {
            CongestionLog.BreakerArmed(logger, options.Arming);
        }

        Log(verdict);
        return verdict;
    }

    /// <summary>
    /// The time-driven checks: the RTCP timeout, the confirmation of a congestion trip and the end of a cut by the congestion feedback
    /// (<see cref="OnTransportFeedback"/>). The transport calls it from its timer.
    /// </summary>
    /// <param name="nowTicks">The time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <returns>The verdict, usually <see cref="CircuitBreakerAction.None"/>.</returns>
    public CircuitBreakerVerdict Process(long nowTicks)
    {
        CircuitBreakerVerdict verdict = default;
        lock (gate)
        {
            long now = scale.ToMicroseconds(nowTicks);
            Advance(now);
            if (armed && !held && state != CircuitBreakerState.Stopped && lastMedia != long.MinValue)
            {
                double td = DeterministicInterval(weSent: true, initial: false);
                long timeout = TimeoutMicroseconds(td);
                bool sending = now - lastMedia <= timeout;
                long reference = Math.Max(lastRtcp, Math.Max(armedAt, mediaEpoch));
                if (sending && now - reference >= timeout)
                {
                    EnterStopped();
                    verdict = new CircuitBreakerVerdict
                    {
                        Action = CircuitBreakerAction.Stop,
                        Reason = CircuitBreakerReason.RtcpTimeout,
                        TriggeringInterval = TimeSpan.FromSeconds(td * RtcpTimeoutIntervals),
                    };
                }
                else
                {
                    verdict = CheckAgainstFeedback();
                }
            }
        }

        Log(verdict);
        return verdict;
    }

    private void Log(in CircuitBreakerVerdict verdict)
    {
        if (logger is null || verdict.Action == CircuitBreakerAction.None)
        {
            return;
        }

        if (verdict.Action == CircuitBreakerAction.Resume)
        {
            CongestionLog.BreakerRecovered(logger);
        }
        else
        {
            CongestionLog.BreakerTripped(logger, verdict.Reason, verdict.Action, verdict.TriggeringInterval);
        }
    }

    private void Advance(long time)
    {
        if (time > lastNow)
        {
            lastNow = time;
        }
    }

    private void Arm(long time)
    {
        armed = true;
        armedAt = time;
        lastRtcp = Math.Max(lastRtcp, time);
        armedLogPending = true;
    }

    private static long TimeoutMicroseconds(double td) => (long)(td * RtcpTimeoutIntervals * 1_000_000.0);

    private CircuitBreakerVerdict ProcessBlock(in ReportBlockObservation block, long time)
    {
        Stream? stream = FindStream(block.Ssrc);
        if (stream is null || held || state == CircuitBreakerState.Stopped)
        {
            return default;
        }

        if (options.Arming == CircuitBreakerArming.FirstReport && !armed)
        {
            Arm(time);
        }

        lastRtcp = Math.Max(lastRtcp, time);
        peerMembers = Math.Max(peerMembers, block.BlocksInReport + 1);
        peerSends = block.FromSenderReport;
        if (block.RoundTripTime > TimeSpan.Zero)
        {
            double sample = block.RoundTripTime.TotalSeconds;
            roundTripSeconds = haveRoundTrip ? RttOldWeight * roundTripSeconds + (1 - RttOldWeight) * sample : sample;
            haveRoundTrip = true;
        }

        receiverIntervalSeconds = DeterministicInterval(weSent: block.FromSenderReport, initial: false);
        stream.BlocksReceived++;

        if (!stream.HasBaseline)
        {
            stream.HasBaseline = true;
            stream.LastExtendedHighest = block.ExtendedHighestSequence;
            stream.LastReportTime = time;
            stream.PacketsSinceReport = 0;
            stream.MaxGapSinceReport = 0;
            stream.MediaLimit = MediaTimeout(stream);
            return default;
        }

        long duration = time - stream.LastReportTime;
        bool sent = stream.PacketsSinceReport > 0;
        long maxGap = stream.MaxGapSinceReport;
        long packets = stream.PacketsSinceReport;
        stream.LastReportTime = time;
        stream.PacketsSinceReport = 0;
        stream.MaxGapSinceReport = 0;

        // RFC 8083 section 4.2: the media timeout.
        bool advancing = (int)(block.ExtendedHighestSequence - stream.LastExtendedHighest) > 0;
        stream.LastExtendedHighest = block.ExtendedHighestSequence;
        int newLimit = MediaTimeout(stream);
        if (!sent || advancing)
        {
            // The media was received (cancel and set a new breaker), or nothing was sent (not sending: cancelled).
            stream.MediaConsecutive = 0;
            stream.MediaLimit = newLimit;
        }
        else
        {
            stream.MediaConsecutive++;
            if (newLimit > stream.MediaLimit)
            {
                stream.MediaLimit = newLimit;
            }

            if (stream.MediaConsecutive >= stream.MediaLimit)
            {
                EnterStopped();
                return new CircuitBreakerVerdict
                {
                    Action = CircuitBreakerAction.Stop,
                    Reason = CircuitBreakerReason.MediaTimeout,
                    TriggeringInterval = TimeSpan.FromSeconds(stream.MediaLimit * ReceiverInterval()),
                    Ssrc = stream.Ssrc,
                };
            }
        }

        // RFC 8083 section 4.3: the congestion breaker. The record is kept even when too few packets were sent; such a
        // record voids the "at least one packet per max(Tdr, Tr)" precondition for the window it falls in.
        double effectiveTdr = ReceiverInterval();
        double minimumRate = Math.Max(effectiveTdr, roundTripSeconds);
        bool enough = packets > 0 && maxGap <= minimumRate * 1_000_000.0 && duration > 0;
        if (duration > 0)
        {
            PushRecord(stream, new Record
            {
                Duration = duration,
                Fraction = block.FractionLost / 256.0,
                SendingEnough = enough,
            });
        }

        return EvaluateCongestion(stream);
    }

    private double ReceiverInterval()
    {
        double tdr = receiverIntervalSeconds;
        double trr = options.ReportMinimumInterval.TotalSeconds;
        return Math.Max(trr, tdr);
    }

    private int MediaTimeout(Stream stream) =>
        CircuitBreakerFormulas.MediaTimeout(options.NonReportingThreshold, FrameInterval(stream), roundTripSeconds, ReceiverInterval());

    private int CbInterval(Stream stream) =>
        Math.Clamp(
            CircuitBreakerFormulas.CbInterval(options.FrameGroupSize, FrameInterval(stream), roundTripSeconds, ReceiverInterval(), DeterministicInterval(weSent: true, initial: false)),
            1,
            RecordCapacity - 1);

    private CircuitBreakerVerdict EvaluateCongestion(Stream stream)
    {
        int interval = CbInterval(stream);
        bool reduced = state == CircuitBreakerState.Reduced;

        // "More than CB_INTERVAL report blocks have been received": the first block only sets the baseline, so CB_INTERVAL
        // records exist once CB_INTERVAL + 1 blocks arrived. After a cut the window restarts with an empty record list.
        if (stream.RecordCount < interval)
        {
            return default;
        }

        Span<double> fractions = stackalloc double[interval];
        Span<double> durations = stackalloc double[interval];
        long totalDuration = 0;
        bool sendingEnough = true;
        for (int i = 0; i < interval; i++)
        {
            Record record = stream.Records[(stream.RecordHead + stream.RecordCount - 1 - i + RecordCapacity) % RecordCapacity];
            fractions[i] = record.Fraction;
            durations[i] = record.Duration;
            totalDuration += record.Duration;
            sendingEnough &= record.SendingEnough;
        }

        // The check applies only while the stream is sent at least one packet per max(Tdr, Tr) and a round-trip time is known; a
        // paused stream decides nothing, neither a trip nor the end of a reduction.
        double smoothedPacketSize = AveragePacketSize(stream);
        if (!sendingEnough || totalDuration <= 0 || roundTripSeconds <= 0 || smoothedPacketSize <= 0)
        {
            return default;
        }

        bool tripped = false;
        double sendRate = 0;
        double p = CircuitBreakerFormulas.AverageLoss(fractions, durations);
        if (p > 0)
        {
            double throughput = CircuitBreakerFormulas.ThroughputBytesPerSecond(smoothedPacketSize, roundTripSeconds, p);

            // "The actual sending rate" is what the stream sends now. Its average over the reports, 5 s apart, is still the one from before a drop of
            // the path when the loss and the round-trip time after it arrive, and would stop a sender that has long cut its rate.
            sendRate = stream.Sent.BytesPerSecond(lastNow);
            tripped = sendRate > CircuitBreakerFormulas.CongestionFactor * throughput;

            // The newest report must say so by itself too. The window reaches back to a drop of the path for some 10 s, with its loss and the
            // round-trip time of its full queue; alone it would stop a sender that has cut its rate and has lost nothing since.
            tripped = tripped && fractions[0] > 0 &&
                sendRate > CircuitBreakerFormulas.CongestionFactor * CircuitBreakerFormulas.ThroughputBytesPerSecond(smoothedPacketSize, roundTripSeconds, fractions[0]);
        }

        if (!tripped)
        {
            // After a cut: the reduced rate resolved the congestion for a whole interval.
            return reduced ? Resume() : default;
        }

        if (lastNow - feedbackAt <= FreshFeedbackMicroseconds)
        {
            // The feedback knows the path better than a report of the last seconds: Process confirms the trip, or drops it.
            if (tripStream is null)
            {
                tripStream = stream;
                trippedAt = lastNow;
            }

            return default;
        }

        return Trip(stream, interval);
    }

    // Whether the stream, sent at this rate, would trip on what the congestion feedback says of the path now; null without fresh feedback.
    private bool? TripsOnFeedback(Stream stream, long bytesPerSecond)
    {
        if (lastNow - feedbackAt > FreshFeedbackMicroseconds)
        {
            return null;
        }

        double size = AveragePacketSize(stream);
        return feedbackLoss > 0 && size > 0 &&
            bytesPerSecond > CircuitBreakerFormulas.CongestionFactor * CircuitBreakerFormulas.ThroughputBytesPerSecond(size, feedbackRoundTripSeconds, feedbackLoss);
    }

    private CircuitBreakerVerdict CheckAgainstFeedback()
    {
        // Noted also while a second trip waits, so that the 2 s without a break are 2 s that were looked at.
        bool reduced = state == CircuitBreakerState.Reduced;
        if (reduced && TripsOnFeedback(cutStream!, rateBeforeCut) != false)
        {
            cutNeededAt = lastNow;
        }

        if (tripStream is { } stream)
        {
            if (lastNow - trippedAt < ConfirmTripMicroseconds)
            {
                return default;
            }

            tripStream = null;

            // Without fresh feedback the report decides, as in the RFC.
            return TripsOnFeedback(stream, stream.Sent.BytesPerSecond(lastNow)) == false ? default : Trip(stream, CbInterval(stream));
        }

        return reduced && lastNow - cutNeededAt >= EndCutMicroseconds ? Resume() : default;
    }

    private CircuitBreakerVerdict Resume()
    {
        state = CircuitBreakerState.Normal;
        tripStream = null;
        cutStream = null;
        ClearRecords();
        return new CircuitBreakerVerdict { Action = CircuitBreakerAction.Resume };
    }

    private void EnterStopped()
    {
        state = CircuitBreakerState.Stopped;
        tripStream = null;
        cutStream = null;
    }

    private CircuitBreakerVerdict Trip(Stream stream, int interval)
    {
        bool reduced = state == CircuitBreakerState.Reduced;
        TimeSpan triggering = TimeSpan.FromSeconds(interval * ReceiverInterval());

        // Whether a tenfold cut is possible is a property of the whole transport: its total send rate, tenfold lower, must stay at or
        // above every enforced minimum (design section 4.5).
        long sendBitsPerSecond = transportSent.BytesPerSecond(lastNow) * 8;
        bool canCut = !reduced && sendBitsPerSecond / 10 >= minimumSendRate;
        if (canCut)
        {
            state = CircuitBreakerState.Reduced;
            cutStream = stream;
            rateBeforeCut = stream.Sent.BytesPerSecond(lastNow);
            cutNeededAt = lastNow;
            ClearRecords();
            return new CircuitBreakerVerdict
            {
                Action = CircuitBreakerAction.ReduceRate,
                Reason = CircuitBreakerReason.Congestion,
                TriggeringInterval = triggering,
                ReducedBitrate = sendBitsPerSecond / 10,
                Ssrc = stream.Ssrc,
            };
        }

        EnterStopped();
        return new CircuitBreakerVerdict
        {
            Action = CircuitBreakerAction.Stop,
            Reason = CircuitBreakerReason.Congestion,
            TriggeringInterval = triggering,
            Ssrc = stream.Ssrc,
        };
    }

    private void ClearRecords()
    {
        for (int i = 0; i < streamCount; i++)
        {
            streams[i].RecordHead = 0;
            streams[i].RecordCount = 0;
        }
    }

    private static void PushRecord(Stream stream, in Record record)
    {
        if (stream.RecordCount == RecordCapacity)
        {
            stream.RecordHead = (stream.RecordHead + 1) % RecordCapacity;
            stream.RecordCount--;
        }

        stream.Records[(stream.RecordHead + stream.RecordCount) % RecordCapacity] = record;
        stream.RecordCount++;
    }

    private Stream? FindStream(uint ssrc)
    {
        for (int i = 0; i < streamCount; i++)
        {
            if (streams[i].Ssrc == ssrc)
            {
                return streams[i];
            }
        }

        return null;
    }

    private Stream? GetOrAddStream(uint ssrc)
    {
        Stream? stream = FindStream(ssrc);
        if (stream is not null || streamCount == MaxStreams)
        {
            return stream;
        }

        stream = new Stream { Ssrc = ssrc, Frames = new Frame[4 * options.FrameGroupSize] };
        streams[streamCount++] = stream;
        return stream;
    }

    private void TrackFrame(Stream stream, long time, int sizeBytes, bool startsFrame)
    {
        if (startsFrame || stream.FrameCount == 0)
        {
            if (startsFrame && stream.LastFrameStart != long.MinValue)
            {
                long interval = time - stream.LastFrameStart;
                long second = time / 1_000_000;
                int bucket = (int)(second % FrameIntervalBuckets);
                if (stream.IntervalBucketSecond[bucket] != second)
                {
                    stream.IntervalBucketSecond[bucket] = second;
                    stream.IntervalBucketMax[bucket] = 0;
                }

                stream.IntervalBucketMax[bucket] = Math.Max(stream.IntervalBucketMax[bucket], interval);
            }

            if (startsFrame)
            {
                stream.LastFrameStart = time;
            }

            if (stream.FrameCount == stream.Frames.Length)
            {
                Frame old = stream.Frames[stream.FrameHead];
                stream.FrameBytes -= old.Bytes;
                stream.FramePackets -= old.Packets;
                stream.FrameHead = (stream.FrameHead + 1) % stream.Frames.Length;
                stream.FrameCount--;
            }

            stream.Frames[(stream.FrameHead + stream.FrameCount) % stream.Frames.Length] = default;
            stream.FrameCount++;
        }

        int slot = (stream.FrameHead + stream.FrameCount - 1) % stream.Frames.Length;
        stream.Frames[slot].Bytes += sizeBytes;
        stream.Frames[slot].Packets++;
        stream.FrameBytes += sizeBytes;
        stream.FramePackets++;
    }

    /// <summary>The average RTP packet size over the packets of the last 4 x G frames (RFC 8083 section 3).</summary>
    internal double AveragePacketSize(uint ssrc)
    {
        lock (gate)
        {
            Stream? stream = FindStream(ssrc);
            return stream is null ? 0 : AveragePacketSize(stream);
        }
    }

    private static double AveragePacketSize(Stream stream) => stream.FramePackets == 0 ? 0 : (double)stream.FrameBytes / stream.FramePackets;

    /// <summary>The media framing interval <c>Tf</c>: the largest inter-frame interval of the last 10 s (RFC 8083 section 3).</summary>
    internal double FrameInterval(uint ssrc)
    {
        lock (gate)
        {
            Stream? stream = FindStream(ssrc);
            return stream is null ? 0 : FrameInterval(stream);
        }
    }

    private double FrameInterval(Stream stream)
    {
        long second = lastNow / 1_000_000;
        long max = 0;
        for (int i = 0; i < FrameIntervalBuckets; i++)
        {
            if (stream.IntervalBucketSecond[i] > second - 10 && stream.IntervalBucketSecond[i] <= second)
            {
                max = Math.Max(max, stream.IntervalBucketMax[i]);
            }
        }

        return max / 1_000_000.0;
    }

    private double DeterministicInterval(bool weSent, bool initial)
    {
        int ours = Math.Max(streamCount, 1);
        int members = peerMembers + ours;
        int senders = ours + (peerSends ? 1 : 0);
        return CircuitBreakerFormulas.DeterministicInterval(members, senders, weSent, options.RtcpBandwidth / 8.0, averageRtcpSize, initial);
    }
}

/// <summary>
/// The formulas of RFC 8083 and RFC 3550 the circuit breaker applies, as pure functions so each can be tested at, above and below
/// its threshold.
/// </summary>
internal static class CircuitBreakerFormulas
{
    // RFC 8083 section 4.3: the send rate is compared with ten times X.
    public const double CongestionFactor = 10.0;

    // RFC 3550 section 6.3.1 and Appendix A.7: Tmin 5 s (2.5 s before the first packet), senders get 25% of the RTCP bandwidth.
    private const double RtcpMinTimeSeconds = 5.0;
    private const double SenderBandwidthFraction = 0.25;

    // RFC 8083 section 4.3 CB_INTERVAL: max(15 s, 3 x Td).
    private const double CbIntervalFloorSeconds = 15.0;

    /// <summary>RFC 8083 section 4.2: <c>MEDIA_TIMEOUT = ceil(k * max(Tf, Tr, Tdr) / Tdr)</c>, in reports.</summary>
    public static int MediaTimeout(int k, double tf, double tr, double tdr)
    {
        double longest = Math.Max(tf, Math.Max(tr, tdr));
        return Math.Max(1, (int)Math.Ceiling(k * longest / tdr));
    }

    /// <summary>
    /// RFC 8083 section 4.3: <c>CB_INTERVAL = ceil(3 * min(max(10 * G * Tf, 10 * Tr, 3 * Tdr), max(15, 3 * Td)) / (3 * Tdr))</c>, in reports.
    /// <paramref name="tdr"/> is already <c>max(T_rr_interval, Tdr)</c> under AVPF.
    /// </summary>
    public static int CbInterval(int g, double tf, double tr, double tdr, double td)
    {
        double window = Math.Min(
            Math.Max(CongestionFactor * g * tf, Math.Max(CongestionFactor * tr, 3 * tdr)),
            Math.Max(CbIntervalFloorSeconds, 3 * td));
        return (int)Math.Ceiling(3 * window / (3 * tdr));
    }

    /// <summary>RFC 8083 section 4.3, the simplified TCP throughput equation (Mathis) in bytes per second: <c>X = s / (Tr * sqrt(2 * b * p / 3))</c> with <c>b = 1</c>.</summary>
    public static double ThroughputBytesPerSecond(double s, double tr, double p) => s / (tr * Math.Sqrt(2.0 * p / 3.0));

    /// <summary>
    /// RFC 8083 section 4.3: the average fraction lost, the sum of each interval's fraction times its duration over the total duration.
    /// </summary>
    public static double AverageLoss(ReadOnlySpan<double> fractions, ReadOnlySpan<double> durations)
    {
        double weighted = 0;
        double total = 0;
        for (int i = 0; i < fractions.Length; i++)
        {
            weighted += fractions[i] * durations[i];
            total += durations[i];
        }

        return total > 0 ? weighted / total : 0;
    }

    /// <summary>
    /// RFC 3550 section 6.3.1 (Appendix A.7): the deterministic interval <c>Td = max(Tmin, n * C)</c>. With at most 25% of the members
    /// sending, a sender uses 25% of the RTCP bandwidth and <c>n</c> counts the senders, a receiver 75% and the receivers; otherwise all
    /// members share the bandwidth. <paramref name="rtcpBandwidth"/> is in bytes per second.
    /// </summary>
    public static double DeterministicInterval(int members, int senders, bool weSent, double rtcpBandwidth, double averageRtcpSize, bool initial)
    {
        double bandwidth = rtcpBandwidth;
        int n = members;
        if (senders <= members * SenderBandwidthFraction)
        {
            if (weSent)
            {
                bandwidth *= SenderBandwidthFraction;
                n = senders;
            }
            else
            {
                bandwidth *= 1 - SenderBandwidthFraction;
                n -= senders;
            }
        }

        double interval = averageRtcpSize * Math.Max(n, 1) / bandwidth;
        double tmin = initial ? RtcpMinTimeSeconds / 2 : RtcpMinTimeSeconds;
        return Math.Max(tmin, interval);
    }
}
