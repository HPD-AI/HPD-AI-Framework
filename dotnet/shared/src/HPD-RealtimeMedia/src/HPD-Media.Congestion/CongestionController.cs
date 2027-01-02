#nullable enable

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Congestion;

/// <summary>
/// The send-side congestion controller (design section 4): libwebrtc's delay-based estimate (trendline and AIMD), its loss model over the
/// packets of the congestion feedback (the report rule without feedback), the drain of a standing queue, probes, the
/// application-limited detector, the remote limit, and the feedback-loss rules.
/// </summary>
/// <remarks>
/// <para>
/// The controller is a deterministic state machine over events stamped with <see cref="TimeProvider"/> timestamps. It owns no timer and
/// no thread: the transport calls <see cref="Process"/> from its 25 ms timer and every other method from the paths named in the design.
/// </para>
/// <para>
/// All members take one leaf lock. The controller never calls out while holding it: log events are written after it is released.
/// Per-packet methods allocate nothing; the send history and the scratch arrays grow in steps and only then allocate.
/// </para>
/// <para>
/// <b>Units.</b> Rates are bit/s over RTP header plus payload plus SRTP tag, excluding IP, UDP and TURN, the basis of W3C
/// <c>availableOutgoingBitrate</c>. A REMB value, which excludes all overhead by definition, is compared as given; the resulting bias of about
/// 5% is the same as libwebrtc's.
/// </para>
/// </remarks>
public sealed class CongestionController
{
    /// <summary>The most probe clusters pending at once (design section 4.4).</summary>
    public const int MaxPendingProbeClusters = 5;

    // design section 4.3 "Feedback lost": hold after 500 ms without feedback while sending, halve once per second from 1 s.
    private const long NoFeedbackHoldMicroseconds = 500_000;
    private const long NoFeedbackHalveMicroseconds = 1_000_000;
    private const long HalveIntervalMicroseconds = 1_000_000;

    // HPD: only keeps the sum of a long pause from overflowing, which is then not used.
    private const int MaxUnreportedBytes = 1 << 22;

    // design section 4.3: the loss fraction over the last second, a statistic only, in a bounded ring of per-report samples; it needs
    // 20 packets (send_side_bandwidth_estimation.cc:41, kLimitNumPackets).
    private const long LossWindowMicroseconds = 1_000_000;
    private const int LossWindowCapacity = 256; // HPD: an upper bound on the per-report samples of one second (feedback every 50-100 ms).
    private const int LossValidPackets = 20;

    // goog_cc_network_control.cc:48-49: the pacing multiplier is 1.1 with send-side feedback and 2.5 without.
    private const double PacingFactorWithFeedback = 1.1;
    private const double PacingFactorWithoutFeedback = 2.5;

    // HPD: the target is capped at twice the allocator's maximum, the multiple of the probe cap (probe_controller.cc, design section 4.4).
    private const long AllocationCapMultiplier = 2;

    // HPD: the target "is increasing" or "is decreasing" for 500 ms after it last moved that way (the state of design section 3.11).
    private const long StateWindowMicroseconds = 500_000;

    private readonly object gate = new();
    private readonly CongestionControllerOptions options;
    private readonly TimeScale scale;
    private readonly ILogger? logger;
    private readonly SendHistory history;
    private readonly AlrDetector alr = new();
    private readonly AcknowledgedBitrateEstimator acknowledged = new();
    private readonly ProbeBitrateEstimator probeEstimator = new();
    private readonly ProbeController probes;
    private readonly DelayBasedEstimator delay = new();
    private readonly LossBasedEstimator loss = new();
    private readonly StandingQueue queue = new();
    private readonly LossSample[] lossWindow = new LossSample[LossWindowCapacity];

    private AckedPacket[] received = new AckedPacket[64];
    private LossPacket[] reported = new LossPacket[64];
    private ProbeClusterBuffer pendingProbes;
    private int pendingProbeCount;
    private AllocationLimits limits;
    private int lossHead;
    private int lossCount;
    private long lossWindowLostBytes;
    private long lossWindowTotalBytes;
    private long lossWindowLostPackets;
    private long lossWindowTotalPackets;

    private long lastNow;
    private long lastSend = long.MinValue;
    private int unreportedBytes;
    private long sendEpochStart = long.MinValue;
    private long lastFeedback = long.MinValue;

    // The propagation round trip of the newest feedback that reported a packet received, or zero.
    private long feedbackRoundTrip;

    // The target when feedback stopped, before the halving of the silence; zero once a packet is reported received again.
    private long targetBeforeSilence;

    // The target when the cap of the senders' maximum fell below it; zero when no cap holds it down.
    private long targetBeforeCap;
    private long lastHalving = long.MinValue;
    private bool hasFeedback;
    private bool noFeedbackHold;
    private bool previouslyInAlr;
    private bool propagationRttStarted;

