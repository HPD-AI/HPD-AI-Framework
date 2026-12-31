#nullable enable

namespace HPD.Media.Congestion;

/// <summary>
/// Estimates how much this side can receive from the absolute send time of the packets it gets (draft-alvestrand-rmcat-remb-03 section 3;
/// draft-ietf-rmcat-gcc-02 section 5): 5 ms send-time groups, a Kalman filter, an adaptive overuse threshold, AIMD rate control and the
/// rate that arrives.
/// </summary>
/// <remarks>
/// <para>
/// Primitives in, primitives out: the caller gives each packet's send time, arrival and size, and reads the estimate. Header bytes are
/// counted. A probe (a packet the sender adds to test the path) may raise the estimate to the rate that arrives while it runs; a probe that
/// overloads the path lowers it as any overload does.
/// </para>
/// <para>Not thread safe: the caller serializes. Nothing is allocated per packet.</para>
/// </remarks>
public sealed class ReceiveSideEstimator
{
    // No packet for this long resets the grouping and the filter; the rate control keeps its rate.
    private const long StreamTimeoutUs = 2_000_000;

    private const long GroupLengthUs = 5_000;

    // The rate control runs at most this often, and at once on a further overuse.
    private const long UpdateIntervalUs = 200_000;

    // The first estimate without an overuse or a probe is the incoming rate after this long.
    private const long InitialEstimateAfterUs = 5_000_000;

    // A probe has ended when none of its packets came for this long.
    private const long ProbeGapUs = 200_000;

    // A probe's rate is read once it covers this long and has this many packets (libwebrtc's smallest probe cluster is four).
    private const long ProbeMinimumSpanUs = 150_000;
    private const int ProbeMinimumPackets = 4;

    private const int SendTimeBits = 24;
    private const int SendTimeFraction = 18;

    private readonly InterArrivalDelta interArrival = new(GroupLengthUs);
    private readonly AimdRateControl rateControl = new();
    private readonly IncomingRateWindow incoming = new();
    private KalmanDelayFilter filter = new();
    private OffsetOveruseDetector detector = new();

    private long sendUnits = long.MinValue;
    private long lastPacketUs = long.MinValue;
    private long firstPacketUs = long.MinValue;
    private long lastUpdateUs = long.MinValue;
    private bool rateDecreaseDue;

    private long probeStartUs = long.MinValue;
    private long probeLastUs = long.MinValue;
    private long probeBytes;
    private int probePackets;
    private bool probeOverused;
    private long probeStartEstimate;

    /// <summary>Gets the estimate in bit/s, or null while there is none.</summary>
    public long? Estimate => rateControl.ValidEstimate ? rateControl.LatestEstimate : null;

    /// <summary>Gets whether the delay grows faster than the path carries.</summary>
    public bool IsOverusing => detector.State == BandwidthUsage.Overusing;

    /// <summary>Gets whether the detector sees neither a growing nor a draining queue.</summary>
    public bool IsNormal => detector.State == BandwidthUsage.Normal;

    /// <summary>Gets how many times the detector turned to overuse.</summary>
    public long OveruseCount { get; private set; }

    /// <summary>Gets how many probes that did not overload the path raised the estimate by more than half, counted when each ends.</summary>
    public long GoodProbeCount { get; private set; }

    /// <summary>Gets the arrival time of the newest packet in microseconds, or null before the first.</summary>
    public long? LastPacketMicroseconds => lastPacketUs == long.MinValue ? null : lastPacketUs;

    internal KalmanDelayFilter Filter => filter;

    internal OffsetOveruseDetector Detector => detector;

    /// <summary>Gets the rate that arrived in the last second in bit/s, or null with too little to tell.</summary>
    /// <param name="nowMicroseconds">The time now, on the clock of the arrivals.</param>
    public long? IncomingRate(long nowMicroseconds) => incoming.Rate(nowMicroseconds / 1000);

    /// <summary>Gets whether a probe runs now.</summary>
    /// <param name="nowMicroseconds">The time now.</param>
    public bool IsProbing(long nowMicroseconds) => probeStartUs != long.MinValue && nowMicroseconds - probeLastUs <= ProbeGapUs;

    /// <summary>Sets the round trip the rate control steps with.</summary>
    /// <param name="roundTripMicroseconds">The round trip.</param>
    public void SetRoundTrip(long roundTripMicroseconds) => rateControl.SetRtt(roundTripMicroseconds);

    /// <summary>Records one received packet.</summary>
    /// <param name="absoluteSendTime">The 24-bit 6.18 fixed-point send time of the abs-send-time extension; it wraps every 64 s.</param>
    /// <param name="arrivalMicroseconds">When the packet arrived, on a clock that does not run backwards.</param>
    /// <param name="size">The packet's bytes, headers included.</param>
    /// <param name="isProbe">Whether the packet is one the sender added to test the path.</param>
    public void OnPacket(uint absoluteSendTime, long arrivalMicroseconds, int size, bool isProbe)
    {
        if (lastPacketUs != long.MinValue && arrivalMicroseconds - lastPacketUs >= StreamTimeoutUs)
        {
            // After a silence the old groups say nothing, and the send time may have wrapped any number of times.
            interArrival.Reset();
            filter = new KalmanDelayFilter();
            detector = new OffsetOveruseDetector();
            incoming.Reset();
            sendUnits = long.MinValue;
            EndProbe();
        }

        if (firstPacketUs == long.MinValue)
        {
            firstPacketUs = arrivalMicroseconds;
        }

        lastPacketUs = arrivalMicroseconds;
        long send = Unwrap(absoluteSendTime);
        incoming.Add(arrivalMicroseconds / 1000, size);
        TrackProbe(arrivalMicroseconds, size, isProbe);

        if (interArrival.ComputeDeltas(send, arrivalMicroseconds, arrivalMicroseconds, size, out long sendDelta, out long arrivalDelta))
        {
            double sendMs = sendDelta / 1000.0;
            double arrivalMs = arrivalDelta / 1000.0;
            filter.Update(arrivalMs, sendMs, interArrival.SizeDelta, detector.State);
            BandwidthUsage before = detector.State;
            BandwidthUsage after = detector.Detect(filter.Offset, filter.PreviousOffset, sendMs, filter.Deltas, arrivalMicroseconds / 1000.0);
            if (after == BandwidthUsage.Overusing)
            {
                if (before != BandwidthUsage.Overusing)
                {
                    OveruseCount++;
                }

                probeOverused |= IsProbing(arrivalMicroseconds);
                rateDecreaseDue = true;
            }
        }

        UpdateRate(arrivalMicroseconds);
        ApplyProbe(arrivalMicroseconds);
    }

