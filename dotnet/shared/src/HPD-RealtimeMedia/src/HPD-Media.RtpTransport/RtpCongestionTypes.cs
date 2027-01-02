#nullable enable

using System.Runtime.CompilerServices;
using HPD.Media.Congestion;

namespace HPD.Media.RtpTransport;

/// <summary>
/// Configures the circuit breaker of RFC 8083 that every transport runs (design section 4.5): it stops the transport's RTP when the peer's
/// RTCP stops, when the peer receives nothing, or when the loss reports say the sending rate is far beyond what a TCP flow would get.
/// </summary>
public sealed record RtpCircuitBreakerOptions
{
    /// <summary>
    /// Gets when the breaker starts to apply. <see cref="CircuitBreakerArming.FirstMediaPacket"/> by default, the rule for WebRTC and LiveKit (RFC 8834
    /// section 7.1 requires the breaker and RTCP is signaled). SIP sets <see cref="CircuitBreakerArming.FirstReport"/>: many SIP endpoints send no RTCP.
    /// </summary>
    public CircuitBreakerArming Arming { get; init; } = CircuitBreakerArming.FirstMediaPacket;

    /// <summary>Gets a value indicating whether the breaker is off: for tests of other behaviour that run long enough in fake time to trip it.</summary>
    internal bool DisabledForTesting { get; init; }

    internal void Validate()
    {
        if (!Enum.IsDefined(Arming))
        {
            throw new ArgumentOutOfRangeException("options.Congestion.CircuitBreaker.Arming", Arming, "The arming mode is not defined.");
        }
    }
}

/// <summary>Configures the congestion control of an <see cref="RtpTransport"/> (design section 3.11).</summary>
public sealed record RtpCongestionOptions
{
    /// <summary>
    /// Gets the rate the target starts at, in bit/s: 300 kbit/s, libwebrtc's default. It is no measurement of the path (see <see cref="RtpBandwidthEstimate.State"/>).
    /// It is a ceiling on the start, not what a transport reports: once senders are applied, the target is capped at twice the sum of their maximum bitrates
    /// (the allocation cap, design section 4.4), and the pacing rate is 2.5 times the target before feedback. One default audio sender (64 kbit/s maximum)
    /// therefore starts at a 128 kbit/s target and a 320 kbit/s pacing rate, not 300 kbit/s.
    /// </summary>
    public long StartBitrate { get; init; } = 300_000;

    /// <summary>Gets the lowest target, in bit/s: 5 kbit/s. The enforced minimums of the senders (audio) raise it.</summary>
    public long MinBitrate { get; init; } = 5_000;

    /// <summary>Gets the highest target in bit/s, or null for none: the senders' maximum allocations then cap it.</summary>
    public long? MaxBitrate { get; init; }

    /// <summary>Gets the circuit breaker.</summary>
    public RtpCircuitBreakerOptions CircuitBreaker { get; init; } = new();

    /// <summary>
    /// Gets a rate that replaces the controller's decision: the target and the pacer's rate are exactly this, and nothing is probed or padded. The
    /// allocator, the circuit breaker and the feedback inputs run as usual. The test mode of the tests that pin a pacer rate (design section 5.1).
    /// </summary>
    internal long? FixedRate { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(CircuitBreaker, "options.Congestion.CircuitBreaker");
        ArgumentOutOfRangeException.ThrowIfLessThan(MinBitrate, 1000L, "options.Congestion.MinBitrate");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinBitrate, 10_000_000_000L, "options.Congestion.MinBitrate");
        ArgumentOutOfRangeException.ThrowIfLessThan(StartBitrate, MinBitrate, "options.Congestion.StartBitrate");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(StartBitrate, 10_000_000_000L, "options.Congestion.StartBitrate");
        if (MaxBitrate is { } max)
        {
            if (max < MinBitrate)
            {
                throw new ArgumentException("MaxBitrate must not be below MinBitrate.", "options.Congestion.MaxBitrate");
            }

            if (StartBitrate > max)
            {
                throw new ArgumentException("StartBitrate must not exceed MaxBitrate.", "options.Congestion.StartBitrate");
            }
        }

        if (FixedRate is { } fixedRate)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(fixedRate, 8_000L, "options.Congestion.FixedRate");
        }

        CircuitBreaker.Validate();
    }
}

