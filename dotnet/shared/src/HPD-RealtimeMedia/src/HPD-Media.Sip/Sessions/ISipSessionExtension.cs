#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// Creates the per-session part of an INVITE session extension (reliable provisional responses, session timers, REFER)
/// and answers the questions the user agent asks before a session exists. The user agent's composition root lists the
/// factories in <see cref="SipSessionHost.Extensions"/>; every session the host creates asks each factory once.
/// </summary>
/// <remarks>
/// Factories are shared by every session of a stack and are called from any thread; they keep no per-session state.
/// </remarks>
internal interface ISipSessionExtensionFactory
{
    /// <summary>
    /// Gets the option tags this extension implements (RFC 3261 section 19.2), such as <c>100rel</c> or <c>timer</c>. The
    /// session lists them in <c>Supported</c> of the INVITE it sends and of its 2xx and 18x responses, and a received
    /// request whose <c>Require</c> names a tag no factory and no host lists is answered 420 with <c>Unsupported</c> (RFC
    /// 3261 section 8.2.2.3). A factory configured off (100rel <c>Never</c>, timers <c>Off</c>) returns an empty list.
    /// </summary>
    IReadOnlyList<string> OptionTags { get; }

    /// <summary>
    /// Gets the in-dialog methods this extension handles (PRACK, REFER, NOTIFY). The session adds them to <c>Allow</c>
    /// (Allow lists only methods with handlers) and routes received requests of these methods to
    /// <see cref="ISipSessionExtension.OnRequestAsync"/> before its own handling.
    /// </summary>
    IReadOnlyList<SipMethod> Methods { get; }

    /// <summary>
    /// Checks a new incoming INVITE before any session exists (after the 420 check of <c>Require</c>), for rejections that
    /// depend on the extension's configuration: 422 with <c>Min-SE</c> for a <c>Session-Expires</c> below the minimum (RFC
    /// 4028 section 8.1), for example. Called on the receive path; must not block.
    /// </summary>
    /// <param name="invite">The INVITE.</param>
    /// <returns>The rejection to send, or null to let the INVITE through.</returns>
    SipExtensionRejection? ValidateIncomingInvite(SipRequest invite);

    /// <summary>
    /// Creates the extension's part of one session, or returns null when the extension has nothing to do in it. Called
    /// once while the session is constructed, before any message of the session is sent or received; the session's
    /// executor already exists (<see cref="ISipSessionExtensionContext.Executor"/>), the dialog may not
    /// (<see cref="ISipSessionExtensionContext.Dialog"/> is null for a user agent client until the first 2xx).
    /// </summary>
    /// <param name="context">The session as the extension sees it.</param>
    ISipSessionExtension? Create(ISipSessionExtensionContext context);
}

/// <summary>A rejection an extension asks for before a session exists.</summary>
/// <param name="StatusCode">The status code, 300-699.</param>
/// <param name="ReasonPhrase">The reason phrase, or null for the standard one.</param>
/// <param name="Decorate">Adds headers to the response (<c>Min-SE</c> for 422, <c>Unsupported</c> for 420), or null.</param>
internal sealed record SipExtensionRejection(int StatusCode, string? ReasonPhrase = null, Action<SipResponse>? Decorate = null);

/// <summary>Which request of an INVITE session a hook sees.</summary>
internal enum SipSessionRequestKind
{
    /// <summary>The dialog-creating INVITE, including its retries (digest, 422, 491, <see cref="SipInviteSession.RetryAsync"/>).</summary>
    InitialInvite = 0,

    /// <summary>An INVITE inside the dialog.</summary>
    Reinvite = 1,

    /// <summary>An UPDATE (RFC 3311).</summary>
    Update = 2,

    /// <summary>The ACK for a 2xx to an INVITE or re-INVITE.</summary>
    Ack = 3,

    /// <summary>A BYE.</summary>
    Bye = 4,

    /// <summary>Another request the session sends (<see cref="SipInviteSession.SendRequestAsync"/>, OPTIONS, INFO).</summary>
    Other = 5
}

