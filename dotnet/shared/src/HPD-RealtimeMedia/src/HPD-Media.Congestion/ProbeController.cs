#nullable enable

namespace HPD.Media.Congestion;

/// <summary>What limits the estimate, as the probe controller gates probes on it (probe_controller.cc:567-585).</summary>
internal enum BandwidthLimitedCause : byte
{
    DelayBased = 0,
    DelayIncreased = 1,
    LossLimited = 2,
    RttBackoff = 3,
}

/// <summary>
/// Decides when to probe and at what rates (libwebrtc <c>probe_controller.cc</c>; design section 4.4). It is a state machine over
/// microsecond timestamps: it returns cluster configs, and the caller's pacer sends them.
/// </summary>
internal sealed class ProbeController
{
    // probe_controller.cc:41-60 (constants) and :84-132 (ProbeControllerConfig defaults).
    private const long MaxWaitingTimeForProbingResult = 1_000_000;
    private const long DefaultMaxProbingBitrate = 5_000_000;
    private const double BitrateDropThreshold = 0.66;
    private const long BitrateDropTimeout = 5_000_000;
    private const double ProbeFractionAfterDrop = 0.85;
    private const long MinTimeBetweenRecoveryProbes = 5_000_000;
    private const double ProbeUncertainty = 0.05;
    private const double FirstExponentialProbeScale = 3.0;
    private const double SecondExponentialProbeScale = 6.0;
    private const double FurtherExponentialProbeScale = 2.0;

    // How long the start probes are asked for again while none has given a result: repeated_initial_probing_time_period.
    private const long RepeatedInitialProbingPeriod = 5_000_000;
    private const double FurtherProbeThreshold = 0.7;

    // The periodic probe (design section 4.4): every 5 s at twice the estimate. One that did not raise the estimate 1.5 times doubles
    // the wait, up to 10 s: longer waits took 15 s to recover and saved nothing.
    private const long PeriodicProbeInterval = 5_000_000;
    private const long MaxPeriodicProbeInterval = 10_000_000;
    private const double PeriodicProbeScale = 2.0;
    private const double PeriodicProbeSuccess = 1.5;
    private const double FirstAllocationProbeScale = 1.0;
    private const double SecondAllocationProbeScale = 2.0;
    private const double AllocationProbeLimitByCurrentScale = 2.0;
    private const int MinProbePacketsSent = 5;
    private const long MinProbeDurationMicroseconds = 15_000;
    private const long MinProbeDeltaMicroseconds = 2_000;

    /// <summary>The most clusters pending at once (design section 4.4).</summary>
    public const int MaxPending = CongestionController.MaxPendingProbeClusters;

    private readonly PendingCluster[] pending = new PendingCluster[MaxPending];
    private State state = State.Init;
    private long periodicInterval = PeriodicProbeInterval;

    // The estimate at the last periodic probe, or zero.
    private long estimateAtPeriodicProbe;
    private long timeLastDelayLimited;
    private BandwidthLimitedCause limitedCause = BandwidthLimitedCause.DelayBased;
    private long estimatedBitrate;
    private long startBitrate;
    private long maxBitrate = DefaultMaxProbingBitrate;
    private long maxTotalAllocatedBitrate;
    private double minBitrateToProbeFurther = double.PositiveInfinity;
    private long timeLastProbingInitiated;
    private long repeatStartProbesUntil = -1;
    private long timeOfLastLargeDrop;
    private long bitrateBeforeLastLargeDrop;
    private long lastBweDropProbingTime;
    private int nextClusterId = 1;
    private bool canProbe = true;

    private enum State : byte
    {
        Init,
        WaitingForProbingResult,
        ProbingComplete,
    }

    private struct PendingCluster
    {
        public int Id;
        public int MinProbes;
        public int MinBytes;
        public long IssuedMicroseconds;
    }

    public bool WaitingForResult => state == State.WaitingForProbingResult;

    public long ClustersIssued { get; private set; }

