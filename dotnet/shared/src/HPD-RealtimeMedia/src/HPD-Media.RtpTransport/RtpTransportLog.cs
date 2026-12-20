#nullable enable

using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport;

/// <summary>
/// Log events of <see cref="RtpTransport"/>, categories <c>HPD.Media.RtpTransport.RtpTransport</c> and
/// <c>HPD.Media.RtpTransport.RtpDemultiplexer</c>; loggers come from <see cref="RtpTransportOptions.LoggerFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Event ids.</b> The transport owns the event id range 5800-5899; no other package uses it. 5800-5819 are the
/// transport's lifecycle, keying, and path; 5820-5829 the demultiplexer; 5830-5849 RTCP; 5850-5869 the egress and pacer; 5852-5859 and the ids above also cover repair, RTX, and the circuit breaker.
/// </para>
/// <para>
/// <b>Levels.</b> Warning reports a media timeout, an SRTP key that reached its lifetime, and packets the pacer dropped;
/// Debug reports everything else. No event is written per packet: each event is written once per occurrence of a
/// condition, and conditions that can repeat per packet are summed and written at most once per sweep.
/// </para>
/// <para>
/// <b>Personal data and secrets.</b> Addresses appear only at Debug. SRTP keys, keying material, and payloads are never written.
/// </para>
/// </remarks>
internal static partial class RtpTransportLog
{
    public const string TransportCategory = "HPD.Media.RtpTransport.RtpTransport";

    public const string DemultiplexerCategory = "HPD.Media.RtpTransport.RtpDemultiplexer";

    [LoggerMessage(EventId = 5800, EventName = "RtpTransportStarted", Level = LogLevel.Debug,
        Message = "RTP transport started on {LocalEndPoint} (keyed {Keyed}).")]
    public static partial void Started(ILogger logger, IPEndPoint? localEndPoint, bool keyed);

    [LoggerMessage(EventId = 5801, EventName = "RtpTransportStopped", Level = LogLevel.Debug,
        Message = "RTP transport stopped: {ReceivedPackets} RTP packets received, {SentPackets} sent, {ReceivedRtcpPackets} RTCP received, {SentRtcpPackets} RTCP sent.")]
    public static partial void Stopped(ILogger logger, long receivedPackets, long sentPackets, long receivedRtcpPackets, long sentRtcpPackets);

    [LoggerMessage(EventId = 5802, EventName = "RtpTransportPathReplaced", Level = LogLevel.Debug,
        Message = "RTP transport moved to a new path from {LocalEndPoint} to {RemoteEndPoint}.")]
    public static partial void PathReplaced(ILogger logger, IPEndPoint? localEndPoint, IPEndPoint? remoteEndPoint);

