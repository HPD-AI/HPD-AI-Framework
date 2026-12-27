#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// How a request is sent: credentials for challenges, a preloaded route, and overrides of next-hop selection.
/// </summary>
public sealed record SipSendOptions
{
    /// <summary>Gets the credentials used to answer 401 and 407 challenges (RFC 3261 section 22), or null to fail on a challenge.</summary>
    public SipCredentials? Credentials { get; init; }

    /// <summary>Gets the route to preload as Route headers (RFC 3261 section 8.1.2), or null for none.</summary>
    public IReadOnlyList<SipUri>? Route { get; init; }

    /// <summary>Gets the transport to use, overriding the one RFC 3263 selection would choose; null selects normally.</summary>
    public SipTransportProtocol? Transport { get; init; }

    /// <summary>Gets a target that bypasses DNS resolution of the next hop, or null to resolve it (RFC 3263).</summary>
    public SipTarget? Target { get; init; }

    /// <summary>Gets the identifier of an open connection to send on (a registration flow or a dialog's connection), or null.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>
    /// Gets the URI to resolve as the next hop, or null to take the first Route when it is a loose router, else the
    /// Request-URI. A dialog sets it from its route set (RFC 3261 section 8.1.2 and 12.2.1.1): with a strict router first,
    /// the request goes to the Request-URI even when the first Route header is a loose router.
    /// </summary>
    public SipUri? NextHop { get; init; }
}

/// <summary>
/// The transaction layer as the dialog, session, and user-agent layers use it (RFC 3261 section 17).
/// </summary>
/// <remarks>
/// Calls return without waiting on the network or the transaction user. Implementations hold a short lock per
/// transaction and never await under it.
/// </remarks>
internal interface ISipTransactionLayer
{
    /// <summary>
    /// Starts a client transaction for <paramref name="request"/>. The layer resolves the next hop (the first Route,
    /// else the Request-URI, unless <see cref="SipSendOptions.Target"/> is given), adds the top Via with a new branch
    /// for the transport it picks, sends the request, retransmits it over unreliable transports, and fails over to the
    /// next resolved target on transport errors, timeouts, and 503 (RFC 3263 section 4.3). Not for ACK; see
    /// <see cref="SendAckAsync"/>.
    /// </summary>
    /// <param name="request">The request; its CSeq method decides between the INVITE and non-INVITE state machines.</param>
    /// <param name="options">Next-hop overrides; <see cref="SipSendOptions.Credentials"/> is used by the layers above, not here.</param>
    ISipClientTransaction SendRequest(SipRequest request, SipSendOptions? options);

    /// <summary>
    /// Sends an ACK for a 2xx statelessly (RFC 3261 section 13.2.2.4): the next hop is resolved like a request's,
    /// the ACK is sent once with the top Via the layer adds, and no transaction is kept. The session layer re-sends
    /// it for each retransmitted 2xx.
    /// </summary>
    ValueTask SendAckAsync(SipRequest ack, SipSendOptions? options, CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="onBye"/> on the receive path as soon as a new BYE arrives in call <paramref name="callId"/> with
    /// <paramref name="localTag"/> as its To tag, before the request is delivered (and queued behind a busy dialog
    /// executor). A user agent server that is still producing the final response to its INVITE watches for one, so a BYE
    /// in the early dialog leads to 487 rather than a 2xx (RFC 3261 section 15.1.2). The callback must not block; dispose
    /// the registration to stop watching.
    /// </summary>
    IDisposable WatchBye(string callId, string localTag, Action onBye);
}

/// <summary>
/// A client transaction as the layers above the transaction layer see it.
/// </summary>
internal interface ISipClientTransaction
{
    /// <summary>Gets the request, with the top Via the layer added.</summary>
    SipRequest Request { get; }

    /// <summary>Gets the current state.</summary>
    SipClientTransactionState State { get; }

    /// <summary>Gets why the transaction ended without a final response from the peer, or <see cref="SipClientTransactionFailure.None"/>.</summary>
    SipClientTransactionFailure Failure { get; }

    /// <summary>Gets the transport the request was last sent on (after failover and the UDP to TCP switch), or null before the first send. Set before any response can arrive.</summary>
    SipTransportInfo? Transport { get; }

    /// <summary>
    /// Gets the final response: the peer's, or a synthesized 408 (<see cref="SipClientTransactionFailure.Timeout"/>)
    /// or 503 (the other failures). For INVITE it is the first final response; later forked 2xx responses arrive
    /// through <see cref="ReadResponsesAsync"/>.
    /// </summary>
    Task<SipResponse> FinalResponse { get; }

