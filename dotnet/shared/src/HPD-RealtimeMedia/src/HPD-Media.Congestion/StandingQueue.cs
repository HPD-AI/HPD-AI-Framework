#nullable enable

namespace HPD.Media.Congestion;

/// <summary>
/// The queue that stands in the path, and whether to drain it (design section 4.3, "Draining a queue"). The loss model never goes
/// below the acknowledged rate, so without this the queue that a drop of the path leaves behind would stand.
/// </summary>
internal sealed class StandingQueue
{
    // A queue longer than this is not the usual one of a call. It is also the longest queue for which the delay-based decrease cuts
    // deeper (design section 4.2): a longer one is drained here, or belongs to a competing flow.
    public const long LongQueueMicroseconds = 100_000;

    // The queue counts as gone at this length: it ends a drain, and no drain starts again before it.
    private const long GoneQueueMicroseconds = 20_000;

    // A drain that has not emptied the queue by now will not: the queue is not ours.
    private const long LongestDrainMicroseconds = 5_000_000;

    // The share of the delivered rate is chosen so that the queue shrinks with this time constant.
    private const long DrainTimeMicroseconds = 1_000_000;

    // Never so little that the call nearly stops.
    private const double MinDrainFactor = 0.3;

    // Not more, because the pacer sends 1.1 times the target and audio comes on top: 0.75 filled a narrow path exactly.
    private const double MaxDrainFactor = 0.6;

    // The delivered rate must have fallen below this share of its recent peak: a drop of the path, not the queue of a competing flow.
    private const double FallFactor = 0.5;

    // The shortest transit is that of the last 10 s, the peak of the delivered rate that of the last 3 s, both in buckets of 1 s.
    private const long BucketMicroseconds = 1_000_000;
    private const int BucketCount = 10;
    private const int PeakBuckets = 3;

    // The delivered rate is that of the last 12 whole slices of 25 ms (300 ms). It is short and not smoothed, so that it falls as fast
    // as the path does.
    private const long SliceMicroseconds = 25_000;
    private const int SliceCount = 12;

    // This many slices without an arrival are a pause of the link or of the receiver. What arrives around it does not show the rate of
    // the path, so the measure starts anew.
    private const int PauseSlices = 5;

    private readonly long[] shortestTransit = new long[BucketCount];
    private readonly long[] peakRate = new long[BucketCount];

    // The bytes by arrival slice: the whole ones and the one still filling.
    private readonly long[] slices = new long[SliceCount + 1];
    private long slice;
    private long firstSlice;
    private long bucket;
    private long drainStarted;
    private bool wasGone;
    private bool wasLong;

    public StandingQueue() => Reset();

    /// <summary>Gets a value indicating whether the queue is being drained.</summary>
    public bool Draining { get; private set; }

    /// <summary>
    /// Gets the queue, in microseconds: how much longer than the shortest of the last 10 s the last report's fastest packet took. The
    /// send and arrival clocks differ by a constant, which the difference removes.
    /// </summary>
    public long Delay { get; private set; }

    /// <summary>Gets the rate delivered over 300 ms, by arrival time, in bit/s: the last measured, without a pause in it.</summary>
    public long DeliveredBitrate { get; private set; }

    /// <summary>Gets the share of the delivered rate to send while draining.</summary>
    public double DrainFactor => Math.Clamp(1 - ((double)Delay / DrainTimeMicroseconds), MinDrainFactor, MaxDrainFactor);

    public void Reset()
    {
        Array.Fill(shortestTransit, long.MaxValue);
        Array.Clear(peakRate);
        Array.Clear(slices);
        slice = long.MinValue;
        firstSlice = long.MinValue;
        bucket = long.MinValue;
        drainStarted = 0;
        wasGone = true;
        wasLong = false;
        Draining = false;
        Delay = 0;
        DeliveredBitrate = 0;
    }

    /// <summary>
    /// Takes the received packets of one feedback report, in arrival order, that came at <paramref name="now"/>. <paramref name="lost"/> is how
    /// many packets the report was the first to call lost.
    /// </summary>
    public void Update(ReadOnlySpan<AckedPacket> packets, long now, long lost = 0)
    {
        if (packets.IsEmpty)
        {
            // A report of losses only says nothing of the queue, but a drain still ends in time.
            Draining &= now - drainStarted < LongestDrainMicroseconds;
            return;
        }

        long fastest = long.MaxValue;
        foreach (ref readonly AckedPacket packet in packets)
        {
            fastest = Math.Min(fastest, packet.ArrivalMicroseconds - packet.SendMicroseconds);
            Deliver(packet.ArrivalMicroseconds / SliceMicroseconds, packet.Size + packet.UnreportedBytes);
        }

        bool measured = slice - firstSlice >= SliceCount;
        if (measured)
        {
            DeliveredBitrate = WholeSlicesBitrate();
        }

        Advance(now / BucketMicroseconds);

        ref long shortest = ref shortestTransit[bucket % BucketCount];
        shortest = Math.Min(shortest, fastest);
        ref long peak = ref peakRate[bucket % BucketCount];
        if (measured)
        {
            peak = Math.Max(peak, DeliveredBitrate);
        }

        long recentPeak = 0;
        for (long i = Math.Max(0, bucket - PeakBuckets + 1); i <= bucket; i++)
        {
            recentPeak = Math.Max(recentPeak, peakRate[i % BucketCount]);
        }

        long shortestOfAll = long.MaxValue;
        foreach (long value in shortestTransit)
        {
            shortestOfAll = Math.Min(shortestOfAll, value);
        }

        Delay = fastest - shortestOfAll;
        bool isLong = Delay > LongQueueMicroseconds;
        wasGone |= Delay <= GoneQueueMicroseconds;
        if (Draining)
        {
            Draining = !wasGone && now - drainStarted < LongestDrainMicroseconds;
        }
        else if (measured && isLong && (wasLong || lost > packets.Length) && wasGone && DeliveredBitrate < FallFactor * recentPeak)
        {
            // Two reports in a row, so that one late packet starts nothing. One is enough when it lost more than it delivered: that is no
            // late packet, and the next report is long in coming on a path that now carries few packets.
            Draining = true;
            wasGone = false;
            drainStarted = now;
        }

        wasLong = isLong;
    }

    // Moves the buckets on, emptying those the clock passed. A clock that stands still or steps back stays in the newest one.
    private void Advance(long current)
    {
        long first = bucket == long.MinValue ? current : Math.Max(bucket + 1, current - BucketCount + 1);
        for (long i = first; i <= current; i++)
        {
            shortestTransit[i % BucketCount] = long.MaxValue;
            peakRate[i % BucketCount] = 0;
        }

        bucket = Math.Max(bucket, current);
    }

    private void Deliver(long at, int size)
    {
        // So does an arrival before the ring's reach: the arrival clock is the peer's and may jump.
        if (slice == long.MinValue || at > slice + PauseSlices || at < slice - SliceCount)
        {
            Array.Clear(slices);
            slice = at;
            firstSlice = at;
        }

        while (slice < at)
        {
            slices[Slot(++slice)] = 0;
        }

        slices[Slot(at)] += size;
    }

    // An arrival time may be negative: its epoch is the peer's.
    private int Slot(long at) => (int)(((at % slices.Length) + slices.Length) % slices.Length);

    private long WholeSlicesBitrate()
    {
        long bytes = 0;
        for (long i = slice - SliceCount; i < slice; i++)
        {
            bytes += slices[Slot(i)];
        }

        return bytes * 8_000_000 / (SliceCount * SliceMicroseconds);
    }
}
