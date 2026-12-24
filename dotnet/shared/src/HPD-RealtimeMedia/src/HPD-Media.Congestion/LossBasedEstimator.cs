#nullable enable

namespace HPD.Media.Congestion;

/// <summary>
/// The loss-based estimate with libwebrtc's v1 rules, plus the RTT back-off, the remote limit and the clamps
/// (libwebrtc <c>send_side_bandwidth_estimation.cc</c>; draft-ietf-rmcat-gcc-02 section 6; design section 4.3, review B1/B2).
/// libwebrtc's default is the v2 estimator, which takes over from v1 after three observations; V-S2 runs v1 fed by loss derived from
/// congestion feedback (design R5).
/// </summary>
internal sealed class LossBasedEstimator
{
    // send_side_bandwidth_estimation.cc:35-45: increase interval 1 s (the sliding minimum), decrease interval 300 ms, start phase 2 s,
    // 20 packets per loss sample, 5 s longest RTCP feedback interval (a report goes stale after 1.2 x that = 6 s).
    private const long BweIncreaseInterval = 1_000_000;
    private const long BweDecreaseInterval = 300_000;
    private const long StartPhase = 2_000_000;
    private const int LimitNumPackets = 20;
    private const long MaxRtcpFeedbackInterval = 5_000_000;

    // :47-48: loss thresholds of 2% and 10%.
    private const float LowLossThreshold = 0.02f;
    private const float HighLossThreshold = 0.1f;

    // :106-112: the RTT back-off: a 3 s limit, x0.8 per second, down to a 5 kbit/s floor.
    private const long RttLimit = 3_000_000;
    private const double RttDropFraction = 0.8;
    private const long RttDropInterval = 1_000_000;
    private const long RttBandwidthFloor = 5_000;

    private const long Unset = long.MinValue / 2;
    private const long Unlimited = long.MaxValue;
    private const int HistoryCapacity = 512;

    private readonly (long Time, long Bitrate)[] minHistory = new (long, long)[HistoryCapacity];
    private int historyHead;
    private int historyCount;

    private long minConfigured = AimdRateControl.CongestionControllerMinBitrate;
    private long maxConfigured = 1_000_000_000;
    private long currentTarget;
    private long receiverLimit = Unlimited;
    private long delayBasedLimit = Unlimited;
    private long timeLastDecrease = Unset;
    private long firstReportTime = Unset;
    private long lastLossPacketReport = Unset;
    private long lastRoundTripTime;
    private int lastFractionLoss;
    private bool hasDecreasedSinceLastFractionLoss;
    private long lostSinceLastUpdate;
    private long expectedSinceLastUpdate;
    private long rttLastPropagationUpdate = long.MaxValue;
    private long rttLastPropagation;
    private long rttLastPacketSent = Unset;

    /// <summary>Gets the target after the remote limit and the minimum.</summary>
    public long TargetRate => Math.Max(minConfigured, Math.Min(currentTarget, receiverLimit));

    /// <summary>Gets the loss-based state before the remote limit.</summary>
    public long CurrentTarget => currentTarget;

    public long ReceiverLimit => receiverLimit;

    public long DelayBasedLimit => delayBasedLimit;

    public long MinConfigured => minConfigured;

    public long MaxConfigured => maxConfigured;

    public int FractionLoss => lastFractionLoss;

    public long RoundTripTime => lastRoundTripTime;

    public bool IsRttAboveLimit => CorrectedRtt() > RttLimit;

    /// <summary>Gets when the target was last cut, or a time before any sample. What was reported up to then has had its cut.</summary>
    public long TimeLastDecrease => timeLastDecrease;

    /// <summary>Gets the lowest target over the last second.</summary>
    public long StableTarget => historyCount == 0 ? currentTarget : minHistory[historyHead].Bitrate;

    public bool LossLimited(long atTime) =>
        lastLossPacketReport != Unset &&
        atTime - lastLossPacketReport < MaxRtcpFeedbackInterval * 6 / 5 &&
        lastFractionLoss / 256.0f > LowLossThreshold;

