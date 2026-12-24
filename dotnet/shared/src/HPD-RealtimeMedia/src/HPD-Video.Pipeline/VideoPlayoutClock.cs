#nullable enable

using HPD.Media.RtpTransport;

namespace HPD.Video.Pipeline;

/// <summary>
/// When a frame is to be delivered (design section 5.4). <see cref="VideoPlayout.Immediate"/> never holds one. Smoothed
/// playout is <c>base + RTP time + delay</c>: the base is the fastest arrival of the last ten seconds, and the delay the
/// 95th percentile of how much later frames completed, plus that of the decode time. It has no thread and no clock. Not
/// safe for concurrent use; it allocates only when it is made.
/// </summary>
internal sealed class VideoPlayoutClock
{
    // The window of the base, in slices of 100 ms: it follows clock drift.
    private const int Slices = 101;
    private static readonly long SliceTicks = TimeSpan.FromMilliseconds(100).Ticks;

    // RtpJitterBuffer's estimate: a forgetting histogram of 5 ms buckets and its 95th percentile.
    private const double Forgetting = 0.995;
    private const double Quantile = 0.95;
    private static readonly long BucketTicks = TimeSpan.FromMilliseconds(5).Ticks;
    private const int Buckets = 201;

    // Three repaired frames within a minute say that repair is part of this path (libwebrtc, R41).
    private const int RepairedFrames = 3;
    private static readonly TimeSpan RepairedWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxRepairDelay = TimeSpan.FromMilliseconds(200);

    // The delay falls by at most this share of the time that passes: 100 ms per second.
    private const int FallDivisor = 10;

    private readonly VideoPlayout playout;
    private readonly (long Slice, long Offset)[] minimums = new (long, long)[Slices];
    private readonly Histogram lateness = new();
    private readonly Histogram decoding = new();
    private readonly TimeSpan?[] repaired = new TimeSpan?[RepairedFrames];
    private int nextRepaired;
    private long baseOffset;
    private bool hasBase;
    private TimeSpan repairDelay;
    private TimeSpan delay;
    private TimeSpan delayAt;
    private TimeSpan peerMinimum;
    private TimeSpan? peerMaximum;

    public VideoPlayoutClock(VideoPlayout playout)
    {
        this.playout = playout;
        Reset();
    }

    public bool IsSmoothed => playout.IsSmoothed;

    /// <summary>Gets the delay in force; zero for immediate playout.</summary>
    public TimeSpan CurrentDelay => delay;

    /// <summary>Gets the 95th percentile of the decode time.</summary>
    public TimeSpan DecodeTime => decoding.Percentile();

    public void Reset()
    {
        Array.Fill(minimums, (long.MinValue, 0));
        lateness.Clear();
        decoding.Clear();
        Array.Clear(repaired);
        hasBase = false;
        repairDelay = TimeSpan.Zero;
        delay = TimeSpan.Zero;
        delayAt = TimeSpan.Zero;
        peerMinimum = TimeSpan.Zero;
        peerMaximum = null;
    }

    /// <summary>The playout delay the peer asked for; it stays until another one.</summary>
    public void SetPeerDelay(in RtpPlayoutDelay bounds)
    {
        peerMinimum = bounds.Min;
        peerMaximum = bounds.Max;
    }

    public void ObserveDecode(TimeSpan duration) => decoding.Add(duration);

