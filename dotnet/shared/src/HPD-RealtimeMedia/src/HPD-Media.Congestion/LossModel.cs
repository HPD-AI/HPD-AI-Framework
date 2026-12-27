#nullable enable

namespace HPD.Media.Congestion;

/// <summary>Where the loss model stands (design section 4.3, "The loss model").</summary>
internal enum LossModelState : byte
{
    /// <summary>Loss does not limit the estimate: the delay-based estimate does.</summary>
    DelayBased = 0,

    /// <summary>Loss limits the estimate and holds it below the delay-based estimate.</summary>
    Decreasing = 1,

    /// <summary>Loss limits the estimate and it is rising again: padding sends at the target, so that the higher rate is really tried.</summary>
    IncreasingWithPadding = 2,
}

/// <summary>One packet of a congestion-feedback report, as the loss model takes it.</summary>
internal struct LossPacket
{
    /// <summary>When the packet was sent, in microseconds.</summary>
    public long SendMicroseconds;

    /// <summary>Its size in bytes.</summary>
    public int Size;

    /// <summary>Whether the report says it did not arrive.</summary>
    public bool Lost;

    /// <summary>
    /// Zero for a packet reported for the first time. For one reported lost before and received now, the value
    /// <see cref="LossModel.OpenObservation"/> had when the loss was given to the model.
    /// </summary>
    public int LossObservation;
}

/// <summary>
/// The loss model of design section 4.3. The path has an inherent loss, which does not depend on the rate, and a loss-limited bandwidth,
/// above which it drops the excess; the pair under which the observed losses are likeliest is the estimate. It is a deterministic state
/// machine over the packets of the feedback reports: its times are send times, it reads no clock and it allocates nothing after construction.
/// </summary>
internal sealed class LossModel
{
    private const long ObservationDuration = 250_000;
    private const int ObservationCount = 15;
    private const int ReadyObservations = 3;
    private const double TemporalWeight = 0.9;

    private const double InitialInherentLoss = 0.01;
    private const double MinInherentLoss = 0.001;
    private const double InherentLossBoundOffset = 0.05;
    private const double InherentLossBoundBalance = 100_000; // bit/s
    private const double MinLossProbability = 1e-6;
    private const double NewtonStep = 0.75;

    private const double IncreaseFactor = 1.02;
    private const double DecreaseFactor = 0.95;
    private const int MaxCandidates = 5;

    private const double UpperBoundLossOffset = 0.05;
    private const double UpperBoundBalance = 100_000; // bit/s

    private const double BandwidthBias = 0.0002;
    private const double LogBandwidthBias = 0.02;
    private const double BiasLossThreshold = 0.2;
    private const double BiasLossSoftness = 0.002;

    private const long IncreaseWindow = 300_000;
    private const double IncreaseWindowFactor = 1.3;
    private const long MinIncreaseWindowLimit = 5_000;
    private const double RampUpFactor = 1.5;
    private const double RampUpFactorNearHold = 1.2;
    private const double NearHoldFactor = 1.3;

    private const long InitialHoldDuration = 300_000;
    private const long MaxHoldDuration = 60_000_000;
    private const long HoldDurationFactor = 2;
    private const long PaddingDuration = 2_000_000;

    private const long None = long.MinValue / 2;

    private readonly Observation[] observations = new Observation[ObservationCount];
    private readonly double[] weights = new double[ObservationCount];
    private readonly double[] rates = new double[ObservationCount];

    private long minBitrate = AimdRateControl.CongestionControllerMinBitrate;
    private long maxBitrate = 1_000_000_000;

    private int observationHead;
    private int observationCount;
    private long openBytes;
    private long openLostBytes;
    private long newestSend;
    private long lastObservationEnd;

    private long bandwidth;
    private double inherentLoss;
    private LossModelState state;
    private long result;
    private long delayBasedEstimate;
    private long increaseWindowStart;
    private long increaseWindowLimit;
    private long holdEnd;
    private long holdDuration;
    private long holdRate;
    private long paddingStart;
    private long paddingRate;

    public LossModel()
    {
        double weight = 1;
        for (int i = 0; i < ObservationCount; i++)
        {
            weights[i] = weight;
            weight *= TemporalWeight;
        }

        Reset();
    }

    private struct Observation
    {
        public long Bytes;
        public long LostBytes;
        public double SendingRate;
    }

