#nullable enable

using HPD.Calls;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.WebRTC;

/// <summary>
/// The logger categories and events of WebRTC calls. Each category names the type whose work it reports, so an application
/// filters by type (for example <c>"HPD.Calls.WebRTC.WebRtcCall": "Debug"</c>). Loggers come from
/// <see cref="WebRtcCallOptions.LoggerFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Event ids.</b> WebRTC owns the event id range 5000-5199, the audio pipeline 5200-5399, the RTP transport 5800-5899, and the video pipeline 7200-7299; no other package uses them:
/// </para>
/// <list type="table">
/// <listheader><term>Ids</term><description>Area</description></listheader>
/// <item><term>5000-5049</term><description>The signaling endpoint (<see cref="WebRtcCallEndpoint"/>).</description></item>
/// <item><term>5050-5149</term><description>WebRTC calls (<see cref="WebRtcCall"/>).</description></item>
/// <item><term>5150-5199</term><description>ICE candidate gathering (<c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>).</description></item>
/// <item><term>5200-5399</term><description>Audio pipelines (<c>HPD.Audio.Rtp.AudioPipeline</c>).</description></item>
/// <item><term>5800-5899</term><description>RTP transports (<c>HPD.Media.RtpTransport.*</c>).</description></item>
/// <item><term>7200-7299</term><description>Video pipelines (<c>HPD.Video.Pipeline.VideoPipeline</c>).</description></item>
/// </list>
/// <para>
/// <b>Levels.</b> Information reports a call restarted by its client and the endpoint stopping; Warning reports a failed
/// DTLS handshake and a failed ICE restart; Debug reports offers, renegotiations, candidate gathering, and ICE state.
/// No event is written per media packet.
/// </para>
/// <para>
/// <b>Personal data.</b> A caller's identity (<see cref="CallParty"/>) appears only at Debug. Addresses of
/// candidates and paths appear only at Debug. Certificates, fingerprints, ICE passwords, and SRTP keys are never written.
/// </para>
/// </remarks>
internal static partial class WebRtcLog
{
    /// <summary>The category of <see cref="WebRtcCallEndpoint"/>.</summary>
    public const string EndpointCategory = "HPD.Calls.WebRTC.WebRtcCallEndpoint";

    /// <summary>The category of <see cref="WebRtcCall"/>.</summary>
    public const string CallCategory = "HPD.Calls.WebRTC.WebRtcCall";

    // The endpoint: 5000-5049.

    [LoggerMessage(EventId = 5000, EventName = "WebRtcOfferAnswered", Level = LogLevel.Debug,
        Message = "WebRTC offer answered: call {CallId} admitted.")]
    public static partial void OfferAnswered(ILogger logger, string callId);