    /// <summary>A whole frame: its RTP time and when its last packet arrived.</summary>
    /// <param name="rtpTime">The RTP timestamp as a time, extended.</param>
    /// <param name="arrival">When it completed.</param>
    /// <param name="wasRepaired">Whether a packet of it arrived after a later one. Such a frame says nothing about jitter.</param>
    /// <param name="roundTrip">The round trip, when measured.</param>
    public void Observe(TimeSpan rtpTime, TimeSpan arrival, bool wasRepaired, TimeSpan? roundTrip)
    {
        if (!playout.IsSmoothed)
        {
            return;
        }

        if (wasRepaired)
        {
            repaired[nextRepaired] = arrival;
            nextRepaired = (nextRepaired + 1) % RepairedFrames;
            TimeSpan? oldest = repaired[nextRepaired];
            if (oldest is { } first && arrival - first <= RepairedWindow && roundTrip is { } rtt)
            {
                TimeSpan add = TimeSpan.FromTicks((long)(rtt.Ticks * 0.9));
                repairDelay = add < MaxRepairDelay ? add : MaxRepairDelay;
            }
        }
        else if (repaired[(nextRepaired + RepairedFrames - 1) % RepairedFrames] is { } newest && arrival - newest > RepairedWindow)
        {
            repairDelay = TimeSpan.Zero;
        }

        long offset = arrival.Ticks - rtpTime.Ticks;
        long slice = arrival.Ticks / SliceTicks;
        ref (long Slice, long Offset) at = ref minimums[(int)(slice % Slices)];
        at = at.Slice == slice ? (slice, Math.Min(at.Offset, offset)) : (slice, offset);
        long minimum = long.MaxValue;
        for (int i = 0; i < minimums.Length; i++)
        {
            if (minimums[i].Slice > slice - Slices && minimums[i].Offset < minimum)
            {
                minimum = minimums[i].Offset;
            }
        }

        baseOffset = minimum;
        hasBase = true;
        if (!wasRepaired)
        {
            lateness.Add(TimeSpan.FromTicks(offset - minimum));
        }
    }

    /// <summary>Returns when the frame of an RTP time is to be delivered; <paramref name="now"/> for immediate playout.</summary>
    public TimeSpan PlayoutTime(TimeSpan rtpTime, TimeSpan now)
    {
        if (!playout.IsSmoothed || !hasBase)
        {
            return now;
        }

        Update(now);
        return TimeSpan.FromTicks(baseOffset + rtpTime.Ticks) + delay;
    }

    // Up at once, down slowly, so that the picture never jumps ahead.
    private void Update(TimeSpan now)
    {
        TimeSpan minimum = peerMinimum > playout.MinDelay ? peerMinimum : playout.MinDelay;
        TimeSpan maximum = peerMaximum is { } peer && peer < playout.MaxDelay ? peer : playout.MaxDelay;

        // The application's maximum wins over a larger minimum of the peer.
        minimum = minimum > maximum ? maximum : minimum;
        TimeSpan target = lateness.Percentile() + decoding.Percentile() + repairDelay;
        target = target < minimum ? minimum : target > maximum ? maximum : target;

        if (target >= delay)
        {
            delay = target;
        }
        else
        {
            TimeSpan lowest = delay - TimeSpan.FromTicks(Math.Max(0, (now - delayAt).Ticks) / FallDivisor);
            delay = target > lowest ? target : lowest;
        }

        delayAt = now;
    }

    private sealed class Histogram
    {
        private readonly double[] buckets = new double[Buckets];
        private double total;

        public void Clear()
        {
            Array.Clear(buckets);
            total = 0;
        }

        public void Add(TimeSpan value)
        {
            for (int i = 0; i < buckets.Length; i++)
            {
                double weight = buckets[i] * Forgetting;
                buckets[i] = weight < 1e-9 ? 0 : weight;
            }

            buckets[(int)Math.Clamp(value.Ticks / BucketTicks, 0, Buckets - 1)] += 1;
            total = (total * Forgetting) + 1;
        }

        public TimeSpan Percentile()
        {
            double needed = Quantile * total;
            double cumulative = 0;
            for (int i = 0; i < buckets.Length; i++)
            {
                double weight = buckets[i];
                if (weight > 0 && cumulative + weight >= needed)
                {
                    return TimeSpan.FromTicks((long)((i + ((needed - cumulative) / weight)) * BucketTicks));
                }

                cumulative += weight;
            }

            return TimeSpan.Zero;
        }
    }
}
