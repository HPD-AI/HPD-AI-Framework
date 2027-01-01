#nullable enable

using HPD.Media.Congestion;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport;

public sealed partial class RtpTransport
{
    /// <summary>How often the transport asks the controller for its next decision (design section 4.0).</summary>
    internal static readonly TimeSpan ProcessInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// How long a sender is given nothing to send before its share goes to the others (libwebrtc <c>video_send_stream_impl.cc</c>: an encoder that
    /// produced nothing for 2 s leaves the allocator until its next frame). A camera that is off and a screen nobody shares take nothing then.
    /// </summary>
    internal static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(2);

    /// <summary>The share of the previous target a new <see cref="BandwidthChanged"/> must differ by when nothing else changed (design section 10: raised when the value changed beyond a threshold).</summary>
    private const double BandwidthChangeFraction = 0.05;

    // goog_cc_network_control.cc:48-49: the pacing multiplier before the first controller exists (no congestion feedback is known).
    private const double PacingFactorWithoutFeedback = 2.5;

    private const string CongestionControllerCategory = "HPD.Media.Congestion.CongestionController";
    private const string AllocatorCategory = "HPD.Media.Congestion.BitrateAllocator";

    private readonly BitrateAllocator allocator;
    private readonly RtcpCircuitBreaker? breaker;
    private readonly RtpCoalescedWorkItem allocationSignal;
    private readonly RtpCoalescedWorkItem bandwidthSignal;
    private readonly RtpCoalescedWorkItem alertSignal;
    private readonly object bandwidthGate = new();
    private CongestionController? controller;
    private bool controllerNegotiated;
    private CongestionPacketMatching controllerMatching;
    private ITimer? processTimer;
    private int processActive;
    private EncodingAllocation[] allocationScratch = new EncodingAllocation[8];
    private RtpBandwidthEstimate bandwidth;
    private RtpBandwidthEstimate lastRaisedBandwidth;
    private bool haveRaisedBandwidth;
    private RtpCircuitBreakerTrip? breakerTrip;
    private AllocationLimits publishedLimits;
    private bool haveLimits;
    private long targetBitrate;
    private long breakerCut = long.MaxValue;
    private int rtpStopped;
    private int mediaHeld;
    private long lastPacingRate;
    private long lastPaddingRate;
    private long paddingSent;
    private long paddingBytesSent;
    private long probeClustersSent;
    private long probePacketsSent;
    private int lastProbeClusterReported;
    private Action<RtpBandwidthEstimate>? bandwidthChanged;

    /// <summary>
    /// Gets what the transport estimates of the path it sends on: the target rate for all senders, the pacing and padding rates, the round trip time,
    /// the loss fraction, the direction and the limit of the estimate, and the feedback it rests on (design section 3.11). <see cref="BandwidthState.NoFeedback"/>
    /// says the target is only the start bitrate or a hold, no measurement of the path, until the first congestion feedback arrives. The start bitrate
    /// (<see cref="RtpCongestionOptions.StartBitrate"/>, 300 kbit/s) is capped at twice the sum of the senders' maximum bitrates, so one default audio sender
    /// starts at a 128 kbit/s target and a 320 kbit/s pacing rate.
    /// </summary>
    public RtpBandwidthEstimate Bandwidth
    {
        get
        {
            lock (bandwidthGate)
            {
                return bandwidth;
            }
        }
    }

    /// <summary>
    /// Raised when <see cref="Bandwidth"/> changed beyond what is worth a callback: its state, limit or feedback mechanism changed, or its target moved by 5%.
    /// It is raised on a pool thread, outside every lock of the transport, never after the transport was disposed; several changes before it runs are
    /// delivered as the latest. A handler that throws is logged and the transport carries on.
    /// </summary>
    public event Action<RtpBandwidthEstimate>? BandwidthChanged
    {
        add
        {
            Action<RtpBandwidthEstimate>? current = Volatile.Read(ref bandwidthChanged);
            while (true)
            {
                var combined = (Action<RtpBandwidthEstimate>?)Delegate.Combine(current, value);
                Action<RtpBandwidthEstimate>? seen = Interlocked.CompareExchange(ref bandwidthChanged, combined, current);
                if (ReferenceEquals(seen, current))
                {
                    return;
                }

                current = seen;
            }
        }

        remove
        {
            Action<RtpBandwidthEstimate>? current = Volatile.Read(ref bandwidthChanged);
            while (true)
            {
                var combined = (Action<RtpBandwidthEstimate>?)Delegate.Remove(current, value);
                Action<RtpBandwidthEstimate>? seen = Interlocked.CompareExchange(ref bandwidthChanged, combined, current);
                if (ReferenceEquals(seen, current))
                {
                    return;
                }

                current = seen;
            }
        }
    }