    [LoggerMessage(EventId = 5001, EventName = "WebRtcCallerIdentified", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId} is from {Caller}.")]
    public static partial void CallerIdentified(ILogger logger, string callId, CallParty caller);

    [LoggerMessage(EventId = 5002, EventName = "WebRtcCallRestarted", Level = LogLevel.Information,
        Message = "WebRTC call {CallId} restarted by its client (restart_pc): the old call ended and a new one takes its id.")]
    public static partial void CallRestarted(ILogger logger, string callId);

    [LoggerMessage(EventId = 5003, EventName = "WebRtcOfferRenegotiated", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: a new offer renegotiated the running call.")]
    public static partial void OfferRenegotiated(ILogger logger, string callId);

    [LoggerMessage(EventId = 5004, EventName = "WebRtcOfferRefused", Level = LogLevel.Debug,
        Message = "WebRTC offer for {CallId} refused: {Failure}.")]
    public static partial void OfferRefused(ILogger logger, string callId, CallFailure failure, Exception exception);

    [LoggerMessage(EventId = 5005, EventName = "WebRtcOfferAfterStop", Level = LogLevel.Debug,
        Message = "WebRTC offer refused: the endpoint is stopped.")]
    public static partial void OfferAfterStop(ILogger logger);

    [LoggerMessage(EventId = 5007, EventName = "WebRtcHangUpReceived", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: the client hung up.")]
    public static partial void HangUpReceived(ILogger logger, string callId);

    [LoggerMessage(EventId = 5008, EventName = "WebRtcEndpointStopped", Level = LogLevel.Information,
        Message = "WebRTC endpoint stopped; {CallCount} running calls ended.")]
    public static partial void EndpointStopped(ILogger logger, int callCount);

    [LoggerMessage(EventId = 5009, EventName = "WebRtcCallAdmittedAfterStop", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId} finished setting up after the endpoint stopped; it is ended.")]
    public static partial void CallAdmittedAfterStop(ILogger logger, string callId);

    // Calls: 5050-5149.

    [LoggerMessage(EventId = 5010, EventName = "WebRtcResumeDenied", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: a request without the token of the call's client was refused.")]
    public static partial void ResumeDenied(ILogger logger, string callId);

    [LoggerMessage(EventId = 5050, EventName = "WebRtcCandidatesGathered", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: gathered {HostCount} host, {ServerReflexiveCount} server-reflexive, and {RelayCount} relay candidates in {ElapsedMilliseconds:F0} ms.")]
    public static partial void CandidatesGathered(ILogger logger, string callId, int hostCount, int serverReflexiveCount, int relayCount, double elapsedMilliseconds);

    [LoggerMessage(EventId = 5051, EventName = "WebRtcGatheringTimedOut", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: candidate gathering ran past {Timeout}; the description carries the {Count} candidates found.")]
    public static partial void GatheringTimedOut(ILogger logger, string callId, TimeSpan timeout, int count);

    [LoggerMessage(EventId = 5052, EventName = "WebRtcIceConnected", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: ICE connected from {LocalEndPoint} to {RemoteEndPoint}.")]
    public static partial void IceConnected(ILogger logger, string callId, System.Net.IPEndPoint localEndPoint, System.Net.IPEndPoint remoteEndPoint);

    [LoggerMessage(EventId = 5053, EventName = "WebRtcIceFailed", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: ICE found no working candidate pair.")]
    public static partial void IceFailed(ILogger logger, string callId, Exception exception);

    [LoggerMessage(EventId = 5054, EventName = "WebRtcDtlsFailed", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: the DTLS-SRTP handshake failed ({Failure}).")]
    public static partial void DtlsFailed(ILogger logger, string callId, CallFailure failure, Exception exception);

    [LoggerMessage(EventId = 5055, EventName = "WebRtcMediaStarted", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: DTLS-SRTP keyed as the DTLS {Role}; media started.")]
    public static partial void MediaStarted(ILogger logger, string callId, HPD.Media.Transport.DtlsRole role);

    [LoggerMessage(EventId = 5056, EventName = "WebRtcPathDegraded", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: ICE consent checks are failing; the call is disconnected until they recover.")]
    public static partial void PathDegraded(ILogger logger, string callId);

    [LoggerMessage(EventId = 5057, EventName = "WebRtcPathRecovered", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: ICE consent recovered.")]
    public static partial void PathRecovered(ILogger logger, string callId);

    [LoggerMessage(EventId = 5058, EventName = "WebRtcConsentExpired", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: ICE consent expired; the call fails.")]
    public static partial void ConsentExpired(ILogger logger, string callId);

    [LoggerMessage(EventId = 5064, EventName = "WebRtcCallCircuitBreakerStopped", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: the circuit breaker stopped the media; the call fails.")]
    public static partial void MediaCongested(ILogger logger, string callId);

    [LoggerMessage(EventId = 5059, EventName = "WebRtcIceRestartStarted", Level = LogLevel.Information,
        Message = "WebRTC call {CallId}: the peer restarted ICE; media stays on the old path until the new one connects.")]
    public static partial void IceRestartStarted(ILogger logger, string callId);

    [LoggerMessage(EventId = 5060, EventName = "WebRtcIceRestartCompleted", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: the ICE restart moved the call to a new path.")]
    public static partial void IceRestartCompleted(ILogger logger, string callId);

    [LoggerMessage(EventId = 5061, EventName = "WebRtcIceRestartFailed", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: the ICE restart found no working path; the call stays on its old path while consent holds.")]
    public static partial void IceRestartFailed(ILogger logger, string callId);

    [LoggerMessage(EventId = 5062, EventName = "WebRtcRenegotiated", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: renegotiated (receiving {CanReceive}, sending {CanSend}).")]
    public static partial void Renegotiated(ILogger logger, string callId, bool canReceive, bool canSend);

    [LoggerMessage(EventId = 5063, EventName = "WebRtcAnswerApplied", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: negotiated audio (receiving {CanReceive}, sending {CanSend}); connecting.")]
    public static partial void Negotiated(ILogger logger, string callId, bool canReceive, bool canSend);

    [LoggerMessage(EventId = 5068, EventName = "WebRtcWaitingForReturn", Level = LogLevel.Information,
        Message = "WebRTC call {CallId}: the connection to the peer is over; the call waits {Seconds:F0} s for it to return.")]
    public static partial void WaitingForReturn(ILogger logger, string callId, double seconds);

    [LoggerMessage(EventId = 5069, EventName = "WebRtcCallReturning", Level = LogLevel.Debug,
        Message = "WebRTC call {CallId}: the peer returns with a new connection.")]
    public static partial void CallReturning(ILogger logger, string callId);

    [LoggerMessage(EventId = 5070, EventName = "WebRtcCallReturned", Level = LogLevel.Information,
        Message = "WebRTC call {CallId}: the peer returned; the call goes on over the new connection.")]
    public static partial void CallReturned(ILogger logger, string callId);

    [LoggerMessage(EventId = 5071, EventName = "WebRtcReturnFailed", Level = LogLevel.Information,
        Message = "WebRTC call {CallId}: the new connection of the returning peer failed; the call stays as it was.")]
    public static partial void ReturnFailed(ILogger logger, string callId, Exception exception);

    [LoggerMessage(EventId = 5067, EventName = "WebRtcScreenSoundFailed", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: the screen's sound could not start; the call goes on without it.")]
    public static partial void ScreenSoundFailed(ILogger logger, string callId, Exception exception);

    [LoggerMessage(EventId = 5065, EventName = "WebRtcVideoRequestValueIgnored", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: a value of the peer's video request is out of bounds and ignored (sizes 16 to 8192, frame rates 0.1 to 120).")]
    public static partial void VideoRequestValueIgnored(ILogger logger, string callId);

    [LoggerMessage(EventId = 5066, EventName = "WebRtcVideoControlFlooded", Level = LogLevel.Warning,
        Message = "WebRTC call {CallId}: the peer sent more than {Limit} control messages within a second; the control channel is closed.")]
    public static partial void VideoControlFlooded(ILogger logger, string callId, int limit);
}
