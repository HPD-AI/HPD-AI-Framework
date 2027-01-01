#nullable enable

using HPD.Media.Congestion;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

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

    /// <summary>No congestion feedback. Without <see cref="SimulationOptions.Repair"/> this is what V-S1 negotiated, and audio packets are byte for byte V-S1's.</summary>
    None,
}

/// <summary>
/// The video stream carried by real <c>VideoPipeline</c>s instead of the synthetic source: the sender encodes what <see cref="Source"/> writes,
/// the receiver decodes into <see cref="Sink"/>. Both are stepped on the simulation's clock, on the thread that runs it, so encoding and decoding
/// take no simulated time. The simulation knows no codec: it takes <see cref="Codecs"/>.
/// </summary>
/// <remarks>
/// The video stream is negotiated as a peer would (<c>RtpVideoMediaMap</c>): <c>nack pli</c> always; <c>nack</c> and RTX when
/// <see cref="SimulationOptions.Repair"/> is set; transport-cc when <see cref="SimulationOptions.Feedback"/> says so. The pipeline sets the
/// sender's allocation itself, so the synthetic source's rates and frame dropping are not read.
/// </remarks>
public sealed record SimulatedVideoPipelines
{
    /// <summary>Gets the codec factory of both ends. The caller keeps it and disposes it after the simulation.</summary>
    public required IVideoCodecFactory Codecs { get; init; }

    /// <summary>Gets the codec's name, for example <c>video/VP8</c>.</summary>
    public string MimeType { get; init; } = "video/VP8";

    /// <summary>Gets the codec's fmtp line, or null.</summary>
    public string? FmtpLine { get; init; }

    /// <summary>
    /// Gets the source: called at every frame time with the sending pipeline's input and the frame's index at 30 frames per second. It stamps
    /// the capture time, and writes nothing when the source is still.
    /// </summary>
    public required Action<IVideoSink, int> Source { get; init; }

    /// <summary>
    /// Gets where the receiving pipeline delivers, on the simulation's thread. An exception it throws is caught by the pipeline, so a test
    /// records and asserts afterwards.
    /// </summary>
    public required IOwnedVideoFrameSink Sink { get; init; }

    /// <summary>
    /// Gets where larger sizes are delivered, the next larger one first; empty for one size. With n of them the video sender has n + 1
    /// encodings, the smallest first, each received by a transport receiver and a receiving pipeline of its own that are told apart by
    /// SSRC (no MID is negotiated then). <see cref="Sink"/> is the smallest size's.
    /// </summary>
    public IReadOnlyList<IOwnedVideoFrameSink> LargerSizeSinks { get; init; } = [];

    /// <summary>Gets a value indicating whether the sending pipeline keeps each size from going quiet (<c>VideoPipelineOptions.KeepSizesAlive</c>).</summary>
    public bool KeepSizesAlive { get; init; }
}

/// <summary>A change of the bottleneck capacity at a time.</summary>
/// <param name="At">When the capacity changes.</param>
/// <param name="BitsPerSecond">The new capacity.</param>
public readonly record struct CapacityStep(TimeSpan At, long BitsPerSecond);

/// <summary>A window of time during which packets are dropped on the reverse path.</summary>
/// <param name="Start">The start.</param>
/// <param name="End">The end.</param>
public readonly record struct Blackout(TimeSpan Start, TimeSpan End);

/// <summary>A window of time during which nothing moves and nothing is dropped.</summary>
/// <param name="Start">The start.</param>
/// <param name="End">The end.</param>
public readonly record struct Pause(TimeSpan Start, TimeSpan End);

