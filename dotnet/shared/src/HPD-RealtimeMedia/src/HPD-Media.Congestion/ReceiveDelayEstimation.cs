#nullable enable

namespace HPD.Media.Congestion;

/// <summary>
/// The arrival-time filter of the receive-side estimator: a Kalman filter whose state is the inverse of the path's capacity and the queuing
/// delay offset (draft-ietf-rmcat-gcc-02 section 5.3, with libwebrtc's noise estimate and constants).
/// </summary>
/// <remarks>
/// The measurement of each group is <c>d = dArrival - dSend</c> in milliseconds, modelled as <c>slope * dSize + offset + noise</c>:
/// <c>slope</c> is milliseconds per byte (the transmission time of the extra bytes of a larger group) and <c>offset</c> is what remains, the
/// growth of the queue from one group to the next.
/// </remarks>
internal sealed class KalmanDelayFilter
{
    // Initial state and covariance, process noise, and the noise estimate's floor (overuse_estimator.h).
    private const double InitialSlope = 8.0 / 512.0;
    private const double InitialSlopeVariance = 100;
    private const double InitialOffsetVariance = 0.1;
    private const double SlopeProcessNoise = 1e-13;
    private const double OffsetProcessNoise = 1e-3;
    private const double InitialNoiseVariance = 50;
    private const double MinNoiseVariance = 1;

    // The noise filter is faster during the first 300 deltas, and its residuals are clipped at three standard deviations.
    private const double FastNoiseAlpha = 0.01;
    private const double SlowNoiseAlpha = 0.002;
    private const int FastNoiseDeltas = 300;
    private const int DeltaCounterMax = 1000;

    // The smallest send delta of the last 60 groups stands for the frame period (overuse_estimator.cc).
    private const int FramePeriodHistory = 60;

    private readonly double[] periods = new double[FramePeriodHistory];
    private int periodCount;
    private int periodNext;

    private double slope = InitialSlope;
    private double offset;
    private double previousOffset;
    private double e00 = InitialSlopeVariance;
    private double e01;
    private double e10;
    private double e11 = InitialOffsetVariance;
    private double noiseMean;
    private double noiseVariance = InitialNoiseVariance;

    public int Deltas { get; private set; }

    public double Offset => offset;

    public double PreviousOffset => previousOffset;

    public double Slope => slope;

    public double NoiseVariance => noiseVariance;

    public void Update(double arrivalDeltaMs, double sendDeltaMs, double sizeDeltaBytes, BandwidthUsage hypothesis)
    {
        double measurement = arrivalDeltaMs - sendDeltaMs;
        Deltas = Math.Min(Deltas + 1, DeltaCounterMax);
        double period = MinimumPeriod(sendDeltaMs);

        e00 += SlopeProcessNoise;
        e11 += OffsetProcessNoise;
        if ((hypothesis == BandwidthUsage.Overusing && offset < previousOffset) ||
            (hypothesis == BandwidthUsage.Underusing && offset > previousOffset))
        {
            // The trend turns back: let the offset follow it faster.
            e11 += 10 * OffsetProcessNoise;
        }

        double h0 = sizeDeltaBytes;
        double eh0 = (e00 * h0) + e01;
        double eh1 = (e10 * h0) + e11;
        double residual = measurement - (slope * h0) - offset;

        // The noise is measured only while the path is stable; a spike is clipped so that it does not widen the estimate.
        if (hypothesis == BandwidthUsage.Normal)
        {
            double clip = 3 * Math.Sqrt(noiseVariance);
            UpdateNoise(Math.Clamp(residual, -clip, clip), period);
        }

        double denominator = noiseVariance + (h0 * eh0) + eh1;
        double k0 = eh0 / denominator;
        double k1 = eh1 / denominator;

        double a00 = 1 - (k0 * h0);
        double a01 = -k0;
        double a10 = -k1 * h0;
        double a11 = 1 - k1;
        double n00 = (a00 * e00) + (a01 * e10);
        double n01 = (a00 * e01) + (a01 * e11);
        double n10 = (a10 * e00) + (a11 * e10);
        double n11 = (a10 * e01) + (a11 * e11);
        e00 = n00;
        e01 = n01;
        e10 = n10;
        e11 = n11;

        previousOffset = offset;
        slope += k0 * residual;
        offset += k1 * residual;
    }

    private double MinimumPeriod(double sendDeltaMs)
    {
        periods[periodNext] = sendDeltaMs;
        periodNext = (periodNext + 1) % FramePeriodHistory;
        periodCount = Math.Min(periodCount + 1, FramePeriodHistory);
        double minimum = double.MaxValue;
        for (int i = 0; i < periodCount; i++)
        {
            minimum = Math.Min(minimum, periods[i]);
        }

        return minimum;
    }

