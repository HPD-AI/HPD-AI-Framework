#nullable enable

using System.Diagnostics.Metrics;
using System.Net;
using HPD.Media.Congestion;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC;

/// <summary>
/// Log events of <see cref="WebRtcPeerConnection"/> (category <c>HPD.Media.WebRTC.WebRtcPeerConnection</c>): ids 5710-5726 and 5729-5737
/// and 5750-5754 (data channels, rejected descriptions, DTLS close), in the peer connection range 5700-5799 (5700-5709 are TURN over TCP and TLS, 5738-5749
/// ICE-TCP). The SCTP association logs under <c>HPD.Media.Sctp.SctpAssociation</c> (5600-5699). Transceivers, offers and answers, ICE
/// connection and restarts, and DTLS. Nothing is logged per packet; the RTP transport logs unknown SSRCs (events 5800-5899). ICE passwords, certificates, fingerprints and keys are never
/// written; addresses appear only at Debug.
/// </summary>
internal static partial class WebRtcPeerConnectionLog
{
    public const string Category = "HPD.Media.WebRTC.WebRtcPeerConnection";

    [LoggerMessage(EventId = 5710, EventName = "WebRtcTransceiverAdded", Level = LogLevel.Debug,
        Message = "Peer connection: transceiver {Mid} added ({Direction}, local SSRC {LocalSsrc}).")]
    public static partial void TransceiverAdded(ILogger logger, string mid, SdpMediaDirection direction, uint localSsrc);

    [LoggerMessage(EventId = 5711, EventName = "WebRtcTransceiverStopped", Level = LogLevel.Debug,
        Message = "Peer connection: transceiver {Mid} stopped; its m-line is rejected from the next description on.")]
    public static partial void TransceiverStopped(ILogger logger, string mid);

    [LoggerMessage(EventId = 5712, EventName = "WebRtcRemoteTransceiverOffered", Level = LogLevel.Debug,
        Message = "Peer connection: the remote offer adds audio m-line {Mid}; it is answered {Direction} unless accepted (common codec: {Acceptable}).")]
    public static partial void RemoteTransceiverOffered(ILogger logger, string mid, SdpMediaDirection direction, bool acceptable);

    [LoggerMessage(EventId = 5713, EventName = "WebRtcOfferCreated", Level = LogLevel.Debug,
        Message = "Peer connection: offer {OfferId} created with {SectionCount} m-lines (ICE restart: {IceRestart}).")]
    public static partial void OfferCreated(ILogger logger, long offerId, int sectionCount, bool iceRestart);

    [LoggerMessage(EventId = 5714, EventName = "WebRtcPeerAnswerApplied", Level = LogLevel.Debug,
        Message = "Peer connection: the answer to offer {OfferId} is applied (media generation {Generation}).")]
    public static partial void AnswerApplied(ILogger logger, long offerId, ulong generation);

    [LoggerMessage(EventId = 5715, EventName = "WebRtcAnswerIgnored", Level = LogLevel.Debug,
        Message = "Peer connection: an answer to offer {OfferId} is ignored ({Status}); the latest offer is {LatestOfferId}.")]
    public static partial void AnswerIgnored(ILogger logger, long? offerId, WebRtcSessionStatus status, long latestOfferId);

    [LoggerMessage(EventId = 5716, EventName = "WebRtcRemoteOfferApplied", Level = LogLevel.Debug,
        Message = "Peer connection: a remote offer with {SectionCount} m-lines is applied (ICE restart: {IceRestart}).")]
    public static partial void RemoteOfferApplied(ILogger logger, int sectionCount, bool iceRestart);

    [LoggerMessage(EventId = 5717, EventName = "WebRtcAnswerCreated", Level = LogLevel.Debug,
        Message = "Peer connection: answer created (media generation {Generation}, {AcceptedCount} audio m-lines accepted).")]
    public static partial void AnswerCreated(ILogger logger, ulong generation, int acceptedCount);

    [LoggerMessage(EventId = 5718, EventName = "WebRtcRemoteOfferGlare", Level = LogLevel.Debug,
        Message = "Peer connection: a remote offer collided with local offer {OfferId}; {Outcome}.")]
    public static partial void Glare(ILogger logger, long offerId, string outcome);

    [LoggerMessage(EventId = 5719, EventName = "WebRtcNegotiationNeeded", Level = LogLevel.Debug,
        Message = "Peer connection: negotiation needed ({PendingRequests} requests coalesced).")]
    public static partial void NegotiationNeeded(ILogger logger, int pendingRequests);

    [LoggerMessage(EventId = 5720, EventName = "WebRtcPeerIceConnected", Level = LogLevel.Debug,
        Message = "Peer connection: ICE connected from {LocalEndPoint} to {RemoteEndPoint} as the {Role} agent.")]
    public static partial void IceConnected(ILogger logger, IPEndPoint localEndPoint, IPEndPoint remoteEndPoint, IceRole role);