    /// <summary>
    /// Reads the responses in arrival order: provisionals, then the final, then for INVITE every retransmitted or
    /// forked 2xx until Timer M (RFC 6026 section 7.2). Single reader. Ends when the transaction terminates.
    /// </summary>
    IAsyncEnumerable<SipResponse> ReadResponsesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// INVITE only: cancels the request (RFC 3261 section 9.1). The CANCEL is held until a provisional response arrives
    /// and is not sent once a final response has arrived; it carries <paramref name="reason"/> (RFC 3326) when given.
    /// </summary>
    ValueTask CancelAsync(SipReason? reason);
}

/// <summary>
/// A server transaction as the layers above the transaction layer see it.
/// </summary>
internal interface ISipServerTransaction
{
    /// <summary>Gets the request that created the transaction.</summary>
    SipRequest Request { get; }

    /// <summary>Gets where the request came from: protocol, local and remote endpoints, connection.</summary>
    SipTransportInfo Source { get; }

    /// <summary>Gets the current state.</summary>
    SipServerTransactionState State { get; }

    /// <summary>Gets a token cancelled when the peer cancels the INVITE (RFC 3261 section 9.2); never cancelled for other methods.</summary>
    CancellationToken Cancelled { get; }

    /// <summary>
    /// Gets the CANCEL that cancelled the INVITE (its <c>Reason</c>, RFC 3326, tells why), set before the 200 to it and the
    /// 487 to the INVITE are sent, and so before <see cref="Cancelled"/> fires; null until then and for other methods.
    /// </summary>
    SipRequest? CancelRequest { get; }

    /// <summary>Gets the last response sent, or null before the first.</summary>
    SipResponse? LastResponse { get; }

    /// <summary>
    /// Creates a response to the request (RFC 3261 section 8.2.6). A To tag is added for status codes above 100 when the
    /// request has none.
    /// </summary>
    SipResponse CreateResponse(int statusCode, string? reasonPhrase = null);

    /// <summary>
    /// Sends a response and moves the state machine: provisional responses keep it in Proceeding, a 2xx to INVITE moves it to
    /// Accepted, other finals to Completed. The top Via gets <c>received</c>/<c>rport</c> and a missing To tag is added above
    /// 100. Completes when the response was handed to the transport; a send failure is reported through
    /// <see cref="ISipTransactionUser.OnServerTransactionFailed"/>, not thrown.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A final response was already sent (in Accepted only further 2xx are allowed), for example the 487 the layer sent when
    /// the peer cancelled; check <see cref="State"/> and <see cref="Cancelled"/> to tell.
    /// </exception>
    ValueTask SendResponseAsync(SipResponse response, CancellationToken cancellationToken);

    /// <summary>
    /// INVITE only, in <see cref="SipServerTransactionState.Accepted"/>: sends the 2xx again over the same transport. The
    /// session layer calls it at T1 doubling to T2 until the ACK arrives (RFC 3261 section 13.3.1.4). Does nothing in any
    /// other state.
    /// </summary>
    ValueTask ResendFinalResponseAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The transaction user: what the transaction layer delivers upward (RFC 3261 section 17). Methods run on the receive
/// path and must not block; implementations post the work to a dialog's serial executor or the bounded inbound queue.
/// </summary>
internal interface ISipTransactionUser
{
    /// <summary>Delivers a new request with its server transaction. Retransmissions are absorbed below and never delivered.</summary>
    void OnRequest(ISipServerTransaction transaction);

    /// <summary>
    /// Delivers an ACK for a 2xx. <paramref name="inviteTransaction"/> is the INVITE server transaction in Accepted it matched
    /// (RFC 6026 section 8.5), or null when that transaction has already ended. Returns false when no dialog takes it; the
    /// layer then drops and counts it.
    /// </summary>
    bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction);

    /// <summary>
    /// Delivers a response that matches no client transaction (a 2xx retransmitted or forked after Timer M; RFC 3261
    /// section 13.2.2.4). Returns false when no dialog takes it; the layer then drops and counts it.
    /// </summary>
    bool OnUnmatchedResponse(SipResponse response);

    /// <summary>
    /// Reports a server transaction failure: no ACK before Timer H (the transaction has ended; RFC 3261 section 17.2.1), or a
    /// final response that could not be sent (the transaction keeps its state; RFC 6026 section 8.8).
    /// </summary>
    void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure);
}
