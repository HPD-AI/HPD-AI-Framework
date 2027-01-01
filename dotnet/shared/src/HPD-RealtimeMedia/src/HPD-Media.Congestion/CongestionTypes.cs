#nullable enable

using System.Runtime.CompilerServices;

namespace HPD.Media.Congestion;

/// <summary>
/// The pacer class a packet left in, which the controller needs to tell media from padding and repair
/// (design section 5.2).
/// </summary>
public enum CongestionPacketClass : byte
{
    /// <summary>Audio media, released at once and counted.</summary>
    Audio = 0,

    /// <summary>A retransmission.</summary>
    Retransmission = 1,

    /// <summary>Video media.</summary>
    Video = 2,

    /// <summary>Padding, including probe packets.</summary>
    Padding = 3,
}

/// <summary>How a congestion-feedback observation names the packet it reports on.</summary>
public enum CongestionPacketMatching : byte
{
    /// <summary>By the transport-wide sequence number (transport-cc, draft-holmer-rmcat-transport-wide-cc-extensions-01).</summary>
    TransportSequence = 0,

    /// <summary>By SSRC and RTP sequence number (RFC 8888 section 3.1).</summary>
    SsrcAndRtpSequence = 1,
}

/// <summary>The direction the controller is moving the target in.</summary>
public enum BandwidthState : byte
{
    /// <summary>The target rose in the last 500 ms.</summary>
    Increasing = 0,

    /// <summary>The target is steady.</summary>
    Holding = 1,

    /// <summary>The delay detector reports overuse, or the target fell in the last 500 ms.</summary>
    Decreasing = 2,

    /// <summary>A probe is waiting for its result.</summary>
    Probing = 3,

    /// <summary>No congestion feedback has arrived yet, or the feedback stopped while sending (design section 4.3).</summary>
    NoFeedback = 4,
}

/// <summary>What currently bounds the target.</summary>
public enum BandwidthLimit : byte
{
    /// <summary>The delay-based estimate (trendline and AIMD), or the drain of a standing queue (design section 4.3).</summary>
    Delay = 0,

    /// <summary>The loss-based estimate, or the RTT back-off.</summary>
    Loss = 1,

    /// <summary>The remote bitrate limit (REMB).</summary>
    RemoteLimit = 2,

    /// <summary>The start bitrate: no measurement yet.</summary>
    Start = 3,

    /// <summary>The allocator's limits: the maximum allocation caps the target, or the minimum allocation raises it.</summary>
    Allocation = 4,
}

/// <summary>
/// One packet's entry in the send history, reported to <see cref="CongestionController.OnPacketSent"/> after the packet left
/// (design section 3.3).
/// </summary>
/// <remarks>
/// All rates in the package are RTP header plus payload plus SRTP tag, excluding IP, UDP and TURN (design section 3.11 "Units").
/// The struct holds no reference, so passing it never allocates.
/// </remarks>
public readonly struct SentPacketInfo
{
    /// <summary>Gets the extended transport-wide sequence number. Numbers are contiguous: the next packet is one higher.</summary>
    public required long TransportSequence { get; init; }

    /// <summary>Gets the SSRC, which RFC 8888 feedback names the packet by.</summary>
    public uint Ssrc { get; init; }

    /// <summary>Gets the RTP sequence number, which RFC 8888 feedback names the packet by.</summary>
    public ushort RtpSequence { get; init; }

    /// <summary>Gets the time the packet was sent, as a <see cref="TimeProvider.GetTimestamp"/> value.</summary>
    public required long SendTicks { get; init; }

    /// <summary>Gets the size on the wire in bytes: RTP plus SRTP, excluding IP, UDP and TURN.</summary>
    public required int SizeBytes { get; init; }

    /// <summary>
    /// Gets the pacer class. A numbered <see cref="CongestionPacketClass.Retransmission"/> is an RTX packet (a same-SSRC resend carries
    /// no transport sequence number) and a <see cref="CongestionPacketClass.Padding"/> packet is padding or a probe. The estimates treat all
    /// packets alike, as libwebrtc's do; the class is carried for traces and the transport's statistics.
    /// </summary>
    public CongestionPacketClass Class { get; init; }

    /// <summary>Gets the id of the probe cluster the packet belongs to, from <see cref="ProbeClusterConfig.Id"/>, or 0 for none.</summary>
    public int ProbeClusterId { get; init; }
}

/// <summary>
/// One packet's fate as a congestion-feedback report states it: a transport-cc or RFC 8888 entry, in the order the report lists them.
/// </summary>
public readonly struct PacketObservation
{
    /// <summary>Gets the extended transport-wide sequence number; used when matching is by transport sequence.</summary>
    public long TransportSequence { get; init; }

    /// <summary>Gets the SSRC; used when matching is by SSRC and RTP sequence (RFC 8888).</summary>
    public uint Ssrc { get; init; }

    /// <summary>Gets the RTP sequence number; used when matching is by SSRC and RTP sequence (RFC 8888).</summary>
    public ushort RtpSequence { get; init; }

    /// <summary>Gets a value indicating whether the receiver reports the packet as received.</summary>
    public required bool Received { get; init; }

    /// <summary>
    /// Gets the arrival time on the receiver's clock, in <see cref="TimeProvider.TimestampFrequency"/> units. Only differences
    /// between arrival times are used, so the origin is arbitrary. Ignored when <see cref="Received"/> is false.
    /// </summary>
    public long ArrivalTicks { get; init; }
}