    [LoggerMessage(EventId = 5721, EventName = "WebRtcDtlsConnected", Level = LogLevel.Debug,
        Message = "Peer connection: DTLS connected as the {Role} with {Profile}; SRTP keyed for every stream.")]
    public static partial void DtlsConnected(ILogger logger, DtlsRole role, SrtpProtectionProfile profile);

    [LoggerMessage(EventId = 5722, EventName = "WebRtcPeerDtlsFailed", Level = LogLevel.Warning,
        Message = "Peer connection: DTLS failed as the {Role}: {Reason}")]
    public static partial void DtlsFailed(ILogger logger, DtlsRole role, string reason, Exception? exception);

    [LoggerMessage(EventId = 5723, EventName = "WebRtcPeerIceFailed", Level = LogLevel.Debug,
        Message = "Peer connection: ICE found no working candidate pair.")]
    public static partial void IceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5724, EventName = "WebRtcPeerIceRestartStarted", Level = LogLevel.Information,
        Message = "Peer connection: ICE restart started by the {Initiator} side; media stays on the old path until the new one is selected.")]
    public static partial void IceRestartStarted(ILogger logger, string initiator);

    [LoggerMessage(EventId = 5725, EventName = "WebRtcPeerIceRestartCompleted", Level = LogLevel.Debug,
        Message = "Peer connection: the ICE restart selected {RemoteEndPoint}; media moved to the new path.")]
    public static partial void IceRestartCompleted(ILogger logger, IPEndPoint remoteEndPoint);

    [LoggerMessage(EventId = 5726, EventName = "WebRtcPeerIceRestartFailed", Level = LogLevel.Warning,
        Message = "Peer connection: the ICE restart found no working path; media stays on the old path while its consent holds.")]
    public static partial void IceRestartFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5730, EventName = "WebRtcRemoteSsrcMapped", Level = LogLevel.Debug,
        Message = "Peer connection: remote SSRC {Ssrc} mapped to m-line {Mid} by signaling.")]
    public static partial void RemoteSsrcMapped(ILogger logger, uint ssrc, string mid);

    [LoggerMessage(EventId = 5731, EventName = "WebRtcPeerConsentDegraded", Level = LogLevel.Debug,
        Message = "Peer connection: ICE consent checks are failing; disconnected until they recover.")]
    public static partial void ConsentDegraded(ILogger logger);

    [LoggerMessage(EventId = 5732, EventName = "WebRtcPeerConsentRecovered", Level = LogLevel.Debug,
        Message = "Peer connection: ICE consent recovered.")]
    public static partial void ConsentRecovered(ILogger logger);

    [LoggerMessage(EventId = 5733, EventName = "WebRtcPeerConsentExpired", Level = LogLevel.Debug,
        Message = "Peer connection: ICE consent expired; the connection failed.")]
    public static partial void ConsentExpired(ILogger logger);

    [LoggerMessage(EventId = 5734, EventName = "WebRtcPeerConnectionClosed", Level = LogLevel.Debug,
        Message = "Peer connection closed: {TransceiverCount} transceivers, {DroppedUnknown} RTP packets of unknown SSRCs dropped, {Retransmitted} packets retransmitted (RTP transport counters).")]
    public static partial void Closed(ILogger logger, int transceiverCount, long droppedUnknown, long retransmitted);

    [LoggerMessage(EventId = 5735, EventName = "WebRtcRemoteCandidateIgnored", Level = LogLevel.Debug,
        Message = "Peer connection: a remote candidate is ignored ({Reason}).")]
    public static partial void RemoteCandidateIgnored(ILogger logger, string reason);

    [LoggerMessage(EventId = 5736, EventName = "WebRtcIceServersReplaced", Level = LogLevel.Information,
        Message = "Peer connection: ICE servers replaced ({ServerCount} servers); the next ICE restart gathers from them.")]
    public static partial void IceServersReplaced(ILogger logger, int serverCount);

    [LoggerMessage(EventId = 5752, EventName = "WebRtcDescriptionRejected", Level = LogLevel.Debug,
        Message = "Peer connection: a remote description is invalid and is not applied: {Reason}")]
    public static partial void DescriptionRejected(ILogger logger, string reason);

    [LoggerMessage(EventId = 5750, EventName = "WebRtcSctpStarted", Level = LogLevel.Debug,
        Message = "Peer connection: the data channel section is negotiated; SCTP starts over DTLS (local port {LocalPort}, remote port {RemotePort}, the peer accepts messages up to {RemoteMaxMessageSize} bytes).")]
    public static partial void SctpStarted(ILogger logger, int localPort, int remotePort, long remoteMaxMessageSize);

    [LoggerMessage(EventId = 5751, EventName = "WebRtcDataChannelsUnavailable", Level = LogLevel.Warning,
        Message = "Peer connection: data channels are unavailable: {Reason}.")]
    public static partial void DataChannelsUnavailable(ILogger logger, string reason);

    [LoggerMessage(EventId = 5753, EventName = "WebRtcDtlsRemoteClosed", Level = LogLevel.Information,
        Message = "Peer connection: the peer ended the DTLS association ({CloseKind}: {Reason}); the DTLS transport is closed.")]
    public static partial void DtlsRemoteClosed(ILogger logger, SecureApplicationDataCloseKind closeKind, string reason);

    [LoggerMessage(EventId = 5754, EventName = "WebRtcDtlsDrainFaulted", Level = LogLevel.Debug,
        Message = "Peer connection: reading the DTLS association stopped on an error and the association is not watched further.")]
    public static partial void DtlsDrainFaulted(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5761, EventName = "WebRtcCircuitBreakerStopped", Level = LogLevel.Warning,
        Message = "Peer connection: the circuit breaker stopped the RTP transport ({Reason}, triggering interval {IntervalMilliseconds} ms); the connection carries no media any more.")]
    public static partial void CircuitBreakerStopped(ILogger logger, CircuitBreakerReason reason, double intervalMilliseconds);

    [LoggerMessage(EventId = 5760, EventName = "WebRtcCongestionMechanismNegotiated", Level = LogLevel.Debug,
        Message = "WebRTC: congestion feedback negotiated for the bundle: {Mechanism}.")]
    public static partial void CongestionMechanismNegotiated(ILogger logger, SdpCongestionMechanisms mechanism);

    [LoggerMessage(EventId = 5762, EventName = "WebRtcMediaHeld", Level = LogLevel.Information,
        Message = "The path in use is silent: no RTP is sent until it answers or a restart selects another.")]
    public static partial void MediaHeld(ILogger logger);

    [LoggerMessage(EventId = 5763, EventName = "WebRtcMediaReleased", Level = LogLevel.Information,
        Message = "The path answers again: RTP is sent.")]
    public static partial void MediaReleased(ILogger logger);

    [LoggerMessage(EventId = 5764, EventName = "WebRtcMediaHeldHandlerFailed", Level = LogLevel.Warning,
        Message = "What was to run before or after the media is held failed or took too long.")]
    public static partial void MediaHeldHandlerFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5765, EventName = "WebRtcIceRestartReplaced", Level = LogLevel.Debug,
        Message = "A newer ICE restart replaced the one that was running.")]
    public static partial void IceRestartReplaced(ILogger logger);

    [LoggerMessage(EventId = 5737, EventName = "WebRtcRemoteCandidatesIgnored", Level = LogLevel.Debug,
        Message = "Peer connection: {Count} candidate lines of the remote description are ignored (a transport or TCP type this side does not pair, TCP with ICE-TCP off, or they do not parse); the rest applies.")]
    public static partial void RemoteCandidatesIgnored(ILogger logger, int count);
}

