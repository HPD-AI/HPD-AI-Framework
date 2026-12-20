#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Simulation;

/// <summary>The audio codec the simulated sender uses.</summary>
public enum SimulatedAudio
{
    /// <summary>Opus at 6-32 kbit/s, 20 ms frames, minimum enforced.</summary>
    Opus,

    /// <summary>G.711, 64 kbit/s fixed, 20 ms frames: no rate reduction is possible.</summary>
    G711,

    /// <summary>No audio sender.</summary>
    None,
}

/// <summary>How the simulated receiver reports congestion feedback.</summary>
public enum SimulatedFeedback
{
    /// <summary>Transport-cc: packets named by transport sequence.</summary>
    TransportCc,

    /// <summary>RFC 8888: packets named by SSRC and RTP sequence.</summary>
    CongestionControlFeedback,
}

/// <summary>A change of the bottleneck capacity at a time.</summary>
/// <param name="At">When the capacity changes.</param>
/// <param name="BitsPerSecond">The new capacity.</param>
public readonly record struct CapacityStep(TimeSpan At, long BitsPerSecond);

/// <summary>A window of time during which packets are dropped on the reverse path.</summary>
/// <param name="Start">The start.</param>
/// <param name="End">The end.</param>
public readonly record struct Blackout(TimeSpan Start, TimeSpan End);

/// <summary>Configures a <see cref="CongestionSimulation"/>: the path, the endpoints and the scenario.</summary>
public sealed record SimulationOptions
{
    /// <summary>Gets the seed of every random choice. The same seed gives the same run.</summary>
    public int Seed { get; init; } = 1;

    /// <summary>Gets the bottleneck capacity in bit/s at the start.</summary>
    public long CapacityBitsPerSecond { get; init; } = 2_500_000;

    /// <summary>Gets the capacity steps, in time order.</summary>
    public IReadOnlyList<CapacityStep> CapacitySteps { get; init; } = [];

    /// <summary>Gets the drop-tail queue of the bottleneck, as the time it takes to drain at the starting capacity.</summary>
    public TimeSpan QueueLimit { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets the one-way propagation delay, forward and reverse each. 25 ms gives a 50 ms round trip.</summary>
    public TimeSpan OneWayDelay { get; init; } = TimeSpan.FromMilliseconds(25);

    /// <summary>Gets the jitter: each packet's delay gains a uniform random time up to this (order is kept).</summary>
    public TimeSpan Jitter { get; init; } = TimeSpan.Zero;

    /// <summary>Gets the random loss probability of media packets, 0 to 1.</summary>
    public double RandomLoss { get; init; }

    /// <summary>Gets the probability of entering the bad state of the Gilbert-Elliott loss model, per packet; zero disables the model.</summary>
    public double GoodToBad { get; init; }

    /// <summary>Gets the probability of leaving the bad state, per packet. A mean burst of 5 is 0.2.</summary>
    public double BadToGood { get; init; } = 0.2;

    /// <summary>Gets the loss probability in the bad state.</summary>
    public double BadStateLoss { get; init; } = 1.0;

    /// <summary>Gets a value indicating whether a competing greedy AIMD flow shares the bottleneck.</summary>
    public bool CompetingFlow { get; init; }

    /// <summary>Gets the audio the sender sends.</summary>
    public SimulatedAudio Audio { get; init; } = SimulatedAudio.Opus;

    /// <summary>Gets a value indicating whether the sender sends the synthetic 30 fps stream.</summary>
    public bool Video { get; init; } = true;

    /// <summary>Gets the video minimum in bit/s.</summary>
    public long VideoMinBitrate { get; init; } = 150_000;

    /// <summary>Gets the video maximum in bit/s.</summary>
    public long VideoMaxBitrate { get; init; } = 8_000_000;

    /// <summary>
    /// Gets a fixed video rate in bit/s that ignores the controller and the allocator, or zero. The breaker scenarios use it to
    /// exercise the RFC 8083 breaker with a sender whose rate control fails.
    /// </summary>
    public long OpenLoopVideoBitrate { get; init; }

    /// <summary>Gets a value indicating whether the sender follows the controller's target (closed loop). False sends audio and video at their maximum.</summary>
    public bool ClosedLoop { get; init; } = true;

    /// <summary>Gets how congestion feedback reaches the sender.</summary>
    public SimulatedFeedback Feedback { get; init; } = SimulatedFeedback.TransportCc;

    /// <summary>Gets the interval between feedback reports (50-100 ms).</summary>
    public TimeSpan FeedbackInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets the interval between receiver reports (RTCP RR).</summary>
    public TimeSpan ReportInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the windows in which congestion feedback is lost (RR still arrives).</summary>
    public IReadOnlyList<Blackout> FeedbackBlackouts { get; init; } = [];

    /// <summary>Gets the windows in which every RTCP packet is lost: feedback and receiver reports.</summary>
    public IReadOnlyList<Blackout> RtcpBlackouts { get; init; } = [];

    /// <summary>Gets the circuit breaker's arming.</summary>
    public CircuitBreakerArming Arming { get; init; } = CircuitBreakerArming.FirstMediaPacket;

    /// <summary>Gets a value indicating whether the circuit breaker is wired in.</summary>
    public bool CircuitBreaker { get; init; } = true;

    /// <summary>Gets a value indicating whether the controller's periodic ALR probing is on.</summary>
    public bool PeriodicAlrProbing { get; init; }
}