    /// <summary>Ends a probe whose packets stopped; call it from a timer too, as a probe may be the last thing that arrives.</summary>
    /// <param name="nowMicroseconds">The time now.</param>
    public void Poll(long nowMicroseconds)
    {
        if (probeStartUs != long.MinValue && !IsProbing(nowMicroseconds))
        {
            EndProbe();
        }
    }

    /// <summary>Forgets everything, as for a new remote.</summary>
    public void Reset()
    {
        interArrival.Reset();
        rateControl.Reset();
        incoming.Reset();
        filter = new KalmanDelayFilter();
        detector = new OffsetOveruseDetector();
        sendUnits = lastPacketUs = firstPacketUs = lastUpdateUs = long.MinValue;
        rateDecreaseDue = false;
        probeStartUs = long.MinValue;
        OveruseCount = 0;
        GoodProbeCount = 0;
    }

    private long Unwrap(uint sendTime)
    {
        long units;
        if (sendUnits == long.MinValue)
        {
            units = sendTime;
            sendUnits = units;
        }
        else
        {
            // The nearest of the 24-bit values to the newest one; a reordered packet lies behind it and does not move it.
            int delta = (int)((sendTime - (uint)sendUnits) << (32 - SendTimeBits)) >> (32 - SendTimeBits);
            units = sendUnits + delta;
            sendUnits = Math.Max(sendUnits, units);
        }

        return (units * 1_000_000) >> SendTimeFraction;
    }

    private void UpdateRate(long nowUs)
    {
        long? rate = incoming.Rate(nowUs / 1000);
        if (rate is not { } throughput)
        {
            return;
        }

        // The window of one second lags behind a probe of a few hundred milliseconds: while one runs, what arrives during it is what the
        // path carries now. Without this, an overload that a probe causes would be measured as the rate before the probe.
        if (ProbeRate(nowUs) is { } probed)
        {
            throughput = Math.Max(throughput, probed);
        }

        if (!rateControl.ValidEstimate && nowUs - firstPacketUs >= InitialEstimateAfterUs)
        {
            rateControl.SetStartBitrate(throughput);
        }

        // A decrease in the first moments of a probe would use the rate from before it, and a later one cannot undo that: wait until the
        // probe says what arrives.
        if (IsOverusing && IsProbing(nowUs) && ProbeRate(nowUs) is null)
        {
            return;
        }

        bool decrease = rateDecreaseDue && IsOverusing &&
            (!rateControl.ValidEstimate || rateControl.TimeToReduceFurther(nowUs, throughput));
        if (!decrease && lastUpdateUs != long.MinValue && nowUs - lastUpdateUs < UpdateIntervalUs)
        {
            return;
        }

        rateDecreaseDue = false;
        lastUpdateUs = nowUs;
        rateControl.Update(detector.State, throughput, nowUs, standingQueueMicroseconds: 0);
    }

    private void TrackProbe(long nowUs, int size, bool isProbe)
    {
        if (probeStartUs != long.MinValue && nowUs - probeLastUs > ProbeGapUs)
        {
            EndProbe();
        }

        if (probeStartUs == long.MinValue)
        {
            if (isProbe)
            {
                probeStartUs = probeLastUs = nowUs;
                probeBytes = 0;
                probePackets = 1;
                probeOverused = false;
                probeStartEstimate = Estimate ?? 0;
            }

            return;
        }

        // Everything that arrives during the probe is what the path carried; the first packet only starts the clock.
        probeBytes += size;
        if (isProbe)
        {
            probeLastUs = nowUs;
            probePackets++;
        }
    }

    // What arrives during the probe that runs, once it covers enough to say.
    private long? ProbeRate(long nowUs)
    {
        long span = nowUs - probeStartUs;
        return probeStartUs == long.MinValue || probePackets < ProbeMinimumPackets || span < ProbeMinimumSpanUs ? null : probeBytes * 8_000_000 / span;
    }

    private void ApplyProbe(long nowUs)
    {
        if (probeOverused || IsOverusing || ProbeRate(nowUs) is not { } rate)
        {
            return;
        }

        if (rateControl.ValidEstimate && rate > rateControl.LatestEstimate)
        {
            rateControl.SetEstimate(rate, nowUs);
        }
    }

    private void EndProbe()
    {
        // A probe that shows much more room than there was (half again, the same margin the rate control allows above what arrives)
        // says the path is no longer what limited it. A probe over a full path reads only the path's rate, which is a little more.
        if (probeStartUs != long.MinValue && !probeOverused && probeStartEstimate > 0 && (Estimate ?? 0) > probeStartEstimate * 3 / 2)
        {
            GoodProbeCount++;
        }

        probeStartUs = long.MinValue;
    }
}
