#nullable enable

namespace HPD.Media.Congestion;

/// <summary>The delay detector's verdict (libwebrtc <c>BandwidthUsage</c>, <c>api/transport/bandwidth_usage.h</c>).</summary>
internal enum BandwidthUsage : byte
{
    Normal = 0,
    Underusing = 1,
    Overusing = 2,
}

/// <summary>A received packet as the delay-based estimator and the acknowledged-rate estimator see it.</summary>
internal struct AckedPacket
{
    public long SendMicroseconds;
    public long ArrivalMicroseconds;
    public int Size;

    /// <summary>The unreported bytes sent just before the packet. They count in the delivered rate, and in nothing that measures this packet.</summary>
    public int UnreportedBytes;
    public int ProbeClusterId;
}

/// <summary>
/// Groups packets by send time and yields the delta between consecutive groups (libwebrtc
/// <c>modules/congestion_controller/goog_cc/inter_arrival_delta.cc</c>; draft-ietf-rmcat-gcc-02 section 5.1).
/// </summary>
internal sealed class InterArrivalDelta
{
    // libwebrtc inter_arrival_delta.cc:20-21: 5 ms burst threshold, 100 ms longest burst.
    private const long BurstDeltaThreshold = 5_000;
    private const long MaxBurstDuration = 100_000;

    // libwebrtc inter_arrival_delta.h:27-31: three reordered groups, or a 3 s clock jump, reset the filter.
    private const int ReorderedResetThreshold = 3;
    private const long ArrivalTimeOffsetThreshold = 3_000_000;

    private const long None = long.MinValue;

    private readonly long groupLength;
    private Group current;
    private Group previous;
    private int consecutiveReordered;

    public InterArrivalDelta(long groupLengthMicroseconds)
    {
        groupLength = groupLengthMicroseconds;
        Reset();
    }

    private struct Group
    {
        public long Size;
        public long FirstSend;
        public long Send;
        public long FirstArrival;
        public long Complete;
        public long LastSystem;

        public readonly bool IsFirstPacket => Complete == None;
    }

    /// <summary>Gets how many bytes the last pair of groups differs by, as the receive-side Kalman filter reads it.</summary>
    public long SizeDelta { get; private set; }

    public void Reset()
    {
        consecutiveReordered = 0;
        current = new Group { Complete = None, FirstArrival = None, FirstSend = None, Send = None, LastSystem = None };
        previous = current;
    }

    public bool ComputeDeltas(long sendTime, long arrivalTime, long systemTime, int packetSize, out long sendDelta, out long arrivalDelta)
    {
        sendDelta = 0;
        arrivalDelta = 0;
        SizeDelta = 0;
        bool calculated = false;
        if (current.IsFirstPacket)
        {
            current.Send = sendTime;
            current.FirstSend = sendTime;
            current.FirstArrival = arrivalTime;
        }
        else if (current.FirstSend > sendTime)
        {
            // Out of order by send time.
            return false;
        }
        else if (NewGroup(arrivalTime, sendTime))
        {
            if (previous.Complete != None)
            {
                sendDelta = current.Send - previous.Send;
                arrivalDelta = current.Complete - previous.Complete;
                long systemDelta = current.LastSystem - previous.LastSystem;
                if (arrivalDelta - systemDelta >= ArrivalTimeOffsetThreshold)
                {
                    Reset();
                    return false;
                }

                if (arrivalDelta < 0)
                {
                    consecutiveReordered++;
                    if (consecutiveReordered >= ReorderedResetThreshold)
                    {
                        Reset();
                    }

                    return false;
                }

                consecutiveReordered = 0;
                SizeDelta = current.Size - previous.Size;
                calculated = true;
            }

            previous = current;
            current.FirstSend = sendTime;
            current.Send = sendTime;
            current.FirstArrival = arrivalTime;
            current.Size = 0;
        }
        else
        {
            current.Send = Math.Max(current.Send, sendTime);
        }

        current.Size += packetSize;
        current.Complete = arrivalTime;
        current.LastSystem = systemTime;
        return calculated;
    }