    [LoggerMessage(EventId = 5803, EventName = "RtpTransportPathReplaceFailed", Level = LogLevel.Debug,
        Message = "RTP transport: connecting a new path failed; the old path stays in use.")]
    public static partial void PathReplaceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5804, EventName = "RtpTransportRemoteChanged", Level = LogLevel.Debug,
        Message = "RTP transport: the {Stream} remote changed from {OldRemote} to {NewRemote} ({Reason}).")]
    public static partial void RemoteChanged(ILogger logger, string stream, IPEndPoint? oldRemote, IPEndPoint? newRemote, RtpRemoteChangeReason reason);

    [LoggerMessage(EventId = 5805, EventName = "RtpTransportKeysUpdated", Level = LogLevel.Debug,
        Message = "RTP transport switched to new SRTP keys (generation {Generation}).")]
    public static partial void KeysUpdated(ILogger logger, int generation);

    [LoggerMessage(EventId = 5806, EventName = "RtpTransportMediaTimeout", Level = LogLevel.Warning,
        Message = "RTP transport: no RTP arrived for {Timeout}; the peer is presumably gone.")]
    public static partial void MediaTimeout(ILogger logger, TimeSpan timeout);

    [LoggerMessage(EventId = 5807, EventName = "RtpTransportKeyExpired", Level = LogLevel.Warning,
        Message = "RTP transport: an SRTP master key reached its lifetime; new keys must be exchanged.")]
    public static partial void KeyExpired(ILogger logger);

    [LoggerMessage(EventId = 5808, EventName = "RtpTransportPathSendFailed", Level = LogLevel.Debug,
        Message = "RTP transport: sending on the path failed ({Reason}); packets are dropped and counted until a send succeeds.")]
    public static partial void PathSendFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 5809, EventName = "RtpTransportSendBeforeKeys", Level = LogLevel.Debug,
        Message = "RTP transport: packets are sent before keys exist; they are dropped and counted until the first keying.")]
    public static partial void SendBeforeKeys(ILogger logger);

    [LoggerMessage(EventId = 5810, EventName = "RtpTransportSenderAdded", Level = LogLevel.Debug,
        Message = "RTP transport: added a {Kind} sender with SSRC {Ssrc}.")]
    public static partial void SenderAdded(ILogger logger, RtpMediaKind kind, uint ssrc);

    [LoggerMessage(EventId = 5811, EventName = "RtpTransportReceiverAdded", Level = LogLevel.Debug,
        Message = "RTP transport: added a {Kind} receiver.")]
    public static partial void ReceiverAdded(ILogger logger, RtpMediaKind kind);

    [LoggerMessage(EventId = 5812, EventName = "RtpTransportSenderRemoved", Level = LogLevel.Debug,
        Message = "RTP transport: removed the sender with SSRC {Ssrc}.")]
    public static partial void SenderRemoved(ILogger logger, uint ssrc);

    [LoggerMessage(EventId = 5813, EventName = "RtpTransportSsrcReplaced", Level = LogLevel.Debug,
        Message = "RTP transport: a sender moved from SSRC {OldSsrc} to {NewSsrc} (RFC 9429 section 5.11).")]
    public static partial void SsrcReplaced(ILogger logger, uint oldSsrc, uint newSsrc);

    [LoggerMessage(EventId = 5814, EventName = "RtpTransportParametersApplied", Level = LogLevel.Debug,
        Message = "RTP transport: negotiated parameters applied ({Extensions} header extensions, {Senders} senders, {Receivers} receivers).")]
    public static partial void ParametersApplied(ILogger logger, int extensions, int senders, int receivers);

    [LoggerMessage(EventId = 5820, EventName = "RtpUnknownSsrcHeld", Level = LogLevel.Debug,
        Message = "RTP of SSRC {Ssrc} (payload type {PayloadType}) arrived before anything named it; held for a description or mapping.")]
    public static partial void UnknownSsrcHeld(ILogger logger, uint ssrc, byte payloadType);

    [LoggerMessage(EventId = 5821, EventName = "RtpUnknownSsrcDropped", Level = LogLevel.Debug,
        Message = "{Count} RTP packets of SSRC {Ssrc} were dropped: nothing named the SSRC in time.")]
    public static partial void UnknownSsrcDropped(ILogger logger, uint ssrc, int count);

    [LoggerMessage(EventId = 5822, EventName = "RtpHeldReplayed", Level = LogLevel.Debug,
        Message = "{Count} held RTP packets of SSRC {Ssrc} were routed to mid {Mid}.")]
    public static partial void HeldReplayed(ILogger logger, uint ssrc, string mid, int count);

    [LoggerMessage(EventId = 5823, EventName = "RtpUnknownMidDiscarded", Level = LogLevel.Debug,
        Message = "RTP of SSRC {Ssrc} names a media identifier no section has; its packets are discarded (RFC 9143 section 9.2).")]
    public static partial void UnknownMidDiscarded(ILogger logger, uint ssrc);

    [LoggerMessage(EventId = 5830, EventName = "RtcpByeSent", Level = LogLevel.Debug,
        Message = "RTP transport sent the closing RTCP BYE for {Count} SSRCs.")]
    public static partial void ByeSent(ILogger logger, int count);

    [LoggerMessage(EventId = 5831, EventName = "RtcpSourceLimit", Level = LogLevel.Debug,
        Message = "RTP transport: a remote source was not tracked; the limit of {Limit} sources is reached.")]
    public static partial void SourceLimitReached(ILogger logger, int limit);

    [LoggerMessage(EventId = 5850, EventName = "RtpExtensionElementOmitted", Level = LogLevel.Debug,
        Message = "RTP transport: a header extension element needs the two-byte form, which extmap-allow-mixed did not negotiate; it is left out (RFC 8285 section 6).")]
    public static partial void ExtensionElementOmitted(ILogger logger);

    [LoggerMessage(EventId = 5852, EventName = "RtcpReducedSizeFallback", Level = LogLevel.Warning,
        Message = "Reduced-size RTCP ended for this session: three NACK rounds got no retransmission while the peer showed it hears our RTCP (RFC 5506 section 4.2.1); early feedback goes out as compound packets.")]
    public static partial void ReducedSizeFallback(ILogger logger);

    [LoggerMessage(EventId = 5853, EventName = "RtpCallbackFailed", Level = LogLevel.Warning,
        Message = "RTP transport: the {Callback} callback threw {ExceptionType}; the transport carries on.")]
    public static partial void CallbackFailed(ILogger logger, string callback, string exceptionType);

    [LoggerMessage(EventId = 5854, EventName = "RtxPacketDropped", Level = LogLevel.Debug,
        Message = "RTP transport: an RTX packet was dropped (a payload of one byte, no RTX payload type, no original stream to associate it with, or a duplicate); counted in the statistics, logged once.")]
    public static partial void RtxPacketDropped(ILogger logger);

    [LoggerMessage(EventId = 5855, EventName = "RtxAssociated", Level = LogLevel.Debug,
        Message = "RTP transport: RTX SSRC {RtxSsrc} repairs media SSRC {MediaSsrc} (RFC 4588 section 5.3).")]
    public static partial void RtxAssociated(ILogger logger, uint rtxSsrc, uint mediaSsrc);

    [LoggerMessage(EventId = 5856, EventName = "RtxSsrcCollision", Level = LogLevel.Debug,
        Message = "RTP transport: a peer used our RTX SSRC {OldSsrc}; the RTX stream moved to {NewSsrc} and the media stream is unchanged (RFC 4588 section 4).")]
    public static partial void RtxSsrcCollision(ILogger logger, uint oldSsrc, uint newSsrc);

    [LoggerMessage(EventId = 5857, EventName = "RtpCircuitBreakerStopped", Level = LogLevel.Warning,
        Message = "RTP transport: the circuit breaker ({Reason}) stopped RTP (RFC 8083); a restart on the same 5-tuple waits at least {TriggeringInterval}.")]
    public static partial void BreakerStopped(ILogger logger, HPD.Media.Congestion.CircuitBreakerReason reason, TimeSpan triggeringInterval);

    [LoggerMessage(EventId = 5858, EventName = "RtpCircuitBreakerCut", Level = LogLevel.Warning,
        Message = "RTP transport: the circuit breaker ({Reason}) cut the send rate to {ReducedBitrate} bit/s and paused the non-audio encodings (RFC 8083 section 4.3).")]
    public static partial void BreakerCut(ILogger logger, HPD.Media.Congestion.CircuitBreakerReason reason, long reducedBitrate);

    [LoggerMessage(EventId = 5859, EventName = "RtpCircuitBreakerResumed", Level = LogLevel.Debug,
        Message = "RTP transport: the reduced rate resolved the congestion; the circuit breaker's cut is lifted.")]
    public static partial void BreakerResumed(ILogger logger);

    [LoggerMessage(EventId = 5851, EventName = "RtpPacerDropped", Level = LogLevel.Warning,
        Message = "RTP transport: the pacer's {Priority} queue was full; {Count} packets were dropped.")]
    public static partial void PacerDropped(ILogger logger, RtpPacketPriority priority, long count);
}