    private long reportedTarget;
    private long reportedStable;
    private BandwidthState reportedState = BandwidthState.NoFeedback;
    private BandwidthLimit reportedLimit = BandwidthLimit.Start;
    private int reportedLoss;
    private long reportedRtt;
    private bool changedSinceProcess;
    private long lastTargetChange;
    private int lastTargetDirection;
    private long lastTarget;
    private BandwidthLimitedCause lastCause;

    private long feedbackReports;
    private long unmatched;
    private long duplicates;

    private LogRequest pendingLog;

    /// <summary>Initializes the controller.</summary>
    /// <param name="options">The options; validated here.</param>
    /// <exception cref="ArgumentException">An option is invalid (for example <see cref="CongestionControllerOptions.MaxBitrate"/> below <see cref="CongestionControllerOptions.MinBitrate"/>).</exception>
    public CongestionController(CongestionControllerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        scale = new TimeScale(options.TimeProvider);
        logger = options.Logger;
        history = new SendHistory(options.Matching == CongestionPacketMatching.SsrcAndRtpSequence);
        probes = new ProbeController();
        lastNow = scale.ToMicroseconds(options.TimeProvider.GetTimestamp());
        ResetEstimators(lastNow, options.StartBitrate);
        reportedTarget = loss.TargetRate;
        reportedStable = loss.StableTarget;
        lastTarget = reportedTarget;
    }

    private struct LossSample
    {
        public long Time;
        public long LostBytes;
        public long TotalBytes;
        public long LostPackets;
        public long TotalPackets;
    }

    private struct LogRequest
    {
        public bool StateChanged;
        public bool RouteChanged;
        public bool FeedbackLost;
        public bool FeedbackHalved;
        public bool FeedbackResumed;
        public BandwidthState State;
        public BandwidthLimit Limit;
        public long Target;
        public long Silence;
    }

    /// <summary>Gets a snapshot of the controller.</summary>
    public CongestionState State
    {
        get
        {
            CongestionState state;
            lock (gate)
            {
                state = Snapshot(lastNow);
            }

            return state;
        }
    }

    /// <summary>Records a packet that left the transport (design section 3.3). Call after the send succeeded, in transport-sequence order.</summary>
    /// <param name="packet">The packet.</param>
    public void OnPacketSent(in SentPacketInfo packet)
    {
        lock (gate)
        {
            long send = scale.ToMicroseconds(packet.SendTicks);
            Advance(send);
            bool resumes = lastSend == long.MinValue || send - lastSend > NoFeedbackHoldMicroseconds;
            var record = new SentRecord
            {
                Sequence = packet.TransportSequence,
                SendMicroseconds = send,
                Size = packet.SizeBytes,

                // After a pause they are the bytes of the whole pause, which this one arrival would make a burst.
                UnreportedBytes = resumes ? 0 : unreportedBytes,
                Ssrc = packet.Ssrc,
                ProbeClusterId = packet.ProbeClusterId,
                RtpSequence = packet.RtpSequence,
                Class = packet.Class,
                Flags = SentRecord.Sent,
            };
            if (!history.TryAdd(record))
            {
                return;
            }

            unreportedBytes = 0;
            if (resumes)
            {
                sendEpochStart = send;
            }

            lastSend = Math.Max(lastSend, send);
            alr.OnBytesSent(packet.SizeBytes, send);
            if (options.CongestionFeedbackNegotiated)
            {
                // The RTT back-off compares the time since the last propagation-RTT sample, which only congestion feedback
                // provides. Without a negotiated mechanism there is none, so the back-off does not apply.
                loss.OnSentPacket(send);
                if (!propagationRttStarted)
                {
                    propagationRttStarted = true;
                    loss.UpdatePropagationRtt(send, 0);
                }
            }
        }
    }

    /// <summary>
    /// Records a packet that left the transport and whose arrival the peer's feedback does not report: its codec did not negotiate the
    /// mechanism. It is load on the path and part of the delivered rate, but no feedback is waited for on its account and its silence is no loss.
    /// </summary>
    /// <param name="sendTicks">The time the packet was sent, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <param name="sizeBytes">The size on the wire in bytes: RTP plus SRTP, excluding IP, UDP and TURN.</param>
    public void OnUnreportedPacketSent(long sendTicks, int sizeBytes)
    {
        lock (gate)
        {
            long send = scale.ToMicroseconds(sendTicks);
            Advance(send);
            alr.OnBytesSent(sizeBytes, send);

            unreportedBytes = Math.Min(unreportedBytes + sizeBytes, MaxUnreportedBytes);
        }
    }

    /// <summary>Records that the packet numbered <paramref name="transportSequence"/> was not sent (a failed send), so feedback gaps for it are not counted as loss.</summary>
    /// <param name="transportSequence">The extended transport sequence.</param>
    public void OnPacketNotSent(long transportSequence)
    {
        lock (gate)
        {
            history.MarkNotSent(transportSequence, lastNow);
        }
    }

