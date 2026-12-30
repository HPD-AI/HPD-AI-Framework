#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>What the feedback generators learn of one authenticated RTP packet.</summary>
/// <param name="Ssrc">The packet's SSRC.</param>
/// <param name="SequenceNumber">The packet's RTP sequence number.</param>
/// <param name="HasTransportSequence">Whether it carries a transport-wide sequence number.</param>
/// <param name="TransportSequence">That number.</param>
/// <param name="FeedbackRequestCount">The <c>transport-wide-cc-02</c> request count, or 0.</param>
/// <param name="HasAbsoluteSendTime">Whether it carries the absolute send time.</param>
/// <param name="AbsoluteSendTime">That time, 24 bits.</param>
/// <param name="ArrivalTicks">When the datagram arrived.</param>
/// <param name="WireSize">The datagram's length.</param>
/// <param name="RembStream">Whether its codec negotiated <c>goog-remb</c>: a REMB names its SSRC.</param>
/// <param name="IsProbe">Whether the sender added it to test the path: on an RTX stream, and not asked for.</param>
internal readonly record struct RtpFeedbackArrival(
    uint Ssrc,
    ushort SequenceNumber,
    bool HasTransportSequence,
    ushort TransportSequence,
    ushort FeedbackRequestCount,
    bool HasAbsoluteSendTime,
    uint AbsoluteSendTime,
    long ArrivalTicks,
    int WireSize,
    bool RembStream,
    bool IsProbe);

/// <summary>
/// One feedback loop of the receive-feedback component (V-S2 design section 4.6): transport-cc, RFC 8888 or REMB. The component
/// keeps the ones the negotiation turned on in a list, hands each the arrivals, and lets each write into the early feedback slot it shares
/// with the others. Every member runs under the component's lock.
/// </summary>
internal interface IRtpFeedbackGenerator
{
    /// <summary>Takes one arrival.</summary>
    void OnRtp(in RtpFeedbackArrival arrival);

    /// <summary>Gets a value indicating whether something must go out now, without waiting for the timer.</summary>
    bool Urgent { get; }

    /// <summary>
    /// When the generator next has something to write through the component's timer, in ticks: a time not after <paramref name="now"/>
    /// when it has it already, or <see cref="long.MaxValue"/>.
    /// </summary>
    long SlotDue(long now);

    /// <summary>Moves the generator's clock to <paramref name="now"/> at the start of a service step.</summary>
    /// <returns>True when it has something to write.</returns>
    bool Prepare(long now);

    /// <summary>Writes into a datagram of the step.</summary>
    /// <param name="destination">The room left.</param>
    /// <param name="now">The time.</param>
    /// <param name="more">Whether something stays for a further datagram.</param>
    /// <returns>The bytes written.</returns>
    int Write(Span<byte> destination, long now, out bool more);

    /// <summary>The step was sent: what <see cref="Prepare"/> promised is done.</summary>
    void Completed(long now);
}