    private void UpdateNoise(double residual, double periodMs)
    {
        double alpha = Deltas > FastNoiseDeltas ? SlowNoiseAlpha : FastNoiseAlpha;
        double beta = Math.Pow(1 - alpha, periodMs * 30.0 / 1000.0);
        noiseMean = (beta * noiseMean) + ((1 - beta) * residual);
        noiseVariance = (beta * noiseVariance) + ((1 - beta) * (noiseMean - residual) * (noiseMean - residual));
        noiseVariance = Math.Max(noiseVariance, MinNoiseVariance);
    }
}

/// <summary>The adaptive-threshold overuse detector over the Kalman offset (draft-ietf-rmcat-gcc-02 section 5.4).</summary>
internal sealed class OffsetOveruseDetector
{
    private const double InitialThreshold = 12.5;
    private const double MinThreshold = 6;
    private const double MaxThreshold = 600;
    private const double KUp = 0.0087;
    private const double KDown = 0.039;
    private const double MaxAdaptOffsetMs = 15;
    private const double OverusingTimeMs = 10;
    private const int MaxDeltasGain = 60;
    private const double MaxTimeDeltaMs = 100;

    private double threshold = InitialThreshold;
    private double timeOverusingMs = -1;
    private int overuseCounter;
    private double lastUpdateMs = -1;

    public BandwidthUsage State { get; private set; } = BandwidthUsage.Normal;

    public double Threshold => threshold;

    public BandwidthUsage Detect(double offset, double previousOffset, double sendDeltaMs, int deltas, double nowMs)
    {
        if (deltas < 2)
        {
            State = BandwidthUsage.Normal;
            return State;
        }

        double value = Math.Min(deltas, MaxDeltasGain) * offset;
        if (value > threshold)
        {
            timeOverusingMs = timeOverusingMs < 0 ? sendDeltaMs / 2 : timeOverusingMs + sendDeltaMs;
            overuseCounter++;
            if (timeOverusingMs > OverusingTimeMs && overuseCounter > 1 && offset >= previousOffset)
            {
                timeOverusingMs = 0;
                overuseCounter = 0;
                State = BandwidthUsage.Overusing;
            }
        }
        else
        {
            timeOverusingMs = -1;
            overuseCounter = 0;
            State = value < -threshold ? BandwidthUsage.Underusing : BandwidthUsage.Normal;
        }

        Adapt(value, nowMs);
        return State;
    }

    private void Adapt(double value, double nowMs)
    {
        if (lastUpdateMs < 0)
        {
            lastUpdateMs = nowMs;
        }

        double magnitude = Math.Abs(value);
        if (magnitude <= threshold + MaxAdaptOffsetMs)
        {
            double k = magnitude < threshold ? KDown : KUp;
            threshold += k * (magnitude - threshold) * Math.Min(nowMs - lastUpdateMs, MaxTimeDeltaMs);
            threshold = Math.Clamp(threshold, MinThreshold, MaxThreshold);
        }

        lastUpdateMs = nowMs;
    }
}

/// <summary>The bytes that arrived in the last second, in millisecond buckets; a window that empties starts over.</summary>
internal sealed class IncomingRateWindow
{
    private const int WindowMs = 1000;

    private readonly int[] bytes = new int[WindowMs];
    private long newest = long.MinValue;
    private long first = long.MinValue;
    private long total;
    private int packets;
    private readonly int[] counts = new int[WindowMs];

    public void Add(long nowMs, int size)
    {
        Advance(nowMs);
        if (packets == 0)
        {
            first = nowMs;
        }

        // A packet stamped a little before the newest one (two receive paths) counts in the newest bucket.
        int slot = (int)(Math.Max(nowMs, newest) % WindowMs);
        newest = Math.Max(nowMs, newest);
        bytes[slot] += size;
        counts[slot]++;
        total += size;
        packets++;
    }

    /// <summary>The rate in bit/s over the part of the window that has passed, or null with fewer than two packets.</summary>
    public long? Rate(long nowMs)
    {
        Advance(nowMs);
        if (packets < 2)
        {
            return null;
        }

        long span = Math.Min(Math.Max(nowMs, newest) - first + 1, WindowMs);
        return total * 8000 / Math.Max(span, 1);
    }

    public void Reset()
    {
        Array.Clear(bytes);
        Array.Clear(counts);
        newest = long.MinValue;
        first = long.MinValue;
        total = 0;
        packets = 0;
    }

    private void Advance(long nowMs)
    {
        if (packets == 0 || nowMs <= newest)
        {
            return;
        }

        if (nowMs - newest >= WindowMs)
        {
            Reset();
            return;
        }

        for (long at = newest + 1; at <= nowMs; at++)
        {
            int slot = (int)(at % WindowMs);
            total -= bytes[slot];
            packets -= counts[slot];
            bytes[slot] = 0;
            counts[slot] = 0;
        }

        newest = nowMs;
        if (packets == 0)
        {
            Reset();
        }
    }
}