    private bool NewGroup(long arrivalTime, long sendTime)
    {
        if (current.IsFirstPacket)
        {
            return false;
        }

        if (BelongsToBurst(arrivalTime, sendTime))
        {
            return false;
        }

        return sendTime - current.FirstSend > groupLength;
    }

    private bool BelongsToBurst(long arrivalTime, long sendTime)
    {
        long arrivalDelta = arrivalTime - current.Complete;
        long sendDelta = sendTime - current.Send;
        if (sendDelta == 0)
        {
            return true;
        }

        long propagationDelta = arrivalDelta - sendDelta;
        return propagationDelta < 0 && arrivalDelta <= BurstDeltaThreshold && arrivalTime - current.FirstArrival < MaxBurstDuration;
    }
}

/// <summary>
/// The trendline filter and the adaptive-threshold overuse detector (libwebrtc <c>trendline_estimator.cc</c>; the filter is the
/// linear fit of draft-ietf-rmcat-gcc-02 section 5.3 replaced by libwebrtc's trendline, design R5).
/// </summary>
internal sealed class TrendlineEstimator
{
    // trendline_estimator.cc:31 (kDefaultTrendlineSmoothingCoeff), :32 (kDefaultTrendlineThresholdGain),
    // trendline_estimator.h:29 (window of 20 packets).
    private const double SmoothingCoefficient = 0.9;
    private const double ThresholdGain = 4.0;
    private const int WindowSize = 20;

    // trendline_estimator.cc:137-140 and the constructor: kMaxAdaptOffsetMs 15, over-using time 10 ms, kMinNumDeltas 60,
    // kDeltaCounterMax 1000, k_up 0.0087, k_down 0.039, initial threshold 12.5 clamped to [6, 600] (:309).
    private const double MaxAdaptOffsetMs = 15.0;
    private const double OverUsingTimeThresholdMs = 10;
    private const int MinNumDeltas = 60;
    private const int DeltaCounterMax = 1000;
    private const double KUp = 0.0087;
    private const double KDown = 0.039;
    private const double InitialThreshold = 12.5;
    private const double MinThreshold = 6.0;
    private const double MaxThreshold = 600.0;

    private readonly double[] arrival = new double[WindowSize];
    private readonly double[] smoothed = new double[WindowSize];
    private int head;
    private int count;
    private int numDeltas;
    private double firstArrivalMs = -1;
    private double accumulatedDelay;
    private double smoothedDelay;
    private double threshold = InitialThreshold;
    private double lastUpdateMs = -1;
    private double previousTrend;
    private double timeOverUsingMs = -1;
    private int overuseCounter;

    public BandwidthUsage State { get; private set; } = BandwidthUsage.Normal;

    internal double Threshold => threshold;

    public void Update(double receiveDeltaMs, double sendDeltaMs, double arrivalMs)
    {
        double delta = receiveDeltaMs - sendDeltaMs;
        numDeltas = Math.Min(numDeltas + 1, DeltaCounterMax);
        if (firstArrivalMs < 0)
        {
            firstArrivalMs = arrivalMs;
        }

        accumulatedDelay += delta;
        smoothedDelay = SmoothingCoefficient * smoothedDelay + (1 - SmoothingCoefficient) * accumulatedDelay;
        int slot = (head + count) % WindowSize;
        if (count == WindowSize)
        {
            slot = head;
            head = (head + 1) % WindowSize;
        }
        else
        {
            count++;
        }

        arrival[slot] = arrivalMs - firstArrivalMs;
        smoothed[slot] = smoothedDelay;

        double trend = previousTrend;
        if (count == WindowSize)
        {
            trend = LinearFitSlope() ?? trend;
        }

        Detect(trend, sendDeltaMs, arrivalMs);
    }

