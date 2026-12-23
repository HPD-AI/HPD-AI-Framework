#nullable enable

using System.Globalization;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.Sip;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Calls.Sip;

/// <summary>
/// A phone call over SIP: a trunk, PBX, or SIP device on the far side, signaling through a <see cref="SipInviteSession"/>
/// and audio over RTP. It reaches the same handler as every other call kind: <see cref="CallAudio.Inbound"/> and
/// <see cref="CallAudio.Outbound"/> exist from the start and stay for the whole call, DTMF arrives as RFC 4733 events or
/// SIP INFO, and hang-up from either side ends it.
/// </summary>
/// <remarks>
/// <para>
/// <b>States.</b> The call maps SIP onto <see cref="CallState"/> without new states: an outbound call is
/// <see cref="CallState.Connecting"/> from its INVITE to the 200 and its ACK, with <see cref="Progress"/> reporting
/// <see cref="SipCallProgress.Trying"/>, <see cref="SipCallProgress.Ringing"/>, and <see cref="SipCallProgress.EarlyMedia"/>;
/// an incoming call is <see cref="CallState.New"/> until the application rings, starts early media, or answers, then
/// <see cref="CallState.Connecting"/> until the ACK of its 200. A BYE, CANCEL, or final failure closes it; why is on
/// <see cref="Call.End"/>, <see cref="Call.Failure"/>, and the exact SIP outcome on <see cref="Termination"/>.
/// </para>
/// <para>
/// <b>Audio.</b> Both audio endpoints are created with the call, in the decoding format of the first configured codec, and
/// stay when the media beneath them is replaced (new keys, a new codec, a new path); a codec at another rate is
/// resampled at the call's edge. Outbound audio is dropped until the call connects, or until the application starts early
/// media on an incoming call: an outbound call never sends the application's audio before the 200. Early media of an
/// outbound call (183 with SDP) arrives on <see cref="CallAudio.Inbound"/> from the first fork that sent it; the fork
/// that answers wins.
/// </para>
/// <para>
/// <b>Hold and transfer.</b> <see cref="HoldAsync"/> and <see cref="ResumeAsync"/> re-offer the media
/// (<see cref="SipCallOptions.HoldStyle"/>); the peer's hold is reported by <see cref="IsRemoteHold"/> and
/// <see cref="ReadHoldChangesAsync"/>. Outbound audio stops while this side holds: running playbacks pause, their unplayed
/// audio kept, and go on when the hold ends, so nothing sent during the hold is lost or counted as heard. The media timeout
/// is suspended while either side holds. <see cref="TransferAsync(string, SipTransferOptions?, CancellationToken)"/> transfers blind with
/// REFER and <see cref="TransferAsync(SipCall, SipTransferOptions?, CancellationToken)"/> attended with Replaces.
/// </para>
/// <para>
/// <b>Ending.</b> <see cref="Call.HangUpAsync"/> ends the call the way its state requires: CANCEL while an outbound call
/// rings, a final response to an unanswered incoming call (603; 503 with <c>Retry-After</c> when the host stops), and BYE
/// with <c>Reason: Q.850;cause=16</c> once connected. <see cref="HangUpAsync(SipReason, CancellationToken)"/> sends a chosen
/// Reason. A media timeout ends the call with <c>Reason: Q.850;cause=102</c>, a peer that removes the audio stream with
/// <c>Reason: SIP;cause=488</c>, and <see cref="SipCallOptions.MaxCallDuration"/> with
/// <c>Reason: Q.850;cause=16;text="max duration"</c>.
/// </para>
/// <para>
/// Calls are created by a SIP endpoint: incoming calls from an INVITE it accepted, outbound calls it places through a trunk.
/// The call reads the session's events itself (<see cref="SipInviteSession.ReadEventsAsync"/> has one reader) and owns the
/// session's description handler; <see cref="SipSession"/> remains available for custom requests and headers.
/// </para>
/// </remarks>
public sealed partial class SipCall : RtpCall
{
    private const int MaxRedirects = 3;
    private static readonly SipReason NormalClearing = new("Q.850", 16, null);
    private static readonly SipReason MediaTimeoutReason = new("Q.850", 102, "media timeout");
    private static readonly SipReason MediaCongestedReason = new("Q.850", 42, "switching equipment congestion");
    private static readonly SipReason MaxDurationReason = new("Q.850", 16, "max duration");
    private static readonly SipReason NoAnswerReason = new("Q.850", 19, "no answer");
    private static readonly TimeSpan SignalingCloseWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinRekeyInterval = TimeSpan.FromSeconds(10);

    private readonly SipCallOptions callOptions;
    private readonly TimeProvider time;
    private readonly SipInviteSession session;
    private readonly DescriptionHandler descriptions;
    private readonly SipCallFeed<SipCallProgress> progress = new(SipCallProgress.None);
    private readonly SipCallFeed<SipHoldState> hold = new(default);
    private readonly SipDtmfDeduplicator infoDeduplicator;
    private readonly SemaphoreSlim modifyGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource sessionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object timerGate = new();
    private readonly Task eventLoop;
    private ITimer? maxDurationTimer;
    private ITimer? ringTimeoutTimer;
    private ITimer? dialTimeoutTimer;
    private SipReason? closingReason;
    private Intended? intended;
    private SipUri? redirectContact;
    private Task<SipTransferOutcome>? activeTransfer;
    private Task? outboundAttempt;
    private int connectedOnce;
    private int answering;
    private int rekeying;
    private long lastRekeyTimestamp;
    private readonly ILogger logger;
    private volatile bool dialTimedOut;
    private volatile bool incomingTransferAccepted;
    private long retiredReceived;
    private long retiredDropped;
    private long retiredLost;

    private SipCall(
        string id,
        CallDirection direction,
        CallIdentity identity,
        SipCallOptions options,
        SipRtpMedia media,
        SdesMode sdes,
        bool refusesEverything,
        Func<ISipSessionDescriptionHandler, SipInviteSession> createSession,
        Func<SipInviteSession, SipCallInfo> createInfo,
        ILogger logger)
        : base(id, direction, identity, options)
    {
        this.logger = logger;
        callOptions = options;
        time = options.TimeProvider;
        infoDeduplicator = new SipDtmfDeduplicator(time);
        CreateAudioEndpoints(SipCallMediaBinding.EndpointFormat(options.Codecs), canReceive: true, canSend: true);
        descriptions = new DescriptionHandler(this, options, media, sdes, refusesEverything);
        session = createSession(descriptions);
        Info = createInfo(session);
        if (options.ReceiveInfoDtmf)
        {
            session.InfoHandler = OnInfoAsync;
        }

        eventLoop = Task.Run(RunEventsAsync);
    }

    /// <summary>Gets who the call is from and to, the trunk, and the INVITE.</summary>
    public SipCallInfo Info { get; }