/// <summary>
/// The peer connection instrument on the <c>HPD.RealtimeMedia</c> meter: <c>hpd.webrtc.ice_tcp.pairs</c>, a Counter in
/// <c>{pair}</c> of ICE-TCP pairs by <c>outcome</c>: <c>selected</c>, <c>connect_failed</c>, <c>check_failed</c>,
/// <c>closed</c> (while checking), <c>unused</c> (another pair was selected), and <c>lost</c> (the selected pair's
/// connection, later).
/// </summary>
internal sealed class WebRtcPeerConnectionMetrics
{
    /// <summary>The meter name shared by every HPD realtime media instrument.</summary>
    public const string MeterName = "HPD.RealtimeMedia";

    private static readonly Meter SharedMeter = new(MeterName);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Meter, WebRtcPeerConnectionMetrics> ByMeter = new();

    private WebRtcPeerConnectionMetrics(Meter meter)
    {
        IceTcpPairs = meter.CreateCounter<long>(
            "hpd.webrtc.ice_tcp.pairs",
            "{pair}",
            "ICE-TCP candidate pairs by outcome: selected, connect_failed, check_failed, closed, unused, lost.");
    }

    public Counter<long> IceTcpPairs { get; }

    public static WebRtcPeerConnectionMetrics Get(IMeterFactory? meterFactory)
    {
        Meter meter = meterFactory is null ? SharedMeter : meterFactory.Create(new MeterOptions(MeterName));
        return ByMeter.GetValue(meter, static m => new WebRtcPeerConnectionMetrics(m));
    }
}