    /// <summary>Gets a value indicating whether enough observations exist for the estimate to be used.</summary>
    public bool IsReady => observationCount >= ReadyObservations;

    /// <summary>Gets the state. <see cref="LossModelState.DelayBased"/> until <see cref="IsReady"/>.</summary>
    public LossModelState State => IsReady ? state : LossModelState.DelayBased;

    /// <summary>Gets the estimate in bit/s. The delay-based estimate last given until <see cref="IsReady"/>.</summary>
    public long Result => IsReady ? result : delayBasedEstimate;

    /// <summary>
    /// Gets the number of the observation that is collecting packets, from 1. It is never reused, also not after <see cref="Reset"/>,
    /// so a loss remembered from before cannot be taken back from a later observation.
    /// </summary>
    public int OpenObservation { get; private set; }

    /// <summary>Sets the configured limits in bit/s.</summary>
    public void SetMinMax(long min, long max)
    {
        minBitrate = min;
        maxBitrate = max;
    }

    public void Reset()
    {
        observationHead = 0;
        observationCount = 0;
        openBytes = 0;
        openLostBytes = 0;
        newestSend = None;
        lastObservationEnd = None;
        OpenObservation++;
        bandwidth = 0;
        inherentLoss = InitialInherentLoss;
        delayBasedEstimate = 0;
        result = 0;
        increaseWindowStart = None;
        increaseWindowLimit = long.MaxValue;
        ResetToDelayBased();
    }

    /// <summary>
    /// Takes the packets of one feedback report. When they close an observation (the newest send time is 250 ms or more after that of
    /// the last one), the estimate takes one step.
    /// </summary>
    /// <param name="packets">The packets, in any order.</param>
    /// <param name="delayBased">The delay-based estimate in bit/s.</param>
    /// <param name="acknowledged">The acknowledged rate in bit/s, or zero before it is known.</param>
    /// <param name="inAlr">Whether the sender is application limited.</param>
    /// <returns>Whether a step was taken.</returns>
    public bool Update(ReadOnlySpan<LossPacket> packets, long delayBased, long acknowledged, bool inAlr)
    {
        delayBasedEstimate = delayBased;
        long oldest = long.MaxValue;
        foreach (ref readonly LossPacket packet in packets)
        {
            if (packet.LossObservation != 0)
            {
                // Counted already, when it was lost. Only the observation that still holds that loss can give it back.
                if (!packet.Lost && packet.LossObservation == OpenObservation)
                {
                    openLostBytes -= packet.Size;
                }

                continue;
            }

            openBytes += packet.Size;
            if (packet.Lost)
            {
                openLostBytes += packet.Size;
            }

            oldest = Math.Min(oldest, packet.SendMicroseconds);
            newestSend = Math.Max(newestSend, packet.SendMicroseconds);
        }

        if (lastObservationEnd == None)
        {
            if (oldest == long.MaxValue)
            {
                return false;
            }

            lastObservationEnd = oldest;
        }

        long duration = newestSend - lastObservationEnd;
        if (duration < ObservationDuration)
        {
            return false;
        }

        bool first = observationCount == 0;
        Push(new Observation { Bytes = openBytes, LostBytes = openLostBytes, SendingRate = openBytes * 8 * 1_000_000.0 / duration });
        openBytes = 0;
        openLostBytes = 0;
        lastObservationEnd = newestSend;
        OpenObservation++;
        if (first)
        {
            bandwidth = delayBased;
        }

        Step(delayBased, acknowledged, inAlr);
        return true;
    }

    private void Step(long delayBased, long acknowledged, bool inAlr)
    {
        double loss = AverageLoss();
        long upperBound = loss > UpperBoundLossOffset ? (long)(UpperBoundBalance / (loss - UpperBoundLossOffset)) : maxBitrate;
        long lowerBound = Math.Max(acknowledged, minBitrate);
        bool lossLimited = state != LossModelState.DelayBased;

        // The candidates and the likeliest of them.
        Span<long> candidates = stackalloc long[MaxCandidates];
        int count = 0;
        candidates[count++] = Scale(bandwidth, IncreaseFactor);
        candidates[count++] = bandwidth;
        candidates[count++] = Scale(bandwidth, DecreaseFactor);
        if (acknowledged > 0 && (!inAlr || newestSend - paddingStart <= PaddingDuration))
        {
            candidates[count++] = acknowledged;
        }

        if (delayBased > bandwidth)
        {
            candidates[count++] = delayBased;
        }

        long cap = Math.Max(bandwidth, lossLimited ? increaseWindowLimit : maxBitrate);
        long best = 0;
        double bestLoss = inherentLoss;
        double bestObjective = double.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            long candidate = Math.Max(Math.Min(candidates[i], cap), 1);
            double candidateLoss = Feasible(NewtonStepOf(Feasible(inherentLoss, candidate), candidate), candidate);
            double objective = Objective(candidateLoss, candidate, loss);
            if (Wins(objective, candidate, bestObjective, best))
            {
                best = candidate;
                bestLoss = candidateLoss;
                bestObjective = objective;
            }
        }

