#nullable enable

using System.Net;
using HPD.Media.Sip;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Sip;

/// <summary>
/// The logger categories and log events of SIP endpoints and SIP calls (<c>[LoggerMessage]</c> source generation, stable
/// event ids).
/// </summary>
/// <remarks>
/// <para>
/// <b>Event ids.</b> HPD.Audio.Sip owns the event id range 3000-3299; no other package uses it. Each area takes a block:
/// </para>
/// <list type="table">
/// <listheader><term>Ids</term><description>Area</description></listheader>
/// <item><term>3000-3049</term><description>Endpoint lifecycle: started (with the configuration summary), stopped, shutdown faults.</description></item>
/// <item><term>3050-3099</term><description>Startup configuration checks and configuration faults found at run time.</description></item>
/// <item><term>3100-3149</term><description>Trunks: registered, unregistered, registration failures.</description></item>
/// <item><term>3150-3199</term><description>Incoming calls: admission, refusals, decisions, authentication limits.</description></item>
/// <item><term>3200-3249</term><description>Outbound calls and transfers.</description></item>
/// <item><term>3250-3299</term><description>SIP calls (category <c>HPD.Audio.Sip.SipAudioCall</c>).</description></item>
/// </list>
/// <para>
/// <b>Personal data and secrets.</b> Events at Information and above carry no phone numbers or URIs unless
/// <see cref="SipEndpointOptions.LogCallerIdentity"/> is set: they name the endpoint, a trunk, a route, a call id, a SIP
/// Call-ID, a status code, or an address. Passwords, digest responses, and keys are never written.
/// </para>
/// </remarks>
internal static partial class SipEndpointLog
{
    /// <summary>The category of endpoint events.</summary>
    public const string EndpointCategory = "HPD.Audio.Sip.SipEndpoint";

    /// <summary>The category of call events.</summary>
    public const string CallCategory = "HPD.Audio.Sip.SipAudioCall";

    // ---- 3000-3049: lifecycle ----

    [LoggerMessage(EventId = 3000, EventName = "SipEndpointStarted", Level = LogLevel.Information,
        Message = "SIP endpoint {Endpoint} started. Listeners: {Listeners}. Media: {Media}. Trunks: {Trunks}. Limits: {Limits}.")]
    public static partial void Started(ILogger logger, string endpoint, string listeners, string media, string trunks, string limits);