/// <summary>What the session does with a response after the extensions saw it (<see cref="ISipSessionExtension.OnResponseAsync"/>).</summary>
internal enum SipResponseAction
{
    /// <summary>Process it normally. For a 101-199, as an unreliable provisional (an answer in it is a preview).</summary>
    Continue = 0,

    /// <summary>
    /// Process a 101-199 as a reliable provisional (RFC 3262): an answer in it completes the offer, an offer in it is
    /// answered at once and the answer handed to <see cref="ISipSessionExtension.OnReliableProvisionalAsync"/> for the PRACK.
    /// Only for 101-199 responses to the dialog-creating INVITE; treated as <see cref="Continue"/> elsewhere.
    /// </summary>
    ContinueReliable = 1,

    /// <summary>Ignore it: a retransmitted reliable provisional, or an RSeq out of order (RFC 3262 section 4).</summary>
    Consume = 2,

    /// <summary>
    /// A 300-699 the extension can cure by sending the request again (422 with <c>Min-SE</c>, RFC 4028 section 7.4): the
    /// session copies the request, gives it the next CSeq (the INVITE keeps its Call-ID and From tag), applies
    /// <see cref="SipResponseVerdict.Adjust"/>, and sends it with the same body. Counted against the attempt limit.
    /// Treated as <see cref="Continue"/> for responses that are not 300-699 or answer a BYE.
    /// </summary>
    Retry = 3
}

/// <summary>An extension's verdict on a response.</summary>
/// <param name="Action">What the session does.</param>
/// <param name="Adjust">For <see cref="SipResponseAction.Retry"/>: changes the copy before it is sent.</param>
internal readonly record struct SipResponseVerdict(SipResponseAction Action, Action<SipRequest>? Adjust = null)
{
    /// <summary>Gets the verdict that lets the session process the response normally.</summary>
    public static SipResponseVerdict Continue => default;

    /// <summary>Gets the verdict that marks a 101-199 reliable.</summary>
    public static SipResponseVerdict Reliable => new(SipResponseAction.ContinueReliable);

    /// <summary>Gets the verdict that makes the session ignore the response.</summary>
    public static SipResponseVerdict Consume => new(SipResponseAction.Consume);

    /// <summary>Returns the verdict that resends the request after <paramref name="adjust"/> changed it.</summary>
    public static SipResponseVerdict Retry(Action<SipRequest> adjust) => new(SipResponseAction.Retry, adjust ?? throw new ArgumentNullException(nameof(adjust)));
}

/// <summary>A response to a request the session sent, as the extensions see it.</summary>
/// <param name="Request">The request as sent (with the Via the transaction layer added).</param>
/// <param name="Response">The response.</param>
/// <param name="Kind">Which request it answers.</param>
/// <param name="Dialog">The dialog it belongs to (the fork's early dialog for 1xx/2xx to the INVITE), or null when it creates none (100, a provisional without To tag, 300-699 to the INVITE).</param>
internal sealed record SipSessionResponse(SipRequest Request, SipResponse Response, SipSessionRequestKind Kind, SipDialog? Dialog);

/// <summary>A response the session is about to send, as the extensions see it.</summary>
/// <param name="Transaction">The server transaction it answers.</param>
/// <param name="Response">The response, built and decorated by the session; extensions may add headers.</param>
/// <param name="Dialog">The dialog.</param>
/// <param name="Kind">Which request it answers (<see cref="SipSessionRequestKind.Other"/> for PRACK, OPTIONS, INFO and the rest).</param>
/// <param name="Reliable">For a 101-199 to the initial INVITE: an extension claimed it as reliable (<see cref="ISipSessionExtension.SendsReliably"/>).</param>
internal sealed record SipSessionOutgoingResponse(ISipServerTransaction Transaction, SipResponse Response, SipDialog Dialog, SipSessionRequestKind Kind, bool Reliable);