/// <summary>A summary of one RTCP report block about the sender's stream, for loss when no congestion feedback exists (RFC 3550 section 6.4.1).</summary>
public readonly struct LossReport
{
    /// <summary>Gets the time the report arrived, as a <see cref="TimeProvider.GetTimestamp"/> value.</summary>
    public required long ReceiveTicks { get; init; }

    /// <summary>Gets the packets the report block says were lost since the previous block (may be negative on duplicates; clamped at zero).</summary>
    public required int LostPackets { get; init; }

    /// <summary>Gets the packets that were expected since the previous block (extended highest sequence delta).</summary>
    public required int ExpectedPackets { get; init; }
}

/// <summary>The allocator's totals, which the controller and the prober read (design section 4.7).</summary>
public readonly struct AllocationLimits : IEquatable<AllocationLimits>
{
    /// <summary>Gets the sum of the minimums of the senders whose minimum is enforced, in bit/s.</summary>
    public long MinAllocatableBitrate { get; init; }

    /// <summary>Gets the sum of the maximums of all active senders, idle ones too, in bit/s.</summary>
    public long MaxAllocatableBitrate { get; init; }

    /// <summary>Gets the most padding the senders ask for, in bit/s. Audio never asks (design R8).</summary>
    public long MaxPaddingBitrate { get; init; }

    /// <inheritdoc/>
    public bool Equals(AllocationLimits other) =>
        MinAllocatableBitrate == other.MinAllocatableBitrate &&
        MaxAllocatableBitrate == other.MaxAllocatableBitrate &&
        MaxPaddingBitrate == other.MaxPaddingBitrate;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is AllocationLimits other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(MinAllocatableBitrate, MaxAllocatableBitrate, MaxPaddingBitrate);

    /// <summary>Compares two values.</summary>
    public static bool operator ==(AllocationLimits left, AllocationLimits right) => left.Equals(right);

    /// <summary>Compares two values.</summary>
    public static bool operator !=(AllocationLimits left, AllocationLimits right) => !left.Equals(right);
}

/// <summary>
/// A probe cluster the pacer sends (libwebrtc <c>ProbeClusterConfig</c>, <c>probe_controller.cc</c>): at least
/// <see cref="MinPacketCount"/> packets over at least <see cref="TargetDuration"/>, at least <see cref="MinPacketDelta"/> apart, at
/// <see cref="TargetBitrate"/>.
/// </summary>
public readonly struct ProbeClusterConfig
{
    /// <summary>The longest a cluster may start late before the pacer discards it, 10 ms (design section 4.4).</summary>
    public static readonly TimeSpan MaxStartLateness = TimeSpan.FromMilliseconds(10);

    /// <summary>Gets the cluster id, positive and increasing. Probe packets carry it in <see cref="SentPacketInfo.ProbeClusterId"/>.</summary>
    public int Id { get; init; }

    /// <summary>Gets the rate to send the cluster at, in bit/s.</summary>
    public long TargetBitrate { get; init; }

    /// <summary>Gets the shortest the cluster lasts: 15 ms (design section 4.4).</summary>
    public TimeSpan TargetDuration { get; init; }

    /// <summary>Gets the least time between two packets of the cluster: 2 ms (design section 4.4).</summary>
    public TimeSpan MinPacketDelta { get; init; }

    /// <summary>Gets the fewest packets in the cluster: 5 (design section 4.4).</summary>
    public int MinPacketCount { get; init; }

    /// <summary>Gets the fewest bytes the cluster carries: <see cref="TargetBitrate"/> over <see cref="TargetDuration"/>.</summary>
    public int MinBytes { get; init; }
}

/// <summary>Up to <see cref="CongestionController.MaxPendingProbeClusters"/> probe clusters, inline.</summary>
[InlineArray(CongestionController.MaxPendingProbeClusters)]
internal struct ProbeClusterBuffer
{
    private ProbeClusterConfig element0;
}