    [LoggerMessage(EventId = 3001, EventName = "SipEndpointStopped", Level = LogLevel.Information,
        Message = "SIP endpoint {Endpoint} stopped.")]
    public static partial void Stopped(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 3010, EventName = "SipEndpointCallsEndedUncleanly", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: ending its calls at shutdown did not finish cleanly.")]
    public static partial void CallsEndedUncleanly(ILogger logger, Exception exception, string endpoint);

    [LoggerMessage(EventId = 3011, EventName = "SipEndpointShutdownStepFailed", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: {Step} failed at shutdown.")]
    public static partial void ShutdownStepFailed(ILogger logger, Exception exception, string endpoint, string step);

    // ---- 3050-3099: configuration checks ----

    [LoggerMessage(EventId = 3050, EventName = "SipNoPublicAddress", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: {Where} is a wildcard or private address, trunk {Trunk} is on the public internet, and no public address is set. Calls will connect without audio; set PublicAddress.")]
    public static partial void NoPublicAddress(ILogger logger, string endpoint, string where, string trunk);

    [LoggerMessage(EventId = 3051, EventName = "SipPrivateAdvertisedAddress", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the advertised media address {AdvertisedAddress} of {Owner} is private, carrier-grade NAT, or link-local, while trunk {Trunk} is on the public internet. Calls will connect without audio; set PublicAddress or AdvertisedAddress to the public address.")]
    public static partial void PrivateAdvertisedAddress(ILogger logger, string endpoint, IPAddress advertisedAddress, string owner, string trunk);

    [LoggerMessage(EventId = 3052, EventName = "SipOpenToAnyCaller", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: AcceptCallsWithoutTrunk is on and the {Protocol} listener on {EndPoint} is not loopback. Anyone who reaches the port can call.")]
    public static partial void OpenToAnyCaller(ILogger logger, string endpoint, SipTransportProtocol protocol, IPEndPoint endPoint);

    [LoggerMessage(EventId = 3053, EventName = "SipNoMediaPortRange", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the media of {Owner} binds a wildcard address with no port range. Firewalls need a fixed range; set Ports.")]
    public static partial void NoMediaPortRange(ILogger logger, string endpoint, string owner);

    [LoggerMessage(EventId = 3054, EventName = "SipTrunkTransportNotListening", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: trunk {Trunk} uses {Transport}, but no {Transport} listener is configured. Requests the trunk sends over {Transport} have nowhere to arrive, and responses over a connection the endpoint opened are lost when it closes.")]
    public static partial void TrunkTransportNotListening(ILogger logger, string endpoint, string trunk, SipTransportProtocol transport);

    [LoggerMessage(EventId = 3060, EventName = "SipRingNeedsAdmittedHandlerStart", Level = LogLevel.Error,
        Message = "SIP endpoint {Endpoint}: the incoming call decision returned Ring, but the host starts handlers only once a call connects (HandlerStart = Connected), so nothing could answer the ringing call. The INVITE (SIP Call-ID {SipCallId}) is refused with 500. Set AudioCallHostOptions.HandlerStart to Admitted to ring calls and answer them from the handler, or return Answer.")]
    public static partial void RingNeedsAdmittedHandlerStart(ILogger logger, string endpoint, string sipCallId);

    [LoggerMessage(EventId = 3061, EventName = "SipRingNeedsAdmittedHandlerStartAgain", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: another Ring decision under HandlerStart = Connected; the INVITE (SIP Call-ID {SipCallId}) is refused with 500.")]
    public static partial void RingNeedsAdmittedHandlerStartAgain(ILogger logger, string endpoint, string sipCallId);

    // ---- 3100-3149: trunks ----

    [LoggerMessage(EventId = 3100, EventName = "SipTrunkRegistered", Level = LogLevel.Information,
        Message = "SIP endpoint {Endpoint}: trunk {Trunk} registered.")]
    public static partial void TrunkRegistered(ILogger logger, string endpoint, string trunk);

    [LoggerMessage(EventId = 3101, EventName = "SipTrunkUnregistered", Level = LogLevel.Information,
        Message = "SIP endpoint {Endpoint}: trunk {Trunk} unregistered.")]
    public static partial void TrunkUnregistered(ILogger logger, string endpoint, string trunk);

    [LoggerMessage(EventId = 3102, EventName = "SipTrunkRegistrationFailed", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: trunk {Trunk} did not register ({StatusCode}); retrying with backoff.")]
    public static partial void TrunkRegistrationFailed(ILogger logger, string endpoint, string trunk, int statusCode);

    [LoggerMessage(EventId = 3103, EventName = "SipTrunkRegistrationLost", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: trunk {Trunk} lost its registration ({StatusCode}); retrying with backoff.")]
    public static partial void TrunkRegistrationLost(ILogger logger, string endpoint, string trunk, int? statusCode);

    // ---- 3150-3199: incoming calls ----

    [LoggerMessage(EventId = 3150, EventName = "SipIncomingCallAdmitted",
        Message = "SIP endpoint {Endpoint}: incoming call {CallId} (SIP Call-ID {SipCallId}) from {Caller} to {Called} on {Route}.")]
    public static partial void IncomingCallAdmitted(ILogger logger, LogLevel level, string endpoint, string callId, string sipCallId, string caller, string called, string route);

    [LoggerMessage(EventId = 3151, EventName = "SipIncomingCallRefused", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: an INVITE (SIP Call-ID {SipCallId}) from {RemoteEndPoint} is refused with {StatusCode}.")]
    public static partial void IncomingCallRefused(ILogger logger, string endpoint, string sipCallId, IPEndPoint remoteEndPoint, int statusCode);

    [LoggerMessage(EventId = 3152, EventName = "SipIncomingCallDecisionTimedOut", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the incoming call decision took longer than {DecisionTimeout}; the INVITE is answered 500.")]
    public static partial void DecisionTimedOut(ILogger logger, string endpoint, TimeSpan decisionTimeout);

    [LoggerMessage(EventId = 3153, EventName = "SipIncomingCallDecisionFailed", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the incoming call decision failed; the INVITE is answered 500.")]
    public static partial void DecisionFailed(ILogger logger, Exception exception, string endpoint);

    [LoggerMessage(EventId = 3154, EventName = "SipMediaPortsExhausted", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: no media port is free; an incoming call is refused with 503.")]
    public static partial void MediaPortsExhausted(ILogger logger, Exception exception, string endpoint);

    [LoggerMessage(EventId = 3155, EventName = "SipSourceOverAuthenticationLimit", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: {RemoteAddress} is over its authentication limit ({MaxFailures} in {Window}); it gets 403 without a challenge. Further hits from it are counted silently for one minute.")]
    public static partial void SourceOverAuthenticationLimit(ILogger logger, string endpoint, IPAddress remoteAddress, int maxFailures, TimeSpan window);

    [LoggerMessage(EventId = 3156, EventName = "SipIncomingCallDecided", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: the incoming call (SIP Call-ID {SipCallId}) is decided {Decision}.")]
    public static partial void IncomingCallDecided(ILogger logger, string endpoint, string sipCallId, SipCallDecisionKind decision);

    [LoggerMessage(EventId = 3157, EventName = "SipIncomingCallAuthenticationRefused", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: an INVITE from {RemoteAddress} failed authentication ({Verification}).")]
    public static partial void AuthenticationRefused(ILogger logger, string endpoint, IPAddress remoteAddress, string verification);

    // ---- 3200-3249: outbound calls and transfers ----

    [LoggerMessage(EventId = 3200, EventName = "SipOutboundCallPlaced",
        Message = "SIP endpoint {Endpoint}: placing call {CallId} (SIP Call-ID {SipCallId}) from {Caller} to {Called} on {Route}.")]
    public static partial void OutboundCallPlaced(ILogger logger, LogLevel level, string endpoint, string callId, string sipCallId, string caller, string called, string route);

    [LoggerMessage(EventId = 3201, EventName = "SipOutboundCallRefused", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: a call on {Route} is refused before it is sent ({Reason}).")]
    public static partial void OutboundCallRefused(ILogger logger, string endpoint, string route, string reason);

    [LoggerMessage(EventId = 3202, EventName = "SipDigitsAfterAnswerFailed", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: sending digits after answer on call {CallId} failed.")]
    public static partial void DigitsAfterAnswerFailed(ILogger logger, Exception exception, string endpoint, string callId);

    [LoggerMessage(EventId = 3210, EventName = "SipReferRefused", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: a REFER on call {CallId} names a target the endpoint cannot call; it is refused with 400.")]
    public static partial void ReferRefused(ILogger logger, string endpoint, string callId);

    [LoggerMessage(EventId = 3215, EventName = "SipReferRefusedDetail", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: why the REFER on call {CallId} was refused.")]
    public static partial void ReferRefusedDetail(ILogger logger, Exception exception, string endpoint, string callId);

    [LoggerMessage(EventId = 3211, EventName = "SipTransferCallNotPlaced", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the new call of a transfer of call {CallId} could not be placed.")]
    public static partial void TransferCallNotPlaced(ILogger logger, Exception exception, string endpoint, string callId);

    [LoggerMessage(EventId = 3212, EventName = "SipTransferFailed", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the transfer of call {CallId} failed.")]
    public static partial void TransferFailed(ILogger logger, Exception exception, string endpoint, string callId);

    [LoggerMessage(EventId = 3213, EventName = "SipTransferDecisionFailed", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: the transfer decision for call {CallId} failed or took too long; the REFER is answered 500.")]
    public static partial void TransferDecisionFailed(ILogger logger, Exception exception, string endpoint, string callId);

    [LoggerMessage(EventId = 3214, EventName = "SipTransferAccepted", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: a transfer of call {CallId} is accepted; placing the new call.")]
    public static partial void TransferAccepted(ILogger logger, string endpoint, string callId);

    [LoggerMessage(EventId = 3220, EventName = "SipCallOperationFailed", Level = LogLevel.Debug,
        Message = "SIP endpoint {Endpoint}: {Operation} of call {CallId} failed.")]
    public static partial void CallOperationFailed(ILogger logger, Exception? exception, string endpoint, string operation, string callId);

    [LoggerMessage(EventId = 3221, EventName = "SipCallEndedUncleanly", Level = LogLevel.Warning,
        Message = "SIP endpoint {Endpoint}: call {CallId} did not end cleanly.")]
    public static partial void CallEndedUncleanly(ILogger logger, Exception exception, string endpoint, string callId);

    // ---- 3250-3299: SIP calls ----

    [LoggerMessage(EventId = 3250, EventName = "SipCallSessionDisposeFailed", Level = LogLevel.Warning,
        Message = "SIP call {CallId}: disposing the session failed.")]
    public static partial void SessionDisposeFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 3251, EventName = "SipCallEventLoopFailed", Level = LogLevel.Error,
        Message = "SIP call {CallId}: the session event loop failed; the call is hung up.")]
    public static partial void EventLoopFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 3252, EventName = "SipCallRekeyThrottled", Level = LogLevel.Warning,
        Message = "SIP call {CallId}: SRTP keys expired again within {MinRekeyInterval} of the last rekey; not re-INVITEing again yet.")]
    public static partial void RekeyThrottled(ILogger logger, string callId, TimeSpan minRekeyInterval);

    [LoggerMessage(EventId = 3253, EventName = "SipCallMediaReleaseFailed", Level = LogLevel.Warning,
        Message = "SIP call: releasing its media ports failed.")]
    public static partial void MediaReleaseFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3254, EventName = "SipCallEarlyAnswerFailed", Level = LogLevel.Warning,
        Message = "SIP call {CallId}: completing the early answer failed.")]
    public static partial void EarlyAnswerFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 3255, EventName = "SipCallMediaWorkFailed", Level = LogLevel.Warning,
        Message = "SIP call {CallId}: media work failed.")]
    public static partial void MediaWorkFailed(ILogger logger, Exception? exception, string callId);
}