/// <summary>The congestion feedback a transport uses to estimate its bandwidth (design section 3.2): at most one, for the whole BUNDLE group.</summary>
public enum RtpFeedbackMechanism
{
    /// <summary>None: the estimate rests on RTCP reports alone and <see cref="RtpBandwidthEstimate.State"/> says <see cref="BandwidthState.NoFeedback"/> until feedback arrives.</summary>
    None = 0,

    /// <summary>Transport-wide congestion control feedback (draft-holmer-rmcat-transport-wide-cc-extensions-01).</summary>
    TransportCc = 1,

    /// <summary>The <c>transport-wide-cc-02</c> experiment: the same feedback, with the sender's periodic requests.</summary>
    TransportCcV2 = 2,

    /// <summary>RTP congestion control feedback (RFC 8888).</summary>
    CongestionControlFeedback = 3
}

/// <summary>
/// What the transport estimates of the path it sends on (design section 3.11): a snapshot, read with <see cref="RtpTransport.Bandwidth"/> and
/// delivered by <see cref="RtpTransport.BandwidthChanged"/>. All rates are bit/s over the RTP header, payload and SRTP tag, excluding IP, UDP
/// and TURN, which is what W3C <c>availableOutgoingBitrate</c> reports.
/// </summary>
/// <remarks>
/// Before feedback the target is <see cref="RtpCongestionOptions.StartBitrate"/> capped at twice the sum of the senders' maximum bitrates, so a transport with
/// one default audio sender (64 kbit/s) starts at a 128 kbit/s target and a 320 kbit/s pacing rate. It is no measurement of the path:
/// <see cref="State"/> says <see cref="BandwidthState.NoFeedback"/> until the first congestion feedback arrives, and the W3C mapping reports
/// <c>availableOutgoingBitrate</c> only after that.
/// </remarks>
public readonly record struct RtpBandwidthEstimate
{
    /// <summary>Gets the target rate for all senders together.</summary>
    public long TargetBitrate { get; init; }

    /// <summary>Gets the lowest target over the last second.</summary>
    public long StableTargetBitrate { get; init; }

    /// <summary>Gets the rate the pacer runs at.</summary>
    public long PacingBitrate { get; init; }

    /// <summary>Gets the rate of padding, zero unless a sender asks for it and the target allows it.</summary>
    public long PaddingBitrate { get; init; }

    /// <summary>Gets the round trip time the controller uses, or zero before one was measured.</summary>
    public TimeSpan RoundTripTime { get; init; }

    /// <summary>
    /// Gets the share of bytes lost in the congestion feedback of the last second, or without feedback in the last report blocks,
    /// between 0 and 1. With feedback it is a statistic only.
    /// </summary>
    public double LossFraction { get; init; }

    /// <summary>Gets the direction of the target.</summary>
    public BandwidthState State { get; init; }

    /// <summary>Gets what bounds the target.</summary>
    public BandwidthLimit Limit { get; init; }

    /// <summary>Gets the congestion feedback the estimate uses.</summary>
    public RtpFeedbackMechanism FeedbackMechanism { get; init; }
}

/// <summary>A sender's or an encoding's share priority (W3C <c>RTCPriorityType</c>); the allocator weights are 0.5, 1, 2 and 4.</summary>
public enum RtpPriority
{
    /// <summary>Weight 0.5.</summary>
    VeryLow = 0,

    /// <summary>Weight 1. The W3C default.</summary>
    Low = 1,

    /// <summary>Weight 2.</summary>
    Medium = 2,

    /// <summary>Weight 4.</summary>
    High = 3
}

/// <summary>
/// One of the picture sizes a sender sends: an encoding, or one spatial layer of an encoding that holds several sizes in one stream.
/// </summary>
/// <param name="Encoding">The encoding's index.</param>
/// <param name="SpatialLayer">The spatial layer in it, lowest first; zero for an encoding of one size.</param>
public readonly record struct RtpSendLayer(int Encoding, int SpatialLayer = 0);

/// <summary>What one size of a sender with several asks of the bitrate allocator.</summary>
/// <param name="Layer">The size.</param>
/// <param name="MinBitrate">The least at which the encoding is worth sending, in bit/s. The smallest encoding that is on needs only the sender's <see cref="RtpAllocationParameters.MinBitrate"/>.</param>
/// <param name="TargetBitrate">What the encoding is given before a larger one gets anything, in bit/s.</param>
/// <param name="MaxBitrate">What it may be given while it is the largest that is on, in bit/s.</param>
public readonly record struct RtpLayerBitrates(RtpSendLayer Layer, long MinBitrate, long TargetBitrate, long MaxBitrate);