/// <summary>
/// The per-session part of an extension: hooks the INVITE session calls at fixed points so reliable provisional responses
/// (RFC 3262), session timers (RFC 4028), and REFER (RFC 3515) plug in without changing the session.
/// </summary>
/// <remarks>
/// <para>
/// <b>Threading.</b> Every hook except <see cref="BeforeFinalResponseAsync"/> runs on the session's
/// <see cref="ISipSessionExtensionContext.Executor"/>, one at a time with everything else of the session. A hook may await
/// local work (the description handler through the context), but never a network round trip: a hook that awaits a
/// response would block every message of the dialog, including the one that completes it. Start such work with
/// <see cref="ISipSessionExtensionContext.RunDetached"/> and come back with <c>Executor.InvokeAsync</c>.
/// </para>
/// <para>
/// <b>Order.</b> Extensions are called in the order of <see cref="SipSessionHost.Extensions"/>. For hooks that return a
/// decision, the first extension that decides wins and later ones are not asked.
/// </para>
/// <para>
/// <b>Call points.</b>
/// <list type="bullet">
/// <item><see cref="OnSendingRequest"/>: each request the session builds (initial INVITE, re-INVITE, UPDATE, ACK, BYE, other), once per
/// logical request after the session's own headers and before the transaction layer sees it. Retries the session derives
/// from an earlier attempt (digest, <see cref="SipResponseAction.Retry"/>) copy that attempt and are not passed again; a
/// glare (491/500) retry or <see cref="SipInviteSession.RetryAsync"/> builds a new request and is passed again.</item>
/// <item><see cref="OnResponseAsync"/>: each response to an initial INVITE, re-INVITE, or UPDATE the session sent (100 excluded),
/// after the dialog layer updated its dialogs and before the session acts on it.</item>
/// <item><see cref="OnReliableProvisionalAsync"/>: after the session processed a provisional an extension marked reliable.</item>
/// <item><see cref="OnRequestAsync"/>: each request received in the session's dialogs (not ACK, not CANCEL), before the session
/// handles it.</item>
/// <item><see cref="SendsReliably"/>: before the session builds a 101-199 to the initial INVITE.</item>
/// <item><see cref="OnSendingResponseAsync"/>: each response the session sends in its dialogs, just before sending.</item>
/// <item><see cref="BeforeFinalResponseAsync"/>: off the executor, before <see cref="SipInviteSession.AcceptAsync"/> builds its 2xx.</item>
/// <item><see cref="HandlesMethod"/>: each time the session builds <c>Allow</c>.</item>
/// <item><see cref="OnStateChanged"/>: after each session state change.</item>
/// <item><see cref="OnTerminated"/>: once, when the session ends, after its state became Terminated.</item>
/// </list>
/// </para>
/// </remarks>
internal interface ISipSessionExtension
{
    /// <summary>
    /// Decorates a request the session is about to send: <c>Session-Expires</c>/<c>Min-SE</c> on INVITE, re-INVITE, and
    /// UPDATE, for example. The session already set <c>Allow</c>, <c>Supported</c> (with every factory's option tags), the
    /// body, and the application's headers. Use <see cref="SipHeaders.Set(string, string)"/> for single headers.
    /// </summary>
    /// <param name="request">The request (writable).</param>
    /// <param name="kind">Which request it is.</param>
    /// <param name="dialog">The dialog it is sent in, or null for the initial INVITE.</param>
    void OnSendingRequest(SipRequest request, SipSessionRequestKind kind, SipDialog? dialog);

    /// <summary>
    /// Sees a response to a request the session sent before the session acts on it, and decides what the session does:
    /// <see cref="SipResponseVerdict.Continue"/>, <see cref="SipResponseVerdict.Reliable"/> (100rel: the provisional
    /// carries <c>Require: 100rel</c> and the next RSeq), <see cref="SipResponseVerdict.Consume"/> (a retransmitted or
    /// out-of-order reliable provisional), or <see cref="SipResponseVerdict.Retry"/> (422).
    /// </summary>
    ValueTask<SipResponseVerdict> OnResponseAsync(SipSessionResponse response, CancellationToken cancellationToken);

