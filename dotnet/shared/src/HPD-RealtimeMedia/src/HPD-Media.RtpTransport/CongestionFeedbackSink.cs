#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>The pacer class a numbered packet left in; the controller tells media from repair and padding by it.</summary>
internal enum SentPacketClass : byte
{
    /// <summary>Audio media.</summary>
    Audio = 0,

    /// <summary>A retransmission (an RTX packet; a same-SSRC resend is never numbered).</summary>
    Retransmission = 1,

    /// <summary>Video media.</summary>
    Video = 2,

    /// <summary>Padding, probes included.</summary>
    Padding = 3
}

/// <summary>How a congestion feedback observation names the packet it is about.</summary>
internal enum ObservationMatching : byte
{
    /// <summary>By the transport-wide sequence number (transport-cc, <see cref="RtpCongestionMechanism.TransportCc"/>).</summary>
    TransportSequence = 0,

    /// <summary>By SSRC and RTP sequence number (RFC 8888, <see cref="RtpCongestionMechanism.CongestionControlFeedback"/>).</summary>
    SsrcAndRtpSequence = 1
}

/// <summary>
/// A packet that left the transport (design section 3.3): what the sequencer reports after the path accepted it. Rates count
/// RTP header plus payload plus SRTP tag, without IP, UDP and TURN. <see cref="RtpCongestionSink"/> maps it to the congestion controller's type.
/// </summary>
internal readonly struct SentPacket
{
    /// <summary>Gets the extended transport-wide sequence number, or -1 for a packet whose arrival the peer does not report. Numbers are contiguous across the packets the transport numbers.</summary>
    public required long TransportSequence { get; init; }

    /// <summary>Gets the SSRC the packet went out with.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the RTP sequence number.</summary>
    public required ushort RtpSequence { get; init; }

    /// <summary>Gets the time the packet was sent, a <see cref="TimeProvider.GetTimestamp"/> value.</summary>
    public required long SendTicks { get; init; }

    /// <summary>Gets the size on the wire: RTP plus SRTP, excluding IP, UDP and TURN.</summary>
    public required int SizeBytes { get; init; }

    /// <summary>Gets the pacer class.</summary>
    public required SentPacketClass Class { get; init; }

    /// <summary>Gets the probe cluster the packet belongs to, or 0.</summary>
    public int ProbeClusterId { get; init; }

    /// <summary>Gets a value indicating whether the packet starts a media frame (an audio packet always does; a video packet when its RTP timestamp is a new one); padding and repair never do. The circuit breaker measures frame intervals with it.</summary>
    public bool StartsFrame { get; init; }
}

/// <summary>One packet's fate as a congestion feedback report states it.</summary>
internal readonly struct FeedbackObservation
{
    /// <summary>Gets the extended transport-wide sequence number (transport-cc).</summary>
    public long TransportSequence { get; init; }

    /// <summary>Gets the SSRC (RFC 8888).</summary>
    public uint Ssrc { get; init; }

    /// <summary>Gets the RTP sequence number (RFC 8888).</summary>
    public ushort RtpSequence { get; init; }

    /// <summary>Gets a value indicating whether the receiver reports the packet as received.</summary>
    public required bool Received { get; init; }

    /// <summary>
    /// Gets the arrival time on the receiver's clock in <see cref="TimeProvider.TimestampFrequency"/> units. Only differences count: the
    /// origin is the receiver's.
    /// </summary>
    public long ArrivalTicks { get; init; }
}

/// <summary>A summary of the loss one report states, over all its blocks, each since the previous block about the same SSRC.</summary>
internal readonly struct LossObservation
{
    /// <summary>Gets the time the report arrived.</summary>
    public required long ReceiveTicks { get; init; }

    /// <summary>Gets the packets lost since the previous blocks, never negative.</summary>
    public required int LostPackets { get; init; }

    /// <summary>Gets the packets expected since the previous blocks.</summary>
    public required int ExpectedPackets { get; init; }
}