    public bool IsInStartPhase(long atTime) => firstReportTime == Unset || atTime - firstReportTime < StartPhase;

    public void Reset()
    {
        lostSinceLastUpdate = 0;
        expectedSinceLastUpdate = 0;
        currentTarget = 0;
        minConfigured = AimdRateControl.CongestionControllerMinBitrate;
        maxConfigured = 1_000_000_000;
        hasDecreasedSinceLastFractionLoss = false;
        lastLossPacketReport = Unset;
        lastFractionLoss = 0;
        lastRoundTripTime = 0;
        receiverLimit = Unlimited;
        delayBasedLimit = Unlimited;
        timeLastDecrease = Unset;
        firstReportTime = Unset;
        historyHead = 0;
        historyCount = 0;
        rttLastPropagationUpdate = long.MaxValue;
        rttLastPropagation = 0;
        rttLastPacketSent = Unset;
    }

    public void SetMinMax(long minBitrate, long maxBitrate)
    {
        minConfigured = Math.Max(minBitrate, AimdRateControl.CongestionControllerMinBitrate);
        maxConfigured = maxBitrate > 0 && maxBitrate != Unlimited ? Math.Max(minConfigured, maxBitrate) : 1_000_000_000;
    }

    public void SetSendBitrate(long bitrate, long atTime)
    {
        delayBasedLimit = Unlimited;
        UpdateTarget(bitrate);
        historyHead = 0;
        historyCount = 0;
    }

    public void UpdateReceiverEstimate(long atTime, long bandwidth)
    {
        receiverLimit = bandwidth == 0 ? Unlimited : bandwidth;
        UpdateTarget(currentTarget);
    }

    public void UpdateDelayBasedEstimate(long atTime, long bitrate)
    {
        delayBasedLimit = bitrate == 0 ? Unlimited : bitrate;
        UpdateTarget(currentTarget);
    }

    public void UpdateRtt(long rttMicroseconds)
    {
        if (rttMicroseconds > 0)
        {
            lastRoundTripTime = rttMicroseconds;
        }
    }

    public void UpdatePropagationRtt(long atTime, long propagationRtt)
    {
        rttLastPropagationUpdate = atTime;
        rttLastPropagation = propagationRtt;
    }

    public void OnSentPacket(long sendTime) => rttLastPacketSent = sendTime;

    /// <summary>A loss sample from an RTCP report block: accumulates until 20 packets are expected (send_side_bandwidth_estimation.cc:<c>UpdatePacketsLost</c>).</summary>
    public void UpdatePacketsLost(long packetsLost, long numberOfPackets, long atTime)
    {
        if (firstReportTime == Unset)
        {
            firstReportTime = atTime;
        }

        if (numberOfPackets <= 0)
        {
            return;
        }

        long expected = expectedSinceLastUpdate + numberOfPackets;
        if (expected < LimitNumPackets)
        {
            expectedSinceLastUpdate = expected;
            lostSinceLastUpdate += packetsLost;
            return;
        }

        hasDecreasedSinceLastFractionLoss = false;
        long lostQ8 = Math.Max(lostSinceLastUpdate + packetsLost, 0) << 8;
        lastFractionLoss = (int)Math.Min(lostQ8 / expected, 255);
        lostSinceLastUpdate = 0;
        expectedSinceLastUpdate = 0;
        lastLossPacketReport = atTime;
        UpdateEstimate(atTime);
    }

    /// <summary>A loss fraction derived from congestion feedback over the last second (design section 4.3, "Inputs").</summary>
    public void UpdateFractionLoss(int fractionQ8, long atTime)
    {
        if (firstReportTime == Unset)
        {
            firstReportTime = atTime;
        }

        hasDecreasedSinceLastFractionLoss = false;
        lastFractionLoss = Math.Clamp(fractionQ8, 0, 255);
        lastLossPacketReport = atTime;
        UpdateEstimate(atTime);
    }

    /// <summary>Notes that feedback arrived (starts the start phase) without a usable loss sample.</summary>
    public void OnFeedback(long atTime)
    {
        if (firstReportTime == Unset)
        {
            firstReportTime = atTime;
        }
    }