    /// <summary>
    /// Gets what the circuit breaker did last (design section 4.5), or null while it did nothing: <see cref="CircuitBreakerAction.ReduceRate"/> cut the rate
    /// and paused the non-audio encodings; <see cref="CircuitBreakerAction.Stop"/> ended the transport's RTP and raised <see cref="RtpTransportAlert.CircuitBreaker"/>.
    /// </summary>
    public RtpCircuitBreakerTrip? CircuitBreakerTrip
    {
        get
        {
            lock (bandwidthGate)
            {
                return breakerTrip;
            }
        }
    }

    /// <summary>Stops the transport as the circuit breaker's <see cref="CircuitBreakerAction.Stop"/> verdict does (a test seam: the breaker itself needs minutes of RTCP silence).</summary>
    internal void StopForTesting(CircuitBreakerReason reason, TimeSpan triggeringInterval) =>
        HandleBreakerVerdict(new CircuitBreakerVerdict { Action = CircuitBreakerAction.Stop, Reason = reason, TriggeringInterval = triggeringInterval });

    /// <summary>Gets a value indicating whether the circuit breaker stopped the transport's RTP: nothing is sent any more and senders drop what they are given.</summary>
    internal bool RtpStopped => Volatile.Read(ref rtpStopped) != 0;

    /// <summary>Gets a value indicating whether a sender of <paramref name="kind"/> may send now: false once the breaker stopped RTP, and for non-audio kinds while the breaker's cut holds.</summary>
    internal bool MaySend(RtpMediaKind kind) => Volatile.Read(ref rtpStopped) == 0 && !MediaHeld && (kind == RtpMediaKind.Audio || Volatile.Read(ref breakerCut) == long.MaxValue);

    /// <summary>Gets a value indicating whether the owner holds the transport's RTP (<see cref="SetMediaHeld"/>).</summary>
    internal bool MediaHeld => Volatile.Read(ref mediaHeld) != 0;

    /// <summary>Gets the controller's target, which the retransmission budget is a share of (design section 3.5): the fixed rate in the test mode.</summary>
    internal long RetransmissionTargetBitrate => Volatile.Read(ref targetBitrate);

    /// <summary>Gets the congestion controller, or null in the fixed-rate test mode.</summary>
    internal CongestionController? Controller => Volatile.Read(ref controller);

    /// <summary>Gets the bitrate allocator.</summary>
    internal BitrateAllocator Allocator => allocator;

    /// <summary>Gets the circuit breaker, or null when it is off.</summary>
    internal RtcpCircuitBreaker? Breaker => breaker;

    /// <summary>
    /// Gets a value indicating whether the egress loop is parked: it waits for a wake-up with nothing queued that it could send now. The network simulator
    /// moves fake time only when both transports are, so a run does not depend on how fast the pool threads are.
    /// </summary>
    internal bool EgressIdle => signal.IsWaiting;

    /// <summary>Gets a value indicating whether every observer has heard its sender's latest allocation, for tests on fake time.</summary>
    internal bool AllocationsDelivered => allocationSignal.IsIdle;

    /// <summary>Holds the parked egress loop: what is queued from here to <see cref="ReleaseEgress"/> is there all at once when it wakes (the network simulator).</summary>
    internal void HoldEgress() => signal.Hold();

    /// <summary>Lets the egress loop run again after <see cref="HoldEgress"/>.</summary>
    internal void ReleaseEgress() => signal.Release();

    /// <summary>Gets the probe packets sent so far (the packets of probe clusters, among the padding packets), for tests.</summary>
    internal long ProbePacketsSent => Interlocked.Read(ref probePacketsSent);

    /// <summary>Gets the padding and probe bytes built so far, for tests.</summary>
    internal long PaddingBytesBuilt => Interlocked.Read(ref paddingBytesSent);

    private long InitialPacingRate() =>
        options.Congestion.FixedRate ?? (long)(options.Congestion.StartBitrate * PacingFactorWithoutFeedback);

    private static CongestionPacketMatching MatchingOf(RtpFeedbackSet feedback) =>
        feedback.Mechanism == RtpCongestionMechanism.CongestionControlFeedback ? CongestionPacketMatching.SsrcAndRtpSequence : CongestionPacketMatching.TransportSequence;