        // The increase is slowed.
        if (loss > bestLoss && best > bandwidth)
        {
            best = bandwidth;
        }

        if (lossLimited)
        {
            if (newestSend - increaseWindowStart < IncreaseWindow)
            {
                best = Math.Min(best, increaseWindowLimit);
            }

            bool rises = best > bandwidth || state == LossModelState.IncreasingWithPadding && best == bandwidth;
            if (rises && acknowledged > 0)
            {
                double factor = acknowledged < NearHoldFactor * holdRate ? RampUpFactorNearHold : RampUpFactor;
                best = Math.Max(bandwidth, Math.Min(best, Scale(acknowledged, factor)));
                if (state == LossModelState.Decreasing && best == bandwidth)
                {
                    best = bandwidth + 1;
                }
            }
        }

        // The result.
        long bounded = Math.Max(lowerBound, Math.Min(best, Math.Min(upperBound, delayBased)));
        if (bounded < best)
        {
            bandwidth = bounded;
            inherentLoss = 0;
        }
        else
        {
            bandwidth = Math.Max(best, lowerBound);
            inherentLoss = bestLoss;
        }

        // The state.
        if (state == LossModelState.Decreasing && newestSend < holdEnd && bounded < delayBased)
        {
            holdRate = Math.Max(lowerBound, holdRate);
            result = Math.Min(holdRate, bounded);
            return;
        }

        bool below = bounded < delayBased && bounded < maxBitrate;
        bool increasing = bounded > result || state == LossModelState.IncreasingWithPadding && bounded == result;
        bool mayPad = state != LossModelState.IncreasingWithPadding || newestSend - paddingStart < PaddingDuration || bounded > paddingRate;
        if (lossLimited && increasing && below && mayPad)
        {
            if (bounded > paddingRate)
            {
                paddingStart = newestSend;
                paddingRate = bounded;
            }

            state = LossModelState.IncreasingWithPadding;
        }
        else if (below)
        {
            if (state != LossModelState.Decreasing)
            {
                holdEnd = newestSend + holdDuration;
                holdDuration = Math.Min(holdDuration * HoldDurationFactor, MaxHoldDuration);
                holdRate = bounded;
            }

            state = LossModelState.Decreasing;
            paddingStart = None;
            paddingRate = 0;
        }
        else
        {
            ResetToDelayBased();
        }