    private double? LinearFitSlope()
    {
        double sumX = 0;
        double sumY = 0;
        for (int i = 0; i < count; i++)
        {
            int slot = (head + i) % WindowSize;
            sumX += arrival[slot];
            sumY += smoothed[slot];
        }

        double xAverage = sumX / count;
        double yAverage = sumY / count;
        double numerator = 0;
        double denominator = 0;
        for (int i = 0; i < count; i++)
        {
            int slot = (head + i) % WindowSize;
            double x = arrival[slot];
            double y = smoothed[slot];
            numerator += (x - xAverage) * (y - yAverage);
            denominator += (x - xAverage) * (x - xAverage);
        }

        return denominator == 0 ? null : numerator / denominator;
    }

    private void Detect(double trend, double sendDeltaMs, double nowMs)
    {
        if (numDeltas < 2)
        {
            State = BandwidthUsage.Normal;
            return;
        }

        double modifiedTrend = Math.Min(numDeltas, MinNumDeltas) * trend * ThresholdGain;
        if (modifiedTrend > threshold)
        {
            if (timeOverUsingMs == -1)
            {
                timeOverUsingMs = sendDeltaMs / 2;
            }
            else
            {
                timeOverUsingMs += sendDeltaMs;
            }

            overuseCounter++;
            if (timeOverUsingMs > OverUsingTimeThresholdMs && overuseCounter > 1 && trend >= previousTrend)
            {
                timeOverUsingMs = 0;
                overuseCounter = 0;
                State = BandwidthUsage.Overusing;
            }
        }
        else if (modifiedTrend < -threshold)
        {
            timeOverUsingMs = -1;
            overuseCounter = 0;
            State = BandwidthUsage.Underusing;
        }
        else
        {
            timeOverUsingMs = -1;
            overuseCounter = 0;
            State = BandwidthUsage.Normal;
        }

        previousTrend = trend;
        UpdateThreshold(modifiedTrend, nowMs);
    }

    private void UpdateThreshold(double modifiedTrend, double nowMs)
    {
        if (lastUpdateMs == -1)
        {
            lastUpdateMs = nowMs;
        }

        if (Math.Abs(modifiedTrend) > threshold + MaxAdaptOffsetMs)
        {
            // Likely a delay spike or a clock jump: do not adapt (trendline_estimator.cc:312-316).
            lastUpdateMs = nowMs;
            return;
        }

        double k = Math.Abs(modifiedTrend) < threshold ? KDown : KUp;
        const double maxTimeDeltaMs = 100;
        double timeDeltaMs = Math.Min(nowMs - lastUpdateMs, maxTimeDeltaMs);
        threshold += k * (Math.Abs(modifiedTrend) - threshold) * timeDeltaMs;
        threshold = Math.Clamp(threshold, MinThreshold, MaxThreshold);
        lastUpdateMs = nowMs;
    }
}

/// <summary>
/// An estimate of the bottleneck capacity, for the AIMD decrease and the choice between multiplicative and additive increase
/// (libwebrtc <c>link_capacity_estimator.cc</c>).
/// </summary>
internal sealed class LinkCapacityEstimator
{
    // link_capacity_estimator.cc:50 (alpha 0.05 for overuse samples), :54 (0.5 for probes), :71 (deviation clamped to [0.4, 2.5]).
    private const double OveruseAlpha = 0.05;
    private const double ProbeAlpha = 0.5;
    private const double MinDeviation = 0.4;
    private const double MaxDeviation = 2.5;

    private double estimateKbps = double.NaN;
    private double deviationKbps = 0.4;

    public bool HasEstimate => !double.IsNaN(estimateKbps);

    public long Estimate => (long)Math.Round(estimateKbps * 1000.0);

    /// <summary>Gets the estimate plus three deviations in bit/s; unbounded without an estimate.</summary>
    public double UpperBound => HasEstimate ? (estimateKbps + 3 * Deviation()) * 1000.0 : double.PositiveInfinity;

