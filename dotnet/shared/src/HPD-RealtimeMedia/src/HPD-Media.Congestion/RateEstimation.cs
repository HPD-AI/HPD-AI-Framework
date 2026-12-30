#nullable enable

namespace HPD.Media.Congestion;

/// <summary>
/// The acknowledged (received) bitrate: a Bayesian estimator over a 500 ms first window and 150 ms later windows, which widens its
/// uncertainty when the sender was application limited (libwebrtc <c>bitrate_estimator.cc</c> and
/// <c>acknowledged_bitrate_estimator.cc</c>).
/// </summary>
internal sealed class AcknowledgedBitrateEstimator
{
    // bitrate_estimator.cc:23-24: 500 ms for the first window, 150 ms afterwards; uncertainty scale 10 (:44).
    private const int InitialRateWindowMs = 500;
    private const int RateWindowMs = 150;
    private const float UncertaintyScale = 10.0f;

    // bitrate_estimator.cc:ExpectFastRateChange: how much the variance widens, so that the next window weighs more.
    private const float FastChangeVariance = 200;

    private int sum;
    private long currentWindowMs;
    private long previousTimeMs = -1;
    private float estimateKbps = -1.0f;
    private float estimateVariance = 50.0f;
    private long alrEndedMicroseconds = -1;

    public bool HasEstimate => estimateKbps >= 0;

    internal float Variance => estimateVariance;

    /// <summary>Gets the estimate in bit/s, or null before the first window completes.</summary>
    public long? Bitrate => estimateKbps < 0 ? null : (long)Math.Round(estimateKbps * 1000.0);

    /// <summary>Gets the rate of the window in progress in bit/s, or null before any time passed.</summary>
    public long? PeekRate => currentWindowMs > 0 ? (long)(sum * 8000.0 / currentWindowMs) : null;

    /// <summary>The next window may show a fast change of the rate: the application-limited region ended, or a probe found the path to carry more.</summary>
    public void ExpectFastChange() => estimateVariance += FastChangeVariance;

    public void SetAlrEnded(long atMicroseconds) => alrEndedMicroseconds = atMicroseconds;

    public void Reset()
    {
        sum = 0;
        currentWindowMs = 0;
        previousTimeMs = -1;
        estimateKbps = -1.0f;
        estimateVariance = 50.0f;
        alrEndedMicroseconds = -1;
    }

    public void Process(ReadOnlySpan<AckedPacket> received)
    {
        foreach (ref readonly AckedPacket packet in received)
        {
            if (alrEndedMicroseconds >= 0 && packet.SendMicroseconds > alrEndedMicroseconds)
            {
                // The first packets sent after the region ended may show a fast rate change (bitrate_estimator.cc:ExpectFastRateChange).
                ExpectFastChange();
                alrEndedMicroseconds = -1;
            }

            Update(packet.ArrivalMicroseconds / 1000, packet.Size + packet.UnreportedBytes);
        }
    }

    private void Update(long atMs, int bytes)
    {
        int window = estimateKbps < 0f ? InitialRateWindowMs : RateWindowMs;
        float sample = UpdateWindow(atMs, bytes, window);
        if (sample < 0.0f)
        {
            return;
        }

        if (estimateKbps < 0.0f)
        {
            estimateKbps = sample;
            return;
        }

        float sampleUncertainty = UncertaintyScale * Math.Abs(estimateKbps - sample) / (estimateKbps + Math.Min(sample, 0f));
        float sampleVariance = sampleUncertainty * sampleUncertainty;
        float predicted = estimateVariance + 5.0f;
        estimateKbps = (sampleVariance * estimateKbps + predicted * sample) / (sampleVariance + predicted);
        estimateKbps = Math.Max(estimateKbps, 0f);
        estimateVariance = sampleVariance * predicted / (sampleVariance + predicted);
    }

