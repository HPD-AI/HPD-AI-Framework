#nullable enable

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// Configures the transaction layer: timers, limits, the automatic 100 Trying, and the hooks the user agent layer
/// supplies (statistics, telemetry, stateless response rate limiting).
/// </summary>
internal sealed record SipTransactionLayerOptions
{
    /// <summary>Gets the timer base values; each transaction reads the layer's current value when it is created.</summary>
    public SipTimerOptions Timers { get; init; } = new();

    /// <summary>Gets the clock for every timer.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the parser limits applied to received messages.</summary>
    public SipParserLimits Parser { get; init; } = SipParserLimits.Default;

    /// <summary>Gets the most server transactions alive at once; new requests beyond it get 503 with Retry-After.</summary>
    public int MaxServerTransactions { get; init; } = 10_000;

    /// <summary>Gets the most client transactions alive at once; requests beyond it complete with a synthesized 503.</summary>
    public int MaxClientTransactions { get; init; } = 10_000;

    /// <summary>
    /// Gets the delay before an INVITE server transaction sends 100 Trying itself: zero sends it before the
    /// transaction user sees the request; a positive delay sends it only when the transaction user has sent nothing by then.
    /// </summary>
    public TimeSpan TryingDelay { get; init; } = TimeSpan.Zero;

    /// <summary>Gets the <c>Server</c> header value of responses the layer generates itself (100, 487, 482, 481, 500, 503), or null for none.</summary>
    public string? UserAgent { get; init; }

    /// <summary>Gets the most responses buffered for a client transaction's reader (provisionals and extra 2xx); the first final is never dropped.</summary>
    public int ResponseQueueCapacity { get; init; } = 64;

    /// <summary>Gets the telemetry emitters, or null.</summary>
    public SipTelemetryEmitters? Telemetry { get; init; }

    /// <summary>
    /// Gets a filter asked before each stateless response (400, 481, 482, 503, 513) with the source address and status
    /// code; false suppresses the response (per-source rate limiting). Null allows every response.
    /// </summary>
    public Func<IPEndPoint, int, bool>? StatelessResponseFilter { get; init; }

    /// <summary>Gets the factory of the layer's logger (category <c>HPD.Media.Sip.SipTransactionLayer</c>).</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>Throws when a value is out of range.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Timers);
        Timers.Validate();
        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(LoggerFactory);
        ArgumentNullException.ThrowIfNull(Parser);
        Parser.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxServerTransactions, 1, nameof(MaxServerTransactions));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxClientTransactions, 1, nameof(MaxClientTransactions));
        ArgumentOutOfRangeException.ThrowIfLessThan(TryingDelay, TimeSpan.Zero, nameof(TryingDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(ResponseQueueCapacity, 4, nameof(ResponseQueueCapacity));
        if (UserAgent is not null && UserAgent.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("The user agent must not contain CR or LF.", nameof(UserAgent));
        }
    }
}

/// <summary>
/// Counters of the transaction layer, updated with <see cref="Interlocked"/> and readable at any time; the user agent
/// layer folds them into the stack statistics.
/// </summary>
internal sealed class SipTransactionStatistics
{
    private readonly long[] timeouts = new long[(int)SipTransactionTimer.HandlerDeadline + 1];
    private readonly long[] parseFailuresByKind = new long[(int)SipParseErrorKind.TooManyElements + 1];

    /// <summary>Requests received and parsed (retransmissions absorbed before parsing are not counted here).</summary>
    public long RequestsReceived;

    /// <summary>Responses received and parsed.</summary>
    public long ResponsesReceived;

    /// <summary>Messages that did not parse or could not be framed (each also counted by kind).</summary>
    public long ParseFailures;

    /// <summary>Client transactions created.</summary>
    public long ClientTransactionsCreated;

    /// <summary>Server transactions created.</summary>
    public long ServerTransactionsCreated;

    /// <summary>Requests and responses re-sent by Timers A, E, G, by provisional refresh, and in answer to request retransmissions.</summary>
    public long RetransmissionsSent;

    /// <summary>Retransmitted requests and responses absorbed by a transaction.</summary>
    public long RetransmissionsAbsorbed;

    /// <summary>ACKs for non-2xx finals that confirmed an INVITE server transaction by key.</summary>
    public long AcksAbsorbed;

    /// <summary>ACKs for non-2xx finals with a new branch absorbed through the dialog index.</summary>
    public long AcksAbsorbedByDialogIndex;

    /// <summary>ACKs no transaction or dialog took.</summary>
    public long UnmatchedAcks;

    /// <summary>Responses no transaction or dialog took, or with a Via count other than one.</summary>
    public long UnmatchedResponses;

    /// <summary>Requests answered 482 as merged (RFC 3261 section 8.2.2.2).</summary>
    public long MergedRequests;

    /// <summary>CANCELs that matched an INVITE server transaction.</summary>
    public long CancelsMatched;

    /// <summary>CANCELs that matched nothing (481).</summary>
    public long CancelsUnmatched;

    /// <summary>Stateless responses sent.</summary>
    public long StatelessResponses;

    /// <summary>Stateless responses the rate-limit filter suppressed.</summary>
    public long StatelessResponsesSuppressed;

    /// <summary>Requests rejected because a transaction limit was reached.</summary>
    public long LimitRejections;

    /// <summary>Send failures and lost connections that affected a transaction.</summary>
    public long TransportErrors;

    /// <summary>Moves to the next resolved target (RFC 3263 section 4.3).</summary>
    public long Failovers;

    /// <summary>Responses dropped because a client transaction's reader fell behind.</summary>
    public long ResponsesDropped;

    /// <summary>Server transaction responses that could not be delivered after the retry.</summary>
    public long ResponseSendFailures;

    /// <summary>Received messages dropped because handling them threw (a guard at the receive boundary; normally 0).</summary>
    public long ReceiveFailures;

    /// <summary>Gets how many transactions ended by <paramref name="timer"/>.</summary>
    public long GetTimeouts(SipTransactionTimer timer) => Interlocked.Read(ref timeouts[(int)timer]);

    internal void CountTimeout(SipTransactionTimer timer) => Interlocked.Increment(ref timeouts[(int)timer]);

    /// <summary>Gets how many messages failed with <paramref name="kind"/>.</summary>
    public long GetParseFailures(SipParseErrorKind kind) =>
        (int)kind is >= 0 and <= (int)SipParseErrorKind.TooManyElements ? Interlocked.Read(ref parseFailuresByKind[(int)kind]) : 0;

    /// <summary>Counts a message that did not parse, in the total and by kind (allocation free).</summary>
    internal void CountParseFailure(SipParseErrorKind kind)
    {
        Interlocked.Increment(ref ParseFailures);
        if ((uint)kind < (uint)parseFailuresByKind.Length)
        {
            Interlocked.Increment(ref parseFailuresByKind[(int)kind]);
        }
    }

    /// <summary>The parse error kind a stream framing failure counts under.</summary>
    internal static SipParseErrorKind KindOf(SipFramingError error) => error switch
    {
        SipFramingError.HeadTooLarge or SipFramingError.BodyTooLarge => SipParseErrorKind.MessageTooLarge,
        SipFramingError.MultipleContentLength => SipParseErrorKind.DuplicateHeader,
        _ => SipParseErrorKind.InvalidContentLength
    };
}