        result = bounded;
        if (state != LossModelState.DelayBased && (increaseWindowStart == None || newestSend - increaseWindowStart > IncreaseWindow))
        {
            increaseWindowStart = newestSend;
            increaseWindowLimit = Math.Max(MinIncreaseWindowLimit, Scale(bandwidth, IncreaseWindowFactor));
        }
    }

    /// <summary>Whether a candidate beats the best so far: the higher objective, and at a tie the higher bandwidth.</summary>
    internal static bool Wins(double objective, long bandwidth, double bestObjective, long bestBandwidth) =>
        objective > bestObjective || objective == bestObjective && bandwidth > bestBandwidth;

    private void ResetToDelayBased()
    {
        state = LossModelState.DelayBased;
        holdEnd = None;
        holdDuration = InitialHoldDuration;
        holdRate = long.MaxValue;
        paddingStart = None;
        paddingRate = 0;
    }

    private void Push(in Observation observation)
    {
        observationHead = (observationHead + 1) % ObservationCount;
        observations[observationHead] = observation;
        observationCount = Math.Min(observationCount + 1, ObservationCount);
    }

    /// <summary>The observation <paramref name="back"/> steps before the newest.</summary>
    private ref readonly Observation Back(int back) => ref observations[(observationHead - back + ObservationCount) % ObservationCount];

    // The weighted share of bytes lost, without the worst and the best observation, so that one spike does not decide.
    private double AverageLoss()
    {
        double bytes = 0;
        double lost = 0;
        int highest = -1;
        int lowest = -1;
        double highestRatio = double.NegativeInfinity;
        double lowestRatio = double.PositiveInfinity;

        // Oldest first: of equals, the oldest is the one left out.
        for (int back = observationCount - 1; back >= 0; back--)
        {
            ref readonly Observation observation = ref Back(back);
            bytes += weights[back] * observation.Bytes;
            lost += weights[back] * observation.LostBytes;
            double ratio = (double)observation.LostBytes / observation.Bytes;
            if (ratio > highestRatio)
            {
                highestRatio = ratio;
                highest = back;
            }
        }

        if (observationCount > ReadyObservations)
        {
            for (int back = observationCount - 1; back >= 0; back--)
            {
                ref readonly Observation observation = ref Back(back);
                double ratio = (double)observation.LostBytes / observation.Bytes;
                if (back != highest && ratio < lowestRatio)
                {
                    lowestRatio = ratio;
                    lowest = back;
                }
            }

            // A burst of the sender's own (its rate at least twice the median) stays in: the loss may be its doing.
            if (2 * MedianSendingRate() > Back(highest).SendingRate)
            {
                double keptBytes = bytes - (weights[highest] * Back(highest).Bytes) - (weights[lowest] * Back(lowest).Bytes);
                if (keptBytes > 0)
                {
                    lost -= (weights[highest] * Back(highest).LostBytes) + (weights[lowest] * Back(lowest).LostBytes);
                    bytes = keptBytes;
                }
            }
        }

        return Math.Max(lost, 0) / bytes;
    }

    private double MedianSendingRate()
    {
        for (int back = 0; back < observationCount; back++)
        {
            rates[back] = Back(back).SendingRate;
        }

        Span<double> sorted = rates.AsSpan(0, observationCount);
        sorted.Sort();
        int middle = observationCount / 2;
        return observationCount % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static double LossProbability(double loss, long limit, double sendingRate)
    {
        double probability = loss;
        if (sendingRate > limit)
        {
            probability += (1 - loss) * (sendingRate - limit) / sendingRate;
        }

        return Math.Clamp(probability, MinLossProbability, 1 - MinLossProbability);
    }

    // The lower limit first, then the upper.
    private static double Feasible(double loss, long limit) =>
        Math.Min(Math.Max(loss, MinInherentLoss), Math.Min(1, InherentLossBoundOffset + (InherentLossBoundBalance / limit)));

    // One Newton step on the weighted log-likelihood; the derivatives are those of each observation's loss probability. Bytes are in kB.
    private double NewtonStepOf(double loss, long limit)
    {
        double first = 0;
        double second = 0;
        for (int back = 0; back < observationCount; back++)
        {
            ref readonly Observation observation = ref Back(back);
            double probability = LossProbability(loss, limit, observation.SendingRate);
            double lost = observation.LostBytes / 1000.0;
            double received = (observation.Bytes - observation.LostBytes) / 1000.0;
            first += weights[back] * ((lost / probability) - (received / (1 - probability)));
            second -= weights[back] * ((lost / (probability * probability)) + (received / ((1 - probability) * (1 - probability))));
        }

        return loss - (NewtonStep * first / second);
    }

    private double Objective(double loss, long limit, double averageLoss)
    {
        double closeness = (BiasLossThreshold - averageLoss) / (BiasLossSoftness + Math.Abs(BiasLossThreshold - averageLoss));
        double kilobits = limit / 1000.0;
        double bias = (BandwidthBias * closeness * kilobits) + (LogBandwidthBias * closeness * Math.Log(1 + kilobits));
        double objective = 0;
        for (int back = 0; back < observationCount; back++)
        {
            ref readonly Observation observation = ref Back(back);
            double probability = LossProbability(loss, limit, observation.SendingRate);
            double lost = observation.LostBytes / 1000.0;
            double received = (observation.Bytes - observation.LostBytes) / 1000.0;
            objective += weights[back] * ((lost * Math.Log(probability)) + (received * Math.Log(1 - probability)));
            objective += weights[back] * (observation.Bytes / 1000.0) * bias;
        }

        return objective;
    }

    private static long Scale(long rate, double factor) => (long)Math.Round(rate * factor);
}