    /// <summary>
    /// Says whether anything can carry a probe now. The first probes wait for it (libwebrtc's <c>BitrateProber</c> holds them
    /// until the first packet of media large enough); a later one that finds nothing to carry it is not asked for.
    /// </summary>
    public int SetCanProbe(bool value, long atTime, Span<ProbeClusterConfig> output)
    {
        bool began = value && !canProbe;
        canProbe = value;
        return began && state == State.Init ? OnMaxTotalAllocatedBitrate(maxTotalAllocatedBitrate, atTime, output) : 0;
    }

    public void Reset(long atTime)
    {
        limitedCause = BandwidthLimitedCause.DelayBased;
        timeLastDelayLimited = atTime;
        periodicInterval = PeriodicProbeInterval;
        estimateAtPeriodicProbe = 0;
        state = State.Init;
        minBitrateToProbeFurther = double.PositiveInfinity;
        timeLastProbingInitiated = atTime;
        repeatStartProbesUntil = -1;
        estimatedBitrate = 0;
        startBitrate = 0;
        maxBitrate = DefaultMaxProbingBitrate;
        maxTotalAllocatedBitrate = 0;
        lastBweDropProbingTime = atTime;
        timeOfLastLargeDrop = atTime;
        bitrateBeforeLastLargeDrop = 0;
        Array.Clear(pending);
    }

    /// <summary>Finds the minimums a cluster must reach before its result counts.</summary>
    public bool TryGetCluster(int id, out int minProbes, out int minBytes)
    {
        for (int i = 0; i < pending.Length; i++)
        {
            if (pending[i].Id == id && id != 0)
            {
                minProbes = pending[i].MinProbes;
                minBytes = pending[i].MinBytes;
                return true;
            }
        }

        minProbes = 0;
        minBytes = 0;
        return false;
    }

    public void SetBitrates(long startBitrateValue, long maxBitrateValue)
    {
        if (startBitrateValue > 0)
        {
            startBitrate = startBitrateValue;
            estimatedBitrate = startBitrateValue;
        }

        maxBitrate = maxBitrateValue > 0 ? maxBitrateValue : DefaultMaxProbingBitrate;
    }

    /// <summary>
    /// The allocation's maximum changed. The first time it exceeds the start rate the controller probes exponentially (3x and 6x);
    /// later rises probe at 1x and 2x the new maximum, clamped to twice the current estimate (review B5).
    /// </summary>
    public int OnMaxTotalAllocatedBitrate(long maxAllocated, long atTime, Span<ProbeClusterConfig> output)
    {
        if (state == State.Init)
        {
            maxTotalAllocatedBitrate = maxAllocated;
            if (canProbe && startBitrate > 0 && maxAllocated > startBitrate)
            {
                return InitiateExponentialProbing(atTime, output);
            }

            return 0;
        }

        if (state == State.ProbingComplete &&
            maxAllocated > maxTotalAllocatedBitrate &&
            estimatedBitrate < maxBitrate &&
            estimatedBitrate < maxAllocated)
        {
            maxTotalAllocatedBitrate = maxAllocated;
            long firstProbeRate = (long)(maxAllocated * FirstAllocationProbeScale);
            long currentLimit = (long)(AllocationProbeLimitByCurrentScale * estimatedBitrate);
            bool limitedByCurrent = currentLimit < firstProbeRate;
            if (limitedByCurrent)
            {
                firstProbeRate = currentLimit;
            }

            Span<long> rates = stackalloc long[2];
            int count = 0;
            rates[count++] = firstProbeRate;
            if (!limitedByCurrent)
            {
                long secondProbeRate = (long)(maxAllocated * SecondAllocationProbeScale);
                limitedByCurrent = currentLimit < secondProbeRate;
                if (limitedByCurrent)
                {
                    secondProbeRate = currentLimit;
                }

                if (secondProbeRate > firstProbeRate)
                {
                    rates[count++] = secondProbeRate;
                }
            }

            return InitiateProbing(atTime, rates[..count], limitedByCurrent, output);
        }

        maxTotalAllocatedBitrate = maxAllocated;
        return 0;
    }