    /// <summary>Gets the estimate minus three deviations in bit/s; zero without an estimate.</summary>
    public double LowerBound => HasEstimate ? Math.Max(0.0, estimateKbps - 3 * Deviation()) * 1000.0 : 0.0;

    public void Reset() => estimateKbps = double.NaN;

    public void OnOveruseDetected(long acknowledgedBitrate) => Update(acknowledgedBitrate, OveruseAlpha);

    public void OnProbeRate(long probeRate) => Update(probeRate, ProbeAlpha);

    private void Update(long sample, double alpha)
    {
        double sampleKbps = sample / 1000.0;
        estimateKbps = HasEstimate ? (1 - alpha) * estimateKbps + alpha * sampleKbps : sampleKbps;
        double norm = Math.Max(estimateKbps, 1.0);
        double error = estimateKbps - sampleKbps;
        deviationKbps = (1 - alpha) * deviationKbps + alpha * error * error / norm;
        deviationKbps = Math.Clamp(deviationKbps, MinDeviation, MaxDeviation);
    }

    private double Deviation() => Math.Sqrt(deviationKbps * estimateKbps);
}

/// <summary>
/// Additive-increase, multiplicative-decrease rate control on the delay detector's state (libwebrtc
/// <c>modules/remote_bitrate_estimator/aimd_rate_control.cc</c>; draft-ietf-rmcat-gcc-02 section 5.5).
/// </summary>
internal sealed class AimdRateControl
{
    // aimd_rate_control.cc:34 (default RTT 200 ms) and :35 (beta 0.85).
    private const long DefaultRttMicroseconds = 200_000;
    public const double Beta = 0.85;

    // design section 4.2: with a standing queue between these 50 ms and StandingQueue.LongQueueMicroseconds, the decrease factor is
    // Beta less what is above 50 ms over the time below: 0.75 at 100 ms. The call returns to the limit of the path within seconds, and
    // Beta alone left a queue standing there. A shorter queue is that of a probe or of a passing burst, and goes by itself.
    private const long ShortQueueMicroseconds = 50_000;
    private const long QueueDecreaseTimeMicroseconds = 500_000;

    // bwe_defines.h:24 (kCongestionControllerMinBitrate, 5 kbit/s); aimd_rate_control.cc:90 (30 Mbit/s default maximum).
    public const long CongestionControllerMinBitrate = 5_000;
    private const long DefaultMaxBitrate = 30_000_000;

    private readonly LinkCapacityEstimator linkCapacity = new();
    private long minBitrate = CongestionControllerMinBitrate;
    private long current = DefaultMaxBitrate;
    private long latestThroughput = DefaultMaxBitrate;
    private RateControlState rateState = RateControlState.Hold;
    private long timeLastChange = long.MinValue / 2;
    private long timeLastDecrease = long.MinValue / 2;
    private bool initialized;
    private long rtt = DefaultRttMicroseconds;

    private enum RateControlState : byte
    {
        Hold,
        Increase,
        Decrease,
    }

    public bool ValidEstimate => initialized;

    public long LatestEstimate => current;

    public bool IsDecreasing => rateState == RateControlState.Decrease;

    public bool IsIncreasing => rateState == RateControlState.Increase;

    public LinkCapacityEstimator LinkCapacity => linkCapacity;

    public void SetStartBitrate(long bitrate)
    {
        current = bitrate;
        latestThroughput = bitrate;
        initialized = true;
    }

    public void SetMinBitrate(long bitrate)
    {
        minBitrate = bitrate;
        current = Math.Max(bitrate, current);
    }

    public void SetRtt(long rttMicroseconds) => rtt = rttMicroseconds;

