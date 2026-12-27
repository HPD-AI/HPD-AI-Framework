#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// What an INVITE session needs from the user agent that hosts it: the dialog layer (and through it the transaction layer
/// and the clock), the local Contact, the timer values, the option tags and extensions of the stack, and the random source
/// of the RFC 3261 retry delays. The user agent's composition root (the stack) creates one and passes it to every session.
/// </summary>
internal sealed class SipSessionHost
{
    /// <summary>Creates a host.</summary>
    /// <param name="dialogs">The dialog layer sessions register their dialogs in.</param>
    /// <param name="localContact">
    /// Returns the local Contact for a session: given the remote URI (the Request-URI of an INVITE we send, the Contact of
    /// one we receive) and the transport the INVITE arrived on (null for one we send). Never an unspecified address.
    /// </param>
    public SipSessionHost(SipDialogLayer dialogs, Func<SipUri, SipTransportInfo?, SipNameAddress> localContact)
    {
        Dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        LocalContact = localContact ?? throw new ArgumentNullException(nameof(localContact));
    }

    /// <summary>Gets the dialog layer.</summary>
    public SipDialogLayer Dialogs { get; }

    /// <summary>Gets the transaction layer.</summary>
    public ISipTransactionLayer Transactions => Dialogs.Transactions;

    /// <summary>Gets the clock of every session timer (the dialog layer's).</summary>
    public TimeProvider Time => Dialogs.Options.TimeProvider;

    /// <summary>Gets the local Contact provider.</summary>
    public Func<SipUri, SipTransportInfo?, SipNameAddress> LocalContact { get; }

    /// <summary>Gets the current timer values (T1, T2): the transaction layer's, read when each timer starts.</summary>
    public Func<SipTimerOptions> Timers { get; init; } = static () => DefaultTimers;

    /// <summary>Gets the <c>User-Agent</c> value of requests and the <c>Server</c> value of responses, or null for none.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Gets option tags the user agent supports beyond the extensions' (<c>replaces</c> when it matches Replaces, RFC 3891).</summary>
    public IReadOnlyList<string> OptionTags { get; init; } = [];

    /// <summary>Gets the extension factories, in hook order (<see cref="ISipSessionExtension"/>).</summary>
    public IReadOnlyList<ISipSessionExtensionFactory> Extensions { get; init; } = [];

    /// <summary>Gets the route preloaded on INVITEs that name none (an outbound proxy), or null.</summary>
    public IReadOnlyList<SipUri>? OutboundRoute { get; init; }

    /// <summary>Gets the most INVITE attempts per session, digest, 422, 491, and <see cref="SipInviteSession.RetryAsync"/> included (5).</summary>
    public int MaxInviteAttempts { get; init; } = 5;

    /// <summary>Gets how many events a session buffers for a slow reader; older events (never Terminated) are dropped beyond it.</summary>
    public int EventCapacity { get; init; } = 256;

    /// <summary>
    /// Gets the random source of the RFC 3261 retry delays: returns an integer in [minimum, maximum). Thread-safe. Tests
    /// replace it with a seeded source.
    /// </summary>
    public Func<int, int, int> RandomBetween { get; init; } = static (minimum, maximum) => Random.Shared.Next(minimum, maximum);

    /// <summary>Gets the receiver of exceptions thrown by detached session work and extensions, or null to log them as errors.</summary>
    public Action<Exception>? UnhandledException { get; init; }