    /// <summary>The estimate changed: note a large drop, and probe further while a probe keeps succeeding.</summary>
    public int SetEstimatedBitrate(long bitrate, BandwidthLimitedCause cause, long atTime, Span<ProbeClusterConfig> output)
    {
        limitedCause = cause;
        if (cause == BandwidthLimitedCause.DelayIncreased)
        {
            timeLastDelayLimited = atTime;
        }

        if (bitrate < BitrateDropThreshold * estimatedBitrate)
        {
            timeOfLastLargeDrop = atTime;
            bitrateBeforeLastLargeDrop = estimatedBitrate;
        }

        estimatedBitrate = bitrate;
        // The path got worse since the last periodic probe: what it found no longer holds.
        if (bitrate < BitrateDropThreshold * estimateAtPeriodicProbe)
        {
            periodicInterval = PeriodicProbeInterval;
            estimateAtPeriodicProbe = 0;
        }

        if (state == State.WaitingForProbingResult && bitrate > minBitrateToProbeFurther)
        {
            Span<long> rates = stackalloc long[1];
            rates[0] = (long)(FurtherExponentialProbeScale * bitrate);
            return InitiateProbing(atTime, rates, true, output);
        }

        return 0;
    }

    /// <summary>
    /// The detector recovered from overuse (its underuse ended): probe at 0.85 of the rate before a large drop of the last 5 s, at least
    /// 5 s after the last such probe (probe_controller.cc:380-422; libwebrtc only in or near the application-limited region, HPD always).
    /// </summary>
    public int RequestProbe(long atTime, Span<ProbeClusterConfig> output)
    {
        if (state == State.ProbingComplete)
        {
            long suggested = (long)(ProbeFractionAfterDrop * bitrateBeforeLastLargeDrop);
            double minExpected = (1 - ProbeUncertainty) * suggested;
            long sinceDrop = atTime - timeOfLastLargeDrop;
            long sinceProbe = atTime - lastBweDropProbingTime;
            if (minExpected > estimatedBitrate && sinceDrop < BitrateDropTimeout && sinceProbe > MinTimeBetweenRecoveryProbes)
            {
                lastBweDropProbingTime = atTime;
                Span<long> rates = stackalloc long[1];
                rates[0] = suggested;
                return InitiateProbing(atTime, rates, false, output);
            }
        }

        return 0;
    }

    /// <summary>A cluster gave a result, whatever its rate: the start probes need no repeating.</summary>
    public void OnProbeResult() => repeatStartProbesUntil = -1;

    /// <summary>
    /// Time-driven part: results time out after 1 s; start probes without any result are repeated; the periodic probe.
    /// </summary>
    public int Process(long atTime, bool feedbackSeen, Span<ProbeClusterConfig> output)
    {
        if (atTime - timeLastProbingInitiated > MaxWaitingTimeForProbingResult && state == State.WaitingForProbingResult)
        {
            UpdateState(State.ProbingComplete);
        }

        if (estimatedBitrate == 0 || state != State.ProbingComplete)
        {
            return 0;
        }

        // The start probes came to nothing: the pacer was held up and discarded them, or they or their feedback were lost. Without
        // another the estimate climbs from the start rate by some percent a second, however fast the path is. libwebrtc repeats
        // them until media is allocated (probe_controller.cc, TimeForNextRepeatedInitialProbe); HPD's first ones wait for media, so
        // here they are repeated until one gives a result. Only transport-wide feedback can give one: without it a repeat is just load.
        if (feedbackSeen && atTime < repeatStartProbesUntil && estimatedBitrate < maxTotalAllocatedBitrate &&
            atTime >= timeLastProbingInitiated + MaxWaitingTimeForProbingResult)
        {
            Span<long> repeated = stackalloc long[1];
            repeated[0] = (long)(FirstExponentialProbeScale * estimatedBitrate);
            return InitiateProbing(atTime, repeated, true, output);
        }

        // The periodic probe (design section 4.4): the delay-based estimate climbs by some percent a second, and only while it is used.
        // It waits after a delay-limited state too, because the limit was just found.
        if (feedbackSeen && estimatedBitrate < maxTotalAllocatedBitrate && atTime >= Math.Max(timeLastProbingInitiated, timeLastDelayLimited) + periodicInterval)
        {
            Span<long> rates = stackalloc long[1];
            rates[0] = (long)(estimatedBitrate * PeriodicProbeScale);
            int count = InitiateProbing(atTime, rates, true, output);
            if (count > 0)
            {
                if (estimateAtPeriodicProbe > 0 && estimatedBitrate < PeriodicProbeSuccess * estimateAtPeriodicProbe)
                {
                    periodicInterval = Math.Min(periodicInterval * 2, MaxPeriodicProbeInterval);
                }
                else
                {
                    periodicInterval = PeriodicProbeInterval;
                }

                estimateAtPeriodicProbe = estimatedBitrate;
            }

            return count;
        }

        return 0;
    }