/// <summary>
/// Configures a <see cref="CongestionSimulation"/>: the path, the endpoints and the scenario. The receiving transport reports congestion feedback at its
/// own intervals (50-100 ms) and receiver reports at the RTCP interval of RFC 3550; neither is an option.
/// </summary>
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

    /// <summary>Gets a value indicating whether the queue holds <see cref="QueueLimit"/> at whatever the capacity is, not the bytes that are that long at the start.</summary>
    public bool QueueLimitFollowsCapacity { get; init; }

    /// <summary>Gets the windows in which the bottleneck serves nothing, as a Wi-Fi link that roams: its queue fills, then drains at the capacity.</summary>
    public IReadOnlyList<Pause> LinkPauses { get; init; } = [];

    /// <summary>Gets the windows in which the receiver reads nothing, as a machine that is held up: it then reads what waited all at once.</summary>
    public IReadOnlyList<Pause> ReceiverPauses { get; init; } = [];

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

    /// <summary>Gets a value indicating whether the sender sends a video stream: the synthetic 30 fps one, or that of <see cref="VideoPipelines"/>.</summary>
    public bool Video { get; init; } = true;

    /// <summary>Gets the real pipelines that carry the video stream, or null for the synthetic source. <see cref="Video"/> must be true.</summary>
    public SimulatedVideoPipelines? VideoPipelines { get; init; }

    /// <summary>Gets the video minimum in bit/s.</summary>
    public long VideoMinBitrate { get; init; } = 150_000;

    /// <summary>Gets the video maximum in bit/s.</summary>
    public long VideoMaxBitrate { get; init; } = 8_000_000;

    /// <summary>
    /// Gets a fixed video rate in bit/s that ignores the controller and the allocator, or zero. The breaker scenarios use it to
    /// exercise the RFC 8083 breaker with a sender whose rate control fails.
    /// </summary>
    public long OpenLoopVideoBitrate { get; init; }

    /// <summary>
    /// Gets a rate in bit/s that replaces the controller's decision (the transport's fixed-rate test mode), or null for the controller's own. The breaker
    /// scenarios use it with <see cref="ClosedLoop"/> false to exercise the RFC 8083 breaker with a sender whose rate control fails: the pacer then lets
    /// through whatever the open-loop sources send, up to this rate.
    /// </summary>
    public long? FixedSendRate { get; init; }

    /// <summary>Gets a value indicating whether the sender follows the controller's target (closed loop). False sends audio and video at their maximum.</summary>
    public bool ClosedLoop { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the receiver asks for lost packets to be sent again (NACK, with RTX for the video stream). False by default: the
    /// congestion rows of design section 12.2 measure the controller, which the retransmissions of a collapsing path would add their own load to
    /// (<c>SimulationScenarioTests.Drop_WithRepairOn</c> records by how much); the repair rows run with real NACK and RTX in the transport's own simulation.
    /// </summary>
    public bool Repair { get; init; }

    /// <summary>
    /// Gets a value indicating whether the sender's RTCP bypasses the bottleneck's queue (still delayed by the propagation delay, and never dropped), as when
    /// control traffic is prioritized. False by default: RTCP shares the drop-tail queue with the media. On a path whose capacity is below the audio alone
    /// (the extreme-congestion rows), shared RTCP is starved, no sender report reaches the receiver, and the sender never measures a round trip.
    /// </summary>
    public bool RtcpBypassesQueue { get; init; }

    /// <summary>Gets a value indicating whether the simulation keeps every datagram the sender sends, with the time it was sent (<see cref="CongestionSimulation.SentDatagrams"/>).</summary>
    public bool CaptureSent { get; init; }

    /// <summary>
    /// Gets the pacer delay above which the synthetic video source drops the frame it would send, as a video encoder does on <c>RtpSender.QueuedDuration</c>
    /// (design section 5.2), or null for a source that sends every frame at the allocated rate.
    /// </summary>
    public TimeSpan? DropFramesAbove { get; init; }

    /// <summary>Gets how long the video sender keeps packets for resending, or null for the transport's default.</summary>
    public TimeSpan? VideoResendAge { get; init; }

    /// <summary>Gets the sender's pacer queue-time limit (<see cref="RtpPacerOptions.MaxQueueTime"/>), or null for the default of 2 s.</summary>
    public TimeSpan? PacerMaxQueueTime { get; init; }

    /// <summary>Gets how congestion feedback reaches the sender.</summary>
    public SimulatedFeedback Feedback { get; init; } = SimulatedFeedback.TransportCc;

    /// <summary>Gets a value indicating whether the audio negotiates the feedback too. LiveKit's server takes it for video only.</summary>
    public bool AudioFeedback { get; init; } = true;

    /// <summary>Gets the windows in which congestion feedback is lost (RR still arrives).</summary>
    public IReadOnlyList<Blackout> FeedbackBlackouts { get; init; } = [];

    /// <summary>Gets the windows in which every RTCP packet is lost: feedback and receiver reports.</summary>
    public IReadOnlyList<Blackout> RtcpBlackouts { get; init; } = [];

    /// <summary>Gets the circuit breaker's arming.</summary>
    public CircuitBreakerArming Arming { get; init; } = CircuitBreakerArming.FirstMediaPacket;

    /// <summary>Gets a value indicating whether the circuit breaker of the sending transport is on.</summary>
    public bool CircuitBreaker { get; init; } = true;

    /// <summary>Gets the meter factory of both transports, so a test reads the instruments the run recorded, or null for the process-wide meter.</summary>
    public System.Diagnostics.Metrics.IMeterFactory? MeterFactory { get; init; }

    /// <summary>Gets the logger factory of both transports, so a test reads what the run logged, or null for no logging.</summary>
    public Microsoft.Extensions.Logging.ILoggerFactory? LoggerFactory { get; init; }

}