    private RtpFeedbackMechanism PublicMechanism()
    {
        RtpFeedbackSet current = Feedback;
        if (!current.ConsumeCongestionFeedback)
        {
            return RtpFeedbackMechanism.None;
        }

        return current.Mechanism switch
        {
            RtpCongestionMechanism.TransportCc => current.TransportSequenceKind == RtpHeaderExtensionKind.TransportSequenceNumberV2 ? RtpFeedbackMechanism.TransportCcV2 : RtpFeedbackMechanism.TransportCc,
            RtpCongestionMechanism.CongestionControlFeedback => RtpFeedbackMechanism.CongestionControlFeedback,
            _ => RtpFeedbackMechanism.None
        };
    }

    /// <summary>
    /// Makes the controller for the feedback the transport negotiated (design section 4.0): one per transport, made again only when the
    /// mechanism or whether it is consumed changes, which happens before media flows. The new controller learns the allocation limits and the round
    /// trip time at once. Under the transport's lock; the controller's lock is a leaf.
    /// </summary>
    private void ConfigureControllerLocked(RtpFeedbackSet feedback)
    {
        bool negotiated = feedback.ConsumeCongestionFeedback;
        CongestionPacketMatching matching = MatchingOf(feedback);
        CongestionController? current = Volatile.Read(ref controller);
        if (current is not null && controllerNegotiated == negotiated && controllerMatching == matching)
        {
            return;
        }

        RtpCongestionOptions congestion = options.Congestion;
        var next = new CongestionController(new CongestionControllerOptions
        {
            TimeProvider = time,
            StartBitrate = congestion.StartBitrate,
            MinBitrate = congestion.MinBitrate,
            MaxBitrate = congestion.MaxBitrate,
            Matching = matching,
            CongestionFeedbackNegotiated = negotiated,
            Logger = options.LoggerFactory?.CreateLogger(CongestionControllerCategory)
        });

        // Nothing has sent yet as far as the new controller knows: the process timer says when a probe can go.
        next.SetCanProbe(false);
        if (haveLimits)
        {
            next.OnAllocationLimits(publishedLimits);
        }

        TimeSpan measured = MeasuredRoundTrip;
        if (measured > TimeSpan.Zero)
        {
            next.OnRoundTripTime(measured);
        }

        controllerNegotiated = negotiated;
        controllerMatching = matching;
        Volatile.Write(ref controller, next);
        if (!Volatile.Read(ref sinkOverridden))
        {
            Volatile.Write(ref congestionSink, new RtpCongestionSink(this, next, breaker));
        }
    }

    /// <summary>Gives the allocator's totals to the controller and the breaker when they changed (design section 4.7).</summary>
    private void PublishLimits()
    {
        AllocationLimits limits = allocator.Limits;
        CongestionController? current;
        lock (bandwidthGate)
        {
            if (haveLimits && limits == publishedLimits)
            {
                return;
            }

            haveLimits = true;
            publishedLimits = limits;
            current = Volatile.Read(ref controller);
        }

        current?.OnAllocationLimits(limits);
        breaker?.SetMinimumSendRate(limits.MinAllocatableBitrate);
    }