/// <summary>
/// The instruments of the transport, on the <c>HPD.RealtimeMedia</c> meter (design section 10). There are no observable gauges: a callback gauge on a
/// shared meter would root every transport for the life of the process. Every value is recorded where it changes, outside the transport's locks where the
/// owner of the value allows it, and every tag array is preallocated, so recording allocates nothing.
/// </summary>
internal sealed class RtpTransportMetrics
{
    /// <summary>The meter name shared by every HPD realtime media instrument.</summary>
    public const string MeterName = "HPD.RealtimeMedia";

    private static readonly Meter SharedMeter = new(MeterName);
    private static readonly ConditionalWeakTable<Meter, RtpTransportMetrics> ByMeter = new();

    private static readonly KeyValuePair<string, object?>[] PriorityTags =
    [
        new("hpd.rtp.priority", "audio"),
        new("hpd.rtp.priority", "retransmission"),
        new("hpd.rtp.priority", "video"),
        new("hpd.rtp.priority", "padding")
    ];

    private static readonly KeyValuePair<string, object?>[] RttSourceTags =
    [
        new("hpd.rtp.rtt.source", "sr_rr"),
        new("hpd.rtp.rtt.source", "ice"),
        new("hpd.rtp.rtt.source", "xr"),
        new("hpd.rtp.rtt.source", "default")
    ];

    private static readonly KeyValuePair<string, object?>[] FeedbackTags =
    [
        new("hpd.rtp.feedback", "transport_cc"),
        new("hpd.rtp.feedback", "transport_cc_v2"),
        new("hpd.rtp.feedback", "ccfb")
    ];

    private static readonly KeyValuePair<string, object?>[] BreakerReasonTags =
    [
        new("hpd.rtp.circuit_breaker.reason", "none"),
        new("hpd.rtp.circuit_breaker.reason", "rtcp_timeout"),
        new("hpd.rtp.circuit_breaker.reason", "media_timeout"),
        new("hpd.rtp.circuit_breaker.reason", "congestion")
    ];