    /// <summary>
    /// After the session processed a 101-199 this extension marked reliable: send the PRACK (RFC 3262 section 4) in
    /// <paramref name="dialog"/>, carrying <paramref name="answer"/> when the provisional carried an offer. Start the PRACK
    /// transaction with <see cref="ISipSessionExtensionContext.RunDetached"/>; do not await its response here.
    /// </summary>
    /// <param name="dialog">The early dialog of the provisional.</param>
    /// <param name="response">The provisional.</param>
    /// <param name="answer">The answer the session produced to an offer in the provisional, or null.</param>
    /// <param name="cancellationToken">Cancelled when the session's executor stops.</param>
    ValueTask OnReliableProvisionalAsync(SipDialog dialog, SipResponse response, SipBody? answer, CancellationToken cancellationToken);

    /// <summary>
    /// Sees a request received in one of the session's dialogs before the session handles it: PRACK (100rel), REFER and
    /// NOTIFY (REFER), and re-INVITE/UPDATE (a session timer checks <c>Session-Expires</c> and may answer 422). Return
    /// true when the extension answered the request (through <see cref="ISipSessionExtensionContext.SendResponseAsync"/>);
    /// the session then does nothing more with it. Return false to let the session handle it; a later
    /// <see cref="OnSendingResponseAsync"/> lets the extension decorate the session's response.
    /// </summary>
    ValueTask<bool> OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Asked before the session builds a 101-199 to the initial INVITE (user agent server): whether this extension sends
    /// it reliably (RFC 3262). <paramref name="requested"/> is what the application asked for; an extension returns true
    /// when it was asked and the peer supports 100rel, and also when the INVITE carries <c>Require: 100rel</c> (RFC 3262
    /// section 3: then every provisional but 100 is reliable). A true answer obliges the extension to send the response in
    /// <see cref="OnSendingResponseAsync"/>. The session asks extensions in order and stops at the first true.
    /// </summary>
    /// <param name="statusCode">The status code, 101-199.</param>
    /// <param name="requested">Whether the application asked for a reliable provisional.</param>
    bool SendsReliably(int statusCode, bool requested);

    /// <summary>
    /// Sees a response the session is about to send in its dialogs, after the session built it. The extension may add
    /// headers (<c>Session-Expires;refresher=</c> and <c>Require: timer</c> on a 2xx, <c>Require: 100rel</c> and
    /// <c>RSeq</c> on a reliable provisional), or take over sending it: return true when the extension sent it itself
    /// (through <see cref="ISipSessionExtensionContext.SendResponseAsync"/>, with its own retransmissions). For a response
    /// marked <see cref="SipSessionOutgoingResponse.Reliable"/>, the extension that claimed it must send it.
    /// </summary>
    ValueTask<bool> OnSendingResponseAsync(SipSessionOutgoingResponse response, CancellationToken cancellationToken);

    /// <summary>
    /// Runs off the executor before <see cref="SipInviteSession.AcceptAsync"/> builds the 2xx to the initial INVITE, and
    /// completes when the 2xx may be sent: an extension that must hold it (RFC 3262 section 3: a reliable provisional that
    /// carried an offer or answer is not acknowledged yet) completes it when its PRACK arrives or gives up. Throwing aborts
    /// the accept with that exception.
    /// </summary>
    ValueTask BeforeFinalResponseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Gets whether this session currently handles received requests of <paramref name="method"/>, one of its factory's
    /// <see cref="ISipSessionExtensionFactory.Methods"/>. The session asks each time it builds <c>Allow</c> (the INVITE
    /// attempt, its 2xx and 18x, OPTIONS, 405), so Allow lists only methods with a handler: REFER only while
    /// <see cref="SipInviteSession.ReferHandler"/> is set, for example. A method no extension of the session claims is
    /// left out. The default claims every method of the factory.
    /// </summary>
    bool HandlesMethod(SipMethod method) => true;

    /// <summary>The session moved to <paramref name="state"/> (a session timer starts on <see cref="SipInviteSessionState.Confirmed"/>).</summary>
    void OnStateChanged(SipInviteSessionState state);