    /// <summary>Whether a further decrease is allowed: at the earliest after one RTT (clamped to 10-200 ms), or at once if the throughput fell below half the estimate.</summary>
    public bool TimeToReduceFurther(long atTime, long estimatedThroughput)
    {
        long interval = Math.Clamp(rtt, 10_000, 200_000);
        if (atTime - timeLastChange >= interval)
        {
            return true;
        }

        if (ValidEstimate)
        {
            return estimatedThroughput < 0.5 * LatestEstimate;
        }

        return false;
    }

    /// <summary>
    /// The decrease gate before any throughput was measured: at most once per <c>clamp(RTT, 10, 200 ms)</c>
    /// (design section 4.2, "Before the first estimate, on overuse, halve every 200 ms").
    /// </summary>
    public bool InitialTimeToReduceFurther(long atTime)
    {
        long interval = Math.Clamp(rtt, 10_000, 200_000);
        return ValidEstimate && atTime - timeLastChange >= interval;
    }

    public long Update(BandwidthUsage state, long? estimatedThroughput, long atTime, long standingQueueMicroseconds)
    {
        ChangeBitrate(state, estimatedThroughput, atTime, standingQueueMicroseconds);
        return current;
    }

    public void SetEstimate(long bitrate, long atTime)
    {
        initialized = true;
        long previous = current;
        current = Math.Max(bitrate, minBitrate);
        timeLastChange = atTime;
        if (current < previous)
        {
            timeLastDecrease = atTime;
        }
    }

    public void Reset()
    {
        linkCapacity.Reset();
        minBitrate = CongestionControllerMinBitrate;
        current = DefaultMaxBitrate;
        latestThroughput = DefaultMaxBitrate;
        rateState = RateControlState.Hold;
        timeLastChange = long.MinValue / 2;
        timeLastDecrease = long.MinValue / 2;
        initialized = false;
        rtt = DefaultRttMicroseconds;
    }

    /// <summary>The additive increase near the capacity: the average packet of a 30 fps frame per <c>2 × (RTT + 100 ms)</c>, at least 4 kbit/s per second (aimd_rate_control.cc:~190-215).</summary>
    internal double NearMaxIncreaseRateBitsPerSecond()
    {
        const double frameInterval = 1.0 / 30.0;
        double frameBytes = current / 8.0 * frameInterval;
        const double packetBytes = 1200;
        double packetsPerFrame = Math.Ceiling(frameBytes / packetBytes);
        double averagePacketBytes = frameBytes / packetsPerFrame;
        double responseSeconds = 2 * (rtt / 1_000_000.0 + 0.1);
        double rate = averagePacketBytes * 8 / responseSeconds;
        return Math.Max(4000, rate);
    }

    private void ChangeBitrate(BandwidthUsage state, long? throughput, long atTime, long standingQueueMicroseconds)
    {
        long estimatedThroughput = throughput ?? latestThroughput;
        if (throughput.HasValue)
        {
            latestThroughput = throughput.Value;
        }

        if (!initialized && state != BandwidthUsage.Overusing)
        {
            return;
        }

        ChangeState(state, atTime);
        long? newBitrate = null;
        switch (rateState)
        {
            case RateControlState.Hold:
                break;

            case RateControlState.Increase:
            {
                if (estimatedThroughput > linkCapacity.UpperBound)
                {
                    linkCapacity.Reset();
                }

                // aimd_rate_control.cc:232: the increase is capped at 1.5 x acknowledged + 10 kbit/s.
                long increaseLimit = (long)Math.Round(1.5 * estimatedThroughput + 10_000);
                if (current < increaseLimit)
                {
                    long increased = linkCapacity.HasEstimate
                        ? current + AdditiveIncrease(atTime)
                        : current + MultiplicativeIncrease(atTime);
                    newBitrate = Math.Min(increased, increaseLimit);
                }

                timeLastChange = atTime;
                break;
            }

            case RateControlState.Decrease:
            {
                double factor = standingQueueMicroseconds <= StandingQueue.LongQueueMicroseconds
                    ? Beta - (Math.Max(standingQueueMicroseconds - ShortQueueMicroseconds, 0) / (double)QueueDecreaseTimeMicroseconds)
                    : Beta;
                long decreased = (long)Math.Round(estimatedThroughput * factor);
                if (decreased > 5_000)
                {
                    decreased -= 5_000;
                }

                // aimd_rate_control.cc:262-278: a decrease that would exceed the current rate falls back to
                // 0.85 x link capacity, whether or not that is lower (review B3).
                if (decreased > current && linkCapacity.HasEstimate)
                {
                    decreased = (long)Math.Round(Beta * linkCapacity.Estimate);
                }

                if (decreased < current)
                {
                    newBitrate = decreased;
                }

                if (estimatedThroughput < linkCapacity.LowerBound)
                {
                    linkCapacity.Reset();
                }

                initialized = true;
                linkCapacity.OnOveruseDetected(estimatedThroughput);
                rateState = RateControlState.Hold;
                timeLastChange = atTime;
                timeLastDecrease = atTime;
                break;
            }
        }

        current = Math.Max(newBitrate ?? current, minBitrate);
    }