    private RtpTransportMetrics(Meter meter)
    {
        UnknownSsrcDropped = meter.CreateCounter<long>(
            "hpd.rtp.unknown_ssrc.dropped",
            "{packet}",
            "RTP packets of SSRCs no description, mapping, MID, or payload type named in time.");
        PacerQueueBytes = meter.CreateUpDownCounter<long>(
            "hpd.rtp.pacer.queue_bytes",
            "By",
            "Bytes waiting in the pacer's retransmission, video, and padding queues. Audio is never queued.");
        PacerDropped = meter.CreateCounter<long>(
            "hpd.rtp.pacer.dropped",
            "{packet}",
            "RTP packets the pacer dropped because a class's queue was full, by class.");
        Retransmitted = meter.CreateCounter<long>(
            "hpd.rtp.retransmitted",
            "{packet}",
            "RTP packets resent for generic NACKs.");
        BandwidthTarget = meter.CreateHistogram<long>(
            "hpd.rtp.bandwidth.target",
            "bit/s",
            "The congestion controller's target bitrate, recorded when the bandwidth estimate changed enough to raise BandwidthChanged.");
        BandwidthPacing = meter.CreateHistogram<long>(
            "hpd.rtp.bandwidth.pacing",
            "bit/s",
            "The pacer's rate, recorded when the bandwidth estimate changed enough to raise BandwidthChanged.");
        RoundTrip = meter.CreateHistogram<double>(
            "hpd.rtp.rtt",
            "ms",
            "The round trip time the transport uses, recorded when it or its source changes; hpd.rtp.rtt.source is sr_rr, ice, xr, or default.");
        NackSent = meter.CreateCounter<long>(
            "hpd.rtp.nack.sent",
            "{packet}",
            "Generic NACK packets the transport queued for its receivers' losses.");
        NackReceived = meter.CreateCounter<long>(
            "hpd.rtp.nack.received",
            "{packet}",
            "Generic NACK packets that named one of the transport's senders.");
        RtxSent = meter.CreateCounter<long>(
            "hpd.rtp.rtx.sent",
            "{packet}",
            "RTP packets resent on an RTX stream (RFC 4588).");
        RtxReceived = meter.CreateCounter<long>(
            "hpd.rtp.rtx.received",
            "{packet}",
            "Authenticated packets that arrived on an RTX stream, repairs and padding alike.");
        PaddingBytes = meter.CreateCounter<long>(
            "hpd.rtp.padding.bytes",
            "By",
            "Bytes of padding and probe packets the transport built and sent to fill the pacer's padding and probe requests.");
        ProbeClusters = meter.CreateCounter<long>(
            "hpd.rtp.probe.clusters",
            "{cluster}",
            "Probe clusters whose first packet was sent.");
        FeedbackSent = meter.CreateCounter<long>(
            "hpd.rtp.feedback.sent",
            "{packet}",
            "Congestion control feedback packets sent, by mechanism: transport_cc, transport_cc_v2, or ccfb.");
        CircuitBreakerTripped = meter.CreateCounter<long>(
            "hpd.rtp.circuit_breaker.tripped",
            "{trip}",
            "Times the RFC 8083 circuit breaker cut the send rate or stopped the transport, by reason: rtcp_timeout, media_timeout, or congestion.");
    }

    public Counter<long> UnknownSsrcDropped { get; }

    public UpDownCounter<long> PacerQueueBytes { get; }

    public Counter<long> PacerDropped { get; }

    public Counter<long> Retransmitted { get; }

    public Histogram<long> BandwidthTarget { get; }

    public Histogram<long> BandwidthPacing { get; }

    public Histogram<double> RoundTrip { get; }

    public Counter<long> NackSent { get; }

    public Counter<long> NackReceived { get; }

    public Counter<long> RtxSent { get; }

    public Counter<long> RtxReceived { get; }

    public Counter<long> PaddingBytes { get; }

    public Counter<long> ProbeClusters { get; }

    public Counter<long> FeedbackSent { get; }

    public Counter<long> CircuitBreakerTripped { get; }

    public static RtpTransportMetrics Get(IMeterFactory? meterFactory)
    {
        Meter meter = meterFactory is null ? SharedMeter : meterFactory.Create(new MeterOptions(MeterName));
        return ByMeter.GetValue(meter, static m => new RtpTransportMetrics(m));
    }

    public static KeyValuePair<string, object?> Tag(RtpPacketPriority priority) => PriorityTags[(int)priority];

    /// <summary>Gets the tag of a round trip source: 0 for SR/RR, 1 for ICE, 2 for XR, 3 for the default.</summary>
    public static KeyValuePair<string, object?> RttSourceTag(int source) => RttSourceTags[source];

    /// <summary>Gets the tag of a feedback mechanism that is not <see cref="RtpFeedbackMechanism.None"/>.</summary>
    public static KeyValuePair<string, object?> FeedbackTag(RtpFeedbackMechanism mechanism) => FeedbackTags[(int)mechanism - 1];

    public static KeyValuePair<string, object?> BreakerReasonTag(HPD.Media.Congestion.CircuitBreakerReason reason) => BreakerReasonTags[(int)reason];
}
