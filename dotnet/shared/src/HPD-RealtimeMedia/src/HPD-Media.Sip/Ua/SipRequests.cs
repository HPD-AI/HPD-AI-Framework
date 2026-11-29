#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// The handler of out-of-dialog requests of one method, mapped with <see cref="SipStack.MapRequest"/>. It answers through
/// <paramref name="request"/>; the token fires on stack disposal. A handler that throws before answering gets a 500 sent
/// for it; one that does not answer within the non-INVITE handler deadline (30 s) gets a 500 from the transaction layer.
/// </summary>
/// <param name="request">The request with its server transaction.</param>
/// <param name="cancellationToken">Cancelled when the stack is disposed.</param>
public delegate ValueTask SipRequestHandler(SipIncomingRequest request, CancellationToken cancellationToken);

/// <summary>
/// An out-of-dialog request delivered to a <see cref="SipRequestHandler"/>, with its server transaction (RFC 3261 section
/// 17.2): retransmissions are absorbed below, so the handler answers once.
/// </summary>
public sealed class SipIncomingRequest
{
    private readonly ISipServerTransaction transaction;
    private readonly SipStack stack;

    internal SipIncomingRequest(ISipServerTransaction transaction, SipStack stack, string? authenticatedUserName)
    {
        this.transaction = transaction;
        this.stack = stack;
        AuthenticatedUserName = authenticatedUserName;
    }

    /// <summary>Gets the request.</summary>
    public SipRequest Request => transaction.Request;

    /// <summary>Gets where the request came from.</summary>
    public SipTransportInfo Source => transaction.Source;

    /// <summary>Gets the server transaction state.</summary>
    public SipServerTransactionState State => transaction.State;

    /// <summary>Gets the last response sent, or null.</summary>
    public SipResponse? LastResponse => transaction.LastResponse;

    /// <summary>
    /// Gets the user name whose digest credentials the stack verified (<see cref="SipStackOptions.InboundAuthentication"/>),
    /// or null when the request was not authenticated.
    /// </summary>
    public string? AuthenticatedUserName { get; }

    internal ISipServerTransaction Transaction => transaction;

    /// <summary>
    /// Creates a response (RFC 3261 section 8.2.6): Via, From, To (with a To tag above 100), Call-ID, and CSeq copied, and
    /// <c>Server</c> set to the stack's user agent.
    /// </summary>
    public SipResponse CreateResponse(int statusCode, string? reasonPhrase = null)
    {
        SipResponse response = transaction.CreateResponse(statusCode, reasonPhrase);
        stack.Decorate(response, transaction.Request);
        return response;
    }

    /// <summary>
    /// Sends a response. A 2xx to OPTIONS and a 405 get the stack's <c>Allow</c> when they carry none, and
    /// every response gets <c>Server</c> when missing.
    /// </summary>
    /// <exception cref="InvalidOperationException">A final response was already sent.</exception>
    public ValueTask SendResponseAsync(SipResponse response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        stack.Decorate(response, transaction.Request);
        return transaction.SendResponseAsync(response, cancellationToken);
    }

    /// <summary>Creates and sends a response with <paramref name="statusCode"/>.</summary>
    public ValueTask RespondAsync(int statusCode, string? reasonPhrase = null, CancellationToken cancellationToken = default) =>
        SendResponseAsync(CreateResponse(statusCode, reasonPhrase), cancellationToken);
}

/// <summary>
/// A request sent with <see cref="SipStack.SendRequest"/>: its client transaction (RFC 3261 section 17.1), observable
/// response by response. No credentials are added; <see cref="SipStack.SendRequestAsync"/> answers challenges.
/// </summary>
public sealed class SipOutgoingRequest
{
    private readonly ISipClientTransaction transaction;

    internal SipOutgoingRequest(ISipClientTransaction transaction)
    {
        this.transaction = transaction;
    }

    /// <summary>Gets the request as sent, with the top Via the transaction layer added.</summary>
    public SipRequest Request => transaction.Request;

    /// <summary>Gets the client transaction state.</summary>
    public SipClientTransactionState State => transaction.State;

    /// <summary>Gets why the transaction ended without a peer's final response, or <see cref="SipClientTransactionFailure.None"/>.</summary>
    public SipClientTransactionFailure Failure => transaction.Failure;

    /// <summary>Gets the transport the request was last sent on, or null before the first send.</summary>
    public SipTransportInfo? Transport => transaction.Transport;

    /// <summary>
    /// Gets the final response: the peer's, or a synthesized 408 (timeout) or 503 (transport failure, every target failed,
    /// limit reached, stack disposed).
    /// </summary>
    public Task<SipResponse> FinalResponse => transaction.FinalResponse;

    internal ISipClientTransaction Transaction => transaction;

    /// <summary>Reads the responses in arrival order: provisionals, then the final (for INVITE, then forked 2xx until Timer M). Single reader.</summary>
    public IAsyncEnumerable<SipResponse> ReadResponsesAsync(CancellationToken cancellationToken = default) =>
        transaction.ReadResponsesAsync(cancellationToken);

    /// <summary>INVITE only: cancels the request (RFC 3261 section 9.1); the CANCEL waits for a provisional response.</summary>
    public ValueTask CancelAsync(SipReason? reason = null) => transaction.CancelAsync(reason);
}