    /// <inheritdoc />
    protected override TimeProvider TimeProvider => time;

    /// <summary>Gets the route name of SIP calls through a trunk: <c>sip:</c> and the trunk's name, or <c>sip</c> without a trunk.</summary>
    /// <param name="trunkName">The trunk's name, or null for calls without a trunk.</param>
    public static string RouteName(string? trunkName) => string.IsNullOrEmpty(trunkName) ? "sip" : "sip:" + trunkName;

    /// <summary>
    /// Gets the SIP session of the call, for what the call does not expose: custom in-dialog requests
    /// (<see cref="SipInviteSession.SendRequestAsync"/>), the dialog, and the INVITE as last sent or received. The call owns
    /// the session's events and its description handler.
    /// </summary>
    public SipInviteSession SipSession => session;

    /// <summary>Gets how far the call has come before it connected (<see cref="SipCallProgress"/>).</summary>
    public SipCallProgress Progress => progress.Current;

    /// <summary>Gets whether this side holds the call (<see cref="HoldAsync"/>).</summary>
    public bool IsOnHold => hold.Current.IsOnHold;

    /// <summary>Gets whether the peer holds the call: its description is <c>sendonly</c>, <c>inactive</c>, or <c>c=0.0.0.0</c>.</summary>
    public bool IsRemoteHold => hold.Current.IsRemoteHold;

    /// <summary>
    /// Gets how the SIP session ended, or null while it lasts: the status code, the Reason (with its Q.850 cause), the
    /// response or request that ended it, and which side ended it. Provider capacity markers (<c>X-Twilio-Error</c>, Telnyx
    /// <c>D</c> codes) are in <see cref="SipSessionTermination.Response"/>.
    /// </summary>
    public SipSessionTermination? Termination => session.Termination;

    /// <inheritdoc />
    /// <remarks>The audio counters add up every audio pipeline of the call, including pipelines a renegotiation replaced.</remarks>
    protected override AudioStatistics ReadAudioStatistics()
    {
        AudioStatistics current = base.ReadAudioStatistics();
        return new AudioStatistics(
            current.ReceivedPackets + Interlocked.Read(ref retiredReceived),
            current.DroppedPackets + Interlocked.Read(ref retiredDropped),
            current.LostPackets + Interlocked.Read(ref retiredLost),
            current.AvailableBitrate,
            current.TargetBitrate);
    }

    /// <summary>Reads <see cref="Progress"/>, starting with the current value, until the call closes. Any number of readers may read at once.</summary>
    public IAsyncEnumerable<SipCallProgress> ReadProgressAsync(CancellationToken cancellationToken = default) =>
        progress.ReadAsync(cancellationToken);

    /// <summary>Reads the hold state, starting with the current one, until the call closes. Any number of readers may read at once.</summary>
    public IAsyncEnumerable<SipHoldState> ReadHoldChangesAsync(CancellationToken cancellationToken = default) =>
        hold.ReadAsync(cancellationToken);

    // ---------------------------------------------------------------------------------------------------------------
    // Creation (the endpoint's API)
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Checks call options the way a call does when it is created; the exception names the option.</summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    internal static void ValidateOptions(SipCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ValidateMediaOptions(options);
    }

    /// <summary>
    /// Creates the call for an incoming INVITE before it is answered: accepts the INVITE into a session whose description
    /// handler is the call (nothing is sent yet). The endpoint then admits the call and decides: <see cref="AnswerAsync"/>,
    /// <see cref="RingAsync"/>, <see cref="RejectAsync"/>, <see cref="RedirectAsync"/>, or <see cref="StartEarlyMediaAsync"/>.
    /// </summary>
    /// <param name="invite">The INVITE, not yet accepted or rejected.</param>
    /// <param name="info">The call information (<see cref="SipCallInfo.ForIncoming"/>, with <see cref="SipCallInfo.Replaces"/> for an INVITE with Replaces).</param>
    /// <param name="options">The call options (the endpoint's, or the trunk's <see cref="SipTrunk.Media"/>).</param>
    /// <param name="media">The bound RTP ports; the call takes them, also when creation fails.</param>
    /// <param name="id">The call id, or null for a new one.</param>
    /// <param name="uas">Session options (Contact, credentials, response headers), or null.</param>
    /// <param name="logger">The logger of the call's events (category <c>HPD.Calls.Sip.SipCall</c>), or null for none.</param>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="SipSessionException">The INVITE cannot create a dialog; the stack already answered it (400, or 503 at the dialog limit).</exception>
    /// <exception cref="InvalidOperationException">The INVITE was already accepted or rejected.</exception>
    internal static SipCall CreateIncoming(
        SipIncomingInvite invite,
        SipCallInfo info,
        SipCallOptions options,
        SipCallMediaBinding media,
        string? id = null,
        SipUasOptions? uas = null,
        ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(media);
        SipRtpMedia bound = media.Take();
        try
        {
            ValidateOptions(options);
            bool secure = invite.Source.IsSecure || invite.Request.RequestUri.IsSecure;
            SdesMode sdes = options.ResolveSdes(secure, out bool refusesEverything);
            SipCall? created = null;
            created = new SipCall(
                id ?? NewId(),
                CallDirection.Inbound,
                info.ToCallIdentity(),
                options,
                bound,
                sdes,
                refusesEverything,
                handler => invite.Accept(handler, WithDecoration(uas, response => created!.DecorateResponse(response))),
                _ => info,
                logger);
            return created;
        }
        catch
        {
            _ = ReleaseAsync(bound, logger);
            throw;
        }
    }