    /// <summary>
    /// The session (its INVITE usage) ended: stop timers and drop queued work. Called once. The dialog may outlive the
    /// session (RFC 5057 section 5): on BYE, sent or received, the session removes only the INVITE usage, so subscription
    /// usages (REFER's implicit subscription) keep the dialog alive and keep receiving their requests through
    /// <see cref="OnRequestAsync"/> until they end. An extension ends its usages here only when the dialog itself is gone
    /// (<see cref="SipSessionEndCause.DialogTerminated"/>, <see cref="SipSessionEndCause.Disposed"/>), or when the session
    /// never had a confirmed dialog. <see cref="SipInviteSession.DisposeAsync"/> closes the dialog set, which ends
    /// whatever usages remain after its linger.
    /// </summary>
    void OnTerminated(SipSessionTermination termination);
}

/// <summary>
/// The INVITE session as an extension sees it: its identity, executor, dialog, offer/answer operations, and the operations
/// that end or refresh it. Implemented by <see cref="SipInviteSession"/>.
/// </summary>
/// <remarks>
/// Members marked "executor" must be called on <see cref="Executor"/>; "detached" members are safe from anywhere,
/// including the executor, because they start their work off it and return a task the caller must not await on the
/// executor.
/// </remarks>
internal interface ISipSessionExtensionContext
{
    /// <summary>Gets the session.</summary>
    SipInviteSession Session { get; }

    /// <summary>Gets whether the session sent the initial INVITE (<see cref="SipRole.Uac"/>) or received it.</summary>
    SipRole Role { get; }

    /// <summary>Gets the host the session runs on (time, timers, dialog layer).</summary>
    SipSessionHost Host { get; }

    /// <summary>Gets the executor the session's state changes on (shared with its dialogs).</summary>
    SipSerialExecutor Executor { get; }

    /// <summary>Gets the initial INVITE: as last sent (user agent client, current attempt) or as received.</summary>
    SipRequest InitialRequest { get; }

    /// <summary>Gets the server transaction of the received INVITE (user agent server), or null.</summary>
    ISipServerTransaction? InviteTransaction { get; }

    /// <summary>Gets the session's dialog: the user agent server's dialog, or the user agent client's confirmed dialog; null before.</summary>
    SipDialog? Dialog { get; }

    /// <summary>Gets the session state.</summary>
    SipInviteSessionState State { get; }

    /// <summary>Gets whether the local side owns the Call-ID (sent the initial INVITE; RFC 3261 section 14.1 glare delays).</summary>
    bool OwnsCallId { get; }

    /// <summary>Gets the option tags the peer listed in <c>Supported</c> of the initial INVITE (user agent server) or of the 2xx/18x it sent (user agent client), lower case.</summary>
    IReadOnlySet<string> PeerSupported { get; }

    /// <summary>Gets the methods the peer listed in <c>Allow</c> (from the initial INVITE or its responses, refreshed by target refreshes).</summary>
    IReadOnlySet<SipMethod> PeerAllow { get; }

    /// <summary>Executor. Gets the offer/answer state of <paramref name="dialog"/>.</summary>
    SipOfferAnswerPhase GetOfferAnswerPhase(SipDialog dialog);

    /// <summary>
    /// Executor. Extracts the session description from a message per the handler's <see cref="ISipSessionDescriptionHandler.ContentTypes"/>
    /// (multipart included). Returns false when the body is present but unusable, with the rejection
    /// status (415) and the response decoration (<c>Accept</c> or <c>Accept-Encoding</c>) to answer a request with.
    /// </summary>
    bool TryGetSessionDescription(SipMessage message, out SipBody? description, out int rejectStatus, out Action<SipResponse>? decorate);

    /// <summary>
    /// Executor. Answers a remote offer through the description handler and records the offer/answer state: an offer in a
    /// PRACK (<see cref="SipOfferKind.Prack"/>), or one in a reliable provisional. Accepted: the exchange is complete
    /// (<see cref="SipOfferAnswerPhase.Stable"/>). Rejected: the state returns to what it was.
    /// </summary>
    ValueTask<SipAnswerResult> AnswerRemoteOfferAsync(SipDialog dialog, SipBody offer, SipOfferKind kind, SipRequest? request, CancellationToken cancellationToken);