    private long MultiplicativeIncrease(long atTime)
    {
        double alpha = 1.08;
        if (timeLastChange > long.MinValue / 4)
        {
            double seconds = Math.Min((atTime - timeLastChange) / 1_000_000.0, 1.0);
            alpha = Math.Pow(alpha, seconds);
        }

        // aimd_rate_control.cc:352: a floor of 1 kbit/s per increase.
        return Math.Max((long)Math.Round(current * (alpha - 1.0)), 1000);
    }

    private long AdditiveIncrease(long atTime)
    {
        double seconds = (atTime - timeLastChange) / 1_000_000.0;
        return (long)(NearMaxIncreaseRateBitsPerSecond() * seconds);
    }

    private void ChangeState(BandwidthUsage state, long atTime)
    {
        switch (state)
        {
            case BandwidthUsage.Normal:
                if (rateState == RateControlState.Hold)
                {
                    timeLastChange = atTime;
                    rateState = RateControlState.Increase;
                }

                break;
            case BandwidthUsage.Overusing:
                rateState = RateControlState.Decrease;
                break;
            case BandwidthUsage.Underusing:
                rateState = RateControlState.Hold;
                break;
        }
    }
}

/// <summary>
/// The delay-based estimator: inter-arrival groups, trendline, overuse detector, and AIMD (libwebrtc
/// <c>delay_based_bwe.cc</c>).
/// </summary>
internal sealed class DelayBasedEstimator
{
    // delay_based_bwe.cc:36-37: 2 s without feedback resets the filters; 5 ms send-time groups.
    private const long StreamTimeOut = 2_000_000;
    private const long SendTimeGroupLength = 5_000;

    private readonly InterArrivalDelta interArrival = new(SendTimeGroupLength);
    private readonly AimdRateControl rateControl = new();
    private TrendlineEstimator trendline = new();
    private long lastSeenPacket = long.MinValue;
    private long previousBitrate;
    private BandwidthUsage previousState = BandwidthUsage.Normal;

    public AimdRateControl RateControl => rateControl;

    public bool ValidEstimate => rateControl.ValidEstimate;

    public long LastEstimate => previousBitrate;

    public BandwidthUsage LastState => previousState;

    public BandwidthUsage DetectorState => trendline.State;

    public void SetStartBitrate(long bitrate)
    {
        rateControl.SetStartBitrate(bitrate);
        previousBitrate = bitrate;
    }

    public void SetMinBitrate(long bitrate) => rateControl.SetMinBitrate(bitrate);

    public void OnRttUpdate(long rttMicroseconds) => rateControl.SetRtt(rttMicroseconds);

    public void SetEstimate(long bitrate, long atTime)
    {
        rateControl.SetEstimate(bitrate, atTime);
        previousBitrate = rateControl.LatestEstimate;
    }