    /// <summary>
    /// Creates an outbound call after its admission; <see cref="StartOutboundAsync"/> sends the INVITE. The encryption
    /// policy is applied here (design section 7.1): a call that requires keys over signaling that may not carry them fails
    /// before anything is sent.
    /// </summary>
    /// <param name="stack">The stack that sends the INVITE.</param>
    /// <param name="invite">Where the INVITE goes and how (<see cref="CreateInviteOptions"/> builds it from a trunk).</param>
    /// <param name="trunk">The trunk the call goes through, or null.</param>
    /// <param name="options">The call options.</param>
    /// <param name="media">The bound RTP ports; the call takes them, also when creation fails.</param>
    /// <param name="id">The call id, or null for a new one.</param>
    /// <param name="transferredFrom">The call an accepted REFER transferred to this one, or null.</param>
    /// <param name="logger">The logger of the call's events (category <c>HPD.Calls.Sip.SipCall</c>), or null for none.</param>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="CallException">
    /// <see cref="CallFailure.NotAcceptable"/>: <see cref="SipMediaEncryption.Required"/> over signaling that is not TLS
    /// without <see cref="SipCallOptions.AllowKeysOverInsecureSignaling"/>; <see cref="CallFailure.Busy"/>: the
    /// stack's dialog limit is reached.
    /// </exception>
    internal static SipCall CreateOutbound(
        SipStack stack,
        SipInviteOptions invite,
        SipTrunk? trunk,
        SipCallOptions options,
        SipCallMediaBinding media,
        string? id = null,
        SipCall? transferredFrom = null,
        ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentNullException.ThrowIfNull(media);
        SipRtpMedia bound = media.Take();
        try
        {
            ValidateOptions(options);
            SdesMode sdes = options.ResolveSdes(IsSecureSignaling(invite), out bool refusesEverything);
            if (refusesEverything)
            {
                throw new CallException(
                    CallFailure.NotAcceptable,
                    "The call requires SRTP, and its SDES keys may travel only over TLS signaling (sips:, transport=tls, or a TLS transport); set AllowKeysOverInsecureSignaling where the path is private.");
            }

            try
            {
                return new SipCall(
                    id ?? NewId(),
                    CallDirection.Outbound,
                    SipCallInfo.OutboundIdentity(invite, trunk),
                    options,
                    bound,
                    sdes,
                    refusesEverything: false,
                    handler => stack.CreateInvite(invite, handler),
                    created => SipCallInfo.ForOutbound(created.Request, trunk) with { TransferredFrom = transferredFrom },
                    logger);
            }
            catch (InvalidOperationException exception)
            {
                throw new CallException(CallFailure.Busy, "The SIP stack cannot open another dialog: " + exception.Message);
            }
        }
        catch
        {
            _ = ReleaseAsync(bound, logger);
            throw;
        }
    }

    /// <summary>
    /// Builds the INVITE options of a call through a trunk from its addressing: Request-URI, From, To, the trunk's
    /// credentials, outbound proxies, and transport, and the addressing's extra headers. A registration trunk's Service-Route
    /// and flow are the endpoint's to add (<see cref="SipInviteOptions.Route"/>, <see cref="SipInviteOptions.ConnectionId"/>).
    /// </summary>
    internal static SipInviteOptions CreateInviteOptions(SipOutboundAddressing addressing, SipTrunk trunk)
    {
        ArgumentNullException.ThrowIfNull(addressing);
        ArgumentNullException.ThrowIfNull(trunk);
        SipCredentials? credentials = trunk.Outbound?.Credentials ?? trunk.Registration?.Credentials;
        return new SipInviteOptions
        {
            Target = addressing.RequestUri,
            From = addressing.From,
            To = addressing.To,
            Credentials = credentials is null ? null : [credentials],
            Route = trunk.Outbound is { OutboundProxy.Count: > 0 } outbound ? outbound.OutboundProxy : null,
            Transport = trunk.Outbound?.Transport,
            Decorate = addressing.Headers.Count == 0 ? null : addressing.ApplyHeaders
        };
    }