/// <summary>
/// What a sender asks of the bitrate allocator (design section 3.11). The sender's own defaults come from its kind: an audio sender enforces a
/// minimum of 6 kbit/s and never exceeds its maximum; a video sender needs 100 kbit/s, does not enforce it, and takes surplus up to twice its maximum.
/// The maximum is the encoding's <see cref="RtpEncodingParameters.MaxBitrate"/>, else <see cref="MaxBitrate"/>, else the kind's default.
/// </summary>
public sealed record RtpAllocationParameters
{
    /// <summary>The default maximum of an audio encoding without a <see cref="RtpEncodingParameters.MaxBitrate"/>, in bit/s.</summary>
    public const int DefaultAudioMaxBitrate = 64_000;

    /// <summary>The default maximum of a video encoding without a <see cref="RtpEncodingParameters.MaxBitrate"/>, in bit/s.</summary>
    public const int DefaultVideoMaxBitrate = 2_500_000;

    /// <summary>Gets the lowest rate the sender works at, in bit/s. Below it the sender is paused, unless <see cref="EnforceMinimum"/> holds it.</summary>
    public required long MinBitrate { get; init; }

    /// <summary>Gets a value indicating whether the minimum is allocated even when the target cannot pay for every sender's minimum (audio: true).</summary>
    public bool EnforceMinimum { get; init; }

    /// <summary>Gets the rate the sender gets after every minimum is covered and before the rest is shared by priority, or null for <see cref="MinBitrate"/>. Video is padded up to it.</summary>
    public long? PriorityBitrate { get; init; }

    /// <summary>
    /// Gets the maximum of an encoding that sets none (<see cref="RtpEncodingParameters.MaxBitrate"/>), in bit/s, or null for the kind's default.
    /// A video pipeline sets it from the picture size, without overwriting what the application set.
    /// </summary>
    public long? MaxBitrate { get; init; }

    /// <summary>
    /// Gets the bit rates of each size of a sender with several, in the order of its encodings, or null when <see cref="MinBitrate"/> and
    /// <see cref="MaxBitrate"/> are all there is to say. An encoding's <see cref="RtpEncodingParameters.MaxBitrate"/> still bounds its
    /// maximum and target.
    /// </summary>
    public IReadOnlyList<RtpLayerBitrates>? Layers { get; init; }

    /// <summary>Gets a value indicating whether the sender shows a screen, which waits for more rate before it turns a larger encoding on.</summary>
    public bool ScreenContent { get; init; }

    /// <summary>Gets a value indicating whether the sender takes surplus above its maximum, up to twice the maximum (video: true; audio: false).</summary>
    public bool Elastic { get; init; }

    /// <summary>Gets the defaults of a sender of <paramref name="kind"/>.</summary>
    /// <param name="kind">The sender's kind.</param>
    public static RtpAllocationParameters Default(RtpMediaKind kind) => kind == RtpMediaKind.Audio
        ? new RtpAllocationParameters { MinBitrate = 6_000, EnforceMinimum = true, Elastic = false }
        : new RtpAllocationParameters { MinBitrate = 100_000, EnforceMinimum = false, Elastic = true };

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MinBitrate, "init.Allocation.MinBitrate");
        foreach (RtpLayerBitrates encoding in Layers ?? [])
        {
            if (encoding.MinBitrate < 0 || encoding.TargetBitrate < encoding.MinBitrate || encoding.MaxBitrate < encoding.TargetBitrate || encoding.MaxBitrate <= 0)
            {
                throw new ArgumentException("An encoding needs 0 <= MinBitrate <= TargetBitrate <= MaxBitrate and a maximum above zero.", "init.Allocation.Layers");
            }
        }

        if (MaxBitrate is <= 0)
        {
            throw new ArgumentOutOfRangeException("init.Allocation.MaxBitrate", MaxBitrate, "MaxBitrate must be above zero.");
        }

        if (PriorityBitrate is < 0)
        {
            throw new ArgumentOutOfRangeException("init.Allocation.PriorityBitrate", PriorityBitrate, "PriorityBitrate must not be negative.");
        }
    }
}

/// <summary>The share of an allocation that one size of a sender has.</summary>
/// <param name="Bitrate">The rate allocated to the size, in bit/s; zero when paused.</param>
/// <param name="Paused">Whether the size is paused: nothing is allocated to it.</param>
public readonly record struct RtpLayerAllocation(long Bitrate, bool Paused);