/// <summary>
/// What <see cref="CongestionController.Process"/> decides: the target, the pacing and padding rates, and any new probe clusters. It
/// holds no reference and allocates nothing.
/// </summary>
public readonly struct CongestionUpdate
{
    private readonly ProbeClusterBuffer clusters;

    internal CongestionUpdate(
        long targetBitrate,
        long stableTargetBitrate,
        long pacingBitrate,
        long paddingBitrate,
        bool changed,
        in ProbeClusterBuffer clusters,
        int clusterCount)
    {
        TargetBitrate = targetBitrate;
        StableTargetBitrate = stableTargetBitrate;
        PacingBitrate = pacingBitrate;
        PaddingBitrate = paddingBitrate;
        Changed = changed;
        this.clusters = clusters;
        ProbeClusterCount = clusterCount;
    }

    /// <summary>Gets the target rate for all senders together, in bit/s: the minimum of the delay-based and loss-based estimates and the remote limit, within the limits.</summary>
    public long TargetBitrate { get; }

    /// <summary>Gets the lowest target over the last second, in bit/s.</summary>
    public long StableTargetBitrate { get; }

    /// <summary>Gets the pacing rate: <c>max(minimum allocatable, target) × factor</c>, with factor 1.1 once feedback is in use and 2.5 before (design section 5.1).</summary>
    public long PacingBitrate { get; }

    /// <summary>
    /// Gets the padding rate, in bit/s: what the senders ask for, capped by the target; the target itself while the loss model tries a
    /// higher rate (design section 4.3, "Use"), whether or not anything can carry it.
    /// </summary>
    public long PaddingBitrate { get; }

    /// <summary>Gets a value indicating whether the target, the state, the limit, the loss fraction or the round-trip time changed since the previous call.</summary>
    public bool Changed { get; }

    /// <summary>Gets the number of new probe clusters.</summary>
    public int ProbeClusterCount { get; }

    /// <summary>Gets a new probe cluster.</summary>
    /// <param name="index">The index, below <see cref="ProbeClusterCount"/>.</param>
    /// <returns>The cluster.</returns>
    public ProbeClusterConfig GetProbeCluster(int index)
    {
        if ((uint)index >= (uint)ProbeClusterCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return clusters[index];
    }

    /// <summary>Copies the new probe clusters.</summary>
    /// <param name="destination">At least <see cref="ProbeClusterCount"/> elements.</param>
    public void CopyProbeClustersTo(Span<ProbeClusterConfig> destination)
    {
        if (destination.Length < ProbeClusterCount)
        {
            throw new ArgumentException("The destination is too small.", nameof(destination));
        }

        for (int i = 0; i < ProbeClusterCount; i++)
        {
            destination[i] = clusters[i];
        }
    }
}

/// <summary>A snapshot of the controller, for statistics and for the transport's bandwidth estimate.</summary>
public readonly struct CongestionState
{
    /// <summary>Gets the target rate in bit/s (see <see cref="CongestionUpdate.TargetBitrate"/>).</summary>
    public long TargetBitrate { get; init; }

    /// <summary>Gets the lowest target over the last second in bit/s.</summary>
    public long StableTargetBitrate { get; init; }

    /// <summary>Gets the pacing rate in bit/s.</summary>
    public long PacingBitrate { get; init; }

    /// <summary>Gets the padding rate in bit/s.</summary>
    public long PaddingBitrate { get; init; }

    /// <summary>Gets the latest round-trip time given to the controller, or zero.</summary>
    public TimeSpan RoundTripTime { get; init; }

    /// <summary>
    /// Gets the share of bytes lost in the congestion feedback of the last second, or without feedback in the last report blocks,
    /// between 0 and 1. With feedback it is a statistic only.
    /// </summary>
    public double LossFraction { get; init; }

    /// <summary>
    /// Gets the share of bytes lost in the congestion feedback of the last second, between 0 and 1, however few packets that was; zero
    /// without feedback. The circuit breaker takes it (<see cref="RtcpCircuitBreaker.OnTransportFeedback"/>).
    /// </summary>
    public double FeedbackLossFraction { get; init; }

    /// <summary>
    /// Gets the round-trip time the newest congestion feedback measured, without the time the receiver held it back, or zero before
    /// one reported a packet received.
    /// </summary>
    public TimeSpan FeedbackRoundTripTime { get; init; }

    /// <summary>Gets the direction of the target.</summary>
    public BandwidthState State { get; init; }

    /// <summary>Gets what bounds the target.</summary>
    public BandwidthLimit Limit { get; init; }

    /// <summary>Gets a value indicating whether the application-limited region is active (design section 4.4).</summary>
    public bool InApplicationLimitedRegion { get; init; }

    /// <summary>Gets a value indicating whether any congestion feedback has been processed.</summary>
    public bool HasFeedback { get; init; }

    /// <summary>Gets the acknowledged (received) rate in bit/s, or zero before it is known.</summary>
    public long AcknowledgedBitrate { get; init; }

    /// <summary>Gets the feedback reports processed.</summary>
    public long FeedbackReports { get; init; }

    /// <summary>Gets the observations that matched no packet in the send history (evicted, never sent, or of an untracked SSRC).</summary>
    public long UnmatchedObservations { get; init; }

    /// <summary>Gets the observations that reported a packet already reported as received.</summary>
    public long DuplicateObservations { get; init; }

    /// <summary>Gets the probe clusters issued.</summary>
    public long ProbeClustersIssued { get; init; }
}