    /// <summary>Registers a new sender with the allocator and starts the process timer when it is the first (under the transport's lock).</summary>
    private void RegisterAllocationLocked(RtpSender sender)
    {
        sender.SetAllocationHandle(allocator.Register(sender.BuildAllocationConfig()));
        PublishLimits();
        if (Interlocked.CompareExchange(ref processActive, 1, 0) == 0)
        {
            Volatile.Read(ref processTimer)?.Change(ProcessInterval, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Gives the allocator a sender's changed state: active or not, its maximum and its priority. Called after the sender's lock was released. A sender
    /// that asks for something else gets its share anew, also when it was idle.
    /// </summary>
    internal void UpdateAllocation(RtpSender sender)
    {
        sender.NoteWork();
        RenewAllocation(sender);
    }

    private void RenewAllocation(RtpSender sender)
    {
        if (sender.AllocationHandle is not { } handle)
        {
            return;
        }

        try
        {
            allocator.Update(handle, sender.BuildAllocationConfig());
        }
        catch (ArgumentException)
        {
            // The sender was removed while its parameters changed: its handle is gone.
            return;
        }

        PublishLimits();
    }

    private void UnregisterAllocation(RtpSender sender)
    {
        if (sender.AllocationHandle is not { } handle)
        {
            return;
        }

        allocator.Unregister(handle);
        PublishLimits();
    }

    /// <summary>Gets the time the packets queued for an SSRC and its RTX SSRC need at the pacer's current rate.</summary>
    internal TimeSpan QueuedDurationOf(uint ssrc, uint rtxSsrc) => pacer.QueuedDuration(ssrc, rtxSsrc, time.GetTimestamp());

    /// <summary>Raises the allocation callbacks: a sender has an allocation to deliver.</summary>
    internal void RaiseAllocationDelivery() => allocationSignal.Raise(0);

    private void RunAllocations(int unused)
    {
        _ = unused;
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            sender.DeliverAllocation();
        }
    }

    private void RunBandwidthChanged(int unused)
    {
        _ = unused;
        Action<RtpBandwidthEstimate>? handler = Volatile.Read(ref bandwidthChanged);
        if (handler is null || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        try
        {
            handler(Bandwidth);
        }
        catch (Exception exception)
        {
            OnCallbackFailed("BandwidthChanged", exception);
        }
    }

    private void RunAlert(int alert)
    {
        if (Volatile.Read(ref disposed) != 0 || options.Alert is not { } handler)
        {
            return;
        }

        try
        {
            handler((RtpTransportAlert)alert);
        }
        catch (Exception exception)
        {
            OnCallbackFailed("Alert", exception);
        }
    }

    // The process timer ------------------------------------------------------------------------------------------------

    private void StartProcessTimer()
    {
        // A separate one-shot timer, re-armed after each run so that two runs never overlap, and disposed with a wait for a run in flight (design section 4.0).
        processTimer = time.CreateTimer(static state => ((RtpTransport)state!).OnProcessTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void OnProcessTimer()
    {
        try
        {
            if (Volatile.Read(ref disposed) == 0)
            {
                ProcessStep();
            }
        }
        catch (Exception exception)
        {
            OnCallbackFailed("Process", exception);
        }
        finally
        {
            RearmProcessTimer();
        }
    }

    private void RearmProcessTimer()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref senderSnapshot).Length == 0)
            {
                // Nothing sends: the timer rests until a sender is added, which arms it again (a sender added meanwhile is seen below).
                // A full fence, as the read of the snapshot below must not pass it: a sender added meanwhile either is seen here or arms the timer itself.
                Interlocked.Exchange(ref processActive, 0);
                if (Volatile.Read(ref senderSnapshot).Length == 0 || Interlocked.CompareExchange(ref processActive, 1, 0) != 0)
                {
                    return;
                }
            }

            Volatile.Read(ref processTimer)?.Change(ProcessInterval, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed while a run was in flight.
        }
    }

    private async ValueTask StopProcessTimerAsync()
    {
        ITimer? timer = Interlocked.Exchange(ref processTimer, null);
        if (timer is not null)
        {
            // Waits for a run in flight, so that Process never runs after the pacer and the senders are torn down.
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One decision of the controller, applied (design sections 4.0, 4.5 and 5): the target within the breaker's cut; the allocation to the senders, delivered
    /// through the work item; the pacing and padding rates and the probe clusters to the pacer; the RTCP bandwidth; and the bandwidth estimate. Runs from
    /// the process timer only, so its scratch is its own. It holds no lock while it calls the controller, the allocator, the pacer or a sender: each one's
    /// lock is a leaf.
    /// </summary>
    private void ProcessStep()
    {
        CongestionController? current = Volatile.Read(ref controller);
        if (current is null)
        {
            return;
        }

        long now = time.GetTimestamp();
        NoteRoundTrip();

        // Audio never probes (design R8), nor does a video sender before its first media.
        bool padCapable = !MediaHeld && HasPaddingCapableSender();
        current.SetCanProbe(padCapable && Volatile.Read(ref breakerCut) == long.MaxValue && options.Congestion.FixedRate is null);
        CongestionUpdate update = current.Process(now);
        if (breaker is { } circuit)
        {
            CircuitBreakerVerdict verdict = circuit.Process(now);
            if (verdict.Action != CircuitBreakerAction.None)
            {
                HandleBreakerVerdict(verdict);
            }
        }

        // The fixed-rate test mode replaces the controller's decision: the target and the pacing rate are the fixed rate, and nothing is probed or padded.
        long? fixedRate = options.Congestion.FixedRate;
        long cut = Volatile.Read(ref breakerCut);
        bool cutActive = cut != long.MaxValue;
        long target = Math.Min(fixedRate ?? update.TargetBitrate, cut);
        Volatile.Write(ref targetBitrate, target);
        if (!RtpStopped)
        {
            Allocate(target, cutActive);
        }

        long padding = cutActive || !padCapable || fixedRate is not null ? 0 : update.PaddingBitrate;
        long pacing = Math.Max(fixedRate ?? update.PacingBitrate, 8_000);
        bool wake = false;
        if (pacing != lastPacingRate)
        {
            lastPacingRate = pacing;
            pacer.SetTargetRate(pacing);
            wake = true;
        }

        if (padding != lastPaddingRate)
        {
            lastPaddingRate = padding;
            pacer.SetPaddingRate(padding);
            wake = true;
        }

        for (int i = 0; i < update.ProbeClusterCount; i++)
        {
            // The breaker's verdict of this very step can still stop a cluster the controller asked for.
            if (!cutActive && !MediaHeld && pacer.AddProbeCluster(update.GetProbeCluster(i)))
            {
                wake = true;
            }
        }

        if (wake)
        {
            signal.Set();
        }

        SetRtcpTargetBitrate(target);
        UpdateBandwidth(current, update, target, padding, pacing);
    }

    /// <summary>Divides the target among the senders and hands each its share (design section 4.7). While the breaker's cut holds, every non-audio sender is paused (RFC 8083 section 4.3).</summary>
    private void Allocate(long target, bool cutActive)
    {
        int senderCount = allocator.SenderCount;
        if (senderCount == 0)
        {
            return;
        }

        long now = time.GetTimestamp();
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            // What it asks is read again before its first share: it may have been negotiated just now.
            sender.AwaitsNegotiation = sender.Allocation is null && !sender.CanSendNow;
            if (sender.FollowIdle(now, cutActive && sender.Kind != RtpMediaKind.Audio) || sender.Allocation is null)
            {
                RenewAllocation(sender);
            }
        }

        // A sender may be added or removed at any time: the allocator says how many entries it wrote, or needs.
        int count;
        while (!allocator.TryAllocate(target, allocationScratch, out count, out _))
        {
            allocationScratch = new EncodingAllocation[Math.Max(count, allocationScratch.Length * 2)];
        }

        ReadOnlySpan<EncodingAllocation> result = allocationScratch.AsSpan(0, count);
        PublishLimits();
        bool deliver = false;
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            // A sender that never could send has no share yet: told "nothing", it would read as a path without room.
            if (sender.IsIdle || sender.AwaitsNegotiation || sender.AllocationHandle is not { } handle)
            {
                continue;
            }

            var buffer = default(RtpEncodingAllocationBuffer);
            int encodings = 0;
            foreach (EncodingAllocation entry in result)
            {
                if (entry.Handle != handle || entry.EncodingIndex >= BitrateAllocator.MaxEncodingsPerSender)
                {
                    continue;
                }

                bool pause = entry.Paused || (cutActive && sender.Kind != RtpMediaKind.Audio);
                buffer[entry.EncodingIndex] = new RtpEncodingAllocation(pause ? 0 : entry.Bitrate, pause);
                encodings = Math.Max(encodings, entry.EncodingIndex + 1);
            }

            if (encodings > 0 && sender.SetAllocation(new RtpSenderAllocation(buffer, encodings)))
            {
                deliver = true;
            }
        }

        if (deliver)
        {
            allocationSignal.Raise(0);
        }
    }

    private bool HasPaddingCapableSender()
    {
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            if (sender.Kind != RtpMediaKind.Audio && sender.CanSendNow && sender.HasQueuedOrSent)
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateBandwidth(CongestionController current, in CongestionUpdate update, long target, long padding, long pacing)
    {
        CongestionState state = current.State;
        var estimate = new RtpBandwidthEstimate
        {
            TargetBitrate = target,
            StableTargetBitrate = Math.Min(update.StableTargetBitrate, target),
            PacingBitrate = pacing,
            PaddingBitrate = padding,
            RoundTripTime = state.RoundTripTime,
            LossFraction = state.LossFraction,
            State = state.State,
            Limit = state.Limit,
            FeedbackMechanism = PublicMechanism()
        };
        bool raise;
        lock (bandwidthGate)
        {
            bandwidth = estimate;
            raise = !haveRaisedBandwidth ||
                estimate.State != lastRaisedBandwidth.State ||
                estimate.Limit != lastRaisedBandwidth.Limit ||
                estimate.FeedbackMechanism != lastRaisedBandwidth.FeedbackMechanism ||
                Math.Abs(estimate.TargetBitrate - lastRaisedBandwidth.TargetBitrate) >= Math.Max(1000, lastRaisedBandwidth.TargetBitrate * BandwidthChangeFraction);
            if (raise)
            {
                haveRaisedBandwidth = true;
                lastRaisedBandwidth = estimate;
            }
        }

        if (raise)
        {
            // The same change rule as BandwidthChanged, recorded outside the lock on the process timer's thread.
            metrics.BandwidthTarget.Record(estimate.TargetBitrate);
            metrics.BandwidthPacing.Record(estimate.PacingBitrate);
            bandwidthSignal.Raise(0);
        }
    }

    private void InitializeBandwidth()
    {
        long start = options.Congestion.FixedRate ?? options.Congestion.StartBitrate;
        Volatile.Write(ref targetBitrate, start);
        lock (bandwidthGate)
        {
            bandwidth = new RtpBandwidthEstimate
            {
                TargetBitrate = start,
                StableTargetBitrate = start,
                PacingBitrate = InitialPacingRate(),
                State = BandwidthState.NoFeedback,
                Limit = BandwidthLimit.Start,
                FeedbackMechanism = RtpFeedbackMechanism.None
            };
        }
    }

    // The circuit breaker -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Acts on a verdict of the RFC 8083 circuit breaker (design section 4.5). <see cref="CircuitBreakerAction.ReduceRate"/> caps the target at the
    /// reduced rate and pauses the non-audio encodings; <see cref="CircuitBreakerAction.Resume"/> lifts the cut; <see cref="CircuitBreakerAction.Stop"/> ends
    /// RTP on the transport, drops what is queued, and raises <see cref="RtpTransportAlert.CircuitBreaker"/> through the work item. Called under the
    /// receive gate or from the process timer; it takes no lock but leaf locks and calls nothing of the owner's.
    /// </summary>
    internal void HandleBreakerVerdict(in CircuitBreakerVerdict verdict)
    {
        switch (verdict.Action)
        {
            case CircuitBreakerAction.ReduceRate:
                Volatile.Write(ref breakerCut, Math.Max(verdict.ReducedBitrate, 1));
                SetTrip(verdict);
                metrics.CircuitBreakerTripped.Add(1, RtpTransportMetrics.BreakerReasonTag(verdict.Reason));
                RtpTransportLog.BreakerCut(logger, verdict.Reason, verdict.ReducedBitrate);
                signal.Set();
                break;
            case CircuitBreakerAction.Resume:
                Volatile.Write(ref breakerCut, long.MaxValue);
                RtpTransportLog.BreakerResumed(logger);
                signal.Set();
                break;
            case CircuitBreakerAction.Stop:
                if (Interlocked.Exchange(ref rtpStopped, 1) == 0)
                {
                    SetTrip(verdict);
                    metrics.CircuitBreakerTripped.Add(1, RtpTransportMetrics.BreakerReasonTag(verdict.Reason));
                    RtpTransportLog.BreakerStopped(logger, verdict.Reason, verdict.TriggeringInterval);
                    ClearNonAudio();
                    pacer.Clear();
                    signal.Set();
                    alertSignal.Raise((int)RtpTransportAlert.CircuitBreaker);
                }

                break;
        }
    }

    private void SetTrip(in CircuitBreakerVerdict verdict)
    {
        lock (bandwidthGate)
        {
            breakerTrip = new RtpCircuitBreakerTrip(verdict.Reason, verdict.Action, verdict.TriggeringInterval, verdict.ReducedBitrate);
        }
    }

    // Padding and probes (design section 5.3) ---------------------------------------------------------------------------

    /// <summary>
    /// Builds the padding or probe packet the pacer asked for, outside the pacer's lock: a sender that can pad (video only: audio never pads, design R8) makes
    /// it under its own lock. False when no sender can.
    /// </summary>
    private bool TryBuildPadding(in PacerItem request, long now, out PacerItem built)
    {
        built = default;
        RtpSender[] current = Volatile.Read(ref senderSnapshot);
        for (int i = 0; i < current.Length; i++)
        {
            RtpSender sender = current[(i + paddingCursor) % current.Length];
            if (sender.TryCreatePadding(request.Length, request.ProbeClusterId, rtxSlab, now, out built))
            {
                paddingCursor = (paddingCursor + i + 1) % current.Length;
                return true;
            }
        }

        return false;
    }

    private int paddingCursor;
}