    /// <summary>
    /// Checks an incoming INVITE's offer before the application is involved (design section 6.1 step 6), without binding
    /// ports: null when it can be answered (or carries no offer), else the status (488) and Warning to reject it with.
    /// </summary>
    internal static async ValueTask<(int Status, string Warning)?> CheckOfferAsync(SipIncomingInvite invite, SipCallOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentNullException.ThrowIfNull(options);
        SipRequest request = invite.Request;
        if (request.Body.IsEmpty || request.GetBody() is not { } body || !SipMediaType.TryParse(body.ContentType, out SipMediaType? type) ||
            !type.Is("application", "sdp"))
        {
            // No offer (the 200 then carries ours), or a body the session answers 415 itself.
            return null;
        }

        bool secure = invite.Source.IsSecure || request.RequestUri.IsSecure;
        SdesMode sdes = options.ResolveSdes(secure, out bool refusesEverything);
        string agent = WarningAgent(request.RequestUri);
        if (refusesEverything)
        {
            return (488, Warning(399, agent, "SRTP is required and its keys need TLS signaling"));
        }

        var probe = new SipSdpNegotiator(options.ToMediaOptions(sdes), new SipMediaAddresses(System.Net.IPAddress.Parse("192.0.2.1"), 9, 10));
        try
        {
            await probe.AnswerAsync(body.GetText(), cancellationToken: cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (SipSdpException exception)
        {
            return (488, WarningFor(exception, agent));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Incoming calls: the ring decision
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Answers an incoming call: the 200 carries the answer to the caller's offer (the same answer as early media, if
    /// started), or an offer when the INVITE had none. Completes when the ACK arrives and the call is connected.
    /// </summary>
    /// <param name="cancellationToken">Abandons the wait for the ACK; the call goes on.</param>
    /// <exception cref="InvalidOperationException">The call is outbound.</exception>
    /// <exception cref="CallException">
    /// The call was already answered or ended (<see cref="CallFailure.InvalidState"/>; the caller may have hung up), or
    /// the caller's offer could not be answered (<see cref="CallFailure.NotAcceptable"/>).
    /// </exception>
    public async ValueTask AnswerAsync(CancellationToken cancellationToken = default)
    {
        RequireIncoming();
        if (Interlocked.Exchange(ref answering, 1) != 0)
        {
            throw new CallException(CallFailure.InvalidState, "The call was already answered.");
        }

        ThrowIfEnded();
        StopRinging();
        Transition(CallState.Connecting);
        try
        {
            await session.AcceptAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SipSessionException exception)
        {
            throw EndedException(exception.Termination);
        }
        catch (InvalidOperationException exception)
        {
            throw new CallException(CallFailure.InvalidState, "The call cannot be answered: " + exception.Message);
        }
        catch (SipSdpException exception)
        {
            // No offer this call may send (SRTP required over signaling that may not carry keys): refused with 488.
            string message = "The call cannot be answered: " + exception.Message;
            FailAndClose(CallFailure.NotAcceptable, message, new SipReason("SIP", 488, "Not Acceptable Here"));
            throw new CallException(CallFailure.NotAcceptable, message);
        }

        OnConnected();
    }

    /// <summary>
    /// Refuses an incoming call before it is answered with a final response; the call ends with
    /// <see cref="CallEnd.Rejected"/>. The default 486 Busy Here tells the caller this party is busy.
    /// </summary>
    /// <param name="statusCode">The status, 300-699: 486 (busy), 480 (unavailable), 603 (decline), 404 (not found).</param>
    /// <param name="reasonPhrase">The reason phrase, or null for the standard one.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 300-699.</exception>
    /// <exception cref="InvalidOperationException">The call is outbound.</exception>
    /// <exception cref="CallException">The call was already answered or ended (<see cref="CallFailure.InvalidState"/>).</exception>
    public async ValueTask RejectAsync(int statusCode = 486, string? reasonPhrase = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        if (reasonPhrase is not null && reasonPhrase.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A reason phrase must not contain CR or LF.", nameof(reasonPhrase));
        }

        await RefuseAsync(statusCode, reasonPhrase, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Redirects an incoming call before it is answered: a 3xx with <c>Contact: &lt;target&gt;</c>; the call ends with
    /// <see cref="CallEnd.Rejected"/>.
    /// </summary>
    /// <param name="target">Where the caller should call instead: a <c>sip:</c>, <c>sips:</c>, or <c>tel:</c> URI.</param>
    /// <param name="statusCode">The status, 300-399; 302 Moved Temporarily by default.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="ArgumentException"><paramref name="target"/> has the host 0.0.0.0 or ::, which never goes into a header.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 300-399.</exception>
    /// <exception cref="InvalidOperationException">The call is outbound.</exception>
    /// <exception cref="CallException">The call was already answered or ended (<see cref="CallFailure.InvalidState"/>).</exception>
    public async ValueTask RedirectAsync(SipUri target, int statusCode = 302, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 399);
        if (target.IsSip && SipTrunkValidation.IsUnspecified(target))
        {
            throw new ArgumentException("A redirect target must not have the host 0.0.0.0 or ::.", nameof(target));
        }

        Volatile.Write(ref redirectContact, target);
        await RefuseAsync(statusCode, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts early media on an incoming call: a 183 Session Progress carrying the answer (reliable, RFC 3262, when the
    /// caller supports 100rel; otherwise unreliable and repeated in the 200), then opens the outbound audio so the
    /// application is heard before the answer. The call stays <see cref="CallState.Connecting"/>; many trunks bill from
    /// the 200, so announcements before the answer are free. <see cref="AnswerAsync"/> later sends the 200 with the same answer.
    /// </summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="InvalidOperationException">The call is outbound.</exception>
    /// <exception cref="CallException">
    /// The call was already answered or ended, or the INVITE carried no offer and the caller does not support 100rel, which
    /// an offer in a provisional response needs (<see cref="CallFailure.InvalidState"/>); the caller's offer could not be
    /// answered (<see cref="CallFailure.NotAcceptable"/>).
    /// </exception>
    public async ValueTask StartEarlyMediaAsync(CancellationToken cancellationToken = default)
    {
        RequireIncoming();
        ThrowIfEnded();
        if (Volatile.Read(ref answering) != 0)
        {
            throw new CallException(CallFailure.InvalidState, "The call was already answered.");
        }

        Transition(CallState.Connecting);
        bool reliable = SupportsReliableProvisionals(session.Request);
        try
        {
            try
            {
                await session.SendProvisionalAsync(183, includeBody: true, reliable: reliable, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (reliable)
            {
                // The stack runs without 100rel: the preview answer goes out unreliably and the 200 repeats it.
                await session.SendProvisionalAsync(183, includeBody: true, reliable: false, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (SipSessionException exception)
        {
            throw EndedException(exception.Termination);
        }
        catch (InvalidOperationException exception)
        {
            throw new CallException(CallFailure.InvalidState, "Early media cannot start: " + exception.Message);
        }

        OpenOutbound();
        progress.Set(SipCallProgress.EarlyMedia);
    }

    /// <summary>
    /// Marks an incoming call as ringing (<see cref="CallState.Connecting"/>, <see cref="SipCallProgress.Ringing"/>)
    /// before it is admitted, so the handler never sees it in an earlier state; <see cref="RingAsync"/> then sends the 180.
    /// </summary>
    internal void MarkRinging()
    {
        RequireIncoming();
        Transition(CallState.Connecting);
        progress.Update(static current => current == SipCallProgress.EarlyMedia ? current : SipCallProgress.Ringing);
    }

    /// <summary>
    /// Rings an incoming call (the <c>Ring</c> decision): sends 180 Ringing, and refuses the call with 480 Temporarily
    /// Unavailable when it is not answered within <paramref name="ringingTimeout"/>; the call then fails with
    /// <see cref="CallFailure.NoAnswer"/>. While the call rings, the stack's INVITE server transaction repeats the last
    /// provisional every <see cref="SipTimerOptions.ProvisionalRefreshInterval"/>, so proxies keep the transaction (RFC 3261
    /// section 13.3.1.1, Timer C).
    /// </summary>
    /// <param name="ringingTimeout">How long the call may ring.</param>
    /// <param name="cancellationToken">Abandons the wait for the 180.</param>
    /// <exception cref="InvalidOperationException">The call is outbound.</exception>
    /// <exception cref="CallException">The call was already answered or ended (<see cref="CallFailure.InvalidState"/>).</exception>
    internal ValueTask RingAsync(TimeSpan ringingTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ringingTimeout, TimeSpan.Zero);
        return RingCoreAsync(ringingTimeout, cancellationToken);
    }

    private async ValueTask RingCoreAsync(TimeSpan ringingTimeout, CancellationToken cancellationToken)
    {
        RequireIncoming();
        ThrowIfEnded();
        Transition(CallState.Connecting);
        try
        {
            await session.SendProvisionalAsync(180, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (SipSessionException exception)
        {
            throw EndedException(exception.Termination);
        }
        catch (InvalidOperationException exception)
        {
            throw new CallException(CallFailure.InvalidState, "The call cannot ring: " + exception.Message);
        }

        progress.Update(static current => current == SipCallProgress.EarlyMedia ? current : SipCallProgress.Ringing);
        lock (timerGate)
        {
            if (IsClosing || Volatile.Read(ref answering) != 0)
            {
                return;
            }

            ringTimeoutTimer?.Dispose();
            ringTimeoutTimer = time.CreateTimer(static state => ((SipCall)state!).OnRingTimeout(), this, ringingTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Outbound calls
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends the INVITE of an outbound call and runs its attempts until it connects or fails: digest challenges, 422, and
    /// glare are retried by the session; this method retries once without crypto after a 488 to a best-effort SRTP offer
    /// (stock FreeSWITCH refuses <c>RTP/AVP</c> with <c>a=crypto</c>), follows up to three <c>sip:</c>/<c>sips:</c>
    /// redirects (<see cref="SipCallOptions.FollowRedirects"/>), and cancels at <paramref name="ringingTimeout"/>
    /// (<see cref="CallFailure.NoAnswer"/>). Failures map per design section 8 and fail the call; the returned task never
    /// faults. Call it once, after admission.
    /// </summary>
    /// <param name="ringingTimeout">How long to wait for the answer, or null for no limit.</param>
    /// <returns>A task that completes when the attempts are over: connected, failed, or hung up.</returns>
    /// <exception cref="InvalidOperationException">The call is incoming, or its INVITE was already started.</exception>
    internal Task StartOutboundAsync(TimeSpan? ringingTimeout)
    {
        if (Direction != CallDirection.Outbound)
        {
            throw new InvalidOperationException("Only an outbound call sends an INVITE.");
        }

        if (ringingTimeout is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero, nameof(ringingTimeout));
        }

        lock (timerGate)
        {
            if (outboundAttempt is not null)
            {
                throw new InvalidOperationException("The call's INVITE was already started.");
            }

            ThrowIfEnded();
            Transition(CallState.Connecting);
            progress.Set(SipCallProgress.Trying);
            outboundAttempt = Task.Run(() => RunOutboundAsync(ringingTimeout));
            return outboundAttempt;
        }
    }

    private async Task RunOutboundAsync(TimeSpan? ringingTimeout)
    {
        await Task.Yield();
        if (IsClosing)
        {
            return;
        }

        if (ringingTimeout is { } limit)
        {
            lock (timerGate)
            {
                dialTimeoutTimer = time.CreateTimer(static state => ((SipCall)state!).OnDialTimeout(), this, limit, Timeout.InfiniteTimeSpan);
            }
        }

        try
        {
            int redirects = 0;
            bool retriedWithoutCrypto = false;
            SipInviteOutcome outcome = await session.InviteAsync(CancellationToken.None).ConfigureAwait(false);
            while (true)
            {
                if (outcome.Kind == SipInviteOutcomeKind.Connected)
                {
                    return;
                }

                if (IsClosing && !dialTimedOut)
                {
                    return;
                }

                if (outcome.Kind == SipInviteOutcomeKind.Rejected && outcome.StatusCode == 488 && outcome.CanRetry && !retriedWithoutCrypto &&
                    descriptions.OffersBestEffortCrypto)
                {
                    // Design section 6.2: a 488 to RTP/AVP with a=crypto is retried once without crypto; Required never is.
                    retriedWithoutCrypto = true;
                    descriptions.DropCrypto();
                    outcome = await session.RetryAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                if (outcome.Kind == SipInviteOutcomeKind.Redirected && callOptions.FollowRedirects && outcome.CanRetry && redirects < MaxRedirects &&
                    PickRedirect(outcome.Contacts) is { } next)
                {
                    redirects++;
                    outcome = await session.RetryAsync(request => request.RequestUri = next, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                ConcludeOutbound(outcome);
                return;
            }
        }
        catch (CallException exception)
        {
            // A new attempt could not bind media (port exhaustion) or similar.
            FailAndClose(exception.Reason, exception.Message, reason: null);
        }
        catch (Exception exception) when (exception is InvalidOperationException or SipSessionException or ObjectDisposedException)
        {
            if (!IsClosing)
            {
                FailAndClose(CallFailure.Unreachable, "The INVITE could not continue: " + exception.Message, reason: null);
            }
        }
        finally
        {
            lock (timerGate)
            {
                dialTimeoutTimer?.Dispose();
                dialTimeoutTimer = null;
            }
        }
    }

    private void ConcludeOutbound(SipInviteOutcome outcome)
    {
        switch (outcome.Kind)
        {
            case SipInviteOutcomeKind.Cancelled:
                if (dialTimedOut)
                {
                    FailAndClose(CallFailure.NoAnswer, "Nobody answered before the ringing timeout; the INVITE was cancelled.", reason: null);
                }
                else
                {
                    _ = HangUpAsync(CallEnd.HungUp);
                }

                break;
            case SipInviteOutcomeKind.Rejected:
                FailAndClose(
                    SipCallOutcomes.MapFinalResponse(outcome.StatusCode, outcome.Response),
                    "The call was refused: " + SipCallOutcomes.Describe(outcome.StatusCode, outcome.Response) + ".",
                    reason: null);
                break;
            case SipInviteOutcomeKind.Redirected:
                FailAndClose(
                    CallFailure.Unreachable,
                    "The call was redirected (" + SipCallOutcomes.Describe(outcome.StatusCode, outcome.Response) + ") and the redirect was not followed; the Contacts are on Termination.",
                    reason: null);
                break;
            default:
                if (outcome.Termination is { } termination)
                {
                    (CallEnd end, CallFailure? failure) = SipCallOutcomes.Classify(termination);
                    if (failure is { } reason)
                    {
                        FailAndClose(reason, Describe(termination), reason: null);
                        return;
                    }

                    _ = HangUpAsync(end);
                    return;
                }

                FailAndClose(CallFailure.Unreachable, "The INVITE failed without a response.", reason: null);
                break;
        }
    }

    private static SipUri? PickRedirect(IReadOnlyList<SipContact> contacts)
    {
        // RFC 3261 section 8.1.3.4: try Contacts in q order; only sip and sips targets are followed (Twilio uses the first).
        SipContact? best = null;
        foreach (SipContact contact in contacts)
        {
            if (contact.IsWildcard || !contact.Address.Uri.IsSip || SipTrunkValidation.IsUnspecified(contact.Address.Uri))
            {
                continue;
            }

            if (best is null || (contact.Q ?? 1.0) > (best.Q ?? 1.0))
            {
                best = contact;
            }
        }

        return best?.Address!.Uri;
    }

    private void OnDialTimeout()
    {
        if (State == CallState.Connected || IsClosing)
        {
            return;
        }

        dialTimedOut = true;
        SetIntended(CallEnd.Failed, CallFailure.NoAnswer, "Nobody answered before the ringing timeout; the INVITE was cancelled.");
        _ = Task.Run(CancelQuietlyAsync);

        async Task CancelQuietlyAsync()
        {
            try
            {
                await session.CancelAsync(NoAnswerReason).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Hang-up
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Ends the call with a chosen Reason (RFC 3326): on the BYE once connected, on the CANCEL while an outbound call rings;
    /// an unanswered incoming call is refused with the status of a <c>SIP</c> reason in 300-699 (603 otherwise). The call
    /// ends with <see cref="CallEnd.HungUp"/>.
    /// </summary>
    /// <param name="reason">The Reason, such as <c>new SipReason("Q.850", 16, null)</c>.</param>
    /// <param name="cancellationToken">Not used to stop the teardown, which always completes.</param>
    public ValueTask HangUpAsync(SipReason reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        Interlocked.CompareExchange(ref closingReason, reason, null);
        return HangUpAsync(CallEnd.HungUp, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The session records a BYE or CANCEL before this call reads its end from the session's events. A transfer in flight,
    /// or an end this side already decided on, settles the reason instead, as in <c>OnSessionTerminatedAsync</c>.
    /// </remarks>
    protected override CallEnd? RemoteEnd
    {
        get
        {
            if (Volatile.Read(ref activeTransfer) is not null || Volatile.Read(ref intended) is not null ||
                session.Termination is not { EndedBy: SipSessionEndedBy.Remote } termination)
            {
                return null;
            }

            if (incomingTransferAccepted && termination.Cause == SipSessionEndCause.RemoteBye)
            {
                return CallEnd.Transferred;
            }

            // A failed end also fails the call, which the event does; only a plain remote end is settled here.
            (CallEnd end, CallFailure? failure) = SipCallOutcomes.Classify(termination);
            return failure is null ? end : null;
        }
    }

    /// <inheritdoc />
    protected override async ValueTask OnClosingAsync()
    {
        lifetime.Cancel();
        DisposeTimers();
        await EndSessionAsync().ConfigureAwait(false);
        await descriptions.CloseAsync().ConfigureAwait(false);
        progress.Set(SipCallProgress.None);
        progress.Complete();
        hold.Complete();
    }

    /// <summary>
    /// Ends the session the way its state requires and waits (bounded) until it has ended; a BYE still waiting for its
    /// response finishes in the background, and a session that did not end in time is disposed.
    /// </summary>
    private async Task EndSessionAsync()
    {
        SipReason? reason = Volatile.Read(ref closingReason) ?? DefaultClosingReason();
        using var wait = new CancellationTokenSource(SignalingCloseWait);

        // A rejected or redirected INVITE leaves the session Terminated but open for a retry for 64·T1; ending it closes
        // that window at once, so the call's teardown does not wait for it.
        if (!sessionEnded.Task.IsCompleted)
        {
            try
            {
                await session.EndAsync(reason, wait.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException or SipSessionException)
            {
            }
        }

        try
        {
            // The BYE of a 2xx not yet acknowledged waits for the ACK (RFC 3261 section 15); disposing earlier would cut it.
            await sessionEnded.Task.WaitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        // A session that ended keeps its dialog while a subscription usage remains (RFC 5057: a REFER's final NOTIFY still
        // flows after the BYE); disposing it would cut that usage. Only a session that did not end in time is disposed.
        if (session.State != SipInviteSessionState.Terminated)
        {
            _ = DisposeSessionAsync();
        }
    }

    private async Task DisposeSessionAsync()
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipEndpointLog.SessionDisposeFailed(logger, exception, Id);
        }
    }

    private SipReason? DefaultClosingReason()
    {
        SipInviteSessionState state = session.State;
        CallEnd end = End ?? CallEnd.HungUp;
        if (session.Role == SipRole.Uas && state is SipInviteSessionState.Incoming or SipInviteSessionState.Early)
        {
            // An unanswered incoming call is refused: 503 when the host stops (callers fail over), 486 for a rejection,
            // 603 Decline otherwise (EndAsync's default).
            return end switch
            {
                CallEnd.HostStopped => new SipReason("SIP", 503, "Service Unavailable"),
                CallEnd.Rejected => new SipReason("SIP", 486, "Busy Here"),
                _ => null
            };
        }

        if (session.Role == SipRole.Uac && state is SipInviteSessionState.Calling or SipInviteSessionState.Early)
        {
            return null;
        }

        return NormalClearing;
    }

    private void FailAndClose(CallFailure failure, string message, SipReason? reason)
    {
        if (reason is not null)
        {
            Interlocked.CompareExchange(ref closingReason, reason, null);
        }

        Fail(failure, message);
        _ = HangUpAsync(CallEnd.Failed);
    }

    private void SetIntended(CallEnd end, CallFailure? failure = null, string? message = null) =>
        Interlocked.CompareExchange(ref intended, new Intended(end, failure, message), null);

    private async ValueTask RefuseAsync(int statusCode, string? reasonPhrase, CancellationToken cancellationToken)
    {
        RequireIncoming();
        ThrowIfEnded();
        if (Volatile.Read(ref answering) != 0)
        {
            throw new CallException(CallFailure.InvalidState, "The call was already answered.");
        }

        StopRinging();
        var refusal = new Intended(CallEnd.Rejected, null, null);
        Interlocked.CompareExchange(ref intended, refusal, null);
        try
        {
            await session.RejectAsync(statusCode, reasonPhrase, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SipSessionException or InvalidOperationException)
        {
            // Not refused (the caller cancelled first, or the call was answered): the end is not a rejection.
            Interlocked.CompareExchange(ref intended, null, refusal);
            throw exception is SipSessionException ended
                ? EndedException(ended.Termination)
                : new CallException(CallFailure.InvalidState, "The call cannot be refused: " + exception.Message);
        }

        await HangUpAsync(CallEnd.Rejected, CancellationToken.None).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Session events
    // ---------------------------------------------------------------------------------------------------------------

    private async Task RunEventsAsync()
    {
        try
        {
            await foreach (SipSessionEvent item in session.ReadEventsAsync(CancellationToken.None).ConfigureAwait(false))
            {
                switch (item)
                {
                    case SipSessionEvent.Provisional provisional:
                        OnProvisional(provisional);
                        break;
                    case SipSessionEvent.Connected:
                        OnConnected();
                        break;
                    case SipSessionEvent.Terminated terminated:
                        await OnSessionTerminatedAsync(terminated.Termination).ConfigureAwait(false);
                        return;
                }
            }
        }
        catch (Exception exception)
        {
            SipEndpointLog.EventLoopFailed(logger, exception, Id);
            sessionEnded.TrySetResult();
            _ = HangUpAsync(CallEnd.HungUp);
        }
    }

    private void OnProvisional(SipSessionEvent.Provisional provisional)
    {
        if (State is not (CallState.New or CallState.Connecting))
        {
            return;
        }

        SipCallProgress next = provisional.HasBody && descriptions.EarlyMediaActive ? SipCallProgress.EarlyMedia : SipCallProgress.Ringing;
        progress.Update(current => current >= next ? current : next);
    }

    private void OnConnected()
    {
        if (Interlocked.Exchange(ref connectedOnce, 1) != 0 || IsClosing)
        {
            return;
        }

        lock (timerGate)
        {
            dialTimeoutTimer?.Dispose();
            dialTimeoutTimer = null;
        }

        StopRinging();
        progress.Set(SipCallProgress.None);
        OpenOutbound();
        SetConnected();
        if (callOptions.MaxCallDuration is { } limit)
        {
            lock (timerGate)
            {
                if (!IsClosing)
                {
                    maxDurationTimer = time.CreateTimer(static state => ((SipCall)state!).OnMaxDuration(), this, limit, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    private async Task OnSessionTerminatedAsync(SipSessionTermination termination)
    {
        sessionEnded.TrySetResult();
        if (Volatile.Read(ref activeTransfer) is { } transfer)
        {
            // A transfer in flight decides how the call ends (a result arriving within 1 s of the end still wins).
            try
            {
                await transfer.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        if (IsClosing)
        {
            return;
        }

        if (Volatile.Read(ref intended) is { } decided)
        {
            if (decided.Failure is { } failure)
            {
                Fail(failure, decided.Message ?? Describe(termination));
            }

            await HangUpAsync(decided.End).ConfigureAwait(false);
            return;
        }

        if (incomingTransferAccepted && termination.Cause == SipSessionEndCause.RemoteBye)
        {
            await HangUpAsync(CallEnd.Transferred).ConfigureAwait(false);
            return;
        }

        (CallEnd end, CallFailure? reason) = SipCallOutcomes.Classify(termination);
        if (reason is { } mapped)
        {
            Fail(mapped, Describe(termination));
        }

        await HangUpAsync(end).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Timers
    // ---------------------------------------------------------------------------------------------------------------

    private void OnMaxDuration()
    {
        if (IsClosing)
        {
            return;
        }

        Interlocked.CompareExchange(ref closingReason, MaxDurationReason, null);
        _ = HangUpAsync(CallEnd.HungUp);
    }

    private void OnRingTimeout()
    {
        if (IsClosing || Volatile.Read(ref answering) != 0)
        {
            return;
        }

        StopRinging();

        // Failing the call lets its host (or anyone watching its end) close it at once; the close then refuses the INVITE
        // with this Reason's 480, never with the default 603, whichever of the two refusals runs first.
        Interlocked.CompareExchange(ref closingReason, new SipReason("SIP", 480, "Temporarily Unavailable"), null);
        SetIntended(CallEnd.Failed, CallFailure.NoAnswer, "The call was not answered within the ringing timeout; it was refused with 480.");
        Fail(CallFailure.NoAnswer, "The call was not answered within the ringing timeout; it was refused with 480.");
        _ = Task.Run(RejectQuietlyAsync);

        async Task RejectQuietlyAsync()
        {
            try
            {
                await session.RejectAsync(480).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or SipSessionException or ObjectDisposedException)
            {
            }

            await HangUpAsync(CallEnd.Failed).ConfigureAwait(false);
        }
    }

    private void StopRinging()
    {
        lock (timerGate)
        {
            ringTimeoutTimer?.Dispose();
            ringTimeoutTimer = null;
        }
    }

    private void DisposeTimers()
    {
        lock (timerGate)
        {
            maxDurationTimer?.Dispose();
            maxDurationTimer = null;
            ringTimeoutTimer?.Dispose();
            ringTimeoutTimer = null;
            dialTimeoutTimer?.Dispose();
            dialTimeoutTimer = null;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Media alerts and DTMF
    // ---------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    /// <remarks>
    /// A media timeout ends the call with BYE <c>Reason: Q.850;cause=102</c> and <see cref="CallFailure.MediaTimeout"/>, unless either side holds the call
    /// (then it is suspended, and restarted when the hold ends). The circuit breaker's stop ends it with <c>Q.850;cause=42</c> and <see cref="CallFailure.MediaCongested"/>
    /// whether or not the call is held: a hold silences RTP, not RTCP (RFC 8083), so the breaker cannot trip from the hold's silence, and a trip during one
    /// (the peer's RTCP stopped) means the peer is gone. An expired SRTP key renews
    /// the SDES keys and re-INVITEs, from outside the session's executor.
    /// </remarks>
    protected override void OnTransportAlert(RtpTransportAlert alert)
    {
        if (IsClosing)
        {
            return;
        }

        switch (alert)
        {
            case RtpTransportAlert.MediaTimeout:
                if (IsOnHold || IsRemoteHold)
                {
                    descriptions.SuppressTimeoutUntilResume();
                    return;
                }

                FailAndClose(CallFailure.MediaTimeout, "No media arrived from the peer within the media timeout.", MediaTimeoutReason);
                break;
            case RtpTransportAlert.CircuitBreaker:
                // The RFC 8083 breaker stopped the transport's RTP, which is final (design section 4.5): a call that stays up on it would carry no media.
                FailAndClose(CallFailure.MediaCongested, "The circuit breaker stopped the media: the path could not carry what was sent (RFC 8083).", MediaCongestedReason);
                break;
            case RtpTransportAlert.KeyExpired:
                // A peer that keeps sending on its expired key would re-raise the alert after every rekey: at most one
                // re-INVITE per interval, and the media timeout ends a call whose media cannot be decrypted any more.
                long last = Interlocked.Read(ref lastRekeyTimestamp);
                if (last != 0 && time.GetElapsedTime(last) < MinRekeyInterval)
                {
                    SipEndpointLog.RekeyThrottled(logger, Id, MinRekeyInterval);
                    break;
                }

                if (Interlocked.Exchange(ref rekeying, 1) == 0)
                {
                    Interlocked.Exchange(ref lastRekeyTimestamp, time.GetTimestamp());

                    // Never awaited on the media loop or the session's executor (design section 5.1).
                    _ = Task.Run(RekeyAsync);
                }

                break;
        }
    }

    /// <summary>Raises a transport alert as the call's transport would, for the tests of how the call ends on each.</summary>
    internal void RaiseTransportAlertForTesting(RtpTransportAlert alert) => OnTransportAlert(alert);

    private async Task RekeyAsync()
    {
        try
        {
            await modifyGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                descriptions.RenewKeysOnNextOffer();
                SipModifyOutcome outcome = await session.ModifyAsync(cancellationToken: lifetime.Token).ConfigureAwait(false);
                if (outcome.Kind == SipModifyOutcomeKind.Rejected)
                {
                    // The old keys reached their lifetime; media cannot continue without new ones.
                    FailAndClose(CallFailure.RenegotiationRejected, "The peer refused the re-INVITE with new SRTP keys (" + outcome.StatusCode.ToString(CultureInfo.InvariantCulture) + ").", NormalClearing);
                }
            }
            finally
            {
                modifyGate.Release();
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException or SipSessionException)
        {
        }
        finally
        {
            Volatile.Write(ref rekeying, 0);
        }
    }

    private void OnRfc4733(RtpTelephoneEventObservation observation)
    {
        if (observation.Code <= (byte)DtmfDigit.D &&
            !infoDeduplicator.AcceptRfc4733((DtmfDigit)observation.Code, observation.StartedAt, observation.Duration))
        {
            return;
        }

        TelephoneEventHandler(observation);
    }

    private async ValueTask OnInfoAsync(SipSessionRequest request, CancellationToken cancellationToken)
    {
        SipRequest info = request.Request;
        if (info.Body.IsEmpty)
        {
            // An INFO without body (a keep-alive) gets 200.
            return;
        }

        if (!SipInfoDtmf.IsDtmfType(info.ContentType, out bool relay))
        {
            SipResponse unsupported = request.CreateResponse(415);
            unsupported.Headers.Set(SipHeaderNames.Accept, SipInfoDtmf.AcceptedTypes);
            await request.SendResponseAsync(unsupported, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!SipInfoDtmf.TryParse(System.Text.Encoding.UTF8.GetString(info.Body.Span), relay, out DtmfDigit digit, out TimeSpan? duration))
        {
            await request.SendResponseAsync(request.CreateResponse(400, "Bad DTMF Body"), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (infoDeduplicator.AcceptInfo(digit, duration))
        {
            PublishDtmf(new DtmfEvent(digit, DtmfSource.SipInfo, time.GetUtcNow(), duration));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Session plumbing for the description handler
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Attaches a pipeline and its transport to the audio endpoints, counting a replaced pipeline's packets; keeps outbound gated while on hold.</summary>
    private void AttachMedia(AudioPipeline running, RtpTransport carrying)
    {
        AudioPipeline? previous = Pipeline;
        if (previous is not null && !ReferenceEquals(previous, running))
        {
            RetirePipeline(previous);
        }

        SetPipeline(running, carrying);
        if (IsOnHold)
        {
            AttachOutbound(null);
        }
    }

    /// <summary>Detaches the pipeline, counting its packets.</summary>
    private void DetachMedia()
    {
        if (DetachPipeline() is { } previous)
        {
            RetirePipeline(previous);
        }
    }

    private void RetirePipeline(AudioPipeline previous)
    {
        Interlocked.Add(ref retiredReceived, previous.ReceivedRtpPackets);
        Interlocked.Add(ref retiredDropped, previous.DroppedRtpPackets);
        Interlocked.Add(ref retiredLost, previous.LostRtpPackets);
    }

    /// <summary>Applies this side's hold to the outbound audio: dropped while held, the pipeline's idle fill keeps RTP flowing.</summary>
    private void ApplyOutboundHold(bool held)
    {
        if (held)
        {
            AttachOutbound(null);
        }
        else if (Pipeline is { } running)
        {
            SetPipeline(running, Transport);
        }
    }

    private void SetRemoteHold(bool held)
    {
        if (hold.Update(current => current with { IsRemoteHold = held }) && !held)
        {
            descriptions.RestartTimeoutIfSuppressed();
        }
    }

    private void SetLocalHold(bool held) => hold.Update(current => current with { IsOnHold = held });

    private void ScheduleRemovedAudio() =>
        _ = Task.Run(() => FailAndClose(
            CallFailure.NotAcceptable,
            "The peer removed the audio stream (port 0); audio is the call's only stream.",
            new SipReason("SIP", 488, "audio stream removed")));

    private void NoteAnswerFailure(CallFailure failure, string message) => SetIntended(CallEnd.Failed, failure, message);

    private void DecorateResponse(SipResponse response)
    {
        if (response.StatusCode is >= 300 and < 400 && Volatile.Read(ref redirectContact) is { } target)
        {
            response.Headers.Set(SipHeaderNames.Contact, new SipNameAddress(target).ToString());
        }
        else if (response.StatusCode == 503 && !response.Headers.Contains(SipHeaderNames.RetryAfter))
        {
            // Providers fail over to the next origination address on 503 (design section 6.1 step 5).
            response.Headers.Set(SipHeaderNames.RetryAfter, "5");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private void RequireIncoming()
    {
        if (Direction != CallDirection.Inbound)
        {
            throw new InvalidOperationException("Only an incoming call is answered, rung, refused, or redirected; an outbound call was placed by this side.");
        }
    }

    private void ThrowIfEnded()
    {
        if (IsClosing || State is CallState.Failed or CallState.Closed || session.State == SipInviteSessionState.Terminated)
        {
            throw new CallException(CallFailure.InvalidState, "The call has ended.");
        }
    }

    private CallException EndedException(SipSessionTermination termination)
    {
        if (termination.Cause == SipSessionEndCause.LocalReject && Volatile.Read(ref intended) is { Failure: { } failure, Message: { } message })
        {
            return new CallException(failure, message);
        }

        return new CallException(CallFailure.InvalidState, "The call has ended: " + Describe(termination));
    }

    private static string Describe(SipSessionTermination termination)
    {
        string text = termination.Cause.ToString();
        if (termination.StatusCode is { } status)
        {
            text += " (" + SipCallOutcomes.Describe(status, termination.Response) + ")";
        }

        if (termination.Reason is { } reason)
        {
            text += ", Reason: " + reason;
        }

        return "The SIP session ended: " + text + ".";
    }

    private static string NewId() => "sip-" + Guid.NewGuid().ToString("N");

    private static async Task ReleaseAsync(SipRtpMedia media, ILogger logger)
    {
        try
        {
            await media.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipEndpointLog.MediaReleaseFailed(logger, exception);
        }
    }

    private static SipUasOptions WithDecoration(SipUasOptions? uas, Action<SipResponse> decorate)
    {
        SipUasOptions options = uas ?? new SipUasOptions();
        Action<SipResponse>? theirs = options.Decorate;
        return options with
        {
            Decorate = theirs is null ? decorate : response =>
            {
                theirs(response);
                decorate(response);
            }
        };
    }

    private static bool IsSecureSignaling(SipInviteOptions invite)
    {
        if (invite.Transport == SipTransportProtocol.Tls || IsTlsUri(invite.Target))
        {
            return true;
        }

        return invite.Route is { Count: > 0 } route && IsTlsUri(route[0]);

        static bool IsTlsUri(SipUri uri) =>
            uri.IsSecure || string.Equals(uri.Parameters["transport"], "tls", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SupportsReliableProvisionals(SipRequest invite)
    {
        foreach (SipHeaderField<IReadOnlyList<string>> field in (ReadOnlySpan<SipHeaderField<IReadOnlyList<string>>>)[SipHeaderFields.Supported, SipHeaderFields.Require])
        {
            if (invite.Headers.TryGet(field, out IReadOnlyList<string>? tags))
            {
                foreach (string tag in tags)
                {
                    if (tag.Equals("100rel", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string WarningAgent(SipUri uri) => uri.IsSip && !SipTrunkValidation.IsUnspecified(uri) ? uri.Host : "hpd";

    private static string Warning(int code, string agent, string text) =>
        code.ToString(CultureInfo.InvariantCulture) + " " + agent + " \"" + Sanitize(text) + "\"";

    /// <summary>The Warning of a 488 by failure kind (RFC 3261 section 20.43): 304 no audio, 305 no common format, 399 for keys and the rest.</summary>
    private static string WarningFor(SipSdpException exception, string agent) => exception.Failure switch
    {
        SipSdpFailure.NoAudio => Warning(304, agent, "Media type not available: " + exception.Message),
        SipSdpFailure.NoCommonCodec => Warning(305, agent, "Incompatible media format: " + exception.Message),
        SipSdpFailure.UnsupportedTransport => Warning(302, agent, "Incompatible transport protocol: " + exception.Message),
        _ => Warning(399, agent, exception.Message)
    };

    private static string Sanitize(string text)
    {
        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            buffer[i] = c is '"' ? '\'' : c is '\\' ? '/' : char.IsControl(c) ? ' ' : c;
        }

        return new string(buffer);
    }

    /// <summary>How a local action decided the call ends, for when the session's end arrives.</summary>
    private sealed record Intended(CallEnd End, CallFailure? Failure, string? Message);
}