    private float UpdateWindow(long nowMs, int bytes, int windowMs)
    {
        if (nowMs < previousTimeMs)
        {
            previousTimeMs = -1;
            sum = 0;
            currentWindowMs = 0;
        }

        if (previousTimeMs >= 0)
        {
            currentWindowMs += nowMs - previousTimeMs;
            if (nowMs - previousTimeMs > windowMs)
            {
                sum = 0;
                currentWindowMs %= windowMs;
            }
        }

        previousTimeMs = nowMs;
        float sample = -1.0f;
        if (currentWindowMs >= windowMs)
        {
            sample = 8.0f * sum / windowMs;
            currentWindowMs -= windowMs;
            sum = 0;
        }

        sum += bytes;
        return sample;
    }
}

/// <summary>
/// Detects the application-limited region: a 500 ms budget refilled at 0.65 x the estimate; the region starts above 80% of the budget
/// unused and ends below 50% (libwebrtc <c>alr_detector.cc</c> and <c>pacing/interval_budget.cc</c>).
/// </summary>
internal sealed class AlrDetector
{
    // alr_detector.h:60-62: bandwidth usage ratio 0.65, start budget level 0.80, stop budget level 0.50.
    private const double BandwidthUsageRatio = 0.65;
    private const double StartBudgetLevelRatio = 0.80;
    private const double StopBudgetLevelRatio = 0.50;

    // interval_budget.cc:15: a 500 ms window.
    private const long WindowMs = 500;

    private long targetRateKbps;
    private long maxBytesInBudget;
    private long bytesRemaining;
    private long lastSendMicroseconds = -1;

    public bool InAlr { get; private set; }

    public void Reset()
    {
        InAlr = false;
        bytesRemaining = 0;
        lastSendMicroseconds = -1;
    }

    public void SetEstimatedBitrate(long bitrate)
    {
        targetRateKbps = (long)(bitrate * BandwidthUsageRatio / 1000.0);
        maxBytesInBudget = WindowMs * targetRateKbps / 8;
        bytesRemaining = Math.Min(Math.Max(-maxBytesInBudget, bytesRemaining), maxBytesInBudget);
    }

    /// <summary>Records bytes sent and returns whether the region started (+1), ended (-1) or neither (0).</summary>
    public int OnBytesSent(int bytes, long sendMicroseconds)
    {
        if (lastSendMicroseconds < 0)
        {
            lastSendMicroseconds = sendMicroseconds;
            return 0;
        }

        long deltaMs = (sendMicroseconds - lastSendMicroseconds) / 1000;
        lastSendMicroseconds = sendMicroseconds;
        bytesRemaining = Math.Max(bytesRemaining - bytes, -maxBytesInBudget);

        // IntervalBudget with can_build_up_underuse: the budget accumulates while the sender uses less than the rate.
        long refill = targetRateKbps * deltaMs / 8;
        bytesRemaining = Math.Min(bytesRemaining + refill, maxBytesInBudget);

        double ratio = maxBytesInBudget == 0 ? 0.0 : (double)bytesRemaining / maxBytesInBudget;
        if (ratio > StartBudgetLevelRatio && !InAlr)
        {
            InAlr = true;
            return 1;
        }

        if (ratio < StopBudgetLevelRatio && InAlr)
        {
            InAlr = false;
            return -1;
        }

        return 0;
    }
}

/// <summary>
/// Estimates the capacity a probe cluster found (libwebrtc <c>probe_bitrate_estimator.cc</c>; design section 4.4,
/// "Results").
/// </summary>
internal sealed class ProbeBitrateEstimator
{
    // probe_bitrate_estimator.cc:30-36: 80% of a cluster's packets and bytes acknowledged, receive/send ratio at most 2,
    // saturated link below 0.9, 0.95 utilisation, one second of history and the longest interval.
    private const double MinReceivedProbesRatio = 0.80;
    private const double MinReceivedBytesRatio = 0.80;
    private const double MaxValidRatio = 2.0;
    private const double MinRatioForUnsaturatedLink = 0.9;
    private const double TargetUtilizationFraction = 0.95;
    private const long MaxClusterHistoryMicroseconds = 1_000_000;
    private const long MaxProbeIntervalMicroseconds = 1_000_000;
    private const int MaxClusters = 16;

    private readonly Cluster[] clusters = new Cluster[MaxClusters];
    private long? estimate;

    /// <summary>Gets a value indicating whether the path delivered the latest result's cluster clearly slower than it was sent.</summary>
    public bool Saturated { get; private set; }