    /// <summary>
    /// Executor. Passes a remote answer to the description handler and records the offer/answer state: the answer to our
    /// offer in a reliable provisional, carried by its PRACK (user agent server). Accepted: <see cref="SipOfferAnswerPhase.Stable"/>.
    /// </summary>
    ValueTask<SipApplyResult> ApplyRemoteAnswerAsync(SipDialog dialog, SipBody answer, SipRequest? request, SipResponse? response, bool reliable, CancellationToken cancellationToken);

    /// <summary>
    /// Executor. Creates a local offer through the description handler and records it as outstanding in
    /// <paramref name="dialog"/> (<see cref="SipOfferAnswerPhase.LocalOffer"/>): an offer in a PRACK, for example. Pair it
    /// with <see cref="ApplyRemoteAnswerAsync"/> or <see cref="LocalOfferFailed"/>.
    /// </summary>
    ValueTask<SipBody> CreateLocalOfferAsync(SipDialog dialog, SipOfferKind kind, SipRequest? request, CancellationToken cancellationToken);

    /// <summary>Executor. Our outstanding offer in <paramref name="dialog"/> will not be answered: the handler rolls back (<see cref="ISipSessionDescriptionHandler.OfferFailed"/>).</summary>
    void LocalOfferFailed(SipDialog dialog, SipResponse? response);

    /// <summary>
    /// Executor. Sends a response in the session's dialog through the dialog layer (To tag, Contact, target refresh;
    /// <see cref="SipDialog"/>) without passing it to the extensions again; adds the session's <c>Allow</c>/<c>Supported</c>
    /// to 2xx and 18x responses to INVITE and UPDATE. Returns false when the transaction no longer takes a final response
    /// (the peer cancelled the INVITE and the transaction layer answered 487).
    /// </summary>
    ValueTask<bool> SendResponseAsync(SipDialog dialog, ISipServerTransaction transaction, SipResponse response, CancellationToken cancellationToken);

    /// <summary>Executor. Adds the session's <c>Allow</c> and <c>Supported</c> headers to a request or response it does not build itself (PRACK, NOTIFY).</summary>
    void AddCapabilities(SipMessage message);

    /// <summary>
    /// Detached. Modifies the session (re-INVITE or UPDATE) as <see cref="SipInviteSession.ModifyAsync"/> does, with the
    /// offer created for <paramref name="offerKind"/> (<see cref="SipOfferKind.SessionRefresh"/> for a session timer
    /// refresh) and the request passed to <see cref="ISipSessionExtension.OnSendingRequest"/> with its kind.
    /// </summary>
    Task<SipModifyOutcome> ModifyAsync(SipModifyOptions options, SipOfferKind offerKind, CancellationToken cancellationToken);

    /// <summary>
    /// Detached. Ends the session with a local cause, the way the state requires: a user agent server that has not sent a
    /// final response rejects the INVITE with <paramref name="rejectStatus"/> (504 when a reliable provisional was never
    /// acknowledged, RFC 3262 section 3); a confirmed session sends BYE with <paramref name="reason"/> (<c>SIP;cause=408;text="session expired"</c>,
    /// RFC 4028 section 10); a user agent client still calling cancels. Completes when the session has terminated.
    /// </summary>
    Task EndAsync(SipSessionEndCause cause, int rejectStatus, SipReason? reason);

    /// <summary>Queues an event for the session's owner (<see cref="SipSessionEvent.SessionRefreshed"/>). Safe from any thread.</summary>
    void PostEvent(SipSessionEvent sessionEvent);

    /// <summary>
    /// Starts <paramref name="work"/> off the executor (with the execution context's flow suppressed, so it is not mistaken
    /// for executor work) and reports its exceptions to the session's unhandled-exception handler. The token is cancelled
    /// when the session terminates.
    /// </summary>
    void RunDetached(Func<CancellationToken, Task> work);
}