    private int InitiateExponentialProbing(long atTime, Span<ProbeClusterConfig> output)
    {
        Span<long> rates = stackalloc long[2];
        rates[0] = (long)(FirstExponentialProbeScale * startBitrate);
        rates[1] = (long)(SecondExponentialProbeScale * startBitrate);
        repeatStartProbesUntil = atTime + RepeatedInitialProbingPeriod;
        return InitiateProbing(atTime, rates, true, output);
    }

    private void UpdateState(State newState)
    {
        state = newState;
        if (newState == State.ProbingComplete)
        {
            minBitrateToProbeFurther = double.PositiveInfinity;
        }
    }

    private int InitiateProbing(long now, ReadOnlySpan<long> bitrates, bool probeFurther, Span<ProbeClusterConfig> output)
    {
        long maxProbeBitrate = maxBitrate;
        if (maxTotalAllocatedBitrate > 0)
        {
            maxProbeBitrate = Math.Min(maxProbeBitrate, maxTotalAllocatedBitrate * 2);
        }

        // probe_controller.cc:567-585: no probe while the limit is loss, a recent delay increase or an RTT back-off.
        if (!canProbe || limitedCause != BandwidthLimitedCause.DelayBased)
        {
            return 0;
        }

        int slots = FreeSlots(now);
        int count = 0;
        double lastRate = 0;
        for (int i = 0; i < bitrates.Length && count < slots && count < output.Length; i++)
        {
            long bitrate = bitrates[i];
            if (bitrate <= 0)
            {
                continue;
            }

            if (bitrate >= maxProbeBitrate)
            {
                bitrate = maxProbeBitrate;
                probeFurther = false;
            }

            output[count++] = CreateCluster(now, bitrate);
            lastRate = bitrate;
        }

        if (count == 0)
        {
            return 0;
        }

        timeLastProbingInitiated = now;
        if (probeFurther)
        {
            state = State.WaitingForProbingResult;
            minBitrateToProbeFurther = lastRate * FurtherProbeThreshold;
        }
        else
        {
            UpdateState(State.ProbingComplete);
        }

        return count;
    }

    private int FreeSlots(long now)
    {
        int free = 0;
        for (int i = 0; i < pending.Length; i++)
        {
            if (pending[i].Id == 0 || now - pending[i].IssuedMicroseconds > MaxWaitingTimeForProbingResult)
            {
                free++;
            }
        }

        return free;
    }

    private ProbeClusterConfig CreateCluster(long now, long bitrate)
    {
        int id = nextClusterId++;
        int minBytes = (int)(bitrate * (MinProbeDurationMicroseconds / 1_000_000.0) / 8);
        int slot = 0;
        for (int i = 0; i < pending.Length; i++)
        {
            if (pending[i].Id == 0 || now - pending[i].IssuedMicroseconds > MaxWaitingTimeForProbingResult)
            {
                slot = i;
                break;
            }
        }

        pending[slot] = new PendingCluster { Id = id, MinProbes = MinProbePacketsSent, MinBytes = minBytes, IssuedMicroseconds = now };
        ClustersIssued++;
        return new ProbeClusterConfig
        {
            Id = id,
            TargetBitrate = bitrate,
            TargetDuration = TimeSpan.FromTicks(MinProbeDurationMicroseconds * (TimeSpan.TicksPerMillisecond / 1000)),
            MinPacketDelta = TimeSpan.FromTicks(MinProbeDeltaMicroseconds * (TimeSpan.TicksPerMillisecond / 1000)),
            MinPacketCount = MinProbePacketsSent,
            MinBytes = minBytes,
        };
    }
}