    public void Reset()
    {
        interArrival.Reset();
        trendline = new TrendlineEstimator();
        rateControl.Reset();
        lastSeenPacket = long.MinValue;
        previousBitrate = 0;
        previousState = BandwidthUsage.Normal;
    }

    public struct Result
    {
        public bool Updated;
        public bool Probe;
        public long TargetBitrate;
        public bool RecoveredFromOveruse;
        public BandwidthUsage DetectorState;
    }

    /// <summary>Processes the received packets of one feedback report, in arrival order (delay_based_bwe.cc:<c>IncomingPacketFeedbackVector</c>).</summary>
    public Result Process(ReadOnlySpan<AckedPacket> received, long feedbackTime, long? ackedBitrate, long? probeBitrate, long standingQueueMicroseconds)
    {
        if (received.IsEmpty)
        {
            return default;
        }

        bool recovered = false;
        BandwidthUsage previousDetector = trendline.State;
        foreach (ref readonly AckedPacket packet in received)
        {
            if (lastSeenPacket == long.MinValue || feedbackTime - lastSeenPacket > StreamTimeOut)
            {
                interArrival.Reset();
                trendline = new TrendlineEstimator();
                previousDetector = BandwidthUsage.Normal;
            }

            lastSeenPacket = feedbackTime;
            bool calculated = interArrival.ComputeDeltas(packet.SendMicroseconds, packet.ArrivalMicroseconds, feedbackTime, packet.Size, out long sendDelta, out long arrivalDelta);
            if (calculated)
            {
                trendline.Update(arrivalDelta / 1000.0, sendDelta / 1000.0, packet.ArrivalMicroseconds / 1000.0);
            }

            if (previousDetector == BandwidthUsage.Underusing && trendline.State == BandwidthUsage.Normal)
            {
                recovered = true;
            }

            previousDetector = trendline.State;
        }

        return MaybeUpdateEstimate(ackedBitrate, probeBitrate, recovered, feedbackTime, standingQueueMicroseconds);
    }

    private Result MaybeUpdateEstimate(long? ackedBitrate, long? probeBitrate, bool recovered, long atTime, long standingQueueMicroseconds)
    {
        var result = new Result();
        if (trendline.State == BandwidthUsage.Overusing)
        {
            if (ackedBitrate.HasValue && rateControl.TimeToReduceFurther(atTime, ackedBitrate.Value))
            {
                result.Updated = UpdateEstimate(atTime, ackedBitrate, standingQueueMicroseconds, out result.TargetBitrate);
            }
            else if (!ackedBitrate.HasValue && rateControl.ValidEstimate && rateControl.InitialTimeToReduceFurther(atTime))
            {
                rateControl.SetEstimate(rateControl.LatestEstimate / 2, atTime);
                result.Updated = true;
                result.TargetBitrate = rateControl.LatestEstimate;
            }
        }
        else if (probeBitrate.HasValue)
        {
            result.Probe = true;
            result.Updated = true;
            rateControl.SetEstimate(probeBitrate.Value, atTime);
            result.TargetBitrate = rateControl.LatestEstimate;
        }
        else
        {
            result.Updated = UpdateEstimate(atTime, ackedBitrate, standingQueueMicroseconds, out result.TargetBitrate);
            result.RecoveredFromOveruse = recovered;
        }

        BandwidthUsage detector = trendline.State;
        if ((result.Updated && previousBitrate != result.TargetBitrate) || detector != previousState)
        {
            previousBitrate = result.Updated ? result.TargetBitrate : previousBitrate;
            previousState = detector;
        }

        result.DetectorState = detector;
        return result;
    }

    private bool UpdateEstimate(long atTime, long? ackedBitrate, long standingQueueMicroseconds, out long target)
    {
        target = rateControl.Update(trendline.State, ackedBitrate, atTime, standingQueueMicroseconds);
        return rateControl.ValidEstimate;
    }
}