/// <summary>The encodings' allocations of one sender, inline.</summary>
[InlineArray(BitrateAllocator.MaxEncodingsPerSender)]
internal struct RtpLayerAllocationBuffer
{
    private RtpLayerAllocation element0;
}

/// <summary>
/// What the allocator gave a sender (design section 4.7): a rate, or a pause, for each of its encodings. The sender's owner follows it:
/// <see cref="IRtpSenderObserver.BitrateAllocated"/> delivers it, and <see cref="RtpSender.Allocation"/> holds the latest. It holds no reference, so
/// delivering it allocates nothing.
/// </summary>
public readonly struct RtpSenderAllocation : IEquatable<RtpSenderAllocation>
{
    private readonly RtpLayerAllocationBuffer encodings;
    private readonly int count;

    internal RtpSenderAllocation(in RtpLayerAllocationBuffer encodings, int count)
    {
        this.encodings = encodings;
        this.count = count;
        long total = 0;
        bool allPaused = true;
        for (int i = 0; i < count; i++)
        {
            RtpLayerAllocation encoding = this.encodings[i];
            total += encoding.Bitrate;
            allPaused &= encoding.Paused;
        }

        Bitrate = total;
        Paused = count == 0 || allPaused;
    }

    /// <summary>Gets the rate allocated to the sender, the sum of its encodings', in bit/s.</summary>
    public long Bitrate { get; }

    /// <summary>Gets a value indicating whether every encoding is paused.</summary>
    public bool Paused { get; }

    /// <summary>Gets the number of encodings.</summary>
    public int EncodingCount => count;

    /// <summary>Gets the allocation of one size.</summary>
    /// <param name="layer">The size: an encoding below <see cref="EncodingCount"/>, and the spatial layer in it.</param>
    /// <exception cref="ArgumentOutOfRangeException">The sender does not have the layer.</exception>
    public RtpLayerAllocation GetLayer(RtpSendLayer layer)
    {
        if ((uint)layer.Encoding >= (uint)count || layer.SpatialLayer != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(layer), layer, "The sender does not have the layer.");
        }

        return encodings[layer.Encoding];
    }

    /// <summary>Whether <paramref name="other"/> differs enough to be worth a callback: a pause changed, or a rate moved by 5% (at least 1 kbit/s) of the larger.</summary>
    internal bool DiffersFrom(in RtpSenderAllocation other)
    {
        if (count != other.count)
        {
            return true;
        }

        for (int i = 0; i < count; i++)
        {
            RtpLayerAllocation a = encodings[i];
            RtpLayerAllocation b = other.encodings[i];
            if (a.Paused != b.Paused)
            {
                return true;
            }

            long larger = Math.Max(a.Bitrate, b.Bitrate);
            if (Math.Abs(a.Bitrate - b.Bitrate) >= Math.Max(1000, larger / 20))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public bool Equals(RtpSenderAllocation other)
    {
        if (count != other.count)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (encodings[i] != other.encodings[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RtpSenderAllocation other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(count, Bitrate, Paused);

    /// <summary>Compares two allocations.</summary>
    public static bool operator ==(RtpSenderAllocation left, RtpSenderAllocation right) => left.Equals(right);

    /// <summary>Compares two allocations.</summary>
    public static bool operator !=(RtpSenderAllocation left, RtpSenderAllocation right) => !left.Equals(right);
}

/// <summary>What stopped, or cut, a transport's RTP: the circuit breaker's verdict (design section 4.5), read with <see cref="RtpTransport.CircuitBreakerTrip"/>.</summary>
/// <param name="Reason">The breaker that tripped.</param>
/// <param name="Action">What it did: <see cref="CircuitBreakerAction.ReduceRate"/> (the rate was cut and non-audio encodings are paused) or <see cref="CircuitBreakerAction.Stop"/> (RTP ended).</param>
/// <param name="TriggeringInterval">The least time a restart on the same 5-tuple waits (RFC 8083 section 4.5).</param>
/// <param name="ReducedBitrate">For <see cref="CircuitBreakerAction.ReduceRate"/>, the rate the transport was cut to, in bit/s; zero for a stop.</param>
public readonly record struct RtpCircuitBreakerTrip(CircuitBreakerReason Reason, CircuitBreakerAction Action, TimeSpan TriggeringInterval, long ReducedBitrate = 0);