    private struct Cluster
    {
        public int Id;
        public long FirstSend;
        public long LastSend;
        public long FirstReceive;
        public long LastReceive;
        public int SizeLastSend;
        public int SizeFirstReceive;
        public long SizeTotal;
        public int NumProbes;
    }

    public void Reset()
    {
        Array.Clear(clusters);
        estimate = null;
    }

    /// <summary>Takes the latest result and clears it.</summary>
    public long? FetchAndResetLastEstimatedBitrate()
    {
        long? result = estimate;
        estimate = null;
        return result;
    }

    public void Handle(in AckedPacket packet, int minProbes, int minBytes)
    {
        EraseOld(packet.ArrivalMicroseconds);
        int slot = FindOrCreate(packet.ProbeClusterId);
        if (slot < 0)
        {
            return;
        }

        ref Cluster cluster = ref clusters[slot];
        if (cluster.NumProbes == 0)
        {
            cluster.FirstSend = long.MaxValue;
            cluster.FirstReceive = long.MaxValue;
            cluster.LastSend = long.MinValue;
            cluster.LastReceive = long.MinValue;
        }

        if (packet.SendMicroseconds < cluster.FirstSend)
        {
            cluster.FirstSend = packet.SendMicroseconds;
        }

        if (packet.SendMicroseconds > cluster.LastSend)
        {
            cluster.LastSend = packet.SendMicroseconds;
            cluster.SizeLastSend = packet.Size;
        }

        if (packet.ArrivalMicroseconds < cluster.FirstReceive)
        {
            cluster.FirstReceive = packet.ArrivalMicroseconds;
            cluster.SizeFirstReceive = packet.Size;
        }

        if (packet.ArrivalMicroseconds > cluster.LastReceive)
        {
            cluster.LastReceive = packet.ArrivalMicroseconds;
        }

        cluster.SizeTotal += packet.Size;
        cluster.NumProbes++;

        int requiredProbes = (int)(minProbes * MinReceivedProbesRatio);
        double requiredBytes = minBytes * MinReceivedBytesRatio;
        if (cluster.NumProbes < requiredProbes || cluster.SizeTotal < requiredBytes)
        {
            return;
        }

        long sendInterval = cluster.LastSend - cluster.FirstSend;
        long receiveInterval = cluster.LastReceive - cluster.FirstReceive;
        if (sendInterval <= 0 || sendInterval > MaxProbeIntervalMicroseconds || receiveInterval <= 0 || receiveInterval > MaxProbeIntervalMicroseconds)
        {
            return;
        }

        long sendSize = cluster.SizeTotal - cluster.SizeLastSend;
        double sendRate = sendSize * 8_000_000.0 / sendInterval;
        long receiveSize = cluster.SizeTotal - cluster.SizeFirstReceive;
        double receiveRate = receiveSize * 8_000_000.0 / receiveInterval;
        if (receiveRate / sendRate > MaxValidRatio)
        {
            return;
        }

        double result = Math.Min(sendRate, receiveRate);
        Saturated = receiveRate < MinRatioForUnsaturatedLink * sendRate;
        if (Saturated)
        {
            // The link is saturated: trust the receive rate, a little below it.
            result = TargetUtilizationFraction * receiveRate;
        }

        estimate = (long)Math.Round(result);
    }

    private int FindOrCreate(int id)
    {
        int free = -1;
        int oldest = 0;
        for (int i = 0; i < MaxClusters; i++)
        {
            if (clusters[i].NumProbes > 0 && clusters[i].Id == id)
            {
                return i;
            }

            if (clusters[i].NumProbes == 0 && free < 0)
            {
                free = i;
            }

            if (clusters[i].NumProbes > 0 && clusters[i].LastReceive < clusters[oldest].LastReceive)
            {
                oldest = i;
            }
        }

        int slot = free >= 0 ? free : oldest;
        clusters[slot] = new Cluster { Id = id };
        return slot;
    }

    private void EraseOld(long arrival)
    {
        for (int i = 0; i < MaxClusters; i++)
        {
            if (clusters[i].NumProbes > 0 && clusters[i].LastReceive + MaxClusterHistoryMicroseconds < arrival)
            {
                clusters[i] = default;
            }
        }
    }
}
