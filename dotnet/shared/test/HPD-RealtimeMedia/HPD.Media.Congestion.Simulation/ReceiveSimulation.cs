#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Simulation;

/// <summary>A change of what a simulated server's sizes need, and what the path does, for a receive-side run.</summary>
public sealed record ReceiveScenario
{
    /// <summary>Gets the bottleneck towards the receiver, in bit/s.</summary>
    public required long Capacity { get; init; }

    /// <summary>Gets the changes of the capacity.</summary>
    public IReadOnlyList<CapacityStep> Steps { get; init; } = [];

    /// <summary>Gets the windows in which nothing moves and nothing is dropped.</summary>
    public IReadOnlyList<Pause> Pauses { get; init; } = [];

    /// <summary>Gets the windows in which the publisher sends nothing, probes included.</summary>
    public IReadOnlyList<Pause> Silences { get; init; } = [];

    /// <summary>Gets the windows in which the media packets are held and then released together, as a jitter spike does.</summary>
    public IReadOnlyList<Pause> Spikes { get; init; } = [];

    /// <summary>Gets the longest a packet waits in the bottleneck's queue before the queue drops.</summary>
    public TimeSpan QueueLimit { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the one-way propagation delay.</summary>
    public TimeSpan OneWayDelay { get; init; } = TimeSpan.FromMilliseconds(25);

    /// <summary>Gets the most extra delay of a packet; packets keep their order unless <see cref="Reorder"/> is set.</summary>
    public TimeSpan Jitter { get; init; } = TimeSpan.FromMilliseconds(3);

    /// <summary>Gets the share of packets swapped with their successor.</summary>
    public double Reorder { get; init; }

    /// <summary>Gets the share of packets lost at random; a lost media packet is asked for again and returns on the RTX stream.</summary>
    public double Loss { get; init; }

    /// <summary>Gets how fast the sender's clock runs, in parts per million.</summary>
    public double DriftPpm { get; init; }

    /// <summary>Gets the send time at the start, to place the 64 s wrap.</summary>
    public TimeSpan SendTimeOrigin { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the keyframe factor: every <see cref="KeyframeEvery"/> one frame is this many times as large; 1 for none.</summary>
    public double KeyframeFactor { get; init; } = 1;

    /// <summary>Gets how often a large frame comes.</summary>
    public TimeSpan KeyframeEvery { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets whether the server may stop the video when no size fits: HPD asks a LiveKit server for that where it takes video.</summary>
    public bool AllowPause { get; init; } = true;

    /// <summary>Gets the seed of the random choices.</summary>
    public int Seed { get; init; } = 1;
}

/// <summary>What a run looked like at one moment.</summary>
public readonly record struct ReceiveSample(TimeSpan At, long? Estimate, long Sent, int Size, TimeSpan QueueDelay, bool Limited, bool Probing);

/// <summary>One REMB that left the receiver.</summary>
public readonly record struct SentRemb(TimeSpan At, long Value);

/// <summary>
/// A <see cref="LiveKitServerModel"/> sending one video to a receiver that estimates what it can take, over a bottleneck.
/// </summary>
public sealed class ReceiveSimulation
{
    private const int Payload = 1200;
    private const long FrameUs = 33_333;
    private readonly ReceiveScenario scenario;
    private readonly Link link;
    private readonly Random random;
    private readonly ReceiveSideEstimator estimator = new();
    private readonly RembPolicy policy = new();
    private readonly PriorityQueue<Action, (long Time, long Order)> events = new();
    private long order;
    private long now;
    private long lastArrival;

    private readonly LiveKitServerModel server;
    private double probeCredit;
    private double frameCarry;

    /// <summary>Creates a run.</summary>
    public ReceiveSimulation(ReceiveScenario scenario)
    {
        this.scenario = scenario;
        random = new Random(scenario.Seed);
        link = new Link(scenario.Capacity, scenario.Steps, scenario.QueueLimit, queueLimitFollowsCapacity: true, scenario.Pauses);
        server = new LiveKitServerModel(2 * scenario.OneWayDelay, scenario.AllowPause);
    }

    /// <summary>Gets a sample every 100 ms.</summary>
    public List<ReceiveSample> Samples { get; } = [];

    /// <summary>Gets every REMB sent.</summary>
    public List<SentRemb> Rembs { get; } = [];

    /// <summary>Gets the changes of the size the server sends: -1 is paused, 0 the smallest, 2 the largest.</summary>
    public List<(TimeSpan At, int Size)> SizeChanges => server.SizeChanges;

    /// <summary>Gets the server.</summary>
    public LiveKitServerModel Server => server;

    /// <summary>Gets the receiver's estimator.</summary>
    public ReceiveSideEstimator Estimator => estimator;

    /// <summary>Gets the receiver's policy.</summary>
    public RembPolicy Policy => policy;

    private TimeSpan At => TimeSpan.FromTicks(now * 10);

    /// <summary>Runs the server, the path and the receiver for a time of the simulation's clock.</summary>
    public void Run(TimeSpan duration)
    {
        long end = duration.Ticks / 10;
        Every(0, FrameUs, Frame);
        Every(0, 5_000, ProbeTick);
        Every(1_000, 100_000, () => server.Tick(now));
        Every(1_500, 20_000, Report);
        Every(100_000, 100_000, Sample);
        while (events.TryDequeue(out Action? action, out (long Time, long Order) key) && key.Time <= end)
        {
            now = key.Time;
            action();
        }
    }

    private void Every(long first, long period, Action action)
    {
        void Tick()
        {
            action();
            Schedule(now + period, Tick);
        }

        Schedule(first, Tick);
    }

    private void Schedule(long time, Action action) => events.Enqueue(action, (time, order++));

    private bool Silent() => scenario.Silences.Any(pause => now >= pause.Start.Ticks / 10 && now < pause.End.Ticks / 10);

    // The publisher's frames of the size the server forwards, paced over a few milliseconds each.
    private void Frame()
    {
        long rate = server.MediaBitrate;
        if (rate == 0 || Silent())
        {
            return;
        }

        double bytes = (rate / 8.0 * FrameUs / 1_000_000.0) + frameCarry;
        long every = scenario.KeyframeEvery.Ticks / 10;
        if (scenario.KeyframeFactor > 1 && now % every < FrameUs && now >= every)
        {
            bytes *= scenario.KeyframeFactor;
        }

        int whole = (int)bytes;
        frameCarry = bytes - whole;
        int packets = (whole + Payload - 1) / Payload;
        for (int i = 0; i < packets; i++)
        {
            int length = Math.Min(Payload, whole - (i * Payload));
            Schedule(now + (i * 2_000L), () => Send(Math.Max(length, 100), probe: false, resend: false));
        }
    }

    private void ProbeTick()
    {
        long rate = server.ProbeBitrate(now);
        if (Silent() || rate == 0)
        {
            probeCredit = 0;
            return;
        }

        // Retransmissions of recent media while a size is sent, padding while the video is stopped (Z0, "Probes").
        int length = server.Size < 0 ? 250 : Payload;
        probeCredit += rate / 8.0 * 0.005;
        while (probeCredit >= length)
        {
            probeCredit -= length;
            Send(length, probe: true, resend: false);
        }
    }

    private void Send(int length, bool probe, bool resend)
    {
        long sentAt = now;
        server.Sent(now);
        double sender = (sentAt * (1 + (scenario.DriftPpm / 1e6))) + (scenario.SendTimeOrigin.Ticks / 10.0);
        uint sendTime = (uint)((long)(sender / 1e6 * (1 << 18)) & 0xFF_FFFF);
        int wire = length + 40;
        if (!link.TryEnqueue(now, wire, out long departure) || random.NextDouble() < scenario.Loss)
        {
            if (!probe && !resend)
            {
                // The receiver sees the gap and asks: the packet returns about a round trip later, on the RTX stream.
                Schedule(now + (2 * (scenario.OneWayDelay.Ticks / 10)) + 40_000, () => Send(length, probe: false, resend: true));
            }

            return;
        }

        long arrival = departure + (scenario.OneWayDelay.Ticks / 10) + (long)(random.NextDouble() * (scenario.Jitter.Ticks / 10));
        foreach (Pause spike in scenario.Spikes)
        {
            if (arrival >= spike.Start.Ticks / 10 && arrival < spike.End.Ticks / 10)
            {
                arrival = spike.End.Ticks / 10;
            }
        }

        arrival = Math.Max(arrival, lastArrival + 1);
        if (random.NextDouble() < scenario.Reorder)
        {
            arrival += 4_000;
        }
        else
        {
            lastArrival = arrival;
        }

        Schedule(arrival, () => Arrive(sendTime, wire, probe, media: !probe && !resend));
    }

    private void Arrive(uint sendTime, int wire, bool probe, bool media)
    {
        estimator.OnPacket(sendTime, now, wire, probe);
        if (media)
        {
            policy.OnMedia(now);
        }

        Report();
    }

    private void Report()
    {
        if (!policy.Update(estimator, now))
        {
            return;
        }

        long value = policy.Value;
        policy.Sent(now);
        Rembs.Add(new SentRemb(At, value));
        long arrival = now + (scenario.OneWayDelay.Ticks / 10) + (long)(random.NextDouble() * (scenario.Jitter.Ticks / 10));
        Schedule(arrival, () => server.OnRemb(value, now));
    }

    private void Sample() => Samples.Add(new ReceiveSample(
        At, estimator.Estimate, policy.Value, server.Size, link.QueueDelay(now), policy.IsLimited, server.ProbeBitrate(now) > 0));
}
