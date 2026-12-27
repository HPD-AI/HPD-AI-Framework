#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Simulation;

/// <summary>The bottleneck: a drop-tail queue served at the capacity in force when a packet reaches the head.</summary>
internal sealed class Link
{
    private readonly CapacityStep[] steps;
    private readonly long initialCapacity;
    private readonly Pause[] pauses;
    private readonly TimeSpan limit;
    private readonly bool limitFollowsCapacity;
    private readonly Queue<(long Departure, int Size)> queue = new();
    private long queuedBytes;
    private long busyUntil;

    public Link(long capacity, IReadOnlyList<CapacityStep> capacitySteps, TimeSpan queueLimit, bool queueLimitFollowsCapacity, IReadOnlyList<Pause> linkPauses)
    {
        pauses = [.. linkPauses];
        initialCapacity = capacity;
        steps = [.. capacitySteps];
        limit = queueLimit;
        limitFollowsCapacity = queueLimitFollowsCapacity;
    }

    /// <summary>Gets the time the simulation started, in microseconds; capacity steps count from it.</summary>
    public long Origin { get; set; }

    public long CapacityAt(long nowUs)
    {
        long capacity = initialCapacity;
        foreach (CapacityStep step in steps)
        {
            if (nowUs - Origin >= step.At.Ticks / 10)
            {
                capacity = step.BitsPerSecond;
            }
        }

        return capacity;
    }

    public bool TryEnqueue(long nowUs, int size, out long departure)
    {
        while (queue.Count > 0 && queue.Peek().Departure <= nowUs)
        {
            queuedBytes -= queue.Dequeue().Size;
        }

        long limitBytes = (long)((limitFollowsCapacity ? CapacityAt(nowUs) : initialCapacity) / 8.0 * limit.TotalSeconds);
        if (queuedBytes + size > limitBytes)
        {
            departure = 0;
            return false;
        }

        long start = AfterPause(Math.Max(nowUs, busyUntil), Origin, pauses);
        long capacity = Math.Max(CapacityAt(start), 1);
        departure = start + size * 8_000_000L / capacity;
        busyUntil = departure;
        queue.Enqueue((departure, size));
        queuedBytes += size;
        return true;
    }

    /// <summary>Returns the time, or the end of the pause it falls in.</summary>
    public static long AfterPause(long timeUs, long origin, IReadOnlyList<Pause> pauses)
    {
        foreach (Pause pause in pauses)
        {
            if (timeUs - origin >= pause.Start.Ticks / 10 && timeUs - origin < pause.End.Ticks / 10)
            {
                return origin + (pause.End.Ticks / 10);
            }
        }

        return timeUs;
    }

    public TimeSpan QueueDelay(long nowUs)
    {
        while (queue.Count > 0 && queue.Peek().Departure <= nowUs)
        {
            queuedBytes -= queue.Dequeue().Size;
        }

        return TimeSpan.FromTicks(Math.Max(busyUntil - nowUs, 0) * 10);
    }
}

/// <summary>A greedy Reno-style flow that shares the bottleneck: slow start, then additive increase and halving on loss.</summary>
internal sealed class CompetingFlow
{
    private const int PacketSize = 1200;

    private readonly CongestionSimulation simulation;
    private double congestionWindow = 10;
    private double slowStartThreshold = 1000;
    private int inFlight;
    private long lastReduction = long.MinValue;
    private long forwardOrder;

    public CompetingFlow(CongestionSimulation simulation)
    {
        this.simulation = simulation;
    }

    public long DeliveredBytes { get; private set; }

    public void Start() => simulation.Schedule(simulation.Now, TrySend);

    private void TrySend()
    {
        while (inFlight < (int)congestionWindow)
        {
            long now = simulation.Now;
            inFlight++;
            if (!simulation.Bottleneck.TryEnqueue(now, PacketSize, out long departure))
            {
                // The sender learns of the loss about one round trip later.
                simulation.Schedule(now + 2 * simulation.OneWayDelayUs + 50_000, OnLoss);
                continue;
            }

            long arrival = Math.Max(departure + simulation.OneWayDelayUs, forwardOrder);
            forwardOrder = arrival;
            long ack = arrival + simulation.OneWayDelayUs;
            simulation.Schedule(arrival, () => DeliveredBytes += PacketSize);
            simulation.Schedule(ack, OnAck);
        }
    }

    private void OnAck()
    {
        inFlight--;
        congestionWindow += congestionWindow < slowStartThreshold ? 1.0 : 1.0 / congestionWindow;
        TrySend();
    }

    private void OnLoss()
    {
        inFlight--;
        long now = simulation.Now;
        if (lastReduction == long.MinValue || now - lastReduction > 4 * simulation.OneWayDelayUs)
        {
            slowStartThreshold = Math.Max(congestionWindow / 2, 2);
            congestionWindow = slowStartThreshold;
            lastReduction = now;
        }

        TrySend();
    }
}