    /// <summary>
    /// Gets the factory of the loggers of sessions (<c>HPD.Media.Sip.SipInviteSession</c>) and their extensions
    /// (<c>HPD.Media.Sip.SipReliableProvisionals</c>, <c>HPD.Media.Sip.SipSessionTimer</c>, <c>HPD.Media.Sip.SipRefer</c>).
    /// </summary>
    public ILoggerFactory LoggerFactory
    {
        get => loggerFactory;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            loggerFactory = value;
            SessionLogger = value.CreateLogger(SipLogCategories.InviteSession);
            ReliableProvisionalsLogger = value.CreateLogger(SipLogCategories.ReliableProvisionals);
            SessionTimerLogger = value.CreateLogger(SipLogCategories.SessionTimer);
            ReferLogger = value.CreateLogger(SipLogCategories.Refer);
        }
    }

    /// <summary>Gets the logger of sessions.</summary>
    public ILogger SessionLogger { get; private init; } = NullLogger.Instance;

    /// <summary>Gets the logger of reliable provisional responses (RFC 3262).</summary>
    public ILogger ReliableProvisionalsLogger { get; private init; } = NullLogger.Instance;

    /// <summary>Gets the logger of session timers (RFC 4028).</summary>
    public ILogger SessionTimerLogger { get; private init; } = NullLogger.Instance;

    /// <summary>Gets the logger of REFER (RFC 3515).</summary>
    public ILogger ReferLogger { get; private init; } = NullLogger.Instance;

    /// <summary>
    /// Gets a callback run once for each session the host creates, of either role, when its construction succeeds and
    /// before any of its work runs; or null. The user agent tracks its sessions with it. It must not block or throw.
    /// </summary>
    public Action<SipInviteSession>? SessionCreated { get; init; }

    /// <summary>
    /// Gets a callback run once when a session ends for good (its <see cref="SipInviteSession.Termination"/> final, before
    /// the <see cref="SipSessionEvent.Terminated"/> event is written), on the session's executor; or null. A user agent
    /// client waiting for <see cref="SipInviteSession.RetryAsync"/> has not ended yet. It must not block or throw.
    /// </summary>
    public Action<SipInviteSession, SipSessionTermination>? SessionTerminated { get; init; }

    private static SipTimerOptions DefaultTimers { get; } = new();

    private readonly ILoggerFactory loggerFactory = NullLoggerFactory.Instance;

    internal void OnSessionCreated(SipInviteSession session)
    {
        try
        {
            SessionCreated?.Invoke(session);
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    internal void OnSessionTerminated(SipInviteSession session, SipSessionTermination end)
    {
        try
        {
            SessionTerminated?.Invoke(session, end);
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    internal void Report(Exception exception)
    {
        if (UnhandledException is { } handler)
        {
            try
            {
                handler(exception);
                return;
            }
            catch (Exception failure)
            {
                exception = new AggregateException(exception, failure);
            }
        }

        SipSessionLog.SessionFault(SessionLogger, exception);
    }
}

/// <summary>How a user agent client session places its INVITE.</summary>
public sealed record SipInviteOptions
{
    /// <summary>Gets the Request-URI of the INVITE: the callee (<c>sip:+15551234567@trunk.example.com</c>).</summary>
    public required SipUri Target { get; init; }

    /// <summary>Gets the From address (the caller); a tag is added.</summary>
    public required SipNameAddress From { get; init; }

    /// <summary>Gets the To address, or null for <see cref="Target"/>.</summary>
    public SipNameAddress? To { get; init; }

    /// <summary>Gets the credentials that answer 401 and 407 challenges to the INVITE and to requests in its dialog, or null.</summary>
    public IReadOnlyList<SipCredentials>? Credentials { get; init; }

    /// <summary>
    /// Gets whether the INVITE carries an offer (default true). False sends it without one, so the offer comes in the 2xx
    /// (or a reliable provisional) and the answer in the ACK (or PRACK): third-party call control, RFC 3261 section 13.2.1.
    /// </summary>
    public bool OfferInInvite { get; init; } = true;

    /// <summary>Gets the route to preload (RFC 3261 section 8.1.2), or null for the host's outbound route.</summary>
    public IReadOnlyList<SipUri>? Route { get; init; }

    /// <summary>Gets the transport to use, or null for RFC 3263 selection.</summary>
    public SipTransportProtocol? Transport { get; init; }

    /// <summary>Gets an open connection to send on (a registration flow), or null.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Gets the Contact to send, or null for the host's (public address, transport parameter).</summary>
    public SipNameAddress? Contact { get; init; }

    /// <summary>Gets the Call-ID to use, or null for a new random one.</summary>
    public string? CallId { get; init; }

    /// <summary>Gets a callback that adds headers (P-Asserted-Identity, Replaces, Subject) to each INVITE attempt, or null.</summary>
    public Action<SipRequest>? Decorate { get; init; }
}

/// <summary>How a user agent server session answers.</summary>
public sealed record SipUasOptions
{
    /// <summary>Gets the credentials that answer challenges to requests the session sends in its dialog (a challenged BYE), or null.</summary>
    public IReadOnlyList<SipCredentials>? Credentials { get; init; }

    /// <summary>Gets the Contact to send, or null for the host's.</summary>
    public SipNameAddress? Contact { get; init; }

    /// <summary>Gets a callback that adds headers to the session's responses to the INVITE (provisional and final), or null.</summary>
    public Action<SipResponse>? Decorate { get; init; }
}

/// <summary>
/// A new INVITE received outside any dialog: the stack has sent 100 Trying and checked
/// <c>Require</c>. The application either accepts it into a session with a description handler or rejects it.
/// </summary>
public sealed class SipIncomingInvite
{
    private readonly SipSessionHost host;
    private readonly ISipServerTransaction transaction;
    private int handled;

    internal SipIncomingInvite(SipSessionHost host, ISipServerTransaction transaction)
    {
        this.host = host;
        this.transaction = transaction;
    }

    /// <summary>Gets the INVITE.</summary>
    public SipRequest Request => transaction.Request;

    /// <summary>Gets where it came from.</summary>
    public SipTransportInfo Source => transaction.Source;

    /// <summary>Gets a token cancelled when the peer cancels the INVITE (the stack has answered 487).</summary>
    public CancellationToken Cancelled => transaction.Cancelled;

    /// <summary>
    /// Gets the peer's CANCEL once it took effect, with its <c>Reason</c> header (RFC 3326), or null. Set before the 200 to
    /// it and the 487 to the INVITE are sent, and so before <see cref="Cancelled"/> fires.
    /// </summary>
    public SipRequest? CancelRequest => transaction.CancelRequest;

    internal ISipServerTransaction Transaction => transaction;

    /// <summary>
    /// Checks a new INVITE before the application sees it, and answers it when it cannot proceed (RFC 3261 section
    /// 8.2.2.3): 420 with <c>Unsupported</c> when <c>Require</c> names an option tag neither the host nor
    /// an extension supports (pjsip, <c>pjua/sip_inv.c:1765, 1825</c>), then each extension's own check (422 for a too
    /// small <c>Session-Expires</c>). The stack calls it for each INVITE without a To tag.
    /// </summary>
    /// <returns>The incoming INVITE, or null when it was rejected.</returns>
    internal static SipIncomingInvite? TryCreate(SipSessionHost host, ISipServerTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(transaction);
        SipRequest request = transaction.Request;
        if (SipInviteSession.FindUnsupported(host, request) is { Count: > 0 } unsupported)
        {
            string value = string.Join(", ", unsupported);
            SipInviteSession.RespondDirect(host.SessionLogger, transaction, 420, null, response => response.Headers.Set(SipHeaderNames.Unsupported, value));
            return null;
        }

        foreach (ISipSessionExtensionFactory factory in host.Extensions)
        {
            if (factory.ValidateIncomingInvite(request) is { } rejection)
            {
                SipInviteSession.RespondDirect(host.SessionLogger, transaction, rejection.StatusCode, rejection.ReasonPhrase, rejection.Decorate);
                return null;
            }
        }

        return new SipIncomingInvite(host, transaction);
    }

    /// <summary>
    /// Creates the user agent server session for this INVITE with <paramref name="descriptions"/> as its offer/answer
    /// handler. Sends nothing; the session answers with <see cref="SipInviteSession.SendProvisionalAsync"/>,
    /// <see cref="SipInviteSession.AcceptAsync"/>, or <see cref="SipInviteSession.RejectAsync"/>. A body the handler cannot
    /// use is answered 415 (with <c>Accept</c>), an <c>Accept</c> that admits none of the handler's types 406 (RFC 4475
    /// section 3.3.15); the session then starts terminated.
    /// </summary>
    /// <param name="descriptions">The offer/answer handler.</param>
    /// <param name="options">Session options, or null.</param>
    /// <exception cref="InvalidOperationException">The INVITE was already accepted or rejected.</exception>
    /// <exception cref="SipSessionException">
    /// The INVITE cannot create a dialog: 400 for a missing or non-SIP Contact or a malformed Record-Route, 503 at the dialog
    /// limit (the response is already sent).
    /// </exception>
    public SipInviteSession Accept(ISipSessionDescriptionHandler descriptions, SipUasOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        if (Interlocked.Exchange(ref handled, 1) != 0)
        {
            throw new InvalidOperationException("The INVITE was already accepted or rejected.");
        }

        return SipInviteSession.CreateUas(host, transaction, descriptions, options ?? new SipUasOptions());
    }

    /// <summary>
    /// Drops the INVITE without a final response: its server transaction ends at once and is removed, so a retransmission
    /// arrives as a new request and meets the same checks again. Use it to stop answering a flood (an over-limit source);
    /// every other refusal is <see cref="RejectAsync"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The INVITE was already accepted or rejected.</exception>
    public void Drop()
    {
        if (Interlocked.Exchange(ref handled, 1) != 0)
        {
            throw new InvalidOperationException("The INVITE was already accepted or rejected.");
        }

        if (transaction is SipServerTransaction concrete)
        {
            concrete.Terminate();
        }
    }

    /// <summary>Rejects the INVITE without a session (RFC 3261 section 13.3.1.3).</summary>
    /// <param name="statusCode">The status, 300-699 (480, 486, 603 and the like).</param>
    /// <param name="reasonPhrase">The reason phrase, or null for the standard one.</param>
    /// <param name="decorate">Adds headers (Retry-After, Warning, Contact for 3xx), or null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 300-699.</exception>
    /// <exception cref="InvalidOperationException">The INVITE was already accepted or rejected.</exception>
    public async ValueTask RejectAsync(int statusCode, string? reasonPhrase = null, Action<SipResponse>? decorate = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        if (Interlocked.Exchange(ref handled, 1) != 0)
        {
            throw new InvalidOperationException("The INVITE was already accepted or rejected.");
        }

        if (transaction.Cancelled.IsCancellationRequested)
        {
            return;
        }

        SipResponse response = transaction.CreateResponse(statusCode, reasonPhrase);
        if (host.UserAgent is { } agent)
        {
            response.Headers.Set(SipHeaderNames.Server, agent);
        }

        decorate?.Invoke(response);
        try
        {
            await transaction.SendResponseAsync(response, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (transaction.Cancelled.IsCancellationRequested)
        {
            // The peer cancelled first; the transaction layer answered 487.
        }
    }
}

/// <summary>
/// A request received in an INVITE session's dialog that the application handles (INFO, RFC 6086),
/// with the means to answer it through the dialog.
/// </summary>
public sealed class SipSessionRequest
{
    private readonly SipInviteSession session;
    private readonly ISipServerTransaction transaction;

    internal SipSessionRequest(SipInviteSession session, SipDialog dialog, ISipServerTransaction transaction)
    {
        this.session = session;
        Dialog = dialog;
        this.transaction = transaction;
    }

    /// <summary>Gets the request.</summary>
    public SipRequest Request => transaction.Request;

    /// <summary>Gets where it came from.</summary>
    public SipTransportInfo Source => transaction.Source;

    /// <summary>Gets the dialog it arrived in.</summary>
    public SipDialog Dialog { get; }

    /// <summary>Gets whether a final response was sent.</summary>
    public bool Answered => transaction.LastResponse is { IsFinal: true };

    /// <summary>Creates a response to the request (send it with <see cref="SendResponseAsync"/>).</summary>
    public SipResponse CreateResponse(int statusCode, string? reasonPhrase = null) => transaction.CreateResponse(statusCode, reasonPhrase);

    /// <summary>Sends a response through the dialog.</summary>
    public ValueTask SendResponseAsync(SipResponse response, CancellationToken cancellationToken = default) =>
        session.SendApplicationResponseAsync(Dialog, transaction, response, cancellationToken);
}

/// <summary>
/// An INVITE session (pjsip's <c>sip_inv</c>, libre's <c>sipsess</c>): one object per INVITE dialog set,
/// the user agent client side across forks until one dialog is confirmed, the user agent server side for its dialog. It
/// runs the offer/answer state machine over opaque bodies through an <see cref="ISipSessionDescriptionHandler"/>, early
/// media signaling, CANCEL and its races, BYE in early and confirmed dialogs, 2xx retransmission and the ACK timeout,
/// forking, re-INVITE and UPDATE with and without offers in both directions, glare with RFC 3261 retry delays, and the
/// extensions (100rel, session timers, REFER) through <see cref="ISipSessionExtension"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Threading.</b> Every state change happens on the serial executor the session shares with its dialogs; the API methods marshal onto it and may be called from any thread. Description handler methods and extension
/// hooks run on it too; they must not await session operations (an operation called from the executor is started off
/// it, but awaiting it there would wait for itself).
/// </para>
/// <para>
/// <b>Application callbacks.</b> While a description handler method, <see cref="InfoHandler"/>, or <see cref="ReferHandler"/>
/// runs, it and the tasks it awaits count as executor work. A task it starts and leaves running counts as application
/// work once the callback returns, with no need to suppress the execution context: its session operations queue onto the
/// executor and wait for their result, so <see cref="EndAsync"/> from such a task returns once the session has ended.
/// </para>
/// <para>
/// <b>Cancellation.</b> Tokens cancel waiting, not protocol obligations: the token of
/// <see cref="InviteAsync"/> sends CANCEL, the token of <see cref="ModifyAsync"/> cancels the re-INVITE, the others abandon
/// the wait while the protocol finishes.
/// </para>
/// <para>
/// <b>Lifetime.</b> A session ends with a <see cref="SipSessionEvent.Terminated"/> event. A user agent client whose
/// attempt was rejected or redirected waits for <see cref="RetryAsync"/> for 64·T1 (or until <see cref="EndAsync"/> or
/// <see cref="DisposeAsync"/>) before it writes that event. <see cref="DisposeAsync"/> ends the session the way its state
/// requires. A BYE, sent or received, ends the INVITE usage of the dialog (RFC 5057 section 5): when a subscription usage
/// remains (REFER's implicit subscription), the dialog outlives the session until that usage ends, so transfer progress
/// still flows; requests no extension takes in it are answered 481 (BYE: 200).
/// </para>
/// <para>
/// <b>Usage failures.</b> A 408 or transport failure of a request in the INVITE usage (re-INVITE, UPDATE, INFO, PRACK)
/// ends the session with one best-effort BYE; one of a subscription request (REFER, NOTIFY,
/// SUBSCRIBE) ends only that subscription.
/// </para>
/// </remarks>
public sealed partial class SipInviteSession : IAsyncDisposable, ISipDialogHandler, ISipSessionExtensionContext
{
    private const int MaxGlareRetries = 3;
    private static readonly SipModifyOptions DefaultModify = new();

    private readonly SipSessionHost host;
    private readonly ISipSessionDescriptionHandler handler;
    private readonly SipInviteOptions? uacOptions;
    private readonly SipUasOptions? uasOptions;
    private readonly ISipServerTransaction? inviteServerTransaction;
    private readonly SipDialogSet set;
    private readonly SipSendOptions inviteSendOptions = new();
    private readonly Channel<SipSessionEvent> events;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource terminated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim modifyGate = new(1, 1);
    private readonly long createdTimestamp;
    private readonly Dictionary<SipDialog, SipOfferAnswerState> offerAnswer = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string Tag, uint CSeq), SipRequest> ackCache = [];
    private readonly Dictionary<uint, PendingAck> pendingAcks = [];
    private ISipSessionExtension[] extensions = [];
    private SipRequest initialRequest;
    private SipDialog? dialog;
    private int state;
    private SipSessionTermination? termination;
    private bool terminationFinal;
    private int eventReader;

    // User agent client.
    private InviteAttempt? attempt;
    private TaskCompletionSource<SipInviteOutcome>? inviteOutcome;
    private SipOfferAnswerState inviteOfferAnswer = new();
    private SipBody? lastAnswerPassed;
    private int attemptCount;
    private int glareRetries;
    private bool cancelRequested;
    private SipReason? cancelReason;
    private bool awaitingRetry;
    private ITimer? retryWindowTimer;
    private ITimer? glareTimer;
    private SipDigestClient? digest;

    // User agent server.
    private SipOfferContext? undeliveredInviteAnswer;
    private bool finalSent;
    private bool byeHeld;
    private SipReason? heldByeReason;
    private SipSessionEndCause heldByeCause = SipSessionEndCause.LocalBye;

    // Both.
    private OutgoingModify? pendingModify;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlySet<string> peerSupported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<SipMethod> peerAllow = new HashSet<SipMethod>();
    private Func<SipSessionRequest, CancellationToken, ValueTask>? infoHandler;

    private SipInviteSession(SipSessionHost host, ISipSessionDescriptionHandler handler, SipInviteOptions options)
    {
        this.host = host;
        this.handler = new ScopedDescriptionHandler(this, handler);
        uacOptions = options;
        Role = SipRole.Uac;
        createdTimestamp = host.Time.GetTimestamp();
        events = CreateEventChannel(host);
        string callId = options.CallId ?? SipDialogId.CreateCallId(options.From.Uri.Host);
        LocalParty = options.From.WithTag(SipDialogId.CreateTag());
        RemoteParty = options.To ?? new SipNameAddress(options.Target);
        CallId = callId;
        LocalContact = options.Contact ?? host.LocalContact(options.Target, null);
        inviteSendOptions = new SipSendOptions
        {
            Route = options.Route ?? host.OutboundRoute,
            Transport = options.Transport,
            ConnectionId = options.ConnectionId
        };
        initialRequest = BuildInvite(SipDialogId.CreateInitialCSeq());
        state = (int)SipInviteSessionState.Calling;
        set = host.Dialogs.CreateUacDialogSet(
            initialRequest,
            this,
            new SipDialogOptions { Credentials = options.Credentials, Transport = options.Transport, ConnectionId = options.ConnectionId });
        extensions = CreateExtensions();
        host.OnSessionCreated(this);
    }

    private SipInviteSession(SipSessionHost host, ISipServerTransaction transaction, ISipSessionDescriptionHandler handler, SipUasOptions options)
    {
        this.host = host;
        this.handler = new ScopedDescriptionHandler(this, handler);
        uasOptions = options;
        inviteServerTransaction = transaction;
        Role = SipRole.Uas;
        createdTimestamp = host.Time.GetTimestamp();
        events = CreateEventChannel(host);
        SipRequest request = transaction.Request;
        initialRequest = request;
        CallId = request.CallId;
        RemoteParty = request.From;
        SipResponse template = transaction.CreateResponse(180);
        LocalParty = template.To;
        SipUri remote = SipDialog.ReadContact(request, out SipUri? contact) == ContactRead.Valid ? contact! : request.RequestUri;
        LocalContact = options.Contact ?? host.LocalContact(remote, transaction.Source);
        template.Headers.Set(SipHeaderNames.Contact, LocalContact.ToString());
        state = (int)SipInviteSessionState.Incoming;
        RecordPeerCapabilities(request);
        if (!host.Dialogs.TryCreateUasDialog(
                transaction,
                template,
                this,
                new SipDialogOptions { Credentials = options.Credentials },
                out SipDialog? created,
                out int reject))
        {
            RespondDirect(host.SessionLogger, transaction, reject, null, reject == 503 ? static response => response.Headers.Set(SipHeaderNames.RetryAfter, "5") : null);
            throw new SipSessionException(
                new SipSessionTermination(SipSessionEndCause.LocalReject, SipSessionEndedBy.Local) { StatusCode = reject },
                reject == 503 ? "The dialog limit is reached; the INVITE was answered 503." : "The INVITE cannot create a dialog (RFC 3261 section 12.1.1); it was answered 400.");
        }

        dialog = created;
        set = created.Set;
        extensions = CreateExtensions();
        host.OnSessionCreated(this);

        // The checks that answer the INVITE run first on the executor, before any API call queued after construction.
        set.Executor.PostRequired(static (session, token) => session.StartUasAsync(token), this);
        transaction.Cancelled.Register(static state => ((SipInviteSession)state!).OnPeerCancelled(), this);
    }

    /// <summary>Gets the state.</summary>
    public SipInviteSessionState State => (SipInviteSessionState)Volatile.Read(ref state);

    /// <summary>Gets whether the local side sent the INVITE (<see cref="SipRole.Uac"/>) or received it.</summary>
    public SipRole Role { get; }

    /// <summary>Gets the Call-ID.</summary>
    public string CallId { get; }

    /// <summary>Gets the local party with the local tag (From of the INVITE we send, To of the one we answer).</summary>
    public SipNameAddress LocalParty { get; }

    /// <summary>Gets the remote party (To of the INVITE we send, without tag; From of the one we answer, with tag).</summary>
    public SipNameAddress RemoteParty { get; }

    /// <summary>Gets the local Contact.</summary>
    public SipNameAddress LocalContact { get; }

    /// <summary>Gets the session's dialog: the user agent server's dialog, or the user agent client's confirmed dialog; null before.</summary>
    public SipDialog? Dialog => Volatile.Read(ref dialog);

    /// <summary>Gets the early dialogs (user agent client: one per fork that sent a provisional with a To tag and no 2xx yet).</summary>
    public IReadOnlyList<SipDialog> EarlyDialogs => set.EarlyDialogs;

    /// <summary>
    /// Gets why the session ended, or null while it lasts. An end the peer brought about (BYE, CANCEL) is here before the
    /// peer has the response that confirms it, and so possibly before <see cref="State"/> is Terminated.
    /// </summary>
    public SipSessionTermination? Termination => Volatile.Read(ref termination) ?? PeerCancellation();

    // The transaction layer takes a CANCEL, and answers it, without waiting for this session's executor: the transaction
    // says the INVITE was cancelled from then on.
    private SipSessionTermination? PeerCancellation() =>
        inviteServerTransaction?.CancelRequest is { } cancel
            ? new SipSessionTermination(SipSessionEndCause.RemoteCancel, SipSessionEndedBy.Remote)
            {
                StatusCode = 487,
                Reason = ReasonOf(cancel),
                Request = cancel
            }
            : null;

    /// <summary>Gets the INVITE: as last sent (user agent client) or as received.</summary>
    public SipRequest Request => Volatile.Read(ref initialRequest);

    /// <summary>Gets the host clock's timestamp when the session was created (the start of its telemetry duration).</summary>
    internal long CreatedTimestamp => createdTimestamp;

    /// <summary>
    /// Gets or sets the handler of INFO requests in the dialog (RFC 6086). It runs on the session's
    /// executor; when it returns without answering, the session answers 200. Without a handler, INFO gets 405 and
    /// <c>Allow</c> does not list it. A task the handler starts and leaves running is ordinary application work once the
    /// handler returns (see the class remarks).
    /// </summary>
    public Func<SipSessionRequest, CancellationToken, ValueTask>? InfoHandler
    {
        get => Volatile.Read(ref infoHandler);
        set => Volatile.Write(ref infoHandler, value);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Creation
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Creates a user agent client session; <see cref="InviteAsync"/> sends the INVITE.</summary>
    /// <exception cref="InvalidOperationException">The dialog limit is reached.</exception>
    internal static SipInviteSession CreateUac(SipSessionHost host, SipInviteOptions options, ISipSessionDescriptionHandler descriptions)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(descriptions);
        ArgumentNullException.ThrowIfNull(options.Target);
        ArgumentNullException.ThrowIfNull(options.From);
        if (!options.Target.IsSip)
        {
            throw new ArgumentException("The target must be a sip or sips URI.", nameof(options));
        }

        return new SipInviteSession(host, descriptions, options);
    }

    internal static SipInviteSession CreateUas(SipSessionHost host, ISipServerTransaction transaction, ISipSessionDescriptionHandler descriptions, SipUasOptions options) =>
        new(host, transaction, descriptions, options);

    // ---------------------------------------------------------------------------------------------------------------
    // Events
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads the session's events in order until <see cref="SipSessionEvent.Terminated"/>. Single reader (the session's
    /// owner); the buffer is bounded and drops the oldest events for a reader that falls far behind, never Terminated.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another reader was started.</exception>
    public IAsyncEnumerable<SipSessionEvent> ReadEventsAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref eventReader, 1) != 0)
        {
            throw new InvalidOperationException("The session's events have a single reader.");
        }

        return events.Reader.ReadAllAsync(cancellationToken);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // User agent client API
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends the INVITE and returns when it ends: connected (a 2xx, acknowledged), rejected,
    /// redirected (3xx, not followed), cancelled, or failed. Digest challenges, 422 (with the session timer
    /// extension), and 491 are retried within the attempt limit. Cancelling <paramref name="cancellationToken"/> cancels the
    /// INVITE (<see cref="CancelAsync"/>); the method then still returns the outcome.
    /// </summary>
    /// <exception cref="InvalidOperationException">The session is not a user agent client, or the INVITE was already sent.</exception>
    public async ValueTask<SipInviteOutcome> InviteAsync(CancellationToken cancellationToken = default)
    {
        if (Role != SipRole.Uac)
        {
            throw new InvalidOperationException("Only a user agent client session sends an INVITE.");
        }

        if (set.Executor.IsCurrent)
        {
            return await Detach(() => InviteAsync(cancellationToken).AsTask()).ConfigureAwait(false);
        }

        Task<SipInviteOutcome> outcome = await set.Executor.InvokeAsync(
            async token =>
            {
                if (inviteOutcome is not null)
                {
                    throw new InvalidOperationException("The INVITE was already sent; use RetryAsync after a failure.");
                }

                inviteOutcome = new TaskCompletionSource<SipInviteOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<SipInviteOutcome> task = inviteOutcome.Task;
                await StartAttemptAsync(first: true, adjust: null, token).ConfigureAwait(false);
                return task;
            },
            CancellationToken.None).ConfigureAwait(false);
        return await WaitOutcomeAsync(outcome, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts another INVITE attempt after a rejected or redirected one: the same
    /// Call-ID and From tag, CSeq + 1, a new branch, and a new offer from the description handler (which the caller may
    /// have changed, such as plain RTP after a 488 to an SDES offer). Counted against the attempt limit.
    /// </summary>
    /// <param name="adjust">Changes the new INVITE before it is sent, or null.</param>
    /// <param name="cancellationToken">Cancels the new INVITE.</param>
    /// <exception cref="InvalidOperationException">The last outcome does not allow a retry, the attempt limit is reached, or the session ended.</exception>
    public async ValueTask<SipInviteOutcome> RetryAsync(Action<SipRequest>? adjust = null, CancellationToken cancellationToken = default)
    {
        if (Role != SipRole.Uac)
        {
            throw new InvalidOperationException("Only a user agent client session retries an INVITE.");
        }

        if (set.Executor.IsCurrent)
        {
            return await Detach(() => RetryAsync(adjust, cancellationToken).AsTask()).ConfigureAwait(false);
        }

        Task<SipInviteOutcome> outcome = await set.Executor.InvokeAsync(
            async token =>
            {
                if (!awaitingRetry || terminationFinal)
                {
                    throw new InvalidOperationException("RetryAsync follows a rejected or redirected INVITE outcome, within 64·T1.");
                }

                if (attemptCount >= host.MaxInviteAttempts)
                {
                    throw new InvalidOperationException($"The attempt limit ({host.MaxInviteAttempts.ToString(CultureInfo.InvariantCulture)}) is reached.");
                }

                awaitingRetry = false;
                retryWindowTimer?.Dispose();
                retryWindowTimer = null;
                Volatile.Write(ref termination, null);
                cancelRequested = false;
                cancelReason = null;
                glareRetries = 0;
                SetState(SipInviteSessionState.Calling);
                inviteOutcome = new TaskCompletionSource<SipInviteOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task<SipInviteOutcome> task = inviteOutcome.Task;
                await StartAttemptAsync(first: false, adjust, token).ConfigureAwait(false);
                return task;
            },
            CancellationToken.None).ConfigureAwait(false);
        return await WaitOutcomeAsync(outcome, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the INVITE (RFC 3261 section 9.1): the CANCEL is held until a provisional arrives and not sent
    /// once a final response has; it carries <paramref name="reason"/> (RFC 3326) and is never authenticated. Every fork is
    /// cancelled. A 2xx that crosses the CANCEL is acknowledged and ended with BYE (<c>Reason: SIP;cause=487</c>). Does
    /// nothing after a final response.
    /// </summary>
    public async ValueTask CancelAsync(SipReason? reason = null)
    {
        if (Role != SipRole.Uac)
        {
            throw new InvalidOperationException("Only a user agent client session cancels its INVITE; a user agent server rejects it.");
        }

        if (set.Executor.IsCurrent)
        {
            await CancelCoreAsync(reason).ConfigureAwait(false);
            return;
        }

        try
        {
            await set.Executor.InvokeAsync(_ => CancelCoreAsync(reason), CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The session's executor is gone: nothing left to cancel.
        }
    }

    /// <summary>
    /// Sends BYE in one early dialog (user agent client; RFC 3261 section 15 allows BYE on early dialogs) without cancelling
    /// the INVITE for the other forks.
    /// </summary>
    /// <exception cref="InvalidOperationException">No early dialog has that tag.</exception>
    public async ValueTask ByeEarlyDialogAsync(string remoteTag, SipReason? reason = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteTag);
        if (Role != SipRole.Uac)
        {
            throw new InvalidOperationException("Only the caller sends BYE in an early dialog (RFC 3261 section 15).");
        }

        Task bye = await InvokeOnExecutorAsync(
            _ =>
            {
                if (!set.TryGetDialog(remoteTag, out SipDialog? early) || early.State != SipDialogState.Early)
                {
                    throw new InvalidOperationException("No early dialog has that remote tag.");
                }

                return ValueTask.FromResult(StartBye(early, reason));
            }).ConfigureAwait(false);
        await bye.ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // User agent server API
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends a provisional response to the INVITE. With <paramref name="includeBody"/>, it carries the
    /// answer to the INVITE's offer (cached and repeated byte for byte in the 2xx when unreliable: an early media preview,
    /// RFC 6337 section 3.1) or, for an offer-less INVITE, an offer (reliable only). A 180 carries no body unless asked.
    /// <paramref name="reliable"/> asks for a reliable provisional (RFC 3262), which needs the 100rel extension and a peer
    /// that supports it; the extension may also make a provisional reliable on its own when the INVITE requires 100rel.
    /// </summary>
    /// <param name="statusCode">The status, 101-199 (default 180).</param>
    /// <param name="includeBody">Whether to include the answer (or offer).</param>
    /// <param name="reliable">Whether to send it reliably.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 101-199.</exception>
    /// <exception cref="InvalidOperationException">The session is not a user agent server, a final response was sent, or a reliable provisional cannot be sent.</exception>
    /// <exception cref="SipSessionException">The session ended (the peer cancelled, the handler rejected the offer).</exception>
    public async ValueTask SendProvisionalAsync(int statusCode = 180, bool includeBody = false, bool reliable = false, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 101);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 199);
        RequireUas();
        await InvokeOnExecutorAsync(token => SendProvisionalCoreAsync(statusCode, includeBody, reliable, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts the INVITE with a 2xx: the answer to its offer (the cached preview answer when one went
    /// out in an unreliable provisional), or an offer for an offer-less INVITE, whose answer must come in the ACK. The 2xx
    /// is retransmitted at T1 doubling to T2 over every transport until the ACK (RFC 3261 section 13.3.1.4).
    /// Completes when the ACK arrives.
    /// </summary>
    /// <param name="cancellationToken">Abandons the wait for the ACK; the session goes on.</param>
    /// <exception cref="InvalidOperationException">The session is not a user agent server or a final response was sent.</exception>
    /// <exception cref="SipSessionException">
    /// The session ended first: the peer cancelled (<see cref="SipSessionEndCause.RemoteCancel"/>), no ACK within 64·T1 (BYE
    /// sent; <see cref="SipSessionEndCause.AckTimeout"/>), the ACK lacked the answer to our offer, or the handler rejected the offer.
    /// </exception>
    public async ValueTask AcceptAsync(CancellationToken cancellationToken = default)
    {
        RequireUas();
        if (set.Executor.IsCurrent)
        {
            await Detach(() => AcceptAsync(cancellationToken).AsTask()).ConfigureAwait(false);
            return;
        }

        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            await extension.BeforeFinalResponseAsync(cancellationToken).ConfigureAwait(false);
        }

        Task ack = await set.Executor.InvokeAsync(AcceptCoreAsync, cancellationToken).ConfigureAwait(false);
        await ack.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Rejects the INVITE with a final response.</summary>
    /// <param name="statusCode">The status, 300-699.</param>
    /// <param name="reasonPhrase">The reason phrase, or null for the standard one.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusCode"/> is not 300-699.</exception>
    /// <exception cref="InvalidOperationException">The session is not a user agent server or a final response was sent.</exception>
    public async ValueTask RejectAsync(int statusCode, string? reasonPhrase = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(statusCode, 699);
        RequireUas();
        await InvokeOnExecutorAsync(
            async token =>
            {
                ThrowIfUasAnswered();
                await RejectCoreAsync(statusCode, reasonPhrase, null, SipSessionEndCause.LocalReject, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Both
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Modifies the session with a re-INVITE or UPDATE. Local modifications run one at a time in call
    /// order; one waits for the ACK of the initial 2xx (RFC 5407 section 3.1.5) and for incoming INVITE transactions to
    /// finish (RFC 3261 section 14.1). A 491 is retried after the RFC 3261 section 14.1 random delay (2.1-4 s when the local
    /// side owns the Call-ID, else 0-2 s) with a new offer, up to three times; a 500 with
    /// <c>Retry-After</c> of at most 10 s after that delay. A rejection rolls the offer back
    /// (<see cref="ISipSessionDescriptionHandler.OfferFailed"/>) and leaves the session unchanged.
    /// </summary>
    /// <param name="options">The method, whether to offer, a Reason, extra headers; null for a re-INVITE with an offer.</param>
    /// <param name="cancellationToken">Cancels a pending re-INVITE (<see cref="CancelModifyAsync"/>) or abandons waiting for an UPDATE.</param>
    /// <exception cref="InvalidOperationException">The session has no dialog in which the modification is allowed yet.</exception>
    public ValueTask<SipModifyOutcome> ModifyAsync(SipModifyOptions? options = null, CancellationToken cancellationToken = default) =>
        new(ModifyCoreAsync(options ?? DefaultModify, null, cancellationToken));

    /// <summary>
    /// Cancels the pending outgoing re-INVITE (RFC 3261 section 9 allows CANCEL of a re-INVITE; <c>pjua/sip_inv.c:3582-3638</c>).
    /// A 487 rolls its offer back and its <see cref="ModifyAsync"/> returns <see cref="SipModifyOutcomeKind.Rejected"/>.
    /// Does nothing when no re-INVITE is pending or its final response arrived.
    /// </summary>
    public async ValueTask CancelModifyAsync()
    {
        try
        {
            await InvokeOnExecutorAsync(
                async _ =>
                {
                    if (pendingModify is { Method: SipModifyMethod.Reinvite, FinalHandled: false } modify)
                    {
                        await modify.Transaction!.CancelAsync(null).ConfigureAwait(false);
                    }

                    return true;
                }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The session is gone.
        }
    }

    /// <summary>
    /// Sends a non-INVITE request in the session's dialog (INFO, OPTIONS, MESSAGE and the like) and returns its final
    /// response; digest challenges are answered with the session's credentials.
    /// </summary>
    /// <param name="method">The method; not INVITE, ACK, CANCEL, BYE (<see cref="EndAsync"/>), UPDATE (<see cref="ModifyAsync"/>), or PRACK.</param>
    /// <param name="body">The body, or null.</param>
    /// <param name="decorate">Adds headers, or null.</param>
    /// <param name="cancellationToken">Abandons the wait; the transaction completes.</param>
    /// <exception cref="ArgumentException">The method is one the session sends itself.</exception>
    /// <exception cref="InvalidOperationException">The session has no dialog.</exception>
    public async ValueTask<SipResponse> SendRequestAsync(SipMethod method, SipBody? body = null, Action<SipRequest>? decorate = null, CancellationToken cancellationToken = default)
    {
        if (method.IsDefault || method == SipMethod.Invite || method == SipMethod.Ack || method == SipMethod.Cancel ||
            method == SipMethod.Bye || method == SipMethod.Update || method == SipMethod.Prack)
        {
            throw new ArgumentException($"{method} is sent by the session's own operations.", nameof(method));
        }

        (SipDialog target, SipRequest request) = await InvokeOnExecutorAsync(
            _ =>
            {
                SipDialog current = Dialog is { State: not SipDialogState.Terminated } d
                    ? d
                    : throw new InvalidOperationException("The session has no dialog to send in.");
                SipRequest request = current.CreateRequest(method);
                if (body is not null)
                {
                    request.SetBody(body);
                }

                decorate?.Invoke(request);
                ForEachExtension(extension => extension.OnSendingRequest(request, SipSessionRequestKind.Other, current));
                return ValueTask.FromResult((current, request));
            },
            cancellationToken).ConfigureAwait(false);
        return await target.SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the session the way its state requires (pjsip's <c>end_session</c>,
    /// <c>pjua/sip_inv.c:3466-3519</c>): a calling user agent client cancels (every fork); a user agent server that has not
    /// answered rejects (603, or the status of a SIP <paramref name="reason"/> in 300-699); a user agent server whose 2xx
    /// is not acknowledged holds the BYE until the ACK arrives or the retransmission gives up (RFC 3261 section 15); a
    /// confirmed session sends BYE with <paramref name="reason"/> and ends locally even when the BYE fails. Completes when
    /// the session has terminated (for BYE, when the BYE got its final response).
    /// </summary>
    public async ValueTask EndAsync(SipReason? reason = null, CancellationToken cancellationToken = default)
    {
        if (set.Executor.IsCurrent)
        {
            _ = Detach(() => EndAsync(reason, CancellationToken.None).AsTask());
            return;
        }

        Task done;
        try
        {
            done = await set.Executor.InvokeAsync(
                token => EndCoreAsync(SipSessionEndCause.LocalBye, 0, reason, token),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await done.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The end is local; a failed BYE or CANCEL still ends the session.
        }
    }

    /// <summary>Ends the session (<see cref="EndAsync"/>) and releases it.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await EndAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }

        try
        {
            await set.Executor.InvokeAsync(
                _ =>
                {
                    if (!terminationFinal)
                    {
                        Terminate(new SipSessionTermination(SipSessionEndCause.Disposed, SipSessionEndedBy.Local));
                    }

                    // Usages that outlived the session end with the dialog set after its linger.
                    set.Close();
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The dialog set is gone with its executor.
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Internal helpers shared with the stack and extensions
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Returns the option tags of <c>Require</c> that neither the host nor an extension supports (RFC 3261 section 8.2.2.3).</summary>
    internal static List<string>? FindUnsupported(SipSessionHost host, SipRequest request)
    {
        if (!request.Headers.Contains(SipHeaderNames.Require) ||
            !request.Headers.TryGet(SipHeaderFields.Require, out IReadOnlyList<string>? required))
        {
            return null;
        }

        List<string>? unsupported = null;
        foreach (string tag in required)
        {
            if (!SupportsTag(host, tag))
            {
                (unsupported ??= []).Add(tag);
            }
        }

        return unsupported;
    }

    /// <summary>Answers a transaction without a dialog (fire and forget; failures traced).</summary>
    internal static void RespondDirect(ILogger logger, ISipServerTransaction transaction, int statusCode, string? reasonPhrase, Action<SipResponse>? decorate)
    {
        _ = SendAsync();

        async Task SendAsync()
        {
            try
            {
                SipResponse response = transaction.CreateResponse(statusCode, reasonPhrase);
                decorate?.Invoke(response);
                await transaction.SendResponseAsync(response, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                SipSessionLog.DirectResponseFailed(logger, exception, statusCode, transaction.Request.CallId);
            }
        }
    }

    internal async ValueTask SendApplicationResponseAsync(SipDialog target, ISipServerTransaction transaction, SipResponse response, CancellationToken cancellationToken)
    {
        await InvokeOnExecutorAsync(
            async token =>
            {
                await target.SendResponseAsync(transaction, response, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static bool SupportsTag(SipSessionHost host, string tag)
    {
        foreach (string supported in host.OptionTags)
        {
            if (supported.Equals(tag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (ISipSessionExtensionFactory factory in host.Extensions)
        {
            foreach (string supported in factory.OptionTags)
            {
                if (supported.Equals(tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Channel<SipSessionEvent> CreateEventChannel(SipSessionHost host) =>
        Channel.CreateBounded<SipSessionEvent>(new BoundedChannelOptions(Math.Max(4, host.EventCapacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private static Task<T> Detach<T>(Func<Task<T>> work)
    {
        // Leaves the executor's execution context behind, so the work is not mistaken for executor work.
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    private static Task Detach(Func<Task> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }

    private ISipSessionExtension[] CreateExtensions()
    {
        var list = new List<ISipSessionExtension>(host.Extensions.Count);
        foreach (ISipSessionExtensionFactory factory in host.Extensions)
        {
            if (factory.Create(this) is { } extension)
            {
                list.Add(extension);
            }
        }

        return [.. list];
    }

    private async Task<T> InvokeOnExecutorAsync<T>(Func<CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default)
    {
        if (set.Executor.IsCurrent)
        {
            return await work(set.Executor.Stopping).ConfigureAwait(false);
        }

        return await set.Executor.InvokeAsync(work, cancellationToken).ConfigureAwait(false);
    }

    private void RequireUas()
    {
        if (Role != SipRole.Uas)
        {
            throw new InvalidOperationException("Only a user agent server session answers the INVITE.");
        }
    }

    private void ThrowIfUasAnswered()
    {
        if (terminationFinal || State == SipInviteSessionState.Terminated)
        {
            throw new SipSessionException(Termination ?? new SipSessionTermination(SipSessionEndCause.Disposed, SipSessionEndedBy.Local));
        }

        if (finalSent)
        {
            throw new InvalidOperationException("A final response to the INVITE was already sent.");
        }
    }

    private SipRequest BuildInvite(uint cseq)
    {
        SipInviteOptions options = uacOptions!;
        SipRequest request = SipRequest.Create(SipMethod.Invite, options.Target, LocalParty, RemoteParty, CallId, new SipCSeq(cseq, SipMethod.Invite));
        request.Headers.Add(SipHeaderNames.Contact, LocalContact.ToString());
        AddCapabilities(request);
        if (host.UserAgent is { } agent)
        {
            request.Headers.Set(SipHeaderNames.UserAgent, agent);
        }

        return request;
    }

    /// <summary>Sets <c>Allow</c> and <c>Supported</c> (Allow lists only methods with handlers).</summary>
    private void AddCapabilitiesCore(SipMessage message)
    {
        var allow = new List<string>(10) { "INVITE", "ACK", "CANCEL", "BYE", "UPDATE", "OPTIONS" };
        if (InfoHandler is not null)
        {
            allow.Add("INFO");
        }

        var supported = new List<string>(6);
        foreach (string tag in host.OptionTags)
        {
            AddDistinct(supported, tag);
        }

        foreach (ISipSessionExtensionFactory factory in host.Extensions)
        {
            foreach (SipMethod method in factory.Methods)
            {
                if (ClaimsMethod(method))
                {
                    AddDistinct(allow, method.Name);
                }
            }

            foreach (string tag in factory.OptionTags)
            {
                AddDistinct(supported, tag);
            }
        }

        message.Headers.Set(SipHeaderNames.Allow, string.Join(", ", allow));
        if (supported.Count > 0)
        {
            message.Headers.Set(SipHeaderNames.Supported, string.Join(", ", supported));
        }

        static void AddDistinct(List<string> list, string value)
        {
            foreach (string existing in list)
            {
                if (existing.Equals(value, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            list.Add(value);
        }
    }

    /// <summary>Gets whether an extension of this session currently handles <paramref name="method"/>.</summary>
    private bool ClaimsMethod(SipMethod method)
    {
        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            try
            {
                if (extension.HandlesMethod(method))
                {
                    return true;
                }
            }
            catch (Exception exception)
            {
                host.Report(exception);
            }
        }

        return false;
    }

    /// <summary>
    /// Ends the INVITE usage of <paramref name="target"/> (RFC 5057 section 5): the dialog terminates when it was the last
    /// usage, and otherwise lives on for its subscription usages (REFER), which end on their own.
    /// </summary>
    private static void EndInviteUsage(SipDialog target)
    {
        if (target.State != SipDialogState.Terminated)
        {
            // The dialog was created with the INVITE usage (SipDialog's constructor); removing the last usage terminates it.
            target.RemoveUsage(SipMethod.Invite.Name);
        }
    }

    private void RecordPeerCapabilities(SipMessage message)
    {
        if (message.Headers.Contains(SipHeaderNames.Supported) && message.Headers.TryGet(SipHeaderFields.Supported, out IReadOnlyList<string>? tags))
        {
            Volatile.Write(ref peerSupported, new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase));
        }

        if (message.Headers.Contains(SipHeaderNames.Allow) && message.Headers.TryGet(SipHeaderFields.Allow, out IReadOnlyList<SipMethod>? methods))
        {
            Volatile.Write(ref peerAllow, new HashSet<SipMethod>(methods));
        }
    }

    private SipOfferAnswerState OfferAnswerOf(SipDialog target)
    {
        if (!offerAnswer.TryGetValue(target, out SipOfferAnswerState? value))
        {
            // A new fork starts from the INVITE's state: our offer outstanding, or none for an offer-less INVITE.
            value = Role == SipRole.Uac ? inviteOfferAnswer.Clone() : new SipOfferAnswerState();
            offerAnswer.Add(target, value);
        }

        return value;
    }

    private void SetState(SipInviteSessionState next)
    {
        if (Interlocked.Exchange(ref state, (int)next) == (int)next)
        {
            return;
        }

        ForEachExtension(extension => extension.OnStateChanged(next));
    }

    private void Post(SipSessionEvent sessionEvent)
    {
        if (!events.Writer.TryWrite(sessionEvent))
        {
            SipSessionLog.EventAfterEnd(host.SessionLogger, CallId, sessionEvent.GetType().Name);
        }
    }

    private void Signal()
    {
        TaskCompletionSource previous = Interlocked.Exchange(ref changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult();
    }

    private void ForEachExtension(Action<ISipSessionExtension> action)
    {
        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            try
            {
                action(extension);
            }
            catch (Exception exception)
            {
                host.Report(exception);
            }
        }
    }

    private void RunDetachedCore(Func<CancellationToken, Task> work, CancellationToken token)
    {
        _ = Detach(async () =>
        {
            try
            {
                await work(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The session ended.
            }
            catch (Exception exception)
            {
                host.Report(exception);
            }
        });
    }

    private TimeSpan T1 => host.Timers().T1;

    private TimeSpan T2 => host.Timers().T2;

    private bool TryGetDescription(SipMessage message, out SipBody? description, out int rejectStatus, out Action<SipResponse>? decorate) =>
        SipOfferAnswerState.TryExtract(message, handler.ContentTypes, out description, out rejectStatus, out decorate);

    /// <summary>Gets a response's session description, tolerating an unusable one (a response cannot be rejected).</summary>
    private SipBody? DescriptionOf(SipResponse response)
    {
        if (TryGetDescription(response, out SipBody? description, out _, out _))
        {
            return description;
        }

        SipSessionLog.UnusableBody(host.SessionLogger, CallId, response.ContentType, response.StatusCode);
        return null;
    }

    private SipReason? ReasonOf(SipMessage message) =>
        message.Headers.Contains(SipHeaderNames.Reason) && message.Headers.TryGet(SipHeaderFields.Reason, out IReadOnlyList<SipReason>? reasons) && reasons.Count > 0
            ? reasons[0]
            : null;

    private async Task<SipInviteOutcome> WaitOutcomeAsync(Task<SipInviteOutcome> outcome, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return await outcome.ConfigureAwait(false);
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => _ = ((SipInviteSession)state!).CancelAsync(new SipReason("SIP", 487, "Request Terminated")).AsTask(),
            this);
        return await outcome.ConfigureAwait(false);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // User agent client: attempts and responses
    // ---------------------------------------------------------------------------------------------------------------

    private async ValueTask StartAttemptAsync(bool first, Action<SipRequest>? adjust, CancellationToken token)
    {
        SipInviteOptions options = uacOptions!;
        SipRequest request = first ? initialRequest : BuildInvite(initialRequest.CSeq.Number + 1);
        inviteOfferAnswer = new SipOfferAnswerState();
        offerAnswer.Clear();
        lastAnswerPassed = null;
        if (options.OfferInInvite)
        {
            var context = new SipOfferContext(SipOfferKind.InitialInvite, null, request);
            SipBody offer = await handler.CreateOfferAsync(context, token).ConfigureAwait(false);
            request.SetBody(offer);
            inviteOfferAnswer.BeginLocalOffer(context, offer);
        }

        AddCapabilities(request);
        options.Decorate?.Invoke(request);
        adjust?.Invoke(request);
        ForEachExtension(extension => extension.OnSendingRequest(request, SipSessionRequestKind.InitialInvite, null));
        if (!first)
        {
            set.UpdateRequest(request);
        }

        if (digest is { HasChallenges: true } client)
        {
            // Credentials learned on an earlier attempt are sent pre-emptively with the next nonce count (design section 9.2).
            client.BeginRequest();
            client.Authorize(request);
        }

        SendAttempt(request);
    }

    private void SendAttempt(SipRequest request)
    {
        attemptCount++;
        Volatile.Write(ref initialRequest, request);
        ISipClientTransaction transaction = host.Transactions.SendRequest(request, inviteSendOptions);
        var current = new InviteAttempt(transaction);
        attempt = current;
        StartInviteReader(current);
        if (cancelRequested)
        {
            _ = transaction.CancelAsync(cancelReason).AsTask();
        }
    }

    private void StartInviteReader(InviteAttempt current)
    {
        // The reader outlives the session's own lifetime: forked 2xx responses until Timer M must still be acknowledged.
        RunDetachedCore(
            async _ =>
            {
                try
                {
                    await foreach (SipResponse response in current.Transaction.ReadResponsesAsync(CancellationToken.None).ConfigureAwait(false))
                    {
                        set.Executor.PostRequired(
                            static (s, token) => s.Session.HandleInviteResponseAsync(s.Attempt, s.Response, token),
                            (Session: this, Attempt: current, Response: response));
                    }
                }
                finally
                {
                    set.Executor.PostRequired(static (s, token) => s.Session.OnInviteTransactionEndedAsync(s.Attempt), (Session: this, Attempt: current));
                }
            },
            CancellationToken.None);
    }

    private ValueTask OnInviteTransactionEndedAsync(InviteAttempt ended)
    {
        if (!ReferenceEquals(ended, attempt))
        {
            return ValueTask.CompletedTask;
        }

        // The INVITE client transaction is over (RFC 3261 section 13.2.2.4: Timer M after a 2xx, or the final failure):
        // forks that never sent a 2xx are abandoned.
        set.TerminateEarlyDialogs(SipDialogTerminationReason.ForkAbandoned);
        if (!ended.FinalHandled && inviteOutcome is { Task.IsCompleted: false })
        {
            FailInvite(SipSessionEndCause.TransportFailed, null, ended.Transaction.FinalResponse.IsCompletedSuccessfully ? ended.Transaction.FinalResponse.Result : null);
        }

        return ValueTask.CompletedTask;
    }

    private async ValueTask HandleInviteResponseAsync(InviteAttempt current, SipResponse response, CancellationToken token)
    {
        if (response.StatusCode == 100)
        {
            return;
        }

        SipDialogResponseResult result = set.ProcessResponse(response);
        if (!ReferenceEquals(current, attempt))
        {
            // A superseded attempt (digest, 422, glare, RetryAsync): its responses no longer match the dialog set's request.
            return;
        }

        (SipResponseVerdict verdict, ISipSessionExtension? decider) = await AskExtensionsAsync(
            new SipSessionResponse(current.Transaction.Request, response, SipSessionRequestKind.InitialInvite, result.Dialog),
            token).ConfigureAwait(false);
        if (verdict.Action == SipResponseAction.Consume)
        {
            return;
        }

        if (response.IsProvisional)
        {
            await HandleProvisionalAsync(current, response, result, verdict.Action == SipResponseAction.ContinueReliable ? decider : null, token).ConfigureAwait(false);
            return;
        }

        if (response.IsSuccess)
        {
            await HandleSuccessAsync(current, response, result, token).ConfigureAwait(false);
            return;
        }

        await HandleInviteFailureAsync(current, response, verdict, token).ConfigureAwait(false);
    }

    private async ValueTask<(SipResponseVerdict Verdict, ISipSessionExtension? Decider)> AskExtensionsAsync(SipSessionResponse response, CancellationToken token)
    {
        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            SipResponseVerdict verdict = await extension.OnResponseAsync(response, token).ConfigureAwait(false);
            if (verdict.Action != SipResponseAction.Continue)
            {
                return (verdict, extension);
            }
        }

        return (SipResponseVerdict.Continue, null);
    }

    private async ValueTask HandleProvisionalAsync(InviteAttempt current, SipResponse response, SipDialogResponseResult result, ISipSessionExtension? reliableBy, CancellationToken token)
    {
        SipDialog? early = result.Dialog;
        string? tag = string.IsNullOrEmpty(response.To.Tag) ? null : response.To.Tag;
        SipBody? body = DescriptionOf(response);
        SipBody? prackAnswer = null;
        bool reliable = reliableBy is not null && early is not null;
        RecordPeerCapabilities(response);
        if (early is not null && result.Kind is SipDialogResponseKind.EarlyCreated or SipDialogResponseKind.EarlyUpdated)
        {
            if (State == SipInviteSessionState.Calling)
            {
                SetState(SipInviteSessionState.Early);
            }

            SipOfferAnswerState offers = OfferAnswerOf(early);
            if (body is not null)
            {
                if (offers.HasLocalOffer)
                {
                    // An answer to our INVITE offer: a preview when unreliable (RFC 6337 section 3.1), final when reliable.
                    if (reliable)
                    {
                        if (await PassInitialAnswerAsync(offers, body, response, provisional: false, tag, token).ConfigureAwait(false))
                        {
                            offers.AnswerReceived(body, reliable: true);
                        }
                    }
                    else if (!SipOfferAnswerState.SameDescription(body, offers.LastAnswerReceived))
                    {
                        await PassInitialAnswerAsync(offers, body, response, provisional: true, tag, token).ConfigureAwait(false);
                        offers.PreviewAnswerReceived(body);
                    }
                }
                else if (reliable && offers.Phase == SipOfferAnswerPhase.Stable && !offers.Negotiated)
                {
                    // An offer in a reliable provisional to our offer-less INVITE: the answer goes in the PRACK (RFC 3262 section 5).
                    offers.RemoteOfferReceived(SipOfferKind.OfferInReliableProvisional, body);
                    SipAnswerResult answer = await handler.AnswerAsync(body, new SipOfferContext(SipOfferKind.OfferInReliableProvisional, early, current.Transaction.Request), token).ConfigureAwait(false);
                    if (answer.Accepted)
                    {
                        offers.AnswerSent(answer.Answer, reliable: true);
                        prackAnswer = answer.Answer;
                    }
                    else
                    {
                        offers.RemoteOfferRejected();
                        await CancelCoreAsync(new SipReason("SIP", answer.RejectStatus, answer.Warning)).ConfigureAwait(false);
                    }
                }
            }
        }

        Post(new SipSessionEvent.Provisional(response, tag, body is not null));
        if (reliable)
        {
            await reliableBy!.OnReliableProvisionalAsync(early!, response, prackAnswer, token).ConfigureAwait(false);
        }
    }

    /// <summary>Passes an answer to the INVITE's offer to the handler unless it already has exactly this one.</summary>
    /// <returns>Whether the handler accepted it (true when not passed because it already had it).</returns>
    private async ValueTask<bool> PassInitialAnswerAsync(SipOfferAnswerState offers, SipBody answer, SipResponse response, bool provisional, string? tag, CancellationToken token)
    {
        if (SipOfferAnswerState.SameDescription(answer, lastAnswerPassed))
        {
            return true;
        }

        lastAnswerPassed = answer;
        SipApplyResult result = await handler.ApplyAnswerAsync(
            answer,
            new SipAnswerContext(offers.PendingKind ?? SipOfferKind.InitialInvite, response, null, provisional, !provisional || response.IsSuccess, tag),
            token).ConfigureAwait(false);
        if (!result.Accepted)
        {
            SipSessionLog.AnswerRejected(host.SessionLogger, CallId, tag, result.Warning);
        }

        return result.Accepted;
    }

    private async ValueTask HandleSuccessAsync(InviteAttempt current, SipResponse response, SipDialogResponseResult result, CancellationToken token)
    {
        SipDialog? target = result.Dialog;
        if (target is null)
        {
            return;
        }

        switch (result.Kind)
        {
            case SipDialogResponseKind.Confirmed:
                await HandleConfirmedAsync(current, response, target, token).ConfigureAwait(false);
                break;
            case SipDialogResponseKind.ForkConfirmed:
                // A second fork answered (decision 24; RFC 3261 section 13.2.2.4; pjsua_call.c:6986-7025): acknowledge, then end it.
                await AckAndByeAsync(target, response, current.Transaction.Request, null, token).ConfigureAwait(false);
                break;
            case SipDialogResponseKind.Retransmission:
                await ResendAckAsync(target, response, current.Transaction.Request, token).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask HandleConfirmedAsync(InviteAttempt current, SipResponse response, SipDialog target, CancellationToken token)
    {
        RecordPeerCapabilities(response);
        if (inviteOutcome is not { Task.IsCompleted: false } || cancelRequested || terminationFinal)
        {
            // 200 after CANCEL, or a fork's 2xx after the INVITE already ended: confirmed by protocol, so acknowledged and
            // ended (decision 37; re/sipsess/connect.c:162, 195; lk/outbound.go:699-735).
            SipReason? reason = cancelRequested ? new SipReason("SIP", 487, "Request Terminated") : null;
            await AckAndByeAsync(target, response, current.Transaction.Request, reason, token).ConfigureAwait(false);
            if (inviteOutcome is { Task.IsCompleted: false })
            {
                current.FinalHandled = true;
                Volatile.Write(ref dialog, target);
                FinishInvite(
                    new SipInviteOutcome(SipInviteOutcomeKind.Cancelled, response),
                    new SipSessionTermination(SipSessionEndCause.LocalCancel, SipSessionEndedBy.Local) { StatusCode = response.StatusCode, Reason = cancelReason, Response = response },
                    final: true);
            }

            return;
        }

        current.FinalHandled = true;
        Volatile.Write(ref dialog, target);
        SipOfferAnswerState offers = OfferAnswerOf(target);
        string? tag = target.Id.RemoteTag;
        SipBody? body = DescriptionOf(response);
        SipBody? ackBody = null;
        string? failure = null;
        if (offers.HasLocalOffer)
        {
            // Our offer is answered here, or was by a preview from this fork that the 2xx need not repeat (SIPSorcery issue
            // 414 handled at the session layer, design section 8.12).
            SipBody? effective = body ?? offers.LastAnswerReceived;
            if (effective is null)
            {
                failure = "no answer";
                if (offers.LocalOfferFailed() is { } context)
                {
                    handler.OfferFailed(context, response);
                }
            }
            else if (await PassInitialAnswerAsync(offers, effective, response, provisional: false, tag, token).ConfigureAwait(false))
            {
                offers.AnswerReceived(effective, reliable: true);
            }
            else
            {
                failure = "answer not acceptable";
                offers.LocalOfferFailed();
            }
        }
        else if (!offers.Negotiated)
        {
            // An offer-less INVITE: the offer is in the 2xx, the answer goes in the ACK (RFC 3261 section 13.2.1).
            if (body is null)
            {
                failure = "no offer";
            }
            else
            {
                offers.RemoteOfferReceived(SipOfferKind.OfferInFinalResponse, body);
                SipAnswerResult answer = await handler.AnswerAsync(body, new SipOfferContext(SipOfferKind.OfferInFinalResponse, target, current.Transaction.Request), token).ConfigureAwait(false);
                if (answer.Accepted)
                {
                    ackBody = answer.Answer;
                    offers.AnswerSent(answer.Answer, reliable: true);
                }
                else
                {
                    offers.RemoteOfferRejected();
                    failure = answer.Warning ?? "offer not acceptable";
                }
            }
        }

        SipRequest ack = BuildAck(target, response.CSeq.Number, current.Transaction.Request, ackBody);
        await SendAckAsync(target, ack, token).ConfigureAwait(false);
        if (failure is not null)
        {
            // A protocol failure, not a rejection: the dialog got its ACK; end it (design section 8.2).
            var reason = new SipReason("SIP", 488, failure);
            _ = StartBye(target, reason);
            FinishInvite(
                new SipInviteOutcome(SipInviteOutcomeKind.Failed, response) { Dialog = target },
                new SipSessionTermination(SipSessionEndCause.OfferAnswerFailed, SipSessionEndedBy.Local) { StatusCode = response.StatusCode, Reason = reason, Response = response },
                final: true);
            return;
        }

        SetState(SipInviteSessionState.Confirmed);
        Post(new SipSessionEvent.Connected(target));
        Signal();
        inviteOutcome.TrySetResult(new SipInviteOutcome(SipInviteOutcomeKind.Connected, response) { Dialog = target });
    }

    private async ValueTask HandleInviteFailureAsync(InviteAttempt current, SipResponse response, SipResponseVerdict verdict, CancellationToken token)
    {
        if (current.FinalHandled)
        {
            return;
        }

        current.FinalHandled = true;
        int status = response.StatusCode;
        ISipClientTransaction transaction = current.Transaction;
        bool peerResponse = transaction.Failure == SipClientTransactionFailure.None;
        if (!cancelRequested && peerResponse && inviteOutcome is { Task.IsCompleted: false })
        {
            if (verdict.Action == SipResponseAction.Retry && RetryCopy(current, verdict.Adjust))
            {
                return;
            }

            if (status is 401 or 407)
            {
                if (TryDigestRetry(current, response, out SipAuthenticationFailedException? authFailure))
                {
                    return;
                }

                InitialOfferFailed(response);
                FinishInvite(
                    new SipInviteOutcome(SipInviteOutcomeKind.Failed, response),
                    new SipSessionTermination(SipSessionEndCause.AuthenticationFailed, SipSessionEndedBy.Remote) { StatusCode = status, Response = response },
                    final: true);
                if (authFailure is not null)
                {
                    SipSessionLog.AuthenticationFailed(host.SessionLogger, CallId, authFailure.Realm, authFailure.Reason, authFailure.StatusCode);
                }

                return;
            }

            if (status == 491 && glareRetries < MaxGlareRetries && attemptCount < host.MaxInviteAttempts)
            {
                // A B2BUA's glare on an initial INVITE (design section 8.3): retry after the RFC 3261 section 14.1 delay.
                InitialOfferFailed(response);
                glareRetries++;
                ScheduleInitialRetry(GlareDelay());
                return;
            }
        }

        InitialOfferFailed(response);
        if (!peerResponse)
        {
            FailInvite(
                cancelRequested ? SipSessionEndCause.LocalCancel : transaction.Failure switch
                {
                    SipClientTransactionFailure.Timeout => SipSessionEndCause.Timeout,
                    SipClientTransactionFailure.Disposed => SipSessionEndCause.Disposed,
                    _ => SipSessionEndCause.TransportFailed
                },
                null,
                response);
            return;
        }

        if (cancelRequested)
        {
            FinishInvite(
                new SipInviteOutcome(SipInviteOutcomeKind.Cancelled, response),
                new SipSessionTermination(SipSessionEndCause.LocalCancel, SipSessionEndedBy.Local) { StatusCode = status, Reason = cancelReason, Response = response },
                final: true);
            return;
        }

        bool canRetry = attemptCount < host.MaxInviteAttempts;
        if (status is >= 300 and < 400)
        {
            IReadOnlyList<SipContact> contacts = response.Headers.TryGet(SipHeaderFields.Contact, out IReadOnlyList<SipContact>? list) ? list : [];
            FinishInvite(
                new SipInviteOutcome(SipInviteOutcomeKind.Redirected, response) { Contacts = contacts, CanRetry = canRetry },
                new SipSessionTermination(SipSessionEndCause.Redirected, SipSessionEndedBy.Remote) { StatusCode = status, Response = response },
                final: !canRetry);
            return;
        }

        FinishInvite(
            new SipInviteOutcome(SipInviteOutcomeKind.Rejected, response) { CanRetry = canRetry },
            new SipSessionTermination(SipSessionEndCause.RemoteReject, SipSessionEndedBy.Remote) { StatusCode = status, Reason = ReasonOf(response), Response = response },
            final: !canRetry);
    }

    private void InitialOfferFailed(SipResponse? response)
    {
        if (inviteOfferAnswer.LocalOfferFailed() is { } context)
        {
            handler.OfferFailed(context, response);
        }
    }

    private bool RetryCopy(InviteAttempt current, Action<SipRequest>? adjust)
    {
        if (attemptCount >= host.MaxInviteAttempts)
        {
            return false;
        }

        // Same Call-ID, From tag, Request-URI, Route, and body; CSeq + 1 and a new branch (RFC 3261 section 22.2).
        SipRequest previous = current.Transaction.Request;
        SipRequest retry = previous.Clone();
        retry.Headers.Remove(SipHeaderNames.Via);
        retry.Headers.Set(SipHeaderNames.CSeq, new SipCSeq(previous.CSeq.Number + 1, SipMethod.Invite).ToString());
        adjust?.Invoke(retry);
        set.UpdateRequest(retry);
        SendAttempt(retry);
        return true;
    }

    private bool TryDigestRetry(InviteAttempt current, SipResponse response, out SipAuthenticationFailedException? failure)
    {
        failure = null;
        if (uacOptions!.Credentials is not { Count: > 0 } credentials)
        {
            return false;
        }

        digest ??= new SipDigestClient(credentials);
        SipDigestChallengeResult result = digest.HandleChallenges(response);
        if (result.Outcome != SipDigestChallengeOutcome.Retry)
        {
            failure = result.ToException();
            return false;
        }

        SipDigestClient client = digest;
        SipSessionLog.InviteChallenged(host.SessionLogger, CallId, response.StatusCode);
        return RetryCopy(current, request => client.Authorize(request));
    }

    private void ScheduleInitialRetry(TimeSpan delay)
    {
        SipSessionLog.InviteRetryScheduled(host.SessionLogger, CallId, delay);
        glareTimer?.Dispose();
        glareTimer = set.Executor.CreateTimer(async token =>
        {
            glareTimer?.Dispose();
            glareTimer = null;
            if (inviteOutcome is not { Task.IsCompleted: false } || cancelRequested || terminationFinal)
            {
                return;
            }

            await StartAttemptAsync(first: false, adjust: null, token).ConfigureAwait(false);
        });
        glareTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void FailInvite(SipSessionEndCause cause, SipReason? reason, SipResponse? response)
    {
        SipInviteOutcomeKind kind = cause == SipSessionEndCause.LocalCancel ? SipInviteOutcomeKind.Cancelled : SipInviteOutcomeKind.Failed;
        FinishInvite(
            new SipInviteOutcome(kind, response),
            new SipSessionTermination(cause, cause == SipSessionEndCause.LocalCancel ? SipSessionEndedBy.Local : SipSessionEndedBy.Remote)
            {
                StatusCode = response?.StatusCode,
                Reason = reason ?? (cause == SipSessionEndCause.LocalCancel ? cancelReason : null),
                Response = response
            },
            final: true);
    }

    private void FinishInvite(SipInviteOutcome outcome, SipSessionTermination end, bool final)
    {
        outcome = outcome with { Termination = end };
        if (final)
        {
            Terminate(end);
        }
        else
        {
            // A rejected or redirected attempt: the caller may retry within 64·T1 (design section 8.3).
            Volatile.Write(ref termination, end);
            SetState(SipInviteSessionState.Terminated);
            awaitingRetry = true;
            retryWindowTimer?.Dispose();
            retryWindowTimer = set.Executor.CreateTimer(_ =>
            {
                if (awaitingRetry && !terminationFinal)
                {
                    Terminate(Volatile.Read(ref termination) ?? end);
                }

                return ValueTask.CompletedTask;
            });
            retryWindowTimer.Change(T1 * 64, Timeout.InfiniteTimeSpan);
        }

        inviteOutcome?.TrySetResult(outcome);
    }

    private async ValueTask CancelCoreAsync(SipReason? reason)
    {
        if (inviteOutcome is not { Task.IsCompleted: false } || cancelRequested)
        {
            return;
        }

        cancelRequested = true;
        cancelReason = reason;
        if (glareTimer is not null || attempt is null || attempt.FinalHandled)
        {
            // Between attempts (a glare delay): nothing is on the wire to cancel.
            glareTimer?.Dispose();
            glareTimer = null;
            FailInvite(SipSessionEndCause.LocalCancel, reason, null);
            return;
        }

        await attempt.Transaction.CancelAsync(reason).ConfigureAwait(false);
    }

    private SipRequest BuildAck(SipDialog target, uint cseq, SipRequest invite, SipBody? body)
    {
        SipRequest ack = target.CreateAck(cseq, invite);
        if (body is not null)
        {
            ack.SetBody(body);
        }

        ForEachExtension(extension => extension.OnSendingRequest(ack, SipSessionRequestKind.Ack, target));
        return ack;
    }

    private async ValueTask SendAckAsync(SipDialog target, SipRequest ack, CancellationToken token)
    {
        ackCache[(target.Id.RemoteTag ?? string.Empty, ack.CSeq.Number)] = ack;
        try
        {
            await target.SendAckAsync(ack, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException)
        {
            // The stack is going away; the ACK is best effort.
        }
    }

    private async ValueTask ResendAckAsync(SipDialog target, SipResponse response, SipRequest invite, CancellationToken token)
    {
        // A retransmitted 2xx gets the cached ACK again, same branch (design section 7.5).
        if (!ackCache.TryGetValue((target.Id.RemoteTag ?? string.Empty, response.CSeq.Number), out SipRequest? ack))
        {
            ack = BuildAck(target, response.CSeq.Number, invite, null);
        }

        await SendAckAsync(target, ack, token).ConfigureAwait(false);
    }

    private async ValueTask AckAndByeAsync(SipDialog target, SipResponse response, SipRequest invite, SipReason? reason, CancellationToken token)
    {
        if (ackCache.ContainsKey((target.Id.RemoteTag ?? string.Empty, response.CSeq.Number)))
        {
            await ResendAckAsync(target, response, invite, token).ConfigureAwait(false);
            return;
        }

        SipRequest ack = BuildAck(target, response.CSeq.Number, invite, null);
        await SendAckAsync(target, ack, token).ConfigureAwait(false);
        _ = StartBye(target, reason);
    }

    /// <summary>
    /// Builds a BYE in <paramref name="target"/> on the executor, ends the INVITE usage, and starts its transaction there; the
    /// response is awaited off the executor (digest retries through the dialog). The returned task completes with the BYE's
    /// final response, never faults.
    /// </summary>
    private Task StartBye(SipDialog target, SipReason? reason)
    {
        SipRequest bye;
        try
        {
            bye = target.CreateRequest(SipMethod.Bye);
        }
        catch (InvalidOperationException)
        {
            return Task.CompletedTask;
        }

        if (reason is not null)
        {
            bye.Headers.Set(SipHeaderNames.Reason, reason.ToString());
        }

        if (host.UserAgent is { } agent)
        {
            bye.Headers.Set(SipHeaderNames.UserAgent, agent);
        }

        ForEachExtension(extension => extension.OnSendingRequest(bye, SipSessionRequestKind.Bye, target));
        EndInviteUsage(target);

        // The transaction starts here, on the executor, before the first await of SendRequestAsync: a request the dialog
        // builds after the BYE (a NOTIFY of a remaining subscription) then cannot reach the transport ahead of it with a
        // higher CSeq and get the BYE refused as out of order (RFC 3261 section 12.2.2). Without the execution context,
        // the wait for the response is not mistaken for executor work.
        Task<SipResponse> sending;
        using (ExecutionContext.SuppressFlow())
        {
            sending = target.SendRequestAsync(bye, CancellationToken.None).AsTask();
        }

        return ObserveByeAsync(sending);
    }

    private async Task ObserveByeAsync(Task<SipResponse> sending)
    {
        try
        {
            await sending.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipSessionLog.ByeFailed(host.SessionLogger, exception, CallId);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // User agent server: answering
    // ---------------------------------------------------------------------------------------------------------------

    private async ValueTask StartUasAsync(CancellationToken token)
    {
        SipRequest request = inviteServerTransaction!.Request;
        SipDialog own = dialog!;
        if (!TryGetDescription(request, out SipBody? offer, out int reject, out Action<SipResponse>? decorate))
        {
            await RejectCoreAsync(reject, null, null, SipSessionEndCause.LocalReject, token, decorate).ConfigureAwait(false);
            return;
        }

        if (!SipOfferAnswerState.Accepts(request, handler.ContentTypes))
        {
            // Every body we could answer with is excluded (RFC 4475 section 3.3.15).
            string accept = string.Join(", ", handler.ContentTypes);
            await RejectCoreAsync(406, null, null, SipSessionEndCause.LocalReject, token, response => response.Headers.Set(SipHeaderNames.Accept, accept)).ConfigureAwait(false);
            return;
        }

        if (offer is not null)
        {
            OfferAnswerOf(own).RemoteOfferReceived(SipOfferKind.InitialInvite, offer);
        }
    }

    private void OnPeerCancelled()
    {
        try
        {
            set.Executor.PostRequired(static (session, _) => session.HandlePeerCancelAsync(), this);
        }
        catch (ObjectDisposedException)
        {
            // Gone.
        }
    }

    private ValueTask HandlePeerCancelAsync()
    {
        if (finalSent || terminationFinal)
        {
            // CANCEL after our 2xx has no effect (RFC 3261 section 9.2); the transaction layer answered it 200.
            return ValueTask.CompletedTask;
        }

        // The transaction layer answered 200 to the CANCEL and 487 to the INVITE (design section 8.4).
        finalSent = true;
        dialog?.Terminate(SipDialogTerminationReason.Rejected);
        if (dialog is not null && OfferAnswerOf(dialog).LocalOfferFailed() is { } context)
        {
            handler.OfferFailed(context, null);
        }

        // The CANCEL's Reason (RFC 3326 section 2) tells why the caller gave up (a call completed elsewhere, for one).
        Terminate(PeerCancellation() ?? new SipSessionTermination(SipSessionEndCause.RemoteCancel, SipSessionEndedBy.Remote) { StatusCode = 487 });
        return ValueTask.CompletedTask;
    }

    private async ValueTask<bool> SendProvisionalCoreAsync(int statusCode, bool includeBody, bool reliable, CancellationToken token)
    {
        ThrowIfUasAnswered();
        ISipServerTransaction transaction = inviteServerTransaction!;
        SipDialog own = dialog!;
        bool sendReliably = false;
        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            if (extension.SendsReliably(statusCode, reliable))
            {
                sendReliably = true;
                break;
            }
        }

        if (reliable && !sendReliably)
        {
            throw new InvalidOperationException("A reliable provisional response needs the 100rel extension and a peer that supports it (RFC 3262).");
        }

        SipResponse response = transaction.CreateResponse(statusCode);
        if (includeBody)
        {
            SipOfferAnswerState offers = OfferAnswerOf(own);
            if (offers.HasRemoteOffer)
            {
                SipBody? answer = offers.PreviewAnswerSent;
                if (answer is null)
                {
                    var answerContext = new SipOfferContext(SipOfferKind.InitialInvite, own, transaction.Request);
                    SipAnswerResult result = await CallHandlerForInviteAsync(
                        work => handler.AnswerAsync(offers.PendingOffer!, answerContext, work),
                        token).ConfigureAwait(false);
                    if (result.Accepted)
                    {
                        // Undelivered until a 2xx or a reliable provisional carries it.
                        undeliveredInviteAnswer = answerContext;
                        if (terminationFinal)
                        {
                            // The session ended while the handler worked: nothing goes out, and the answer is released.
                            DiscardInviteAnswer();
                            throw new SipSessionException(Termination!);
                        }
                    }
                    else
                    {
                        offers.RemoteOfferRejected();
                        await RejectCoreAsync(result.RejectStatus, null, result.Warning, SipSessionEndCause.LocalReject, token).ConfigureAwait(false);
                        throw new SipSessionException(Termination!, "The description handler rejected the INVITE's offer; the INVITE was rejected.");
                    }

                    answer = result.Answer;
                }

                if (sendReliably)
                {
                    offers.AnswerSent(answer, reliable: true);
                }
                else
                {
                    offers.PreviewAnswerSentInProvisional(answer);
                }

                response.SetBody(answer);
            }
            else if (offers.Phase == SipOfferAnswerPhase.Stable && !offers.Negotiated)
            {
                if (!sendReliably)
                {
                    throw new InvalidOperationException("An offer in a provisional response needs a reliable provisional (RFC 3262 section 5).");
                }

                var context = new SipOfferContext(SipOfferKind.OfferInReliableProvisional, own, transaction.Request);
                SipBody offer = await CallHandlerForInviteAsync(work => handler.CreateOfferAsync(context, work), token).ConfigureAwait(false);
                offers.BeginLocalOffer(context, offer);
                response.SetBody(offer);
            }
        }

        AddCapabilities(response);
        uasOptions!.Decorate?.Invoke(response);
        if (token.IsCancellationRequested)
        {
            // The executor stops while the handler worked: nothing goes out; Terminate releases a fresh answer.
            throw new OperationCanceledException(token);
        }

        if (!await SendSessionResponseAsync(own, transaction, response, SipSessionRequestKind.InitialInvite, sendReliably, token).ConfigureAwait(false))
        {
            await HandlePeerCancelAsync().ConfigureAwait(false);
            throw new SipSessionException(Termination!);
        }

        if (sendReliably && includeBody)
        {
            // A reliable provisional delivers the answer (RFC 3262); an unreliable one is only a preview.
            undeliveredInviteAnswer = null;
        }

        if (State == SipInviteSessionState.Incoming)
        {
            SetState(SipInviteSessionState.Early);
        }

        return true;
    }

    private async ValueTask<Task> AcceptCoreAsync(CancellationToken token)
    {
        ThrowIfUasAnswered();
        ISipServerTransaction transaction = inviteServerTransaction!;
        SipDialog own = dialog!;
        SipOfferAnswerState offers = OfferAnswerOf(own);

        // A BYE in the early dialog that arrives while the 2xx is being prepared waits behind this work item; the
        // transaction layer tells us at once, so no 2xx follows it (RFC 3261 section 15.1.2: the INVITE gets 487 when the
        // BYE is handled next).
        using var earlyBye = new CancellationTokenSource();
        using IDisposable byeWatch = host.Transactions.WatchBye(CallId, LocalParty.Tag!, earlyBye.Cancel);
        SipBody? body = null;
        SipBody? answer = null;
        bool offerInResponse = false;
        try
        {
            switch (offers.Phase)
            {
                case SipOfferAnswerPhase.RemoteOffer:
                    var answerContext = new SipOfferContext(SipOfferKind.InitialInvite, own, transaction.Request);
                    SipAnswerResult result = await CallHandlerForInviteAsync(
                        work => handler.AnswerAsync(offers.PendingOffer!, answerContext, work),
                        token,
                        earlyBye.Token).ConfigureAwait(false);
                    if (result.Accepted)
                    {
                        // Undelivered until the 2xx goes out; a CANCEL, an early BYE, or disposal releases it (Terminate).
                        undeliveredInviteAnswer = answerContext;
                    }
                    else
                    {
                        offers.RemoteOfferRejected();
                        await RejectCoreAsync(result.RejectStatus, null, result.Warning, SipSessionEndCause.LocalReject, token).ConfigureAwait(false);
                        throw new SipSessionException(Termination!, "The description handler rejected the INVITE's offer; the INVITE was rejected.");
                    }

                    body = answer = result.Answer;
                    break;
                case SipOfferAnswerPhase.ProvisionalAnswerSent:
                    // The 2xx repeats the preview answer byte for byte (RFC 6337 section 3.1).
                    body = answer = offers.PreviewAnswerSent;
                    break;
                case SipOfferAnswerPhase.Stable when !offers.Negotiated:
                    var context = new SipOfferContext(SipOfferKind.OfferInFinalResponse, own, transaction.Request);
                    body = await CallHandlerForInviteAsync(work => handler.CreateOfferAsync(context, work), token, earlyBye.Token).ConfigureAwait(false);
                    offers.BeginLocalOffer(context, body);
                    offerInResponse = true;
                    break;
                case SipOfferAnswerPhase.LocalOffer:
                case SipOfferAnswerPhase.ProvisionalAnswerReceived:
                    throw new InvalidOperationException("Our offer in a reliable provisional is not answered yet; the 2xx waits for its PRACK (RFC 3262 section 3).");
            }
        }
        catch (OperationCanceledException) when (earlyBye.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return EndedBeforeAnswer();
        }

        if (earlyBye.IsCancellationRequested)
        {
            // The handler finished, but the BYE came first: the queued BYE answers the INVITE 487 and ends the session.
            return EndedBeforeAnswer();
        }

        if (terminationFinal)
        {
            // The session ended while the handler worked: no 2xx, and the answer is released.
            DiscardInviteAnswer();
            throw new SipSessionException(Termination!);
        }

        if (token.IsCancellationRequested)
        {
            // The executor stops (the user agent shuts down) while the handler worked: no 2xx goes out on a stopping
            // stack, and the answer is released.
            DiscardInviteAnswer();
            throw new OperationCanceledException(token);
        }

        if (answer is not null)
        {
            offers.AnswerSent(answer, reliable: true);
        }

        SipResponse response = transaction.CreateResponse(200);
        if (body is not null)
        {
            response.SetBody(body);
        }

        AddCapabilities(response);
        uasOptions!.Decorate?.Invoke(response);
        if (!await SendSessionResponseAsync(own, transaction, response, SipSessionRequestKind.InitialInvite, reliable: false, token).ConfigureAwait(false))
        {
            await HandlePeerCancelAsync().ConfigureAwait(false);
            throw new SipSessionException(Termination!);
        }

        finalSent = true;
        undeliveredInviteAnswer = null;
        SetState(SipInviteSessionState.Connecting);
        return StartPendingAck(own, transaction, initial: true, offerInResponse, SipOfferKind.InitialInvite).Completion.Task;

        async Task EndedBeforeAnswer()
        {
            await terminated.Task.ConfigureAwait(false);
            throw new SipSessionException(Termination!);
        }
    }

    /// <summary>
    /// Runs a description handler call for the INVITE we answer with a token that also fires when the peer cancels the
    /// INVITE (and when <paramref name="also"/> fires). The transaction layer has then answered 200 to the CANCEL and 487
    /// to the INVITE without waiting for this executor; a slow handler is abandoned and the
    /// session ends as cancelled, never with a 2xx.
    /// </summary>
    private async ValueTask<T> CallHandlerForInviteAsync<T>(Func<CancellationToken, ValueTask<T>> call, CancellationToken token, CancellationToken also = default)
    {
        ISipServerTransaction transaction = inviteServerTransaction!;
        using CancellationTokenSource work = CancellationTokenSource.CreateLinkedTokenSource(token, transaction.Cancelled, also);
        try
        {
            return await call(work.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (transaction.Cancelled.IsCancellationRequested && !token.IsCancellationRequested)
        {
            await HandlePeerCancelAsync().ConfigureAwait(false);
            throw new SipSessionException(Termination!);
        }
    }

    /// <summary>Releases the INVITE's undelivered answer, once (<see cref="ISipSessionDescriptionHandler.AnswerDiscarded"/>).</summary>
    private void DiscardInviteAnswer()
    {
        if (undeliveredInviteAnswer is { } context)
        {
            undeliveredInviteAnswer = null;
            DiscardAnswer(context);
        }
    }

    /// <summary>Tells the handler an answer it produced never reached the peer.</summary>
    private void DiscardAnswer(SipOfferContext context)
    {
        try
        {
            handler.AnswerDiscarded(context);
        }
        catch (Exception exception)
        {
            host.Report(exception);
        }
    }

    private async ValueTask RejectCoreAsync(int status, string? reasonPhrase, string? warning, SipSessionEndCause cause, CancellationToken token, Action<SipResponse>? decorate = null)
    {
        ISipServerTransaction transaction = inviteServerTransaction!;
        SipDialog own = dialog!;
        SipResponse response = transaction.CreateResponse(status, reasonPhrase);
        if (warning is not null)
        {
            response.Headers.Set(SipHeaderNames.Warning, warning);
        }

        if (host.UserAgent is { } agent)
        {
            response.Headers.Set(SipHeaderNames.Server, agent);
        }

        decorate?.Invoke(response);
        uasOptions!.Decorate?.Invoke(response);
        if (!await SendSessionResponseAsync(own, transaction, response, SipSessionRequestKind.InitialInvite, reliable: false, token).ConfigureAwait(false))
        {
            await HandlePeerCancelAsync().ConfigureAwait(false);
            return;
        }

        finalSent = true;
        if (OfferAnswerOf(own).LocalOfferFailed() is { } context)
        {
            handler.OfferFailed(context, null);
        }

        own.Terminate(SipDialogTerminationReason.Rejected);
        Terminate(new SipSessionTermination(cause, SipSessionEndedBy.Local) { StatusCode = status });
    }

    /// <summary>
    /// Sends a response in a dialog after the extensions saw it. Returns false when the transaction refused it because a
    /// final response is already out (the transaction layer's 487 after the peer's CANCEL).
    /// </summary>
    private async ValueTask<bool> SendSessionResponseAsync(SipDialog target, ISipServerTransaction transaction, SipResponse response, SipSessionRequestKind kind, bool reliable, CancellationToken token)
    {
        if (host.UserAgent is { } agent && !response.Headers.Contains(SipHeaderNames.Server))
        {
            response.Headers.Set(SipHeaderNames.Server, agent);
        }

        var outgoing = new SipSessionOutgoingResponse(transaction, response, target, kind, reliable);
        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            if (await extension.OnSendingResponseAsync(outgoing, token).ConfigureAwait(false))
            {
                return true;
            }
        }

        if (reliable)
        {
            throw new InvalidOperationException("The extension that claimed the reliable provisional did not send it.");
        }

        return await SendInDialogAsync(target, transaction, response, token).ConfigureAwait(false);
    }

    private static async ValueTask<bool> SendInDialogAsync(SipDialog target, ISipServerTransaction transaction, SipResponse response, CancellationToken token)
    {
        try
        {
            await target.SendResponseAsync(transaction, response, token).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException) when (transaction.State is not (SipServerTransactionState.Trying or SipServerTransactionState.Proceeding) || transaction.Cancelled.IsCancellationRequested)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // 2xx retransmission and ACK (RFC 3261 section 13.3.1.4; design section 8.6)
    // ---------------------------------------------------------------------------------------------------------------

    private PendingAck StartPendingAck(SipDialog target, ISipServerTransaction transaction, bool initial, bool offerInResponse, SipOfferKind kind)
    {
        var pending = new PendingAck(target, transaction, transaction.Request.CSeq.Number, initial, offerInResponse, kind, host.Time.GetTimestamp(), T1);
        pendingAcks[pending.CSeq] = pending;
        pending.Timer = set.Executor.CreateTimer(token => OnRetransmitTimerAsync(pending, token));
        pending.Timer.Change(pending.Interval, Timeout.InfiniteTimeSpan);
        return pending;
    }

    private async ValueTask OnRetransmitTimerAsync(PendingAck pending, CancellationToken token)
    {
        if (!pendingAcks.TryGetValue(pending.CSeq, out PendingAck? current) || !ReferenceEquals(current, pending))
        {
            return;
        }

        TimeSpan deadline = T1 * 64;
        TimeSpan elapsed = host.Time.GetElapsedTime(pending.Started);
        if (elapsed >= deadline)
        {
            await AckTimeoutAsync(pending).ConfigureAwait(false);
            return;
        }

        // T1, 2·T1, 4·T1, ... capped at T2, on every transport (decision 16; not sipgo's fixed interval,
        // sg/dialog_server.go:323-338).
        // Armed before the send: neither a slow send delays the next one, nor does a failed one end the retransmission.
        pending.Interval = pending.Interval * 2 < T2 ? pending.Interval * 2 : T2;
        TimeSpan next = elapsed + pending.Interval < deadline ? pending.Interval : deadline - elapsed;
        pending.Timer!.Change(next, Timeout.InfiniteTimeSpan);
        await pending.Transaction.ResendFinalResponseAsync(token).ConfigureAwait(false);
    }

    private ValueTask AckTimeoutAsync(PendingAck pending)
    {
        pendingAcks.Remove(pending.CSeq);
        pending.Timer?.Dispose();
        if (pending.OfferInResponse && OfferAnswerOf(pending.Dialog).LocalOfferFailed() is { } context)
        {
            handler.OfferFailed(context, null);
        }

        // Confirmed by protocol and ended (pjua/sip_inv.c:6236-6267; re/sipsess/reply.c:49-75).
        var reason = new SipReason("SIP", 408, "ACK timeout");
        var end = new SipSessionTermination(SipSessionEndCause.AckTimeout, SipSessionEndedBy.Local) { Reason = reason };
        _ = StartBye(pending.Dialog, reason);
        Terminate(end);
        pending.Completion.TrySetException(new SipSessionException(end));
        return ValueTask.CompletedTask;
    }

    private async ValueTask HandleAckAsync(SipDialog target, SipRequest ack, CancellationToken token)
    {
        if (!pendingAcks.TryGetValue(ack.CSeq.Number, out PendingAck? pending) || !ReferenceEquals(pending.Dialog, target))
        {
            // A retransmitted ACK, or one for an older CSeq (design section 8.6).
            return;
        }

        pendingAcks.Remove(pending.CSeq);
        pending.Timer?.Dispose();
        bool remoteChanged = false;
        if (pending.OfferInResponse)
        {
            SipOfferAnswerState offers = OfferAnswerOf(target);
            SipBody? answer = TryGetDescription(ack, out SipBody? found, out _, out _) ? found : null;
            if (answer is null)
            {
                // The answer was due in the ACK (RFC 3261 section 13.3.1.4; re/sipsess/listen.c:129-172).
                if (offers.LocalOfferFailed() is { } context)
                {
                    handler.OfferFailed(context, null);
                }

                await EndForOfferAnswerAsync(target, pending, "no answer in ACK").ConfigureAwait(false);
                return;
            }

            SipApplyResult applied = await handler.ApplyAnswerAsync(
                answer,
                new SipAnswerContext(offers.PendingKind ?? SipOfferKind.OfferInFinalResponse, null, ack, Provisional: false, Reliable: true, target.Id.RemoteTag),
                token).ConfigureAwait(false);
            if (!applied.Accepted)
            {
                offers.LocalOfferFailed();
                await EndForOfferAnswerAsync(target, pending, applied.Warning ?? "answer not acceptable").ConfigureAwait(false);
                return;
            }

            remoteChanged = !SipOfferAnswerState.SameDescription(answer, offers.RemoteDescription);
            offers.AnswerReceived(answer, reliable: true);
        }

        if (pending.Initial)
        {
            SetState(SipInviteSessionState.Confirmed);
            Post(new SipSessionEvent.Connected(target));
            pending.Completion.TrySetResult();
            Signal();
            if (byeHeld)
            {
                // The BYE waited for the ACK (RFC 3261 section 15; pjua/sip_inv.c:4392-4409).
                _ = StartBye(target, heldByeReason);
                Terminate(new SipSessionTermination(heldByeCause, SipSessionEndedBy.Local) { Reason = heldByeReason });
            }

            return;
        }

        if (pending.OfferInResponse)
        {
            Post(new SipSessionEvent.RemoteModified(SipOfferKind.OfferInFinalResponse, remoteChanged));
        }

        pending.Completion.TrySetResult();
        Signal();
    }

    private ValueTask EndForOfferAnswerAsync(SipDialog target, PendingAck pending, string text)
    {
        var reason = new SipReason("SIP", 488, text);
        var end = new SipSessionTermination(SipSessionEndCause.OfferAnswerFailed, SipSessionEndedBy.Local) { Reason = reason };
        _ = StartBye(target, reason);
        Terminate(end);
        pending.Completion.TrySetException(new SipSessionException(end));
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Requests received in the dialog
    // ---------------------------------------------------------------------------------------------------------------

    private async ValueTask HandleRequestAsync(SipDialog target, ISipServerTransaction transaction, CancellationToken token)
    {
        foreach (ISipSessionExtension extension in Volatile.Read(ref extensions))
        {
            if (await extension.OnRequestAsync(target, transaction, token).ConfigureAwait(false))
            {
                return;
            }
        }

        SipRequest request = transaction.Request;
        if (terminationFinal)
        {
            // The session ended but a subscription usage keeps the dialog (RFC 5057): requests no extension took get what a
            // terminated session answers (design section 8.5; pjua/sip_inv.c:6940-6980).
            await RespondAsync(target, transaction, request.Method == SipMethod.Bye ? 200 : 481, SipSessionRequestKind.Other, null, token).ConfigureAwait(false);
            return;
        }

        if (FindUnsupported(host, request) is { Count: > 0 } unsupported)
        {
            string value = string.Join(", ", unsupported);
            await RespondAsync(target, transaction, 420, SipSessionRequestKind.Other, response => response.Headers.Set(SipHeaderNames.Unsupported, value), token).ConfigureAwait(false);
            return;
        }

        SipMethod method = request.Method;
        if (method == SipMethod.Invite)
        {
            await HandleReinviteAsync(target, transaction, token).ConfigureAwait(false);
        }
        else if (method == SipMethod.Update)
        {
            await HandleUpdateAsync(target, transaction, token).ConfigureAwait(false);
        }
        else if (method == SipMethod.Bye)
        {
            await HandleByeAsync(target, transaction, token).ConfigureAwait(false);
        }
        else if (method == SipMethod.Options)
        {
            // In-dialog OPTIONS: 200 with Allow, Supported, Accept, no body (design section 8.11).
            string accept = string.Join(", ", handler.ContentTypes);
            await RespondAsync(target, transaction, 200, SipSessionRequestKind.Other, response =>
            {
                AddCapabilities(response);
                response.Headers.Set(SipHeaderNames.Accept, accept);
            }, token).ConfigureAwait(false);
        }
        else if (method == SipMethod.Info && InfoHandler is { } info)
        {
            var incoming = new SipSessionRequest(this, target, transaction);
            await set.Executor.RunCallbackAsync(static (state, work) => state.info(state.incoming, work), (info, incoming), token).ConfigureAwait(false);
            if (!incoming.Answered)
            {
                await RespondAsync(target, transaction, 200, SipSessionRequestKind.Other, null, token).ConfigureAwait(false);
            }
        }
        else if (method == SipMethod.Prack)
        {
            // No reliable provisional matches (RFC 3262 section 3; pjua/sip_100rel.c:497-519).
            await RespondAsync(target, transaction, 481, SipSessionRequestKind.Other, null, token).ConfigureAwait(false);
        }
        else if (method == SipMethod.Notify)
        {
            // NOTIFY outside a subscription of ours: 481 for refer (no subscription), else 489 Bad Event (RFC 6665 section 8.3.2).
            bool refer = request.Headers.TryGet(SipHeaderFields.Event, out SipEvent? sipEvent) && sipEvent.Package.Equals("refer", StringComparison.OrdinalIgnoreCase);
            await RespondAsync(target, transaction, refer ? 481 : 489, SipSessionRequestKind.Other, null, token).ConfigureAwait(false);
        }
        else if (method.IsKnown)
        {
            // A known method without a handler: 405 with an honest Allow (decision 20).
            await RespondAsync(target, transaction, 405, SipSessionRequestKind.Other, AddCapabilities, token).ConfigureAwait(false);
        }
        else
        {
            await RespondAsync(target, transaction, 501, SipSessionRequestKind.Other, AddCapabilities, token).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> RespondAsync(SipDialog target, ISipServerTransaction transaction, int status, SipSessionRequestKind kind, Action<SipResponse>? decorate, CancellationToken token, SipBody? body = null)
    {
        SipResponse response = transaction.CreateResponse(status);
        if (body is not null)
        {
            response.SetBody(body);
        }

        decorate?.Invoke(response);
        return await SendSessionResponseAsync(target, transaction, response, kind, reliable: false, token).ConfigureAwait(false);
    }

    private async ValueTask HandleByeAsync(SipDialog target, ISipServerTransaction transaction, CancellationToken token)
    {
        SipRequest bye = transaction.Request;
        if (Role == SipRole.Uac && !ReferenceEquals(target, Dialog))
        {
            // BYE in one early dialog of ours ends that fork only.
            await RespondAsync(target, transaction, 200, SipSessionRequestKind.Bye, null, token).ConfigureAwait(false);
            target.Terminate(SipDialogTerminationReason.Ended);
            return;
        }

        // Recorded before the 200: once the peer has it, this session says the peer ended it (Termination), even to a
        // local end that is asked for before the session has finished terminating.
        var end = new SipSessionTermination(SipSessionEndCause.RemoteBye, SipSessionEndedBy.Remote) { Reason = ReasonOf(bye), Request = bye };
        Volatile.Write(ref termination, end);
        await RespondAsync(target, transaction, 200, SipSessionRequestKind.Bye, null, token).ConfigureAwait(false);

        if (Role == SipRole.Uas && !finalSent)
        {
            // BYE in the early dialog: 200 to the BYE, 487 to the INVITE (pjua/sip_inv.c:6158-6193; re/sipsess/listen.c:93-126).
            finalSent = true;
            SipResponse terminatedResponse = inviteServerTransaction!.CreateResponse(487);
            await SendInDialogAsync(target, inviteServerTransaction, terminatedResponse, token).ConfigureAwait(false);
            if (OfferAnswerOf(target).LocalOfferFailed() is { } context)
            {
                handler.OfferFailed(context, null);
            }
        }

        EndInviteUsage(target);
        Terminate(end);
    }

    private async ValueTask HandleReinviteAsync(SipDialog target, ISipServerTransaction transaction, CancellationToken token)
    {
        SipRequest request = transaction.Request;
        RecordPeerCapabilities(request);
        SipOfferAnswerState offers = OfferAnswerOf(target);

        // Glare and overlap rules (RFC 3261 section 14; RFC 5407; pjua/sip_inv.c:6323-6512).
        bool ourInvitePending = (Role == SipRole.Uac && inviteOutcome is { Task.IsCompleted: false }) ||
                                pendingModify is { Method: SipModifyMethod.Reinvite, FinalHandled: false };
        if (ourInvitePending || State == SipInviteSessionState.Connecting || offers.HasLocalOffer)
        {
            await RespondAsync(target, transaction, 491, SipSessionRequestKind.Reinvite, null, token).ConfigureAwait(false);
            return;
        }

        if ((Role == SipRole.Uas && !finalSent) || offers.HasRemoteOffer || HasPendingIncomingInvite())
        {
            // A second INVITE before our final response to the first: 500 with a random Retry-After of 0-10 s (RFC 3261
            // section 14.2; re/sipsess/listen.c:252-267).
            string retryAfter = host.RandomBetween(0, 11).ToString(CultureInfo.InvariantCulture);
            await RespondAsync(target, transaction, 500, SipSessionRequestKind.Reinvite, response => response.Headers.Set(SipHeaderNames.RetryAfter, retryAfter), token).ConfigureAwait(false);
            return;
        }

        if (!TryGetDescription(request, out SipBody? offer, out int reject, out Action<SipResponse>? decorate))
        {
            await RespondAsync(target, transaction, reject, SipSessionRequestKind.Reinvite, decorate, token).ConfigureAwait(false);
            return;
        }

        SipResponse response = transaction.CreateResponse(200);
        bool offerInResponse = false;
        bool changedRemote = false;
        SipBody? answer = null;
        SipOfferContext? answerContext = null;

        // The peer may CANCEL the re-INVITE while the handler works (RFC 3261 section 9; the transaction layer answers 487):
        // the handler's token fires then, so a slow answer or offer is abandoned and the session stays as it was
        // (pjua/sip_inv.c:3582-3638 cancels the negotiation the same way).
        using CancellationTokenSource work = CancellationTokenSource.CreateLinkedTokenSource(token, transaction.Cancelled);
        try
        {
            if (offer is not null)
            {
                changedRemote = !SipOfferAnswerState.SameDescription(offer, offers.RemoteDescription);
                offers.RemoteOfferReceived(SipOfferKind.Reinvite, offer);
                answerContext = new SipOfferContext(SipOfferKind.Reinvite, target, request);
                SipAnswerResult result = await handler.AnswerAsync(offer, answerContext, work.Token).ConfigureAwait(false);
                if (!result.Accepted)
                {
                    // The old session stays (pjua/sip_inv.c:6592-6653).
                    offers.RemoteOfferRejected();
                    string? warning = result.Warning;
                    await RespondAsync(target, transaction, result.RejectStatus, SipSessionRequestKind.Reinvite, r =>
                    {
                        if (warning is not null)
                        {
                            r.Headers.Set(SipHeaderNames.Warning, warning);
                        }
                    }, token).ConfigureAwait(false);
                    return;
                }

                answer = result.Answer;
                response.SetBody(answer!);
            }
            else
            {
                // A re-INVITE without an offer: our current description goes in the 2xx as the offer (design section 8.2;
                // pjua/sip_inv.c:6664-6708); the answer comes in the ACK.
                var context = new SipOfferContext(SipOfferKind.OfferInFinalResponse, target, request);
                SipBody local = await handler.CreateOfferAsync(context, work.Token).ConfigureAwait(false);
                offers.BeginLocalOffer(context, local);
                response.SetBody(local);
                offerInResponse = true;
            }
        }
        catch (OperationCanceledException) when (transaction.Cancelled.IsCancellationRequested && !token.IsCancellationRequested)
        {
            offers.RemoteOfferRejected();
            return;
        }

        AddCapabilities(response);
        bool sent = false;
        try
        {
            token.ThrowIfCancellationRequested();
            sent = await SendSessionResponseAsync(target, transaction, response, SipSessionRequestKind.Reinvite, reliable: false, token).ConfigureAwait(false);
        }
        finally
        {
            if (!sent && answer is not null)
            {
                // Cancelled (or the session stopped) after the handler answered: the answer never reached the peer.
                DiscardAnswer(answerContext!);
            }
        }

        if (!sent)
        {
            // The peer cancelled the re-INVITE and the transaction layer answered 487: the exchange did not happen, so the
            // descriptions stay as they were on both sides.
            if (offerInResponse && offers.LocalOfferFailed() is { } context)
            {
                handler.OfferFailed(context, null);
            }

            offers.RemoteOfferRejected();
            return;
        }

        if (answer is not null)
        {
            offers.AnswerSent(answer, reliable: true);
        }

        StartPendingAck(target, transaction, initial: false, offerInResponse, SipOfferKind.Reinvite);
        if (offer is not null)
        {
            Post(new SipSessionEvent.RemoteModified(SipOfferKind.Reinvite, changedRemote));
        }
    }

    private bool HasPendingIncomingInvite()
    {
        foreach (PendingAck pending in pendingAcks.Values)
        {
            if (!pending.Initial && pending.Transaction.LastResponse is not { IsFinal: true })
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask HandleUpdateAsync(SipDialog target, ISipServerTransaction transaction, CancellationToken token)
    {
        SipRequest request = transaction.Request;
        RecordPeerCapabilities(request);
        SipOfferAnswerState offers = OfferAnswerOf(target);
        if (!TryGetDescription(request, out SipBody? offer, out int reject, out Action<SipResponse>? decorate))
        {
            await RespondAsync(target, transaction, reject, SipSessionRequestKind.Update, decorate, token).ConfigureAwait(false);
            return;
        }

        if (offer is null)
        {
            // An UPDATE without a body: a session refresh (RFC 3311 section 5.2; pjua/sip_inv.c:4696-4760).
            await RespondAsync(target, transaction, 200, SipSessionRequestKind.Update, AddCapabilities, token).ConfigureAwait(false);
            Post(new SipSessionEvent.RemoteModified(SipOfferKind.Update, false));
            return;
        }

        if (offers.HasLocalOffer)
        {
            await RespondAsync(target, transaction, 491, SipSessionRequestKind.Update, null, token).ConfigureAwait(false);
            return;
        }

        if (offers.HasRemoteOffer || (target.State == SipDialogState.Early && !offers.NegotiatedReliably))
        {
            // A remote offer is unanswered, or the early dialog has no reliable exchange yet (RFC 3311 section 5.2).
            string retryAfter = host.RandomBetween(0, 11).ToString(CultureInfo.InvariantCulture);
            await RespondAsync(target, transaction, 500, SipSessionRequestKind.Update, response => response.Headers.Set(SipHeaderNames.RetryAfter, retryAfter), token).ConfigureAwait(false);
            return;
        }

        bool changedRemote = !SipOfferAnswerState.SameDescription(offer, offers.RemoteDescription);
        offers.RemoteOfferReceived(SipOfferKind.Update, offer);
        var updateContext = new SipOfferContext(SipOfferKind.Update, target, request);
        SipAnswerResult result = await handler.AnswerAsync(offer, updateContext, token).ConfigureAwait(false);
        if (!result.Accepted)
        {
            offers.RemoteOfferRejected();
            string? warning = result.Warning;
            await RespondAsync(target, transaction, result.RejectStatus, SipSessionRequestKind.Update, r =>
            {
                if (warning is not null)
                {
                    r.Headers.Set(SipHeaderNames.Warning, warning);
                }
            }, token).ConfigureAwait(false);
            return;
        }

        bool sent = false;
        try
        {
            token.ThrowIfCancellationRequested();
            sent = await RespondAsync(target, transaction, 200, SipSessionRequestKind.Update, AddCapabilities, token, result.Answer).ConfigureAwait(false);
        }
        finally
        {
            if (sent)
            {
                offers.AnswerSent(result.Answer, reliable: true);
            }
            else
            {
                // The 2xx never went out (the session stopped): the answer is released and the descriptions stay.
                offers.RemoteOfferRejected();
                DiscardAnswer(updateContext);
            }
        }

        if (!sent)
        {
            return;
        }

        Post(new SipSessionEvent.RemoteModified(SipOfferKind.Update, changedRemote));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Outgoing re-INVITE and UPDATE (design section 8.7)
    // ---------------------------------------------------------------------------------------------------------------

    private Task<SipModifyOutcome> ModifyCoreAsync(SipModifyOptions options, SipOfferKind? offerKind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return set.Executor.IsCurrent
            ? Detach(() => ModifyLoopAsync(options, offerKind, cancellationToken))
            : ModifyLoopAsync(options, offerKind, cancellationToken);
    }

    private async Task<SipModifyOutcome> ModifyLoopAsync(SipModifyOptions options, SipOfferKind? offerKind, CancellationToken cancellationToken)
    {
        await modifyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int glare = 0;
            int retries = 0;
            while (true)
            {
                OutgoingModify? modify;
                while (true)
                {
                    ModifyStart start;
                    try
                    {
                        start = await set.Executor.InvokeAsync(token => TryStartModifyAsync(options, offerKind, token), cancellationToken).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        return new SipModifyOutcome(SipModifyOutcomeKind.Terminated, null);
                    }

                    if (start.Ended)
                    {
                        return new SipModifyOutcome(SipModifyOutcomeKind.Terminated, null);
                    }

                    if (start.Modify is not null)
                    {
                        modify = start.Modify;
                        break;
                    }

                    await start.Wait!.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                ModifyResult result;
                using (cancellationToken.Register(static state => _ = ((SipInviteSession)state!).CancelModifyAsync().AsTask(), this))
                {
                    result = await modify.Completion.Task.ConfigureAwait(false);
                }

                if (result.RetryAfter is not { } delay)
                {
                    return result.Outcome;
                }

                bool isGlare = result.Outcome.StatusCode == 491;
                if ((isGlare && ++glare > MaxGlareRetries) || ++retries > MaxGlareRetries + 1)
                {
                    return result.Outcome;
                }

                await Task.Delay(delay, host.Time, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            modifyGate.Release();
        }
    }

    private async ValueTask<ModifyStart> TryStartModifyAsync(SipModifyOptions options, SipOfferKind? offerKind, CancellationToken token)
    {
        if (terminationFinal || State == SipInviteSessionState.Terminated)
        {
            return ModifyStart.Terminated;
        }

        // Wait for the ACK of the initial 2xx (RFC 5407 section 3.1.5) and of 2xx to incoming re-INVITEs, and for any
        // offer in flight (RFC 3261 section 14.1).
        foreach (PendingAck pending in pendingAcks.Values)
        {
            return ModifyStart.WaitFor(pending.Completion.Task.ContinueWith(static _ => { }, TaskScheduler.Default));
        }

        SipDialog target = ModifyTarget(options.Method);
        SipOfferAnswerState offers = OfferAnswerOf(target);
        if (offers.Phase != SipOfferAnswerPhase.Stable)
        {
            return ModifyStart.WaitFor(Volatile.Read(ref changed).Task);
        }

        SipMethod method = options.Method == SipModifyMethod.Update ? SipMethod.Update : SipMethod.Invite;
        SipSessionRequestKind requestKind = options.Method == SipModifyMethod.Update ? SipSessionRequestKind.Update : SipSessionRequestKind.Reinvite;
        SipOfferKind kind = offerKind ?? (options.Method == SipModifyMethod.Update ? SipOfferKind.Update : SipOfferKind.Reinvite);
        SipRequest request = target.CreateRequest(method);
        SipBody? offer = null;
        SipOfferContext? context = null;
        if (options.WithOffer)
        {
            context = new SipOfferContext(kind, target, request);
            offer = await handler.CreateOfferAsync(context, token).ConfigureAwait(false);
            offers.BeginLocalOffer(context, offer);
            request.SetBody(offer);
        }

        AddCapabilities(request);
        if (options.Reason is { } reason)
        {
            request.Headers.Set(SipHeaderNames.Reason, reason.ToString());
        }

        if (host.UserAgent is { } agent)
        {
            request.Headers.Set(SipHeaderNames.UserAgent, agent);
        }

        options.Decorate?.Invoke(request);
        ForEachExtension(extension => extension.OnSendingRequest(request, requestKind, target));
        var modify = new OutgoingModify(target, options.Method, requestKind, kind, offer, context);
        pendingModify = modify;
        SendModify(modify, request);
        return new ModifyStart(modify, null, false);
    }

    private SipDialog ModifyTarget(SipModifyMethod method)
    {
        if (Dialog is { State: SipDialogState.Confirmed } confirmed && State is SipInviteSessionState.Confirmed)
        {
            return confirmed;
        }

        if (method == SipModifyMethod.Update)
        {
            // UPDATE in an early dialog only after a reliable offer/answer exchange (RFC 3311 section 5.1).
            SipDialog? early = Role == SipRole.Uas ? Dialog : set.EarlyDialogs.LastOrDefault(d => OfferAnswerOf(d).NegotiatedReliably);
            if (early is { State: SipDialogState.Early } && OfferAnswerOf(early).NegotiatedReliably)
            {
                return early;
            }
        }

        throw new InvalidOperationException(
            method == SipModifyMethod.Update
                ? "UPDATE needs a confirmed dialog, or an early dialog with a reliable offer/answer exchange (RFC 3311 section 5.1)."
                : "A re-INVITE needs a confirmed session.");
    }

    private void SendModify(OutgoingModify modify, SipRequest request)
    {
        modify.FinalHandled = false;
        ISipClientTransaction transaction = modify.Dialog.SendRequest(request);
        modify.Transaction = transaction;
        if (modify.Method == SipModifyMethod.Reinvite)
        {
            RunDetachedCore(
                async _ =>
                {
                    await foreach (SipResponse response in transaction.ReadResponsesAsync(CancellationToken.None).ConfigureAwait(false))
                    {
                        set.Executor.PostRequired(
                            static (s, token) => s.Session.HandleModifyResponseAsync(s.Modify, s.Transaction, s.Response, token),
                            (Session: this, Modify: modify, Transaction: transaction, Response: response));
                    }
                },
                CancellationToken.None);
        }
        else
        {
            RunDetachedCore(
                async _ =>
                {
                    SipResponse response = await transaction.FinalResponse.ConfigureAwait(false);
                    set.Executor.PostRequired(
                        static (s, token) => s.Session.HandleModifyResponseAsync(s.Modify, s.Transaction, s.Response, token),
                        (Session: this, Modify: modify, Transaction: transaction, Response: response));
                },
                CancellationToken.None);
        }
    }

    private async ValueTask HandleModifyResponseAsync(OutgoingModify modify, ISipClientTransaction transaction, SipResponse response, CancellationToken token)
    {
        SipDialog target = modify.Dialog;
        if (response.StatusCode == 100)
        {
            return;
        }

        if (!ReferenceEquals(modify.Transaction, transaction) || modify.FinalHandled)
        {
            // A retransmitted 2xx (or one to a superseded attempt) gets the cached ACK again.
            if (response.IsSuccess && modify.Method == SipModifyMethod.Reinvite)
            {
                await ResendAckAsync(target, response, transaction.Request, token).ConfigureAwait(false);
            }

            return;
        }

        (SipResponseVerdict verdict, _) = await AskExtensionsAsync(new SipSessionResponse(transaction.Request, response, modify.RequestKind, target), token).ConfigureAwait(false);
        if (verdict.Action == SipResponseAction.Consume || response.IsProvisional)
        {
            return;
        }

        modify.FinalHandled = true;
        SipOfferAnswerState offers = OfferAnswerOf(target);
        if (terminationFinal)
        {
            if (response.IsSuccess && modify.Method == SipModifyMethod.Reinvite)
            {
                await ResendAckAsync(target, response, transaction.Request, token).ConfigureAwait(false);
            }

            CompleteModify(modify, new ModifyResult(new SipModifyOutcome(SipModifyOutcomeKind.Terminated, response), null));
            return;
        }

        if (response.IsSuccess)
        {
            target.ApplyResponse(transaction.Request, response, transaction.Failure);
            RecordPeerCapabilities(response);
            await CompleteModifySuccessAsync(modify, transaction, response, offers, token).ConfigureAwait(false);
            return;
        }

        SipDialogResponseEffect effect = target.ApplyResponse(transaction.Request, response, transaction.Failure);
        if (effect != SipDialogResponseEffect.None)
        {
            // 481 and the other dialog-ending responses, or 408 and transport failures (the usage handler sends BYE).
            FailModifyOffer(modify, offers, response);
            CompleteModify(modify, new ModifyResult(new SipModifyOutcome(SipModifyOutcomeKind.Terminated, response), null));
            if (effect == SipDialogResponseEffect.EndedDialog && !terminationFinal)
            {
                Terminate(new SipSessionTermination(SipSessionEndCause.DialogTerminated, SipSessionEndedBy.Remote) { StatusCode = response.StatusCode, Response = response });
            }

            return;
        }

        int status = response.StatusCode;
        if (verdict.Action == SipResponseAction.Retry && RetryModifyCopy(modify, transaction.Request, verdict.Adjust))
        {
            return;
        }

        if (status is 401 or 407 && TryModifyDigestRetry(modify, transaction.Request, response))
        {
            return;
        }

        FailModifyOffer(modify, offers, response);
        TimeSpan? retryAfter = null;
        if (status == 491)
        {
            retryAfter = GlareDelay();
        }
        else if (status == 500 && response.Headers.TryGet(SipHeaderFields.RetryAfter, out SipRetryAfter? after) && after.Seconds <= 10)
        {
            // re/sipsess/modify.c:106-113.
            retryAfter = TimeSpan.FromSeconds(after.Seconds);
        }

        CompleteModify(modify, new ModifyResult(new SipModifyOutcome(SipModifyOutcomeKind.Rejected, response), retryAfter));
    }

    private async ValueTask CompleteModifySuccessAsync(OutgoingModify modify, ISipClientTransaction transaction, SipResponse response, SipOfferAnswerState offers, CancellationToken token)
    {
        SipDialog target = modify.Dialog;
        SipBody? body = DescriptionOf(response);
        SipBody? ackBody = null;
        string? failure = null;
        if (modify.Offer is not null)
        {
            if (body is null)
            {
                failure = "no answer";
                FailModifyOffer(modify, offers, response);
            }
            else
            {
                SipApplyResult applied = await handler.ApplyAnswerAsync(
                    body,
                    new SipAnswerContext(modify.OfferKind, response, null, Provisional: false, Reliable: true, target.Id.RemoteTag),
                    token).ConfigureAwait(false);
                if (applied.Accepted)
                {
                    offers.AnswerReceived(body, reliable: true);
                }
                else
                {
                    failure = applied.Warning ?? "answer not acceptable";
                    offers.LocalOfferFailed();
                }
            }
        }
        else if (modify.Method == SipModifyMethod.Reinvite)
        {
            // Our re-INVITE had no offer: the 2xx carries one, answered in the ACK.
            if (body is null)
            {
                failure = "no offer";
            }
            else
            {
                offers.RemoteOfferReceived(SipOfferKind.OfferInFinalResponse, body);
                SipAnswerResult answer = await handler.AnswerAsync(body, new SipOfferContext(SipOfferKind.OfferInFinalResponse, target, transaction.Request), token).ConfigureAwait(false);
                if (answer.Accepted)
                {
                    ackBody = answer.Answer;
                    offers.AnswerSent(answer.Answer, reliable: true);
                }
                else
                {
                    offers.RemoteOfferRejected();
                    failure = answer.Warning ?? "offer not acceptable";
                }
            }
        }

        if (modify.Method == SipModifyMethod.Reinvite)
        {
            SipRequest ack = BuildAck(target, response.CSeq.Number, transaction.Request, ackBody);
            await SendAckAsync(target, ack, token).ConfigureAwait(false);
        }

        if (failure is not null)
        {
            var reason = new SipReason("SIP", 488, failure);
            _ = StartBye(target, reason);
            CompleteModify(modify, new ModifyResult(new SipModifyOutcome(SipModifyOutcomeKind.Terminated, response), null));
            Terminate(new SipSessionTermination(SipSessionEndCause.OfferAnswerFailed, SipSessionEndedBy.Local) { StatusCode = response.StatusCode, Reason = reason, Response = response });
            return;
        }

        CompleteModify(modify, new ModifyResult(new SipModifyOutcome(SipModifyOutcomeKind.Accepted, response), null));
    }

    private void FailModifyOffer(OutgoingModify modify, SipOfferAnswerState offers, SipResponse? response)
    {
        if (modify.Offer is not null && offers.LocalOfferFailed() is { } context)
        {
            handler.OfferFailed(context, response);
        }
    }

    private void CompleteModify(OutgoingModify modify, ModifyResult result)
    {
        if (ReferenceEquals(pendingModify, modify))
        {
            pendingModify = null;
        }

        modify.FinalHandled = true;
        modify.Completion.TrySetResult(result);
        Signal();
    }

    private bool RetryModifyCopy(OutgoingModify modify, SipRequest previous, Action<SipRequest>? adjust)
    {
        if (modify.Dialog.State == SipDialogState.Terminated || modify.Retries >= host.MaxInviteAttempts)
        {
            return false;
        }

        modify.Retries++;
        SipRequest retry = previous.Clone();
        retry.Headers.Remove(SipHeaderNames.Via);
        uint cseq = modify.Dialog.CreateRequest(previous.Method).CSeq.Number;
        retry.Headers.Set(SipHeaderNames.CSeq, new SipCSeq(cseq, previous.Method).ToString());
        adjust?.Invoke(retry);
        SendModify(modify, retry);
        return true;
    }

    private bool TryModifyDigestRetry(OutgoingModify modify, SipRequest previous, SipResponse response)
    {
        IReadOnlyList<SipCredentials>? credentials = Role == SipRole.Uac ? uacOptions!.Credentials : uasOptions!.Credentials;
        if (credentials is not { Count: > 0 })
        {
            return false;
        }

        digest ??= new SipDigestClient(credentials);
        digest.BeginRequest();
        SipDigestChallengeResult result = digest.HandleChallenges(response);
        if (result.Outcome != SipDigestChallengeOutcome.Retry)
        {
            return false;
        }

        SipDigestClient client = digest;
        return RetryModifyCopy(modify, previous, request => client.Authorize(request));
    }

    private TimeSpan GlareDelay()
    {
        // RFC 3261 section 14.1: the Call-ID owner waits 2.1-4 s, the other side 0-2 s, in units of 10 ms.
        bool owner = Role == SipRole.Uac;
        int steps = owner ? host.RandomBetween(210, 401) : host.RandomBetween(0, 201);
        return TimeSpan.FromMilliseconds(steps * 10);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Ending
    // ---------------------------------------------------------------------------------------------------------------

    private async ValueTask<Task> EndCoreAsync(SipSessionEndCause cause, int rejectStatus, SipReason? reason, CancellationToken token)
    {
        if (terminationFinal)
        {
            return Task.CompletedTask;
        }

        if (awaitingRetry)
        {
            Terminate(Volatile.Read(ref termination) ?? new SipSessionTermination(SipSessionEndCause.Disposed, SipSessionEndedBy.Local));
            return Task.CompletedTask;
        }

        if (Role == SipRole.Uac && inviteOutcome is null)
        {
            Terminate(new SipSessionTermination(cause, SipSessionEndedBy.Local));
            return Task.CompletedTask;
        }

        if (Role == SipRole.Uac && inviteOutcome is { Task.IsCompleted: false })
        {
            await CancelCoreAsync(reason).ConfigureAwait(false);
            return terminated.Task;
        }

        if (Role == SipRole.Uas && !finalSent)
        {
            int status = rejectStatus is >= 300 and <= 699
                ? rejectStatus
                : reason is { Cause: >= 300 and <= 699 } && reason.Protocol.Equals("SIP", StringComparison.OrdinalIgnoreCase) ? reason.Cause : 603;
            await RejectCoreAsync(status, null, null, cause == SipSessionEndCause.LocalBye ? SipSessionEndCause.LocalReject : cause, token).ConfigureAwait(false);
            return Task.CompletedTask;
        }

        if (State == SipInviteSessionState.Connecting)
        {
            // RFC 3261 section 15: no BYE before the ACK; it goes out when the ACK arrives or the 2xx retransmission gives up.
            byeHeld = true;
            heldByeReason = reason;
            heldByeCause = cause;
            return terminated.Task;
        }

        SipDialog? own = Dialog;
        if (own is null || own.State == SipDialogState.Terminated)
        {
            Terminate(new SipSessionTermination(cause, SipSessionEndedBy.Local) { Reason = reason });
            return Task.CompletedTask;
        }

        Task bye = StartBye(own, reason);
        Terminate(new SipSessionTermination(cause, SipSessionEndedBy.Local) { Reason = reason });
        return bye;
    }

    /// <summary>Ends the session for good: state, timers, waiters, dialogs, extensions, the Terminated event, the dialog set.</summary>
    private void Terminate(SipSessionTermination end)
    {
        if (terminationFinal)
        {
            return;
        }

        terminationFinal = true;
        awaitingRetry = false;
        Volatile.Write(ref termination, end);
        SetState(SipInviteSessionState.Terminated);
        retryWindowTimer?.Dispose();
        glareTimer?.Dispose();
        foreach (PendingAck pending in pendingAcks.Values)
        {
            pending.Timer?.Dispose();
            pending.Completion.TrySetException(new SipSessionException(end));
        }

        pendingAcks.Clear();
        if (pendingModify is { } modify)
        {
            FailModifyOffer(modify, OfferAnswerOf(modify.Dialog), null);
            CompleteModify(modify, new ModifyResult(new SipModifyOutcome(SipModifyOutcomeKind.Terminated, null), null));
        }

        if (inviteOutcome is { Task.IsCompleted: false } outcome)
        {
            InitialOfferFailed(null);
            outcome.TrySetResult(new SipInviteOutcome(
                end.Cause == SipSessionEndCause.LocalCancel ? SipInviteOutcomeKind.Cancelled : SipInviteOutcomeKind.Failed,
                end.Response) { Termination = end });
        }

        if (Dialog is { State: not SipDialogState.Terminated } own)
        {
            EndInviteUsage(own);
        }

        // An answer to the INVITE's offer that never went out in a 2xx or a reliable provisional is released.
        DiscardInviteAnswer();
        ForEachExtension(extension => extension.OnTerminated(end));
        host.OnSessionTerminated(this, end);
        events.Writer.TryWrite(new SipSessionEvent.Terminated(end));
        events.Writer.TryComplete();
        lifetime.Cancel();
        terminated.TrySetResult();
        Signal();
        if (Dialog is not { State: not SipDialogState.Terminated })
        {
            set.Close();
        }

        // Otherwise subscription usages keep the dialog (RFC 5057 section 5): the set closes when the dialog terminates
        // (OnTerminatedAsync) or the session is disposed.
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ISipDialogHandler
    // ---------------------------------------------------------------------------------------------------------------

    ValueTask ISipDialogHandler.OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken) =>
        HandleRequestAsync(dialog, transaction, cancellationToken);

    ValueTask ISipDialogHandler.OnAckAsync(SipDialog dialog, SipRequest ack, ISipServerTransaction? inviteTransaction, CancellationToken cancellationToken) =>
        HandleAckAsync(dialog, ack, cancellationToken);

    async ValueTask ISipDialogHandler.OnUnmatchedResponseAsync(SipDialogSet dialogSet, SipDialogResponseResult result, SipResponse response, CancellationToken cancellationToken)
    {
        if (result.Dialog is not { } target || !response.IsSuccess || response.CSeq.Method != SipMethod.Invite)
        {
            return;
        }

        SipRequest invite = attempt?.Transaction.Request ?? Request;
        switch (result.Kind)
        {
            case SipDialogResponseKind.Confirmed when attempt is { } current && inviteOutcome is { Task.IsCompleted: false } && !cancelRequested:
                await HandleConfirmedAsync(current, response, target, cancellationToken).ConfigureAwait(false);
                break;
            case SipDialogResponseKind.Confirmed:
            case SipDialogResponseKind.ForkConfirmed:
                // A 2xx after Timer M from a fork, or after the INVITE ended: acknowledge, then end (decision 24).
                await AckAndByeAsync(target, response, invite, cancelRequested ? new SipReason("SIP", 487, "Request Terminated") : null, cancellationToken).ConfigureAwait(false);
                break;
            case SipDialogResponseKind.Retransmission:
            case SipDialogResponseKind.InDialog:
                await ResendAckAsync(target, response, invite, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    ValueTask ISipDialogHandler.OnServerTransactionFailedAsync(SipDialog dialog, ISipServerTransaction transaction, SipServerTransactionFailure failure, CancellationToken cancellationToken)
    {
        if (failure != SipServerTransactionFailure.TransportError || terminationFinal)
        {
            return ValueTask.CompletedTask;
        }

        foreach (PendingAck pending in pendingAcks.Values)
        {
            if (ReferenceEquals(pending.Transaction, transaction))
            {
                // Our 2xx cannot reach the peer: end the session (best effort BYE).
                var end = new SipSessionTermination(SipSessionEndCause.TransportFailed, SipSessionEndedBy.Local);
                pendingAcks.Remove(pending.CSeq);
                pending.Timer?.Dispose();
                _ = StartBye(dialog, null);
                Terminate(end);
                pending.Completion.TrySetException(new SipSessionException(end));
                break;
            }
        }

        return ValueTask.CompletedTask;
    }

    ValueTask ISipDialogHandler.OnUsageFailedAsync(SipDialog dialog, SipRequest request, SipResponse response, CancellationToken cancellationToken)
    {
        if (request.Method == SipMethod.Bye || terminationFinal || !ReferenceEquals(dialog, Dialog) ||
            request.Method == SipMethod.Notify || request.Method == SipMethod.Subscribe || request.Method == SipMethod.Refer)
        {
            // A timeout of a subscription request (REFER, its NOTIFY, a refreshing SUBSCRIBE) ends only that subscription
            // usage (RFC 5057 section 5.1); the extension that owns it handles that. The call goes on.
            return ValueTask.CompletedTask;
        }

        // A 408 or transport failure ended the INVITE usage: BYE once, best effort (design section 7.4; pjua/sip_inv.c:5413-5484).
        SipSessionEndCause cause = response.StatusCode == 408 ? SipSessionEndCause.Timeout : SipSessionEndCause.TransportFailed;
        _ = StartBye(dialog, null);
        Terminate(new SipSessionTermination(cause, SipSessionEndedBy.Remote) { StatusCode = response.StatusCode, Response = response });
        return ValueTask.CompletedTask;
    }

    ValueTask ISipDialogHandler.OnTerminatedAsync(SipDialog dialog, SipDialogTerminationReason reason, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(dialog, Dialog))
        {
            offerAnswer.Remove(dialog);
            return ValueTask.CompletedTask;
        }

        if (terminationFinal)
        {
            // The last subscription usage that outlived the session ended.
            set.Close();
        }
        else
        {
            switch (reason)
            {
                case SipDialogTerminationReason.ErrorResponse:
                    Terminate(new SipSessionTermination(SipSessionEndCause.DialogTerminated, SipSessionEndedBy.Remote));
                    break;
                case SipDialogTerminationReason.Disposed:
                    Terminate(new SipSessionTermination(SipSessionEndCause.Disposed, SipSessionEndedBy.Local));
                    break;
                case SipDialogTerminationReason.UsagesEnded:
                    Terminate(new SipSessionTermination(SipSessionEndCause.LocalBye, SipSessionEndedBy.Local));
                    break;
            }
        }

        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ISipSessionExtensionContext
    // ---------------------------------------------------------------------------------------------------------------

    SipInviteSession ISipSessionExtensionContext.Session => this;

    SipSessionHost ISipSessionExtensionContext.Host => host;

    SipSerialExecutor ISipSessionExtensionContext.Executor => set.Executor;

    SipRequest ISipSessionExtensionContext.InitialRequest => Request;

    ISipServerTransaction? ISipSessionExtensionContext.InviteTransaction => inviteServerTransaction;

    bool ISipSessionExtensionContext.OwnsCallId => Role == SipRole.Uac;

    IReadOnlySet<string> ISipSessionExtensionContext.PeerSupported => Volatile.Read(ref peerSupported);

    IReadOnlySet<SipMethod> ISipSessionExtensionContext.PeerAllow => Volatile.Read(ref peerAllow);

    SipOfferAnswerPhase ISipSessionExtensionContext.GetOfferAnswerPhase(SipDialog dialog) => OfferAnswerOf(dialog).Phase;

    bool ISipSessionExtensionContext.TryGetSessionDescription(SipMessage message, out SipBody? description, out int rejectStatus, out Action<SipResponse>? decorate) =>
        TryGetDescription(message, out description, out rejectStatus, out decorate);

    async ValueTask<SipAnswerResult> ISipSessionExtensionContext.AnswerRemoteOfferAsync(SipDialog dialog, SipBody offer, SipOfferKind kind, SipRequest? request, CancellationToken cancellationToken)
    {
        SipOfferAnswerState offers = OfferAnswerOf(dialog);
        offers.RemoteOfferReceived(kind, offer);
        SipAnswerResult result = await handler.AnswerAsync(offer, new SipOfferContext(kind, dialog, request), cancellationToken).ConfigureAwait(false);
        if (result.Accepted)
        {
            offers.AnswerSent(result.Answer, reliable: true);
        }
        else
        {
            offers.RemoteOfferRejected();
        }

        Signal();
        return result;
    }

    async ValueTask<SipApplyResult> ISipSessionExtensionContext.ApplyRemoteAnswerAsync(SipDialog dialog, SipBody answer, SipRequest? request, SipResponse? response, bool reliable, CancellationToken cancellationToken)
    {
        SipOfferAnswerState offers = OfferAnswerOf(dialog);
        SipApplyResult result = await handler.ApplyAnswerAsync(
            answer,
            new SipAnswerContext(offers.PendingKind ?? SipOfferKind.OfferInReliableProvisional, response, request, Provisional: !reliable, reliable, dialog.Id.RemoteTag),
            cancellationToken).ConfigureAwait(false);
        if (result.Accepted)
        {
            if (reliable)
            {
                offers.AnswerReceived(answer, reliable: true);
            }
            else
            {
                offers.PreviewAnswerReceived(answer);
            }
        }
        else
        {
            offers.LocalOfferFailed();
        }

        Signal();
        return result;
    }

    async ValueTask<SipBody> ISipSessionExtensionContext.CreateLocalOfferAsync(SipDialog dialog, SipOfferKind kind, SipRequest? request, CancellationToken cancellationToken)
    {
        SipOfferAnswerState offers = OfferAnswerOf(dialog);
        var context = new SipOfferContext(kind, dialog, request);
        SipBody offer = await handler.CreateOfferAsync(context, cancellationToken).ConfigureAwait(false);
        offers.BeginLocalOffer(context, offer);
        return offer;
    }

    void ISipSessionExtensionContext.LocalOfferFailed(SipDialog dialog, SipResponse? response)
    {
        if (OfferAnswerOf(dialog).LocalOfferFailed() is { } context)
        {
            handler.OfferFailed(context, response);
        }

        Signal();
    }

    ValueTask<bool> ISipSessionExtensionContext.SendResponseAsync(SipDialog dialog, ISipServerTransaction transaction, SipResponse response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is > 100 and < 300 && transaction.Request.Method is var method && (method == SipMethod.Invite || method == SipMethod.Update))
        {
            AddCapabilities(response);
        }

        return SendInDialogAsync(dialog, transaction, response, cancellationToken);
    }

    void ISipSessionExtensionContext.AddCapabilities(SipMessage message) => AddCapabilities(message);

    Task<SipModifyOutcome> ISipSessionExtensionContext.ModifyAsync(SipModifyOptions options, SipOfferKind offerKind, CancellationToken cancellationToken) =>
        Detach(() => ModifyLoopAsync(options ?? DefaultModify, offerKind, cancellationToken));

    Task ISipSessionExtensionContext.EndAsync(SipSessionEndCause cause, int rejectStatus, SipReason? reason) =>
        Detach(async () =>
        {
            try
            {
                Task done = await set.Executor.InvokeAsync(token => EndCoreAsync(cause, rejectStatus, reason, token), CancellationToken.None).ConfigureAwait(false);
                await done.ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already gone.
            }
        });

    void ISipSessionExtensionContext.PostEvent(SipSessionEvent sessionEvent)
    {
        ArgumentNullException.ThrowIfNull(sessionEvent);
        if (sessionEvent is SipSessionEvent.Terminated)
        {
            throw new ArgumentException("Only the session writes its Terminated event.", nameof(sessionEvent));
        }

        Post(sessionEvent);
    }

    void ISipSessionExtensionContext.RunDetached(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        RunDetachedCore(work, lifetime.Token);
    }

    private void AddCapabilities(SipMessage message) => AddCapabilitiesCore(message);

    // ---------------------------------------------------------------------------------------------------------------
    // Records
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>One INVITE attempt of a user agent client session: its client transaction.</summary>
    private sealed class InviteAttempt(ISipClientTransaction transaction)
    {
        public ISipClientTransaction Transaction { get; } = transaction;

        /// <summary>Gets or sets whether the attempt's final response (2xx or failure) was handled.</summary>
        public bool FinalHandled { get; set; }
    }

    /// <summary>A 2xx to an INVITE or re-INVITE we sent, retransmitted until its ACK.</summary>
    private sealed class PendingAck(SipDialog dialog, ISipServerTransaction transaction, uint cseq, bool initial, bool offerInResponse, SipOfferKind kind, long started, TimeSpan interval)
    {
        public SipDialog Dialog { get; } = dialog;

        public ISipServerTransaction Transaction { get; } = transaction;

        public uint CSeq { get; } = cseq;

        public bool Initial { get; } = initial;

        public bool OfferInResponse { get; } = offerInResponse;

        public SipOfferKind Kind { get; } = kind;

        public long Started { get; } = started;

        public TimeSpan Interval { get; set; } = interval;

        public ITimer? Timer { get; set; }

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A re-INVITE or UPDATE we sent and its outcome.</summary>
    private sealed class OutgoingModify(SipDialog dialog, SipModifyMethod method, SipSessionRequestKind requestKind, SipOfferKind offerKind, SipBody? offer, SipOfferContext? context)
    {
        public SipDialog Dialog { get; } = dialog;

        public SipModifyMethod Method { get; } = method;

        public SipSessionRequestKind RequestKind { get; } = requestKind;

        public SipOfferKind OfferKind { get; } = offerKind;

        public SipBody? Offer { get; } = offer;

        public SipOfferContext? Context { get; } = context;

        public ISipClientTransaction? Transaction { get; set; }

        public bool FinalHandled { get; set; }

        public int Retries { get; set; }

        public TaskCompletionSource<ModifyResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct ModifyResult(SipModifyOutcome Outcome, TimeSpan? RetryAfter);

    private readonly record struct ModifyStart(OutgoingModify? Modify, Task? Wait, bool Ended)
    {
        public static ModifyStart Terminated => new(null, null, true);

        public static ModifyStart WaitFor(Task task) => new(null, task, false);
    }
}