/// <summary>A reception report block about a stream the transport sends, as the circuit breaker reads it (RFC 8083).</summary>
internal readonly struct ReportBlockObservation
{
    /// <summary>Gets the time the report arrived.</summary>
    public required long ReceiveTicks { get; init; }

    /// <summary>Gets the SSRC the block is about.</summary>
    public required uint Ssrc { get; init; }

    /// <summary>Gets the fraction lost field, in 1/256.</summary>
    public required byte FractionLost { get; init; }

    /// <summary>Gets the cumulative number of packets lost.</summary>
    public required int CumulativeLost { get; init; }

    /// <summary>Gets the extended highest sequence number received.</summary>
    public required uint ExtendedHighestSequence { get; init; }

    /// <summary>Gets the round-trip time the block gives (RFC 3550 section 6.4.1), or zero.</summary>
    public TimeSpan RoundTripTime { get; init; }

    /// <summary>Gets the number of blocks in the report.</summary>
    public int BlocksInReport { get; init; }

    /// <summary>Gets a value indicating whether the report is a sender report.</summary>
    public bool FromSenderReport { get; init; }
}

/// <summary>
/// What the transport tells the congestion controller and the circuit breaker (design sections 3.3 and 3.10): the transport talks to this
/// internal sink, and <see cref="RtpCongestionSink"/> maps it to the types of <c>HPD.Media.Congestion</c>. Every member is called from a thread that
/// holds no lock of the sink's, with the transport's own lock held where the member says so: the receive-side members under the
/// receive gate, the send-side members from the egress loop with no lock. An implementation takes its own leaf lock and never
/// calls back into the transport.
/// </summary>
internal interface ICongestionFeedbackSink
{
    /// <summary>A packet that is no same-SSRC resend left the transport. Called from the egress loop, in transport-sequence order, after the path accepted it.</summary>
    /// <param name="packet">The packet.</param>
    void OnPacketSent(in SentPacket packet);

    /// <summary>A packet that was numbered did not leave (protection or the path failed): the peer's gap for it is not loss.</summary>
    /// <param name="transportSequence">The extended transport-wide sequence number.</param>
    void OnPacketNotSent(long transportSequence);

    /// <summary>A congestion feedback report arrived (transport-cc or RFC 8888), parsed into observations in report order.</summary>
    /// <param name="observations">The observations; the span lives in a transport-owned buffer and is valid for the call.</param>
    /// <param name="matching">How the observations name packets.</param>
    /// <param name="feedbackTicks">When the report arrived.</param>
    void OnCongestionFeedback(ReadOnlySpan<FeedbackObservation> observations, ObservationMatching matching, long feedbackTicks);

    /// <summary>A report gave a loss summary for the streams the transport sends.</summary>
    /// <param name="report">The summary.</param>
    void OnLossReport(in LossObservation report);

    /// <summary>A reception report block arrived for a stream the transport sends.</summary>
    /// <param name="block">The block.</param>
    void OnReportBlock(in ReportBlockObservation block);

    /// <summary>A valid REMB (draft-alvestrand-rmcat-remb-03) named a stream the transport sends.</summary>
    /// <param name="bitsPerSecond">The remote limit.</param>
    void OnRemoteBitrateLimit(long bitsPerSecond);

    /// <summary>A new round-trip measurement was taken (SR/RR, the ICE check, or RFC 3611).</summary>
    /// <param name="roundTrip">The round trip.</param>
    void OnRoundTripTime(TimeSpan roundTrip);

    /// <summary>An authenticated RTCP compound of any kind arrived from the peer (RFC 8083 section 5: it resets the RTCP timeout).</summary>
    /// <param name="ticks">When it arrived.</param>
    /// <param name="sizeBytes">Its length.</param>
    void OnRtcpReceived(long ticks, int sizeBytes);
}