    /// <summary>
    /// Processes one congestion-feedback report (transport-cc or RFC 8888), already parsed to per-packet observations
    /// (design section 3.10). The observations are matched against the send history; the arrays behind the span stay the caller's.
    /// </summary>
    /// <param name="observations">The report's observations, in the order the report lists them.</param>
    /// <param name="feedbackTicks">The time the report arrived, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    public void OnTransportFeedback(ReadOnlySpan<PacketObservation> observations, long feedbackTicks)
    {
        LogRequest log;
        lock (gate)
        {
            long feedbackTime = scale.ToMicroseconds(feedbackTicks);
            Advance(feedbackTime);
            ProcessFeedback(observations, feedbackTime);
            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>Gives the controller a loss summary from an RTCP report block. It is used only while no congestion feedback has been processed (design section 4.3).</summary>
    /// <param name="report">The summary.</param>
    public void OnLossReport(in LossReport report)
    {
        LogRequest log;
        lock (gate)
        {
            long time = scale.ToMicroseconds(report.ReceiveTicks);
            Advance(time);
            if (!hasFeedback)
            {
                loss.UpdatePacketsLost(Math.Max(report.LostPackets, 0), Math.Max(report.ExpectedPackets, 0), time);
                MaybeTriggerOnNetworkChanged(time);
            }

            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>Sets the remote bitrate limit (REMB, draft-alvestrand-rmcat-remb-03), in bit/s; zero or less removes it.</summary>
    /// <param name="bitsPerSecond">The limit.</param>
    public void OnRemoteBitrateLimit(long bitsPerSecond)
    {
        LogRequest log;
        lock (gate)
        {
            loss.UpdateReceiverEstimate(lastNow, bitsPerSecond <= 0 ? 0 : bitsPerSecond);
            MaybeTriggerOnNetworkChanged(lastNow);
            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>Gives the controller a round-trip time measurement (SR/RR, ICE or RFC 3611).</summary>
    /// <param name="roundTripTime">The round-trip time; zero or less is ignored.</param>
    public void OnRoundTripTime(TimeSpan roundTripTime)
    {
        if (roundTripTime <= TimeSpan.Zero)
        {
            return;
        }

        LogRequest log;
        lock (gate)
        {
            long micros = roundTripTime.Ticks / (TimeSpan.TicksPerMillisecond / 1000);
            delay.OnRttUpdate(micros);
            loss.UpdateRtt(micros);
            MaybeTriggerOnNetworkChanged(lastNow);
            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>The network route changed (ICE restart or path replace): every estimate restarts from the start bitrate (libwebrtc <c>OnNetworkRouteChange</c> with restart).</summary>
    public void OnNetworkRouteChanged()
    {
        LogRequest log;
        lock (gate)
        {
            history.Clear();
            ResetEstimators(lastNow, options.StartBitrate);
            pendingLog.RouteChanged = true;
            changedSinceProcess = true;
            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>
    /// Sending goes on after the transport held it while the path was silent. What was sent before is forgotten, so late
    /// feedback reports no loss of it. When feedback had stopped, every estimator starts over from the target it had then,
    /// not from what the silence halved it to, and probes as at a start.
    /// </summary>
    /// <param name="nowTicks">The time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    public void OnSendingReleased(long nowTicks)
    {
        LogRequest log;
        lock (gate)
        {
            Advance(scale.ToMicroseconds(nowTicks));
            history.Clear();
            unreportedBytes = 0;
            lastSend = long.MinValue;
            if (targetBeforeSilence > 0)
            {
                ResetEstimators(lastNow, targetBeforeSilence);
                changedSinceProcess = true;
            }

            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>
    /// Gives the controller the allocator's totals. A larger maximum can start a probe (design section 4.4). While no feedback
    /// arrives, as when only audio that nobody reports is sent, a larger maximum also gives back what the smaller one took:
    /// nothing else would raise the target for a sender that joins.
    /// </summary>
    /// <param name="newLimits">The totals.</param>
    public void OnAllocationLimits(in AllocationLimits newLimits)
    {
        LogRequest log;
        lock (gate)
        {
            limits = newLimits;
            long target = loss.CurrentTarget;
            long cap = loss.MaxConfigured;
            ApplyLimits();
            FollowCap(target, cap);
            int count = probes.OnMaxTotalAllocatedBitrate(newLimits.MaxAllocatableBitrate, lastNow, ProbeScratch());
            CommitProbes(count);
            MaybeTriggerOnNetworkChanged(lastNow);
            log = TakeLog();
        }

        Emit(in log);
    }

    /// <summary>
    /// Says whether the caller has anything that can carry a probe: a sender that pads and has sent media. True until it is
    /// told otherwise. While it is false no probe is asked for, and the first ones, which find the rate a call starts at, wait
    /// for it.
    /// </summary>
    /// <param name="canProbe">Whether a probe cluster asked for now would be sent.</param>
    public void SetCanProbe(bool canProbe)
    {
        lock (gate)
        {
            CommitProbes(probes.SetCanProbe(canProbe, lastNow, ProbeScratch()));
        }
    }

    /// <summary>
    /// Advances the controller to <paramref name="nowTicks"/>: applies the time-driven rules (loss evaluation, feedback loss, probe
    /// timeouts) and returns the target, the pacing and padding rates and any new probe clusters. The transport calls it every 25 ms.
    /// </summary>
    /// <param name="nowTicks">The time, as a <see cref="TimeProvider.GetTimestamp"/> value.</param>
    /// <returns>The update.</returns>
    public CongestionUpdate Process(long nowTicks)
    {
        LogRequest log;
        CongestionUpdate update;
        lock (gate)
        {
            long now = scale.ToMicroseconds(nowTicks);
            Advance(now);
            UpdateFeedbackLoss(now);
            if (!noFeedbackHold)
            {
                loss.UpdateEstimate(now);
            }

            int count = probes.Process(now, hasFeedback, ProbeScratch());
            CommitProbes(count);
            MaybeTriggerOnNetworkChanged(now);
            long target = loss.TargetRate;
            long paddingRate = PaddingRate(target);
            update = new CongestionUpdate(
                target,
                Math.Min(loss.StableTarget, target),
                PacingRate(target),
                paddingRate,
                changedSinceProcess,
                in pendingProbes,
                pendingProbeCount);
            changedSinceProcess = false;
            pendingProbes = default;
            pendingProbeCount = 0;
            log = TakeLog();
        }

        Emit(in log);
        return update;
    }

    private Span<ProbeClusterConfig> ProbeScratch()
    {
        Span<ProbeClusterConfig> all = pendingProbes;
        return all[pendingProbeCount..];
    }

    private void CommitProbes(int count) => pendingProbeCount += count;

    private void Advance(long time)
    {
        if (time > lastNow)
        {
            lastNow = time;
        }
    }

    private void ResetEstimators(long now, long start)
    {
        targetBeforeSilence = 0;
        delay.Reset();
        queue.Reset();
        loss.Reset();
        acknowledged.Reset();
        probeEstimator.Reset();
        alr.Reset();
        probes.Reset(now);
        lossHead = 0;
        lossCount = 0;
        lossWindowLostBytes = lossWindowTotalBytes = lossWindowLostPackets = lossWindowTotalPackets = 0;
        hasFeedback = false;
        noFeedbackHold = false;
        unreportedBytes = 0;
        lastFeedback = long.MinValue;
        lastHalving = long.MinValue;
        sendEpochStart = now;
        previouslyInAlr = false;
        propagationRttStarted = false;
        pendingProbes = default;
        pendingProbeCount = 0;
        reportedRtt = 0;
        feedbackRoundTrip = 0;

        long min = options.MinBitrate;
        long max = options.MaxBitrate ?? 0;
        loss.SetMinMax(min, max);
        loss.SetSendBitrate(start, now);
        delay.SetStartBitrate(start);
        delay.SetMinBitrate(min);
        probes.SetBitrates(start, max);
        alr.SetEstimatedBitrate(start);
        ApplyLimits();
        targetBeforeCap = start > loss.MaxConfigured ? start : 0;
        reportedState = BandwidthState.NoFeedback;
        reportedLimit = BandwidthLimit.Start;
        lastTarget = loss.TargetRate;
        reportedTarget = lastTarget;
        lastTargetDirection = 0;
        lastTargetChange = now;
        lastCause = BandwidthLimitedCause.DelayBased;
        if (limits.MaxAllocatableBitrate > 0)
        {
            int count = probes.OnMaxTotalAllocatedBitrate(limits.MaxAllocatableBitrate, now, ProbeScratch());
            CommitProbes(count);
        }
    }

    // Only what the cap took comes back: a target below the cap is what the network left of it.
    private void FollowCap(long target, long previousCap)
    {
        bool capped = target >= previousCap;
        long cap = loss.MaxConfigured;
        if (cap < target)
        {
            targetBeforeCap = capped ? Math.Max(targetBeforeCap, target) : target;
        }
        else if (!capped)
        {
            targetBeforeCap = 0;
        }
        else if (cap > previousCap && targetBeforeCap > 0 && (!hasFeedback || lastNow - lastFeedback >= NoFeedbackHoldMicroseconds))
        {
            long back = Math.Min(targetBeforeCap, cap);
            loss.SetSendBitrate(back, lastNow);
            if (hasFeedback)
            {
                delay.SetEstimate(back, lastNow);
                loss.RestartLossModel();
            }

            if (back == targetBeforeCap)
            {
                targetBeforeCap = 0;
            }
        }
    }

    private void ApplyLimits()
    {
        long min = Math.Max(Math.Max(options.MinBitrate, AimdRateControl.CongestionControllerMinBitrate), limits.MinAllocatableBitrate);
        long max = options.MaxBitrate ?? 0;
        if (limits.MaxAllocatableBitrate > 0)
        {
            long cap = limits.MaxAllocatableBitrate * AllocationCapMultiplier;
            max = max > 0 ? Math.Min(max, cap) : cap;
        }

        if (max > 0 && max < min)
        {
            max = min;
        }

        loss.SetMinMax(min, max);
        delay.SetMinBitrate(min);
        probes.SetBitrates(0, options.MaxBitrate ?? 0);
    }

    private void ProcessFeedback(ReadOnlySpan<PacketObservation> observations, long feedbackTime)
    {
        feedbackReports++;
        if (received.Length < observations.Length)
        {
            received = new AckedPacket[Math.Max(received.Length * 2, observations.Length)];
        }

        if (reported.Length < observations.Length)
        {
            reported = new LossPacket[Math.Max(reported.Length * 2, observations.Length)];
        }

        int reportedCount = 0;
        int openObservation = loss.OpenLossObservation;

        int receivedCount = 0;
        long lostBytes = 0;
        long totalBytes = 0;
        long lostPackets = 0;
        long totalPackets = 0;
        bool bySsrc = options.Matching == CongestionPacketMatching.SsrcAndRtpSequence;
        foreach (ref readonly PacketObservation observation in observations)
        {
            ref SentRecord record = ref (bySsrc
                ? ref history.Find(observation.Ssrc, observation.RtpSequence)
                : ref history.Find(observation.TransportSequence));
            if (Unsafe.IsNullRef(ref record) || (record.Flags & SentRecord.Sent) == 0)
            {
                if (Unsafe.IsNullRef(ref record) || (record.Flags & SentRecord.NotSent) == 0)
                {
                    unmatched++;
                }

                continue;
            }

            if (observation.Received)
            {
                if ((record.Flags & SentRecord.Received) != 0)
                {
                    duplicates++;
                    continue;
                }

                if ((record.Flags & SentRecord.LossCounted) == 0)
                {
                    totalBytes += record.Size;
                    totalPackets++;
                }

                record.Flags |= SentRecord.Received;
                reported[reportedCount++] = new LossPacket
                {
                    SendMicroseconds = record.SendMicroseconds,
                    Size = record.Size,
                    LossObservation = record.LossObservation,
                };
                received[receivedCount++] = new AckedPacket
                {
                    SendMicroseconds = record.SendMicroseconds,
                    ArrivalMicroseconds = scale.ToMicroseconds(observation.ArrivalTicks),
                    Size = record.Size,
                    UnreportedBytes = record.UnreportedBytes,
                    ProbeClusterId = record.ProbeClusterId,
                };
            }
            else if ((record.Flags & (SentRecord.LossCounted | SentRecord.Received)) == 0)
            {
                // Reported lost the first time. A later report may still show it received (late): the loss model takes it back
                // if the observation that holds the loss is still open; the loss fraction of the last second keeps it.
                record.Flags |= SentRecord.LossCounted;
                record.LossObservation = openObservation;
                reported[reportedCount++] = new LossPacket { SendMicroseconds = record.SendMicroseconds, Size = record.Size, Lost = true };
                lostBytes += record.Size;
                totalBytes += record.Size;
                lostPackets++;
                totalPackets++;
            }
        }

        Span<AckedPacket> sorted = received.AsSpan(0, receivedCount);
        SortByArrival(sorted);

        bool firstFeedback = !hasFeedback;
        hasFeedback = true;
        if (noFeedbackHold)
        {
            noFeedbackHold = false;
            pendingLog.FeedbackResumed = true;
            pendingLog.Target = loss.TargetRate;
        }

        lastFeedback = feedbackTime;
        if (receivedCount > 0)
        {
            targetBeforeSilence = 0;
        }

        if (firstFeedback)
        {
            changedSinceProcess = true;
        }

        long maxReceive = long.MinValue;
        foreach (ref readonly AckedPacket packet in sorted)
        {
            maxReceive = Math.Max(maxReceive, packet.ArrivalMicroseconds);
        }

        long minPropagationRtt = long.MaxValue;
        foreach (ref readonly AckedPacket packet in sorted)
        {
            long feedbackRtt = feedbackTime - packet.SendMicroseconds;
            long pending = maxReceive - packet.ArrivalMicroseconds;
            minPropagationRtt = Math.Min(minPropagationRtt, feedbackRtt - pending);
        }

        if (minPropagationRtt != long.MaxValue)
        {
            loss.UpdatePropagationRtt(feedbackTime, minPropagationRtt);
            feedbackRoundTrip = minPropagationRtt;
        }

        if (previouslyInAlr && !alr.InAlr)
        {
            acknowledged.SetAlrEnded(feedbackTime);
        }

        previouslyInAlr = alr.InAlr;
        acknowledged.Process(sorted);
        long? acked = acknowledged.Bitrate;

        for (int i = 0; i < sorted.Length; i++)
        {
            ref readonly AckedPacket packet = ref sorted[i];
            if (packet.ProbeClusterId != 0 && probes.TryGetCluster(packet.ProbeClusterId, out int minProbes, out int minBytes))
            {
                probeEstimator.Handle(in packet, minProbes, minBytes);
            }
        }

        long? probeBitrate = probeEstimator.FetchAndResetLastEstimatedBitrate();
        if (probeBitrate.HasValue && acked.HasValue)
        {
            // goog_cc_network_control.cc:<c>limit_probes_lower_than_throughput_estimate_</c>: a probe result is at least
            // min(the delay-based estimate, 0.85 x the acknowledged rate).
            long limit = Math.Min(delay.LastEstimate, (long)(acked.Value * 0.85));
            probeBitrate = Math.Max(probeBitrate.Value, limit);
        }

        if (probeBitrate.HasValue)
        {
            probes.OnProbeResult();
        }

        // A cluster that arrived as fast as it left shows that the path carries at least its rate, and nothing about more. Below the
        // delay-based estimate that is no news, and taking it would lower the estimate to the rate the cluster was sent at: the
        // target is capped by what the senders ask for, so a probe for senders turned on again is that slow.
        if (probeBitrate < delay.LastEstimate && !probeEstimator.Saturated)
        {
            probeBitrate = null;
        }

        if (probeBitrate.HasValue)
        {
            acknowledged.ExpectFastChange();

            // The pinned libwebrtc defines LinkCapacityEstimator::OnProbeRate but never calls it; HPD wires it on purpose (design section 4.2).
            delay.RateControl.LinkCapacity.OnProbeRate(probeBitrate.Value);
        }

        bool wasDraining = queue.Draining;
        queue.Update(sorted, feedbackTime, lostPackets);
        DelayBasedEstimator.Result result = delay.Process(sorted, feedbackTime, acked, probeBitrate, queue.Delay);
        if (result.Updated)
        {
            if (result.Probe)
            {
                loss.SetSendBitrate(result.TargetBitrate, feedbackTime);
            }

            loss.UpdateDelayBasedEstimate(feedbackTime, result.TargetBitrate);
        }

        AddLossSample(feedbackTime, lostBytes, totalBytes, lostPackets, totalPackets);
        if (lossWindowTotalPackets >= LossValidPackets && lossWindowTotalBytes > 0)
        {
            loss.SetFeedbackLossFraction((int)Math.Min(255, lossWindowLostBytes * 256 / lossWindowTotalBytes));
        }

        loss.UpdateFeedback(reported.AsSpan(0, reportedCount), delay.LastEstimate, acked ?? 0, alr.InAlr);
        loss.UpdateEstimate(feedbackTime);

        if (wasDraining && !queue.Draining)
        {
            EndDrain(feedbackTime);
        }

        // Below the delivered rate while the queue drains, so that it shrinks.
        loss.SetDrainLimit(queue.Draining ? (long)(queue.DeliveredBitrate * queue.DrainFactor) : long.MaxValue);
        MaybeTriggerOnNetworkChanged(feedbackTime);
        if (result.RecoveredFromOveruse)
        {
            CommitProbes(probes.RequestProbe(feedbackTime, ProbeScratch()));
        }
    }

    // While a queue stands the delivered rate is the path's. The delay-based estimate from before is not kept above it, or it would
    // fill the queue again at once; and what the loss model saw was the drop.
    private void EndDrain(long feedbackTime)
    {
        long decreased = (long)(AimdRateControl.Beta * queue.DeliveredBitrate);
        if (decreased > 0 && decreased < delay.LastEstimate)
        {
            delay.SetEstimate(decreased, feedbackTime);
            loss.UpdateDelayBasedEstimate(feedbackTime, delay.LastEstimate);
        }

        loss.RestartLossModel();
    }

    /// <summary>
    /// Sorts by arrival time, then send time, in place and without allocating: an insertion sort for the usual almost-ordered report,
    /// a heap sort when a report is far out of order.
    /// </summary>
    internal static void SortByArrival(Span<AckedPacket> packets)
    {
        int moves = 0;
        for (int i = 1; i < packets.Length; i++)
        {
            AckedPacket key = packets[i];
            int j = i - 1;
            while (j >= 0 && After(in packets[j], in key))
            {
                packets[j + 1] = packets[j];
                j--;
                if (++moves > 8 * packets.Length)
                {
                    packets[j + 1] = key;
                    HeapSort(packets);
                    return;
                }
            }

            packets[j + 1] = key;
        }
    }

    private static bool After(in AckedPacket left, in AckedPacket right) =>
        left.ArrivalMicroseconds > right.ArrivalMicroseconds ||
        left.ArrivalMicroseconds == right.ArrivalMicroseconds && left.SendMicroseconds > right.SendMicroseconds;

    private static void HeapSort(Span<AckedPacket> packets)
    {
        int count = packets.Length;
        for (int start = count / 2 - 1; start >= 0; start--)
        {
            SiftDown(packets, start, count);
        }

        for (int end = count - 1; end > 0; end--)
        {
            (packets[0], packets[end]) = (packets[end], packets[0]);
            SiftDown(packets, 0, end);
        }
    }

    private static void SiftDown(Span<AckedPacket> packets, int root, int count)
    {
        while (true)
        {
            int child = 2 * root + 1;
            if (child >= count)
            {
                return;
            }

            if (child + 1 < count && After(in packets[child + 1], in packets[child]))
            {
                child++;
            }

            if (!After(in packets[child], in packets[root]))
            {
                return;
            }

            (packets[root], packets[child]) = (packets[child], packets[root]);
            root = child;
        }
    }

    // The last second of loss.
    private void AddLossSample(long time, long lostBytes, long totalBytes, long lostPackets, long totalPackets)
    {
        while (lossCount > 0 && (time - lossWindow[lossHead].Time > LossWindowMicroseconds || lossCount == LossWindowCapacity))
        {
            ref LossSample old = ref lossWindow[lossHead];
            lossWindowLostBytes -= old.LostBytes;
            lossWindowTotalBytes -= old.TotalBytes;
            lossWindowLostPackets -= old.LostPackets;
            lossWindowTotalPackets -= old.TotalPackets;
            lossHead = (lossHead + 1) % LossWindowCapacity;
            lossCount--;
        }

        if (totalPackets == 0)
        {
            return;
        }

        lossWindow[(lossHead + lossCount) % LossWindowCapacity] = new LossSample
        {
            Time = time,
            LostBytes = lostBytes,
            TotalBytes = totalBytes,
            LostPackets = lostPackets,
            TotalPackets = totalPackets,
        };
        lossCount++;
        lossWindowLostBytes += lostBytes;
        lossWindowTotalBytes += totalBytes;
        lossWindowLostPackets += lostPackets;
        lossWindowTotalPackets += totalPackets;
    }

    /// <summary>The feedback-loss rules (design section 4.3, "Feedback lost"; RFC 8888 section 5).</summary>
    private void UpdateFeedbackLoss(long now)
    {
        if (!options.CongestionFeedbackNegotiated)
        {
            return;
        }

        bool sending = lastSend != long.MinValue && now - lastSend <= NoFeedbackHoldMicroseconds;
        if (!sending)
        {
            noFeedbackHold = false;
            return;
        }

        long reference = Math.Max(lastFeedback, sendEpochStart);
        long silence = now - reference;
        if (silence < NoFeedbackHoldMicroseconds)
        {
            return;
        }

        if (!noFeedbackHold)
        {
            noFeedbackHold = true;
            if (hasFeedback && targetBeforeSilence == 0)
            {
                targetBeforeSilence = loss.TargetRate;
            }

            pendingLog.FeedbackLost = true;
            pendingLog.Silence = silence;
            pendingLog.Target = loss.TargetRate;
            changedSinceProcess = true;
        }

        if (silence >= NoFeedbackHalveMicroseconds && (lastHalving == long.MinValue || now - lastHalving >= HalveIntervalMicroseconds))
        {
            lastHalving = now;
            long halved = Math.Max(loss.TargetRate / 2, loss.MinConfigured);
            if (halved < loss.TargetRate)
            {
                loss.SetSendBitrate(halved, now);
                delay.SetEstimate(halved, now);
                loss.RestartLossModel();
                pendingLog.FeedbackHalved = true;
                pendingLog.Silence = silence;
                pendingLog.Target = halved;
                MaybeTriggerOnNetworkChanged(now);
            }
        }
    }

    // While the loss model tries a higher rate, padding fills what the encoder leaves, so that the rate is really tried.
    // It goes on while the path is overused or its queue drained: when every video is paused it is all that is sent, and without feedback
    // about it neither would ever end.
    private long PaddingRate(long target) => loss.IncreasingWithPadding ? target : Math.Min(limits.MaxPaddingBitrate, target);

    private long PacingRate(long target)
    {
        double factor = options.CongestionFeedbackNegotiated || hasFeedback ? PacingFactorWithFeedback : PacingFactorWithoutFeedback;
        return (long)(Math.Max(limits.MinAllocatableBitrate, target) * factor);
    }

    private void MaybeTriggerOnNetworkChanged(long now)
    {
        long target = loss.TargetRate;
        int fraction = loss.FractionLoss;
        long rtt = loss.RoundTripTime;
        BandwidthLimit limit = CurrentLimit(now);
        BandwidthState state = CurrentState(now);
        if (target != lastTarget)
        {
            lastTargetDirection = target > lastTarget ? 1 : -1;
            lastTargetChange = now;
        }

        if (target != reportedTarget || fraction != reportedLoss || rtt != reportedRtt || limit != reportedLimit || state != reportedState)
        {
            bool targetChanged = target != reportedTarget;
            bool stateChanged = limit != reportedLimit || state != reportedState;
            reportedTarget = target;
            reportedStable = loss.StableTarget;
            reportedLoss = fraction;
            reportedRtt = rtt;
            reportedLimit = limit;
            reportedState = state;
            changedSinceProcess = true;
            if (targetChanged)
            {
                alr.SetEstimatedBitrate(target);
            }

            if (stateChanged)
            {
                pendingLog.StateChanged = true;
                pendingLog.State = state;
                pendingLog.Limit = limit;
                pendingLog.Target = target;
            }
        }

        // The probe controller hears of a new target and of a new cause: the loss model can change state at one target.
        BandwidthLimitedCause cause = LimitedCause(now);
        if (target != lastTarget || cause != lastCause)
        {
            lastCause = cause;
            int count = probes.SetEstimatedBitrate(target, cause, now, ProbeScratch());
            CommitProbes(count);
            lastTarget = target;
        }
    }

    private BandwidthLimitedCause LimitedCause(long now)
    {
        BandwidthUsage detector = delay.LastState;
        if (queue.Draining || detector == BandwidthUsage.Overusing || detector == BandwidthUsage.Underusing)
        {
            return BandwidthLimitedCause.DelayIncreased;
        }

        if (loss.IsRttAboveLimit)
        {
            return BandwidthLimitedCause.RttBackoff;
        }

        return loss.LossLimited(now) ? BandwidthLimitedCause.LossLimited : BandwidthLimitedCause.DelayBased;
    }

    private BandwidthLimit CurrentLimit(long now)
    {
        if (!hasFeedback)
        {
            return BandwidthLimit.Start;
        }

        long target = loss.TargetRate;
        if (loss.ReceiverLimit != long.MaxValue && target >= loss.ReceiverLimit && loss.ReceiverLimit < loss.CurrentTarget)
        {
            return BandwidthLimit.RemoteLimit;
        }

        if (limits.MaxAllocatableBitrate > 0 && target >= loss.MaxConfigured)
        {
            return BandwidthLimit.Allocation;
        }

        if (limits.MinAllocatableBitrate > 0 && target <= loss.MinConfigured && loss.MinConfigured == limits.MinAllocatableBitrate)
        {
            return BandwidthLimit.Allocation;
        }

        // The drain is the delay's doing, whatever the loss model says meanwhile.
        if (queue.Draining)
        {
            return BandwidthLimit.Delay;
        }

        return loss.IsRttAboveLimit || loss.LossLimited(now) ? BandwidthLimit.Loss : BandwidthLimit.Delay;
    }

    private BandwidthState CurrentState(long now)
    {
        if (!hasFeedback || noFeedbackHold)
        {
            return BandwidthState.NoFeedback;
        }

        if (probes.WaitingForResult)
        {
            return BandwidthState.Probing;
        }

        if (delay.DetectorState == BandwidthUsage.Overusing || (lastTargetDirection < 0 && now - lastTargetChange < StateWindowMicroseconds))
        {
            return BandwidthState.Decreasing;
        }

        if (lastTargetDirection > 0 && now - lastTargetChange < StateWindowMicroseconds)
        {
            return BandwidthState.Increasing;
        }

        return BandwidthState.Holding;
    }

    private CongestionState Snapshot(long now)
    {
        long target = loss.TargetRate;
        return new CongestionState
        {
            TargetBitrate = target,
            StableTargetBitrate = Math.Min(loss.StableTarget, target),
            PacingBitrate = PacingRate(target),
            PaddingBitrate = PaddingRate(target),
            RoundTripTime = TimeSpan.FromTicks(loss.RoundTripTime * (TimeSpan.TicksPerMillisecond / 1000)),
            LossFraction = loss.FractionLoss / 256.0,
            FeedbackLossFraction = lossWindowTotalBytes > 0 ? (double)lossWindowLostBytes / lossWindowTotalBytes : 0,
            FeedbackRoundTripTime = TimeSpan.FromTicks(feedbackRoundTrip * (TimeSpan.TicksPerMillisecond / 1000)),
            State = CurrentState(now),
            Limit = CurrentLimit(now),
            InApplicationLimitedRegion = alr.InAlr,
            HasFeedback = hasFeedback,
            AcknowledgedBitrate = acknowledged.Bitrate ?? 0,
            FeedbackReports = feedbackReports,
            UnmatchedObservations = unmatched,
            DuplicateObservations = duplicates,
            ProbeClustersIssued = probes.ClustersIssued,
        };
    }

    private LogRequest TakeLog()
    {
        LogRequest request = pendingLog;
        pendingLog = default;
        return request;
    }

    private void Emit(in LogRequest log)
    {
        if (logger is null)
        {
            return;
        }

        if (log.RouteChanged)
        {
            CongestionLog.RouteChanged(logger, options.StartBitrate);
        }

        if (log.StateChanged)
        {
            CongestionLog.StateChanged(logger, log.State, log.Limit, log.Target);
        }

        if (log.FeedbackLost)
        {
            CongestionLog.FeedbackLost(logger, TimeSpan.FromTicks(log.Silence * (TimeSpan.TicksPerMillisecond / 1000)), log.Target);
        }

        if (log.FeedbackHalved)
        {
            CongestionLog.FeedbackHalved(logger, TimeSpan.FromTicks(log.Silence * (TimeSpan.TicksPerMillisecond / 1000)), log.Target);
        }

        if (log.FeedbackResumed)
        {
            CongestionLog.FeedbackResumed(logger, log.Target);
        }
    }
}