    public void UpdateEstimate(long atTime)
    {
        if (IsRttAboveLimit)
        {
            if (atTime - timeLastDecrease >= RttDropInterval && currentTarget > RttBandwidthFloor)
            {
                timeLastDecrease = atTime;
                long reduced = Math.Max((long)(currentTarget * RttDropFraction), RttBandwidthFloor);
                UpdateTarget(reduced);
                return;
            }

            UpdateTarget(currentTarget);
            return;
        }

        if (lastFractionLoss == 0 && IsInStartPhase(atTime))
        {
            // Start phase: with no loss, the larger of the delay-based estimate and the remote limit; the remote limit
            // still caps the target in TargetRate (design section 4.3, review A1).
            long newBitrate = currentTarget;
            if (receiverLimit != Unlimited)
            {
                newBitrate = Math.Max(receiverLimit, newBitrate);
            }

            if (delayBasedLimit != Unlimited)
            {
                newBitrate = Math.Max(delayBasedLimit, newBitrate);
            }

            if (newBitrate != currentTarget)
            {
                historyHead = 0;
                historyCount = 0;
                PushHistory(atTime, currentTarget);
                UpdateTarget(newBitrate);
                return;
            }
        }

        UpdateMinHistory(atTime);
        if (lastLossPacketReport == Unset)
        {
            UpdateTarget(currentTarget);
            return;
        }

        long sinceReport = atTime - lastLossPacketReport;
        if (sinceReport < MaxRtcpFeedbackInterval * 6 / 5)
        {
            float loss = lastFractionLoss / 256.0f;
            if (loss <= LowLossThreshold)
            {
                // Review B2: 1.08 x the minimum target of the last second, plus 1 kbit/s, on every evaluation. The sliding
                // minimum, not a timer, bounds the growth to about 8% per second.
                long newBitrate = (long)(minHistory[historyHead].Bitrate * 1.08 + 0.5) + 1000;
                UpdateTarget(newBitrate);
                return;
            }

            if (loss > HighLossThreshold &&
                !hasDecreasedSinceLastFractionLoss &&
                atTime - timeLastDecrease >= BweDecreaseInterval + lastRoundTripTime)
            {
                timeLastDecrease = atTime;
                long newBitrate = (long)(currentTarget * (double)(512 - lastFractionLoss) / 512.0);
                hasDecreasedSinceLastFractionLoss = true;
                UpdateTarget(newBitrate);
                return;
            }
        }

        UpdateTarget(currentTarget);
    }

    private long CorrectedRtt()
    {
        long timeoutCorrection = rttLastPropagationUpdate == long.MaxValue
            ? 0
            : Math.Max(rttLastPacketSent - rttLastPropagationUpdate, 0);
        return timeoutCorrection + rttLastPropagation;
    }

    private void UpdateTarget(long newBitrate)
    {
        long upper = Math.Min(delayBasedLimit, maxConfigured);
        newBitrate = Math.Min(newBitrate, upper);
        if (newBitrate < minConfigured)
        {
            newBitrate = minConfigured;
        }

        currentTarget = newBitrate;
    }

    private void UpdateMinHistory(long atTime)
    {
        while (historyCount > 0 && atTime - minHistory[historyHead].Time + 1000 > BweIncreaseInterval)
        {
            historyHead = (historyHead + 1) % HistoryCapacity;
            historyCount--;
        }

        while (historyCount > 0 && currentTarget <= minHistory[(historyHead + historyCount - 1) % HistoryCapacity].Bitrate)
        {
            historyCount--;
        }

        PushHistory(atTime, currentTarget);
    }

    private void PushHistory(long atTime, long bitrate)
    {
        if (historyCount == HistoryCapacity)
        {
            historyHead = (historyHead + 1) % HistoryCapacity;
            historyCount--;
        }

        minHistory[(historyHead + historyCount) % HistoryCapacity] = (atTime, bitrate);
        historyCount++;
    }
}