/// <summary>
/// The transaction layer (RFC 3261 section 17, RFC 6026): matches received messages to client and server transactions,
/// runs the four state machines with their timers, absorbs retransmissions, answers what needs a stateless response,
/// routes responses (RFC 3261 section 18.2.2, RFC 3581), and fails over across resolved targets (RFC 3263 section 4.3).
/// </summary>
/// <remarks>
/// <para>
/// Threading: the transport calls <see cref="OnMessage"/> on its receive loops. Tables are guarded by one
/// short lock; each transaction has its own lock; no lock is held across an await or while calling the transaction user,
/// and the two kinds of lock never nest. Timers come from <see cref="SipTransactionLayerOptions.TimeProvider"/>.
/// </para>
/// <para>
/// Retransmissions that match a transaction in a state that only re-sends or absorbs are handled from the raw bytes
/// without parsing (<see cref="SipMessageParser.TryPeek"/>), allocation free.
/// </para>
/// </remarks>
internal sealed class SipTransactionLayer : ISipTransactionLayer, ISipTransportSink, IAsyncDisposable
{
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    private readonly object gate = new();
    private readonly Dictionary<string, SipServerTransaction> servers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SipClientAttempt> clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SipServerTransaction> merged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SipServerTransaction> dialogs = new(StringComparer.Ordinal);
    private readonly HashSet<SipClientTransaction> activeClients = [];
    private readonly Dictionary<string, SipServerTransaction>.AlternateLookup<ReadOnlySpan<char>> serverLookup;
    private readonly Dictionary<string, SipClientAttempt>.AlternateLookup<ReadOnlySpan<char>> clientLookup;
    private readonly HashSet<string> aliasedConnections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string CallId, string LocalTag), ByeWatch> byeWatches = new();
    private readonly CancellationTokenSource disposal = new();
    private readonly SipTransportProtocol[] protocols;
    private SipTimerOptions timers;
    private ISipTransactionUser? user;
    private int disposed;

    /// <summary>Creates the layer over a transport and a resolver; <see cref="Start"/> connects it to its transaction user.</summary>
    public SipTransactionLayer(ISipTransport transport, ISipResolver resolver, SipTransactionLayerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(resolver);
        options ??= new SipTransactionLayerOptions();
        options.Validate();
        Transport = transport;
        Resolver = resolver;
        Options = options;
        Time = options.TimeProvider;
        Logger = options.LoggerFactory.CreateLogger(SipLogCategories.Transactions);
        timers = options.Timers;
        serverLookup = servers.GetAlternateLookup<ReadOnlySpan<char>>();
        clientLookup = clients.GetAlternateLookup<ReadOnlySpan<char>>();
        protocols = transport.Listeners.Select(listener => listener.Protocol).Distinct().ToArray();
    }

    /// <summary>Gets the transport.</summary>
    public ISipTransport Transport { get; }

    /// <summary>Gets the resolver used for next hops.</summary>
    public ISipResolver Resolver { get; }

    /// <summary>Gets the options.</summary>
    public SipTransactionLayerOptions Options { get; }

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>Gets the logger of the layer and its transactions.</summary>
    public ILogger Logger { get; }

    /// <summary>Gets the counters.</summary>
    public SipTransactionStatistics Statistics { get; } = new();

    /// <summary>
    /// Gets or sets the timer values; each transaction reads the value current when it is created (the static capture of
    /// <c>ss/core/SIPTransactions/SIPTransactionEngine.cs:35-37</c> is the bug this avoids).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public SipTimerOptions Timers
    {
        get => Volatile.Read(ref timers);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate();
            Volatile.Write(ref timers, value);
        }
    }

    /// <summary>Gets the number of live server transactions.</summary>
    public int ServerTransactionCount
    {
        get
        {
            lock (gate)
            {
                return servers.Count;
            }
        }
    }

    /// <summary>Gets the number of live client transactions.</summary>
    public int ClientTransactionCount
    {
        get
        {
            lock (gate)
            {
                return activeClients.Count;
            }
        }
    }

    /// <summary>Gets a token cancelled when the layer is disposed.</summary>
    internal CancellationToken DisposalToken => disposal.Token;

    internal ISipTransactionUser User => user ?? throw new InvalidOperationException("The transaction layer has not started.");

    internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>Connects the transaction user and starts the transport's receive loops. Called once.</summary>
    /// <exception cref="InvalidOperationException">Already started.</exception>
    public void Start(ISipTransactionUser transactionUser)
    {
        ArgumentNullException.ThrowIfNull(transactionUser);
        if (Interlocked.CompareExchange(ref user, transactionUser, null) is not null)
        {
            throw new InvalidOperationException("The transaction layer has already started.");
        }

        Transport.Start(this);
    }

    /// <inheritdoc />
    public ISipClientTransaction SendRequest(SipRequest request, SipSendOptions? options)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IsReceived)
        {
            throw new ArgumentException("A received request cannot be sent; send a new request.", nameof(request));
        }

        if (request.Method == SipMethod.Ack)
        {
            throw new ArgumentException("ACK has no client transaction; use SendAckAsync for a 2xx ACK.", nameof(request));
        }

        if (request.CSeq.Method != request.Method)
        {
            throw new ArgumentException("The CSeq method must equal the request method.", nameof(request));
        }

        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PrepareRequest(request, options);
        var transaction = new SipClientTransaction(this, request, options, Timers);
        bool admitted;
        lock (gate)
        {
            admitted = activeClients.Count < Options.MaxClientTransactions;
            if (admitted)
            {
                activeClients.Add(transaction);
            }
        }

        Interlocked.Increment(ref Statistics.ClientTransactionsCreated);
        if (!admitted)
        {
            Interlocked.Increment(ref Statistics.LimitRejections);
            transaction.FailBeforeStart(SipClientTransactionFailure.LimitReached);
            return transaction;
        }

        transaction.Start();
        return transaction;
    }

    /// <inheritdoc />
    public async ValueTask SendAckAsync(SipRequest ack, SipSendOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ack);
        if (ack.Method != SipMethod.Ack)
        {
            throw new ArgumentException("The request is not an ACK.", nameof(ack));
        }

        ObjectDisposedException.ThrowIf(IsDisposed, this);
        PrepareRequest(ack, options);

        // A re-sent ACK keeps its branch, so the peer sees a retransmission of the same ACK (RFC 3261 section 13.2.2.4).
        string branch;
        lock (ack)
        {
            branch = ack.TopVia?.Branch is { } existing && SipTransactionKey.IsRfc3261Branch(existing) ? existing : NewBranch();
        }

        IReadOnlyList<(SipSendTarget Send, SipTarget Target)> targets;
        try
        {
            targets = await ResolveAsync(ack, options, cancellationToken).ConfigureAwait(false);
        }
        catch (SipResolutionException)
        {
            Interlocked.Increment(ref Statistics.TransportErrors);
            return;
        }

        var state = new AckState(ack, branch);
        foreach ((SipSendTarget send, SipTarget target) in targets)
        {
            try
            {
                await Transport.SendRequestAsync(send, state, EncodeAck, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (IsTransportError(exception))
            {
                Interlocked.Increment(ref Statistics.TransportErrors);
                Resolver.ReportFailure(target, null);
            }
        }
    }

    /// <inheritdoc />
    public IDisposable WatchBye(string callId, string localTag, Action onBye)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(localTag);
        ArgumentNullException.ThrowIfNull(onBye);
        var watch = new ByeWatch(this, (callId, localTag), onBye);
        byeWatches[watch.Key] = watch;
        return watch;
    }

    /// <inheritdoc />
    public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        if (IsDisposed || user is null)
        {
            return;
        }

        // No exception escapes into the transport's receive loop (design 3.3): a message whose handling throws is counted
        // and dropped, and the loop goes on with the next one.
        try
        {
            if (SipMessageParser.TryPeek(message, out SipMessagePeek peek))
            {
                bool absorbed = peek.IsRequest ? TryAbsorbRequest(message, in peek, in source) : TryAbsorbResponse(message, in peek);
                if (absorbed)
                {
                    return;
                }
            }

            ReceiveParsed(message, in source);
        }
        catch (Exception exception)
        {
            DropFailedReceive(exception);
        }
    }

    private void DropFailedReceive(Exception exception)
    {
        Interlocked.Increment(ref Statistics.ReceiveFailures);
        SipTransactionLog.ReceivedMessageDropped(Logger, exception);
    }

    /// <inheritdoc />
    public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
        try
        {
            AnswerFramingError(error, head, in source);
        }
        catch (Exception exception)
        {
            DropFailedReceive(exception);
        }
    }

    private void AnswerFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
        Statistics.CountParseFailure(SipTransactionStatistics.KindOf(error));
        int status = error is SipFramingError.HeadTooLarge or SipFramingError.BodyTooLarge ? 513 : 400;
        SipParseResult result = SipMessageParser.Parse(head.ToArray(), SipParseMode.Datagram, Options.Parser);
        SipResponse? response = null;
        if (result.Message is SipRequest request && request.Method != SipMethod.Ack)
        {
            response = SipResponse.Create(request, status);
            if (request.To.Tag is null)
            {
                response.Headers.Set(SipHeaderNames.To, request.Headers.Get(SipHeaderNames.To) + ";tag=" + NewTag());
            }
        }
        else if (result.Error is { CanRespond: true } parseError)
        {
            SipResponse parsed = parseError.CreateResponse();
            response = new SipResponse(status);
            foreach (SipHeader header in parsed.Headers)
            {
                response.Headers.Add(header.Name, header.Value);
            }
        }

        if (response is not null)
        {
            response.Headers.Add(SipHeaderNames.Warning, new SipWarning(399, Options.UserAgent ?? "-", error.ToString()).ToString());
            EmitRejected(SipRejectReason.Malformed, status);
            SendStateless(response, in source);
        }
    }

    /// <inheritdoc />
    public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
        ArgumentNullException.ThrowIfNull(connection);
        List<SipClientAttempt> affected = [];
        lock (gate)
        {
            aliasedConnections.Remove(connection.Id);
            foreach (SipClientAttempt attempt in clients.Values)
            {
                if (ReferenceEquals(attempt.Connection, connection))
                {
                    affected.Add(attempt);
                }
            }
        }

        foreach (SipClientAttempt attempt in affected)
        {
            attempt.Owner.OnTransportError(attempt);
        }
    }

    /// <summary>
    /// Ends every transaction: client transactions complete with a synthesized 503 (<see cref="SipClientTransactionFailure.Disposed"/>),
    /// server transactions end without further sends, and every timer is released.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        disposal.Cancel();
        SipClientTransaction[] clientTransactions;
        SipServerTransaction[] serverTransactions;
        SipClientAttempt[] attempts;
        lock (gate)
        {
            clientTransactions = [.. activeClients];
            serverTransactions = [.. servers.Values];
            attempts = [.. clients.Values];
        }

        foreach (SipClientTransaction transaction in clientTransactions)
        {
            transaction.OnDisposed();
        }

        foreach (SipClientAttempt attempt in attempts)
        {
            attempt.Owner.TerminateAttempt(attempt);
        }

        foreach (SipServerTransaction transaction in serverTransactions)
        {
            transaction.Terminate();
        }

        return ValueTask.CompletedTask;
    }

    // ---- tables ----

    internal void Register(SipClientAttempt attempt)
    {
        lock (gate)
        {
            clients[attempt.Key] = attempt;
        }
    }

    internal void Unregister(SipClientAttempt attempt)
    {
        lock (gate)
        {
            if (clients.TryGetValue(attempt.Key, out SipClientAttempt? current) && ReferenceEquals(current, attempt))
            {
                clients.Remove(attempt.Key);
            }
        }
    }

    /// <summary>Tracks a transaction the layer starts itself (a CANCEL), outside the client transaction limit.</summary>
    internal void Track(SipClientTransaction transaction)
    {
        lock (gate)
        {
            activeClients.Add(transaction);
        }

        Interlocked.Increment(ref Statistics.ClientTransactionsCreated);
    }

    internal void Unregister(SipClientTransaction transaction)
    {
        lock (gate)
        {
            activeClients.Remove(transaction);
        }
    }

    internal void Unregister(SipServerTransaction transaction)
    {
        lock (gate)
        {
            RemoveIfSame(servers, transaction.Key, transaction);
            if (transaction.MergeKey is { } mergeKey)
            {
                RemoveIfSame(merged, mergeKey, transaction);
            }

            if (transaction.DialogKey is { } dialogKey)
            {
                RemoveIfSame(dialogs, dialogKey, transaction);
            }
        }
    }

    internal void IndexDialog(SipServerTransaction transaction, string dialogKey)
    {
        lock (gate)
        {
            dialogs[dialogKey] = transaction;
        }
    }

    /// <summary>Gets whether every table is empty (tests: no transaction leaked).</summary>
    internal bool TablesEmpty
    {
        get
        {
            lock (gate)
            {
                return servers.Count == 0 && clients.Count == 0 && merged.Count == 0 && dialogs.Count == 0 && activeClients.Count == 0;
            }
        }
    }

    /// <summary>Gets the table sizes (tests).</summary>
    internal (int Servers, int Clients, int Merged, int Dialogs, int ActiveClients) TableSizes
    {
        get
        {
            lock (gate)
            {
                return (servers.Count, clients.Count, merged.Count, dialogs.Count, activeClients.Count);
            }
        }
    }

    // ---- receive: fast path ----

    private bool TryAbsorbRequest(ReadOnlySpan<byte> message, in SipMessagePeek peek, in SipTransportSource source)
    {
        if (!peek.TopViaBranch.IsPresent || !peek.TopViaHost.IsPresent || !peek.CSeqMethod.IsPresent)
        {
            return false;
        }

        ReadOnlySpan<byte> branch = peek.TopViaBranch.Slice(message);
        ReadOnlySpan<byte> method = peek.Method.Slice(message);
        if (!SipTransactionKey.IsRfc3261Branch(branch) || method.Length > 32 || !method.SequenceEqual(peek.CSeqMethod.Slice(message)))
        {
            return false;
        }

        bool isAck = method.SequenceEqual("ACK"u8);
        Span<char> methodChars = stackalloc char[32];
        scoped ReadOnlySpan<char> keyMethod;
        if (isAck)
        {
            keyMethod = "INVITE";
        }
        else
        {
            for (int i = 0; i < method.Length; i++)
            {
                methodChars[i] = (char)method[i];
            }

            keyMethod = methodChars[..method.Length];
        }

        Span<char> key = stackalloc char[SipTransactionKey.StackLength];
        int length = SipTransactionKey.Server(key, branch, peek.TopViaHost.Slice(message), peek.TopViaPort, keyMethod);
        if (length < 0)
        {
            return false;
        }

        SipServerTransaction? transaction;
        lock (gate)
        {
            serverLookup.TryGetValue(key[..length], out transaction);
        }

        return transaction is not null && transaction.TryAbsorb(isAck, peek.CSeqNumber, in source);
    }

    private bool TryAbsorbResponse(ReadOnlySpan<byte> message, in SipMessagePeek peek)
    {
        if (!peek.TopViaBranch.IsPresent || !peek.CSeqMethod.IsPresent)
        {
            return false;
        }

        ReadOnlySpan<byte> branch = peek.TopViaBranch.Slice(message);
        if (!SipTransactionKey.IsRfc3261Branch(branch))
        {
            return false;
        }

        Span<char> key = stackalloc char[SipTransactionKey.StackLength];
        int length = SipTransactionKey.Client(key, branch, peek.CSeqMethod.Slice(message));
        if (length < 0)
        {
            return false;
        }

        SipClientAttempt? attempt;
        lock (gate)
        {
            clientLookup.TryGetValue(key[..length], out attempt);
        }

        return attempt is not null && attempt.Owner.TryAbsorbResponse(attempt, peek.StatusCode, peek.CSeqNumber);
    }

    // ---- receive: parsed path ----

    private void ReceiveParsed(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        // The parsed message references its memory, and the transport's buffer is valid only during this call.
        byte[] copy = message.ToArray();
        var info = new SipTransportInfo(
            source.Protocol,
            source.LocalEndPoint,
            source.RemoteEndPoint,
            source.ConnectionId);
        SipParseResult result = SipMessageParser.Parse(copy, source.IsReliable ? SipParseMode.Stream : SipParseMode.Datagram, Options.Parser, info);
        if (result.Status != SipParseStatus.Success)
        {
            Statistics.CountParseFailure(result.Error?.Kind ?? SipParseErrorKind.MalformedStartLine);
            if (result.Error is { CanRespond: true } error)
            {
                EmitRejected(RejectReasonOf(error.Kind), error.StatusCode);
                SendStateless(error.CreateResponse(Options.UserAgent), in source);
            }
            else if (result.Error is { } dropped)
            {
                EmitRejected(RejectReasonOf(dropped.Kind), 0);
            }

            return;
        }

        if (result.Message is SipRequest request)
        {
            Interlocked.Increment(ref Statistics.RequestsReceived);
            ReceiveRequest(request, in source);
        }
        else if (result.Message is SipResponse response)
        {
            Interlocked.Increment(ref Statistics.ResponsesReceived);
            ReceiveResponse(response);
        }
    }

    private void ReceiveResponse(SipResponse response)
    {
        // A response with more than one Via is not ours to handle (RFC 3261 section 18.1.2; RFC 4475 3.3.10 bcast).
        if (response.Via.Count != 1 || !SipMessageKeys.TryRead(response, out SipMessageKeys keys))
        {
            DropUnmatchedResponse();
            return;
        }

        SipClientAttempt? attempt = null;
        if (keys.HasRfc3261Branch)
        {
            string key = keys.ClientKey();
            lock (gate)
            {
                clients.TryGetValue(key, out attempt);
            }
        }

        if (attempt is not null && attempt.Owner.OnResponse(attempt, response))
        {
            return;
        }

        bool taken;
        try
        {
            taken = User.OnUnmatchedResponse(response);
        }
        catch (Exception exception)
        {
            SipTransactionLog.UnmatchedResponseHandlerFailed(Logger, exception, response.StatusCode, response.CallId);
            taken = false;
        }

        if (!taken)
        {
            DropUnmatchedResponse();
        }
    }

    private void DropUnmatchedResponse()
    {
        Interlocked.Increment(ref Statistics.UnmatchedResponses);
        EmitRejected(SipRejectReason.UnmatchedResponse, 0);
    }

    private void ReceiveRequest(SipRequest request, in SipTransportSource source)
    {
        if (!SipMessageKeys.TryRead(request, out SipMessageKeys keys))
        {
            return;
        }

        SipVia topVia = request.TopVia!;

        // RFC 5923: a connection whose first request carries ;alias is reused for our requests to its sent-by.
        if (source.Connection is { } connection && topVia.Alias)
        {
            bool first;
            lock (gate)
            {
                first = aliasedConnections.Add(connection.Id);
            }

            if (first)
            {
                Transport.TryAddAlias(connection, topVia.Host, topVia.Port);
            }
        }

        SipMethod method = request.Method;
        string key = keys.ServerKey(method);
        SipServerTransaction? existing;
        lock (gate)
        {
            servers.TryGetValue(key, out existing);
        }

        if (method == SipMethod.Ack)
        {
            ReceiveAck(request, keys, existing);
            return;
        }

        if (existing is not null && existing.Method == method && !existing.IsTerminated)
        {
            if (existing.CSeqNumber != keys.CSeq.Number)
            {
                // Same branch, different CSeq: a broken retransmission (pj/sip_transaction.c:986-1016).
                RejectStateless(request, in source, 400, SipRejectReason.CSeqMismatch, "Retransmission with different CSeq");
                return;
            }

            if (!keys.HasRfc3261Branch && existing.Request.To.Tag != (keys.ToTag.Length == 0 ? null : keys.ToTag))
            {
                // RFC 2543 matching also compares the To tag (RFC 3261 section 17.2.3).
                RejectStateless(request, in source, 400, SipRejectReason.CSeqMismatch, "Request does not match the transaction");
                return;
            }

            existing.OnRetransmission();
            return;
        }

        if (method == SipMethod.Cancel)
        {
            ReceiveCancel(request, keys, key, in source);
            return;
        }

        string? mergeKey = null;
        if (keys.ToTag.Length == 0)
        {
            mergeKey = keys.MergeKey();
            SipServerTransaction? other;
            lock (gate)
            {
                merged.TryGetValue(mergeKey, out other);
            }

            if (other is not null && !other.IsTerminated)
            {
                // RFC 3261 section 8.2.2.2: same From tag, Call-ID, and CSeq as an ongoing transaction it does not match.
                Interlocked.Increment(ref Statistics.MergedRequests);
                RejectStateless(request, in source, 482, SipRejectReason.LoopDetected, null);
                return;
            }
        }

        if (method == SipMethod.Bye && !byeWatches.IsEmpty && keys.ToTag.Length > 0 &&
            byeWatches.TryGetValue((request.CallId, request.To.Tag!), out ByeWatch? watch))
        {
            watch.Fire();
        }

        CreateServerTransaction(request, in source, key, mergeKey, deliver: true);
    }

    /// <summary>A <see cref="WatchBye"/> registration.</summary>
    private sealed class ByeWatch(SipTransactionLayer layer, (string CallId, string LocalTag) key, Action onBye) : IDisposable
    {
        public (string CallId, string LocalTag) Key { get; } = key;

        public void Fire()
        {
            try
            {
                onBye();
            }
            catch (Exception exception)
            {
                SipTransactionLog.ByeWatcherFailed(layer.Logger, exception, Key.CallId);
            }
        }

        public void Dispose() => layer.byeWatches.TryRemove(new KeyValuePair<(string, string), ByeWatch>(Key, this));
    }

    private SipServerTransaction? CreateServerTransaction(SipRequest request, in SipTransportSource source, string key, string? mergeKey, bool deliver)
    {
        SipServerTransaction? existing = null;
        SipServerTransaction? created = null;
        bool overLimit = false;
        lock (gate)
        {
            if (servers.TryGetValue(key, out existing))
            {
                // Two copies raced through the slow path: the second is a retransmission.
            }
            else if (servers.Count >= Options.MaxServerTransactions || IsDisposed)
            {
                overLimit = true;
            }
            else
            {
                created = new SipServerTransaction(this, request, in source, key, mergeKey, Timers);
                servers.Add(key, created);
                if (mergeKey is not null)
                {
                    merged.TryAdd(mergeKey, created);
                }
            }
        }

        if (existing is not null)
        {
            existing.OnRetransmission();
            return null;
        }

        if (overLimit)
        {
            Interlocked.Increment(ref Statistics.LimitRejections);
            SipResponse busy = SipResponse.Create(request, 503);
            busy.Headers.Set(SipHeaderNames.RetryAfter, RandomNumberGenerator.GetInt32(5, 16).ToString(CultureInfo.InvariantCulture));
            RejectStateless(request, in source, busy, SipRejectReason.LimitReached);
            return null;
        }

        Interlocked.Increment(ref Statistics.ServerTransactionsCreated);
        created!.Start();
        if (deliver)
        {
            try
            {
                User.OnRequest(created);
            }
            catch (Exception exception)
            {
                SipTransactionLog.RequestUserFailed(Logger, exception, created.Request.Method, created.Request.CallId);
            }
        }

        return created;
    }

    private void ReceiveCancel(SipRequest cancel, SipMessageKeys keys, string cancelKey, in SipTransportSource source)
    {
        // The CANCEL matches the INVITE server transaction with the same key computed for INVITE
        // (RFC 3261 section 9.2; pjua/sip_inv.c:4521-4545; re/sip/strans.c:211-239).
        string inviteKey = keys.ServerKey(SipMethod.Invite);
        SipServerTransaction? invite;
        lock (gate)
        {
            servers.TryGetValue(inviteKey, out invite);
        }

        if (invite is null || invite.IsTerminated || invite.Method != SipMethod.Invite)
        {
            Interlocked.Increment(ref Statistics.CancelsUnmatched);
            RejectStateless(cancel, in source, 481, SipRejectReason.DoesNotExist, null);
            return;
        }

        Interlocked.Increment(ref Statistics.CancelsMatched);
        SipServerTransaction? transaction = CreateServerTransaction(cancel, in source, cancelKey, null, deliver: false);
        if (transaction is null)
        {
            return;
        }

        // 200 to the CANCEL first, then 487 to the INVITE when it has no final response, then the transaction user learns
        // through the INVITE's Cancelled token (sg/sip/transaction_server_tx_fsm.go:296-316).
        transaction.SendFromLayer(transaction.CreateResponse(200));
        invite.OnCancel(cancel);
    }

    private void ReceiveAck(SipRequest ack, SipMessageKeys keys, SipServerTransaction? byKey)
    {
        if (byKey is not null && byKey.Method == SipMethod.Invite && !byKey.IsTerminated && byKey.CSeqNumber == keys.CSeq.Number)
        {
            switch (byKey.OnAck(ack, byDialogIndex: false))
            {
                case SipServerTransaction.AckOutcome.Absorbed:
                    return;
                case SipServerTransaction.AckOutcome.ToUser:
                    DeliverAck(ack, byKey);
                    return;
            }
        }

        // An ACK with a new branch: every ACK for a 2xx, and some phones' ACK for a non-2xx (decision 18).
        SipServerTransaction? byDialog = null;
        if (keys.ToTag.Length > 0)
        {
            string dialogKey = keys.DialogKey();
            lock (gate)
            {
                dialogs.TryGetValue(dialogKey, out byDialog);
            }
        }

        if (byDialog is not null && !byDialog.IsTerminated)
        {
            switch (byDialog.OnAck(ack, byDialogIndex: true))
            {
                case SipServerTransaction.AckOutcome.Absorbed:
                    return;
                case SipServerTransaction.AckOutcome.ToUser:
                    DeliverAck(ack, byDialog);
                    return;
            }
        }

        DeliverAck(ack, null);
    }

    private void DeliverAck(SipRequest ack, SipServerTransaction? invite)
    {
        bool taken;
        try
        {
            taken = User.OnAck(ack, invite);
        }
        catch (Exception exception)
        {
            SipTransactionLog.AckUserFailed(Logger, exception, ack.CallId);
            taken = false;
        }

        if (!taken)
        {
            Interlocked.Increment(ref Statistics.UnmatchedAcks);
            EmitRejected(SipRejectReason.UnmatchedAck, 0);
        }
    }

    // ---- stateless responses ----

    private void RejectStateless(SipRequest request, in SipTransportSource source, int status, SipRejectReason reason, string? warning)
    {
        SipResponse response = SipResponse.Create(request, status);
        if (warning is not null)
        {
            response.Headers.Add(SipHeaderNames.Warning, new SipWarning(399, Options.UserAgent ?? "-", warning).ToString());
        }

        RejectStateless(request, in source, response, reason);
    }

    private void RejectStateless(SipRequest request, in SipTransportSource source, SipResponse response, SipRejectReason reason)
    {
        if (request.Method == SipMethod.Ack)
        {
            return;
        }

        if (request.To.Tag is null)
        {
            response.Headers.Set(SipHeaderNames.To, request.Headers.Get(SipHeaderNames.To) + ";tag=" + NewTag());
        }

        EmitRejected(reason, response.StatusCode);
        SendStateless(response, in source);
    }

    /// <summary>
    /// Sends a response without a transaction, routed like a transaction's response and filtered by
    /// <see cref="SipTransactionLayerOptions.StatelessResponseFilter"/>.
    /// </summary>
    internal void SendStateless(SipResponse response, in SipTransportSource source)
    {
        if (Options.StatelessResponseFilter is { } filter && !filter(source.RemoteEndPoint, response.StatusCode))
        {
            Interlocked.Increment(ref Statistics.StatelessResponsesSuppressed);
            return;
        }

        if (Options.UserAgent is { } agent && !response.Headers.Contains(SipHeaderNames.Server))
        {
            response.Headers.Add(SipHeaderNames.Server, agent);
        }

        SipResponseRoute route;
        if (response.Headers.TryGet(SipHeaderFields.Via, out IReadOnlyList<SipVia>? vias) && vias.Count > 0)
        {
            route = SipResponseRoute.Create(vias[0], in source);
            ReplaceTopVia(response.Headers, route.TopVia);
        }
        else if (response.Headers.Contains(SipHeaderNames.Via))
        {
            // A Via that does not parse (RFC 4475 section 3.1.2.1, badinv01): its values go back byte for byte, and the
            // response goes to the address and port the request came from, the only usable return path (as RFC 3581
            // section 4 does for rport; design 3.6).
            route = SipResponseRoute.BackToSource(in source);
        }
        else
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Encode(response);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        Interlocked.Increment(ref Statistics.StatelessResponses);
        _ = SendResponseBytesAsync(route, bytes, retry: false);
    }

    /// <summary>
    /// Sends response bytes along <paramref name="route"/>: back to the source (connection or datagram), or to the computed
    /// destination; on a reliable transport whose connection has closed, once more over a new connection to the source
    /// address and sent-by port (RFC 3261 section 18.2.2). Returns false when nothing was delivered.
    /// </summary>
    internal async Task<bool> SendResponseBytesAsync(SipResponseRoute route, byte[] bytes, bool retry)
    {
        SipSendTarget fallback;
        try
        {
            if (route.UseSource)
            {
                await Transport.SendToSourceAsync(route.Source, bytes, DisposalToken).ConfigureAwait(false);
            }
            else
            {
                await Transport.SendAsync(route.Target, bytes, DisposalToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception exception) when (IsTransportError(exception))
        {
            Interlocked.Increment(ref Statistics.TransportErrors);
            EmitTransportFailure(route.Source.Protocol, exception);
            if (!retry || route.Fallback is not { } alternate)
            {
                return false;
            }

            fallback = alternate;
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            await Transport.SendAsync(fallback, bytes, DisposalToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (IsTransportError(exception))
        {
            Interlocked.Increment(ref Statistics.TransportErrors);
            EmitTransportFailure(fallback.Protocol, exception);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Sends bytes to a fixed target (retransmissions, ACK for a non-2xx, CANCEL); errors go to <paramref name="onError"/>.</summary>
    internal void SendFixed(SipSendTarget target, byte[] bytes, Action<Exception>? onError)
    {
        ValueTask<SipSendRoute> send;
        try
        {
            send = Transport.SendAsync(target, bytes, DisposalToken);
        }
        catch (Exception exception) when (IsTransportError(exception) || exception is OperationCanceledException)
        {
            Interlocked.Increment(ref Statistics.TransportErrors);
            onError?.Invoke(exception);
            return;
        }

        if (send.IsCompletedSuccessfully)
        {
            return;
        }

        _ = ObserveAsync(send, target.Protocol, onError);
    }

    private async Task ObserveAsync(ValueTask<SipSendRoute> send, SipTransportProtocol protocol, Action<Exception>? onError)
    {
        try
        {
            await send.ConfigureAwait(false);
        }
        catch (Exception exception) when (IsTransportError(exception) || exception is OperationCanceledException)
        {
            if (exception is not OperationCanceledException)
            {
                Interlocked.Increment(ref Statistics.TransportErrors);
                EmitTransportFailure(protocol, exception);
            }

            onError?.Invoke(exception);
        }
    }

    // ---- next hop ----

    /// <summary>
    /// Resolves the next hop of <paramref name="request"/>: <see cref="SipSendOptions.Target"/>, else an open connection named
    /// by <see cref="SipSendOptions.ConnectionId"/>, else <see cref="SipSendOptions.NextHop"/>, else the first Route when it is
    /// a loose router, else the Request-URI (RFC 3261 sections 8.1.2 and 12.2.1.1). A sips Request-URI asks the resolver for
    /// TLS whatever the next hop's scheme.
    /// </summary>
    internal async ValueTask<IReadOnlyList<(SipSendTarget Send, SipTarget Target)>> ResolveAsync(SipRequest request, SipSendOptions? options, CancellationToken cancellationToken)
    {
        string? connectionId = options?.ConnectionId;
        SipUri nextHop = options?.NextHop ?? NextHop(request);
        bool transportExplicit = nextHop.Transport is not null;
        if (options?.Target is { } fixedTarget)
        {
            return [(ToSendTarget(fixedTarget, transportExplicit, connectionId), fixedTarget)];
        }

        if (connectionId is not null && Transport.TryGetConnection(connectionId, out SipStreamConnection? connection) && connection.IsOpen)
        {
            var target = new SipTarget(connection.Protocol, connection.RemoteEndPoint, connection.TlsHost, nextHop.Host);
            return [(ToSendTarget(target, transportExplicit, connectionId), target)];
        }

        IReadOnlyList<SipTransportProtocol> available = options?.Transport is { } only ? [only] : protocols;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, DisposalToken);
        // A sips Request-URI requires TLS on every hop we control, even toward a sip next hop (RFC 3261 sections 8.1.2, 26.2).
        bool secure = request.RequestUri.IsSecure || nextHop.IsSecure;
        IReadOnlyList<SipTarget> targets = await Resolver.ResolveAsync(nextHop, new SipResolveRequest(available, secure), linked.Token).ConfigureAwait(false);
        var result = new List<(SipSendTarget, SipTarget)>(targets.Count);
        foreach (SipTarget target in targets)
        {
            result.Add((ToSendTarget(target, transportExplicit, null), target));
        }

        if (result.Count == 0)
        {
            throw new SipResolutionException(SipResolutionFailure.NotFound, nextHop.Host, "The next hop resolved to no target.");
        }

        return result;
    }

    internal static SipUri NextHop(SipRequest request)
    {
        IReadOnlyList<SipNameAddress> route = request.Route;
        if (route.Count > 0 && route[0].Uri.LooseRouting)
        {
            return route[0].Uri;
        }

        return request.RequestUri;
    }

    private static SipSendTarget ToSendTarget(SipTarget target, bool transportExplicit, string? connectionId) =>
        new(target.Protocol, target.EndPoint)
        {
            Host = target.TlsHost ?? target.Domain,
            TransportExplicit = transportExplicit,
            ConnectionId = connectionId
        };

    /// <summary>Gets the target that sends again on the route a message went out on (same transport, destination, connection, socket).</summary>
    internal static SipSendTarget TargetOf(in SipSendRoute route) =>
        new(route.Protocol, route.RemoteEndPoint)
        {
            Listener = route.Listener,
            ConnectionId = route.Connection?.Id,
            TransportExplicit = true
        };

    private static void PrepareRequest(SipRequest request, SipSendOptions? options)
    {
        lock (request)
        {
            if (options?.Route is { Count: > 0 } preloaded && !request.Headers.Contains(SipHeaderNames.Route))
            {
                foreach (SipUri uri in preloaded)
                {
                    request.Headers.Add(SipHeaderNames.Route, "<" + uri + ">");
                }
            }

            if (!request.Headers.Contains(SipHeaderNames.MaxForwards))
            {
                request.Headers.Add(SipHeaderNames.MaxForwards, "70");
            }
        }
    }

    private sealed class AckState(SipRequest ack, string branch)
    {
        public SipRequest Ack { get; } = ack;

        public string Branch { get; } = branch;
    }

    private static void EncodeAck(in SipSendRoute route, AckState state, IBufferWriter<byte> destination)
    {
        lock (state.Ack)
        {
            SetTopVia(state.Ack, BuildVia(in route, state.Branch));
            SipMessageWriter.Write(state.Ack, destination);
        }
    }

    // ---- helpers shared by the transactions ----

    /// <summary>Builds our top Via for a route: transport, sent-by, a new branch, <c>;rport</c> always (RFC 3581), and <c>;alias</c> when the route says so (RFC 5923).</summary>
    internal static string BuildVia(in SipSendRoute route, string branch)
    {
        string host = route.SentByHost.Contains(':', StringComparison.Ordinal) ? "[" + route.SentByHost + "]" : route.SentByHost;
        string via = "SIP/2.0/" + route.ViaTransport + " " + host + ":" + route.SentByPort.ToString(CultureInfo.InvariantCulture) + ";branch=" + branch + ";rport";
        return route.AdvertiseAlias ? via + ";alias" : via;
    }

    /// <summary>Sets the top Via of a request we send: replaces the first Via line when it is ours, else inserts one.</summary>
    internal static void SetTopVia(SipRequest request, string via)
    {
        SipHeaders headers = request.Headers;
        int index = headers.IndexOf(SipHeaderId.Via, SipHeaderNames.Via, 0);
        if (index >= 0)
        {
            headers.RemoveAt(index);
            headers.Insert(index, SipHeaderNames.Via, via);
            return;
        }

        headers.Insert(0, SipHeaderNames.Via, via);
    }

    /// <summary>Replaces the first Via value of a response (the first element of the first Via line).</summary>
    internal static void ReplaceTopVia(SipHeaders headers, string topVia)
    {
        int index = headers.IndexOf(SipHeaderId.Via, SipHeaderNames.Via, 0);
        if (index < 0)
        {
            headers.Insert(0, SipHeaderNames.Via, topVia);
            return;
        }

        string line = headers.GetValue(index);
        int comma = SipTextScanner.IndexOfTopLevelComma(line);
        string value = comma < 0 ? topVia : topVia + ", " + line[(comma + 1)..].TrimStart();
        headers.RemoveAt(index);
        headers.Insert(index, SipHeaderNames.Via, value);
    }

    /// <summary>Writes a message into a new array.</summary>
    internal static byte[] Encode(SipMessage message)
    {
        using var writer = new SipPooledBufferWriter();
        SipMessageWriter.Write(message, writer);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>Creates a branch: the magic cookie and 128 random bits in base32.</summary>
    internal static string NewBranch()
    {
        return string.Create(SipVia.MagicCookie.Length + 26, 0, (chars, _) =>
        {
            SipVia.MagicCookie.AsSpan().CopyTo(chars);
            Span<byte> bits = stackalloc byte[16];
            RandomNumberGenerator.Fill(bits);
            int position = SipVia.MagicCookie.Length;
            int buffer = 0;
            int count = 0;
            foreach (byte b in bits)
            {
                buffer = (buffer << 8) | b;
                count += 8;
                while (count >= 5)
                {
                    count -= 5;
                    chars[position++] = Base32Alphabet[(buffer >> count) & 31];
                }
            }

            if (count > 0)
            {
                chars[position++] = Base32Alphabet[(buffer << (5 - count)) & 31];
            }
        });
    }

    /// <summary>Creates a To tag: 64 random bits in hex.</summary>
    internal static string NewTag() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>Gets whether an exception is a transport failure (the request did not leave, or a connection was lost).</summary>
    internal static bool IsTransportError(Exception exception) =>
        exception is SipTransportException or IOException or System.Net.Sockets.SocketException or ObjectDisposedException;

    internal void EmitTimeout(SipMethod method, SipTransactionTimer timer, int retransmissions, string callId)
    {
        Statistics.CountTimeout(timer);
        SipTransactionLog.TransactionTimedOut(Logger, method, timer, retransmissions, callId);
        if (Options.Telemetry is { } telemetry)
        {
            _ = telemetry.TransactionTimeout.Emit(new SipTransactionTimeoutSample { Method = TelemetryMethod(method), Timer = timer, Retransmissions = retransmissions });
        }
    }

    internal void EmitRetransmissions(SipMethod method, int count)
    {
        if (count > 0 && Options.Telemetry is { } telemetry)
        {
            _ = telemetry.Retransmission.Emit(new SipRetransmissionSample { Method = TelemetryMethod(method), Count = count });
        }
    }

    internal void EmitRejected(SipRejectReason reason, int status)
    {
        if (Options.Telemetry is { } telemetry)
        {
            _ = telemetry.MessageRejected.Emit(new SipMessageRejectedSample { Reason = reason, StatusCode = status });
        }
    }

    internal void EmitTransportFailure(SipTransportProtocol protocol, Exception exception)
    {
        if (Options.Telemetry is { } telemetry)
        {
            SipTransportError error = exception is SipTransportException transportException ? transportException.Error : SipTransportError.SendFailed;
            _ = telemetry.TransportFailure.Emit(new SipTransportFailureSample { Protocol = SipTransportNames.ToTelemetry(protocol), Error = error });
        }
    }

    /// <summary>Maps a method to its telemetry value.</summary>
    internal static SipTelemetryMethod TelemetryMethod(SipMethod method) => method.Name switch
    {
        "INVITE" => SipTelemetryMethod.Invite,
        "ACK" => SipTelemetryMethod.Ack,
        "BYE" => SipTelemetryMethod.Bye,
        "CANCEL" => SipTelemetryMethod.Cancel,
        "OPTIONS" => SipTelemetryMethod.Options,
        "REGISTER" => SipTelemetryMethod.Register,
        "PRACK" => SipTelemetryMethod.Prack,
        "UPDATE" => SipTelemetryMethod.Update,
        "INFO" => SipTelemetryMethod.Info,
        "REFER" => SipTelemetryMethod.Refer,
        "NOTIFY" => SipTelemetryMethod.Notify,
        "SUBSCRIBE" => SipTelemetryMethod.Subscribe,
        "MESSAGE" => SipTelemetryMethod.Message,
        "PUBLISH" => SipTelemetryMethod.Publish,
        _ => SipTelemetryMethod.Other
    };

    private static SipRejectReason RejectReasonOf(SipParseErrorKind kind) => kind switch
    {
        SipParseErrorKind.MissingHeader => SipRejectReason.MissingMandatoryHeader,
        SipParseErrorKind.CSeqMethodMismatch => SipRejectReason.CSeqMismatch,
        SipParseErrorKind.InvalidBranch => SipRejectReason.InvalidBranch,
        SipParseErrorKind.UnsupportedVersion => SipRejectReason.UnsupportedVersion,
        SipParseErrorKind.MessageTooLarge => SipRejectReason.MessageTooLarge,
        _ => SipRejectReason.Malformed
    };

    private static void RemoveIfSame(Dictionary<string, SipServerTransaction> table, string key, SipServerTransaction transaction)
    {
        if (table.TryGetValue(key, out SipServerTransaction? current) && ReferenceEquals(current, transaction))
        {
            table.Remove(key);
        }
    }
}

/// <summary>
/// Where the responses of a server transaction go (RFC 3261 section 18.2.2, RFC 3581 section 4), and the top
/// Via they carry with <c>received</c> and <c>rport</c> filled in (RFC 3261 section 18.2.1).
/// </summary>
/// <remarks>
/// Reliable: the connection the request came on, else (closed) a new connection to the source address and the sent-by port
/// (the source address is the <c>received</c> value whenever it differs from sent-by). Unreliable: <c>maddr</c> with the
/// sent-by port when it is an address; else with <c>rport</c> the source address and port; else the source address and the
/// sent-by port; always from the socket the request arrived on (<c>pj/sip_util.c:1776-1879</c>; <c>re/sip/reply.c:236-268</c>;
/// <c>sg/sip/transport_layer.go:504-517</c>).
/// </remarks>
internal readonly struct SipResponseRoute
{
    private SipResponseRoute(SipTransportSource source, bool useSource, SipSendTarget target, SipSendTarget? fallback, string topVia)
    {
        Source = source;
        UseSource = useSource;
        Target = target;
        Fallback = fallback;
        TopVia = topVia;
    }

    /// <summary>Gets where the request came from.</summary>
    public SipTransportSource Source { get; }

    /// <summary>Gets whether responses go back to <see cref="Source"/> (its connection, or its address and port from its socket).</summary>
    public bool UseSource { get; }

    /// <summary>Gets the destination when <see cref="UseSource"/> is false.</summary>
    public SipSendTarget Target { get; }

    /// <summary>Gets the reliable fallback: a new connection to the source address and sent-by port, or null.</summary>
    public SipSendTarget? Fallback { get; }

    /// <summary>Gets the top Via value responses carry.</summary>
    public string TopVia { get; }

    /// <summary>
    /// The route of a response to a request whose Via does not parse: back to the source (its connection, or its address
    /// and port from the socket it arrived on), with the Via values left as received.
    /// </summary>
    public static SipResponseRoute BackToSource(in SipTransportSource source) => new(source, true, default, null, string.Empty);

    /// <summary>Computes the route for a request's top Via and source.</summary>
    public static SipResponseRoute Create(SipVia via, in SipTransportSource source)
    {
        IPAddress address = SipLocalAddresses.Normalize(source.RemoteEndPoint.Address);
        bool hostIsSource = IPAddress.TryParse(via.Host, out IPAddress? hostAddress) && SipLocalAddresses.Normalize(hostAddress).Equals(address);
        SipVia top = via;
        if (!hostIsSource || via.HasRport)
        {
            top = top.WithParameter("received", address.ToString());
        }

        if (via.HasRport)
        {
            top = top.WithParameter("rport", source.RemoteEndPoint.Port.ToString(CultureInfo.InvariantCulture));
        }

        string topVia = top.ToString();
        if (source.IsReliable)
        {
            var fallback = new SipSendTarget(source.Protocol, new IPEndPoint(address, via.Port ?? SipTransportNames.DefaultPort(source.Protocol)))
            {
                Host = via.HostKind == SipHostKind.Domain ? via.Host : null,
                TransportExplicit = true
            };
            return new SipResponseRoute(source, true, default, fallback, topVia);
        }

        if (via.Maddr is { } maddr && IPAddress.TryParse(maddr.Trim('[', ']'), out IPAddress? maddrAddress) &&
            !SipLocalAddresses.IsMulticastOrBroadcast(maddrAddress) && !SipLocalAddresses.IsUnspecified(maddrAddress))
        {
            var target = new SipSendTarget(SipTransportProtocol.Udp, new IPEndPoint(maddrAddress, via.Port ?? 5060))
            {
                Listener = source.Listener,
                TransportExplicit = true
            };
            return new SipResponseRoute(source, false, target, null, topVia);
        }

        int port = via.HasRport ? source.RemoteEndPoint.Port : via.Port ?? 5060;
        if (port == source.RemoteEndPoint.Port)
        {
            return new SipResponseRoute(source, true, default, null, topVia);
        }

        var destination = new SipSendTarget(SipTransportProtocol.Udp, new IPEndPoint(source.RemoteEndPoint.Address, port))
        {
            Listener = source.Listener,
            TransportExplicit = true
        };
        return new SipResponseRoute(source, false, destination, null, topVia);
    }
}

/// <summary>
/// One reusable timer of a transaction: an <see cref="ITimer"/> from the layer's clock re-armed with
/// <see cref="ITimer.Change"/>. A fire that arrives after the timer was stopped or re-armed is recognized and ignored.
/// </summary>
internal sealed class SipTimerSlot
{
    private readonly TimeProvider time;
    private readonly ISipTimerOwner owner;
    private ITimer? timer;
    private long armedAt;
    private TimeSpan duration;
    private int kind = -1;

    public SipTimerSlot(TimeProvider time, ISipTimerOwner owner)
    {
        this.time = time;
        this.owner = owner;
    }

    /// <summary>Gets what the slot is armed for, or -1. Read under the owner's lock.</summary>
    public int Kind => kind;

    /// <summary>Gets the current interval (retransmission timers double it). Read under the owner's lock.</summary>
    public TimeSpan Duration => duration;

    /// <summary>Arms the slot (under the owner's lock); zero fires as soon as the clock runs callbacks.</summary>
    public void Arm(int timerKind, TimeSpan due)
    {
        kind = timerKind;
        armedAt = time.GetTimestamp();
        duration = due;
        timer ??= time.CreateTimer(static state => ((SipTimerSlot)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Arms the next retransmission of a doubling or capped series from inside the callback of the one that just fired (under the
    /// owner's lock). The interval counts from when the fired timer was due, not from when the clock ran it: a clock that wakes timers
    /// late (coalescing, a busy pool) would otherwise add its lateness to every interval, and the series would drift past RFC 3261
    /// figures 5 and 6 (Timer A's seventh send at 63 T1 against Timer B at 64 T1). A wake more than one interval late fires the next
    /// retransmission at once, once, and the series counts on from there: it never fires several back to back.
    /// </summary>
    public void ArmNext(int timerKind, TimeSpan due)
    {
        long interval = ToTimestamp(due);
        long previousDeadline = armedAt + ToTimestamp(duration);
        long now = time.GetTimestamp();
        kind = timerKind;
        armedAt = Math.Max(previousDeadline, now - interval);
        duration = due;
        timer ??= time.CreateTimer(static state => ((SipTimerSlot)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(TimeSpan.FromTicks(Math.Max(0, due.Ticks - time.GetElapsedTime(armedAt, now).Ticks)), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Stops the slot (under the owner's lock).</summary>
    public void Stop()
    {
        if (kind >= 0)
        {
            kind = -1;
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Releases the timer (under the owner's lock).</summary>
    public void Dispose()
    {
        kind = -1;
        timer?.Dispose();
        timer = null;
    }

    private long ToTimestamp(TimeSpan span) => (long)(span.Ticks * ((double)time.TimestampFrequency / TimeSpan.TicksPerSecond));

    private void OnTimer()
    {
        Action? after;
        lock (owner.Gate)
        {
            if (kind < 0)
            {
                return;
            }

            TimeSpan elapsed = time.GetElapsedTime(armedAt);
            if (elapsed < duration)
            {
                timer?.Change(duration - elapsed, Timeout.InfiniteTimeSpan);
                return;
            }

            int fired = kind;
            kind = -1;
            after = owner.OnTimerLocked(this, fired);
        }

        after?.Invoke();
    }
}

/// <summary>A transaction that owns <see cref="SipTimerSlot"/>s.</summary>
internal interface ISipTimerOwner
{
    /// <summary>Gets the transaction's lock.</summary>
    object Gate { get; }

    /// <summary>Handles a fired timer under <see cref="Gate"/>; returns the work to run after the lock is released (sends, deliveries), or null.</summary>
    Action? OnTimerLocked(SipTimerSlot slot, int kind);
}
