#nullable enable

using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// Counters of a <see cref="SipStack"/>, updated with <see cref="Interlocked"/> and readable at any
/// time from any thread. Counts are totals since the stack started; gauges (open connections, live transactions, dialogs,
/// registrations by state) are current values.
/// </summary>
public sealed class SipStackStatistics
{
    private const int MethodCount = (int)SipTelemetryMethod.Publish + 1;
    private const int TimerCount = (int)SipTransactionTimer.HandlerDeadline + 1;

    private readonly long[] requestsReceived = new long[MethodCount];
    private readonly long[] requestsSent = new long[MethodCount];
    private readonly long[] responsesReceived = new long[7];
    private readonly long[] responsesSent = new long[7];
    private readonly long[] statelessResponses = new long[700];
    private readonly long[] coreResponses = new long[700];
    private readonly long[] verifications = new long[(int)SipDigestVerificationStatus.AlgorithmNotAllowed + 1];
    private readonly long[] registrationStates = new long[(int)SipRegistrationState.Unregistered + 1];
    private readonly long[] sessionsEnded = new long[(int)SipSessionEndCause.Disposed + 1];
    private long authChallengesReceived;
    private long authChallengesAnswered;
    private long authFailures;
    private long rateLimited;
    private long floodDropped;
    private long inboundQueueRejections;
    private long strayResponsesAcknowledged;
    private long sessionsCreated;
    private long registrationRefreshes;
    private long registrationFailures;
    private long keepAliveFailures;
    private long optionsPings;
    private long optionsPingFailures;
    private long handlerFailures;

    internal SipStackStatistics()
    {
    }

    internal SipTransactionStatistics? Transactions { get; set; }

    internal Func<int>? ServerTransactionCount { get; set; }

    internal Func<int>? ClientTransactionCount { get; set; }

    internal SipTransportCounters? Transport { get; set; }

    internal Func<int>? OpenConnectionCount { get; set; }

    internal SipDnsResolver? DnsResolver { get; set; }

    internal Func<int>? DialogCount { get; set; }

    internal Func<int>? ActiveSessionCount { get; set; }

    // ---- messages ----

    /// <summary>Gets the requests received with <paramref name="method"/> (retransmissions included); extension methods count under any unknown method.</summary>
    public long GetRequestsReceived(SipMethod method) => Interlocked.Read(ref requestsReceived[(int)SipTransactionLayer.TelemetryMethod(method)]);

    /// <summary>Gets the requests sent with <paramref name="method"/> (retransmissions included).</summary>
    public long GetRequestsSent(SipMethod method) => Interlocked.Read(ref requestsSent[(int)SipTransactionLayer.TelemetryMethod(method)]);

    /// <summary>Gets the responses received of a status class (1 for 1xx through 6 for 6xx).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusClass"/> is not 1 to 6.</exception>
    public long GetResponsesReceived(int statusClass) => Interlocked.Read(ref responsesReceived[CheckClass(statusClass)]);

    /// <summary>Gets the responses sent of a status class (1 for 1xx through 6 for 6xx), retransmissions included.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statusClass"/> is not 1 to 6.</exception>
    public long GetResponsesSent(int statusClass) => Interlocked.Read(ref responsesSent[CheckClass(statusClass)]);

    /// <summary>
    /// Gets the messages that did not parse or could not be framed (each answered 400/413/416/505/513 when it addressed a
    /// response, else dropped); the sum of <see cref="GetParseFailures"/> over every kind.
    /// </summary>
    public long ParseFailures => Transactions is { } stats ? Interlocked.Read(ref stats.ParseFailures) : 0;

    /// <summary>
    /// Gets the messages that failed with <paramref name="kind"/>. A stream framing failure counts as
    /// <see cref="SipParseErrorKind.MessageTooLarge"/> (oversized head or body), <see cref="SipParseErrorKind.DuplicateHeader"/>
    /// (conflicting Content-Length values), or <see cref="SipParseErrorKind.InvalidContentLength"/> (missing or invalid).
    /// </summary>
    public long GetParseFailures(SipParseErrorKind kind) => Transactions?.GetParseFailures(kind) ?? 0;

    /// <summary>
    /// Gets the received messages dropped because handling them failed unexpectedly. The receive path never lets an
    /// exception reach the transport; a non-zero value points at a stack bug worth reporting.
    /// </summary>
    public long ReceiveFailures => Transactions is { } stats ? Interlocked.Read(ref stats.ReceiveFailures) : 0;

    /// <summary>Gets the stream messages that could not be framed.</summary>
    public long FramingErrors => Transport?.FramingErrorsCount ?? 0;

    /// <summary>Gets the stateless responses sent with <paramref name="statusCode"/> (400, 481, 482, 503, 513).</summary>
    public long GetStatelessResponses(int statusCode) => Interlocked.Read(ref statelessResponses[CheckStatus(statusCode)]);

    /// <summary>Gets the stateless responses suppressed by the per-source error rate limit.</summary>
    public long StatelessResponsesSuppressed => Transactions is { } stats ? Interlocked.Read(ref stats.StatelessResponsesSuppressed) : 0;

    /// <summary>
    /// Gets the responses the core responder sent with <paramref name="statusCode"/> for requests no handler took (200 to OPTIONS, 404, 405, 406, 415, 416, 420, 480, 481, 500, 501, 503).
    /// </summary>
    public long GetCoreResponses(int statusCode) => Interlocked.Read(ref coreResponses[CheckStatus(statusCode)]);

    // ---- transactions ----

    /// <summary>Gets the requests and responses re-sent by the transaction timers and in answer to retransmissions.</summary>
    public long RetransmissionsSent => Transactions is { } stats ? Interlocked.Read(ref stats.RetransmissionsSent) : 0;

    /// <summary>Gets the retransmitted requests and responses a transaction absorbed.</summary>
    public long RetransmissionsAbsorbed => Transactions is { } stats ? Interlocked.Read(ref stats.RetransmissionsAbsorbed) : 0;

    /// <summary>Gets the transactions that ended by <paramref name="timer"/> firing.</summary>
    public long GetTransactionTimeouts(SipTransactionTimer timer) =>
        (int)timer is >= 0 and < TimerCount && Transactions is { } stats ? stats.GetTimeouts(timer) : 0;

    /// <summary>Gets the live server transactions.</summary>
    public int ServerTransactions => ServerTransactionCount?.Invoke() ?? 0;

    /// <summary>Gets the live client transactions.</summary>
    public int ClientTransactions => ClientTransactionCount?.Invoke() ?? 0;

    /// <summary>Gets the requests answered 482 as merged (RFC 3261 section 8.2.2.2).</summary>
    public long MergedRequests => Transactions is { } stats ? Interlocked.Read(ref stats.MergedRequests) : 0;

    /// <summary>Gets the responses no transaction or dialog took.</summary>
    public long UnmatchedResponses => Transactions is { } stats ? Interlocked.Read(ref stats.UnmatchedResponses) : 0;

    /// <summary>Gets the ACKs no transaction or dialog took.</summary>
    public long UnmatchedAcks => Transactions is { } stats ? Interlocked.Read(ref stats.UnmatchedAcks) : 0;

    /// <summary>Gets the requests rejected because a transaction limit was reached.</summary>
    public long TransactionLimitRejections => Transactions is { } stats ? Interlocked.Read(ref stats.LimitRejections) : 0;

    /// <summary>Gets the stray 2xx responses to INVITE (no dialog left) that the stack acknowledged and ended with BYE.</summary>
    public long StrayResponsesAcknowledged => Interlocked.Read(ref strayResponsesAcknowledged);

    // ---- transport ----

    /// <summary>Gets the send failures and lost connections that affected a transaction.</summary>
    public long TransportErrors => Transactions is { } stats ? Interlocked.Read(ref stats.TransportErrors) : 0;

    /// <summary>Gets the moves to the next resolved target (RFC 3263 section 4.3).</summary>
    public long Failovers => Transactions is { } stats ? Interlocked.Read(ref stats.Failovers) : 0;

    /// <summary>Gets the TCP and TLS connections open now.</summary>
    public int ConnectionsOpen => OpenConnectionCount?.Invoke() ?? 0;

    /// <summary>Gets the connections the stack opened.</summary>
    public long ConnectionsOpened => Transport?.ConnectionsOpenedCount ?? 0;

    /// <summary>Gets the connections the stack accepted.</summary>
    public long ConnectionsAccepted => Transport?.ConnectionsAcceptedCount ?? 0;

    /// <summary>Gets the connections closed.</summary>
    public long ConnectionsClosed => Transport?.ConnectionsClosedCount ?? 0;

    /// <summary>Gets the connections refused by the connection limits.</summary>
    public long ConnectionsRefused => Transport?.ConnectionsRefusedCount ?? 0;

    /// <summary>Gets the failed TLS handshakes, both directions.</summary>
    public long TlsHandshakeFailures => Transport?.TlsHandshakeFailuresCount ?? 0;

    /// <summary>Gets the CRLF keep-alive pings sent.</summary>
    public long KeepAlivePingsSent => Transport?.PingsSentCount ?? 0;

    /// <summary>Gets the STUN Binding requests answered on SIP UDP ports.</summary>
    public long StunRequestsAnswered => Transport?.StunRequestsAnsweredCount ?? 0;

    /// <summary>Gets the requests switched from UDP to TCP for size (RFC 3261 section 18.1.1).</summary>
    public long TcpSwitches => Transport?.TcpSwitchesCount ?? 0;

    // ---- authentication ----

    /// <summary>Gets the 401 and 407 challenges received for requests the stack sent.</summary>
    public long AuthenticationChallengesReceived => Interlocked.Read(ref authChallengesReceived);

    /// <summary>Gets the challenges answered with credentials.</summary>
    public long AuthenticationChallengesAnswered => Interlocked.Read(ref authChallengesAnswered);

    /// <summary>Gets the requests whose authentication failed (credentials rejected, stale or round limit, no usable credentials).</summary>
    public long AuthenticationFailures => Interlocked.Read(ref authFailures);

    /// <summary>Gets the inbound digest verifications with <paramref name="status"/>.</summary>
    public long GetAuthenticationVerifications(SipDigestVerificationStatus status) =>
        (int)status is >= 0 and < (int)SipDigestVerificationStatus.AlgorithmNotAllowed + 1 ? Interlocked.Read(ref verifications[(int)status]) : 0;

    // ---- dialogs, sessions, registrations ----

    /// <summary>Gets the dialogs in the table, lingering ones included.</summary>
    public int DialogsActive => DialogCount?.Invoke() ?? 0;

    /// <summary>Gets the INVITE sessions of the stack, of both roles, not yet terminated.</summary>
    public int SessionsActive => ActiveSessionCount?.Invoke() ?? 0;

    /// <summary>Gets the INVITE sessions the stack created or accepted: placed (user agent client) and answered (user agent server).</summary>
    public long SessionsCreated => Interlocked.Read(ref sessionsCreated);

    /// <summary>Gets the INVITE sessions of the stack that ended with <paramref name="cause"/>.</summary>
    public long GetSessionsEnded(SipSessionEndCause cause) =>
        (int)cause is >= 0 and <= (int)SipSessionEndCause.Disposed ? Interlocked.Read(ref sessionsEnded[(int)cause]) : 0;

    /// <summary>Gets the registrations of the stack currently in <paramref name="state"/>.</summary>
    public long GetRegistrations(SipRegistrationState state) =>
        (int)state is >= 0 and <= (int)SipRegistrationState.Unregistered ? Interlocked.Read(ref registrationStates[(int)state]) : 0;

    /// <summary>Gets the REGISTER requests that ended in a 2xx (initial, refresh, and Contact rewrite).</summary>
    public long RegistrationRefreshes => Interlocked.Read(ref registrationRefreshes);

    /// <summary>Gets the registration attempts that failed (each later retried with backoff).</summary>
    public long RegistrationFailures => Interlocked.Read(ref registrationFailures);

    /// <summary>Gets the keep-alive flows that failed (missing pong or STUN answer, changed NAT mapping, closed connection).</summary>
    public long KeepAliveFailures => Interlocked.Read(ref keepAliveFailures);

    /// <summary>Gets the OPTIONS pings sent by pingers.</summary>
    public long OptionsPings => Interlocked.Read(ref optionsPings);

    /// <summary>Gets the OPTIONS pings that timed out or failed on the transport.</summary>
    public long OptionsPingFailures => Interlocked.Read(ref optionsPingFailures);

    // ---- DNS ----

    /// <summary>Gets the DNS queries sent by the built-in resolver (0 with a custom <see cref="ISipResolver"/>).</summary>
    public long DnsQueries => DnsResolver?.Client.QueriesSent ?? 0;

    /// <summary>Gets the DNS cache hits of the built-in resolver.</summary>
    public long DnsCacheHits => DnsResolver?.Cache.Hits ?? 0;

    /// <summary>Gets the DNS cache misses of the built-in resolver.</summary>
    public long DnsCacheMisses => DnsResolver?.Cache.Misses ?? 0;

    /// <summary>Gets the DNS queries that timed out on every name server attempt.</summary>
    public long DnsTimeouts => DnsResolver?.Client.Timeouts ?? 0;

    /// <summary>Gets the DNS responses ignored as mismatched (wrong ID or question: spoofing defense).</summary>
    public long DnsResponsesIgnored => DnsResolver?.Client.ResponsesIgnored ?? 0;

    /// <summary>Gets the lookups that joined a query already in flight.</summary>
    public long DnsCoalescedLookups => DnsResolver?.CoalescedLookups ?? 0;

    // ---- protection ----

    /// <summary>Gets the new requests refused by the per-source request rate limit (answered 503 within the error budget, else dropped).</summary>
    public long RateLimited => Interlocked.Read(ref rateLimited);

    /// <summary>Gets the messages dropped unparsed because their source exceeded the flood threshold.</summary>
    public long FloodDropped => Interlocked.Read(ref floodDropped);

    /// <summary>Gets the out-of-dialog requests answered 503 because the inbound queue was full.</summary>
    public long InboundQueueRejections => Interlocked.Read(ref inboundQueueRejections);

    /// <summary>Gets the request handlers that threw or answered late.</summary>
    public long HandlerFailures => Interlocked.Read(ref handlerFailures);

    // ---- updates ----

    internal void CountReceived(in SipMessagePeekInfo info)
    {
        if (info.IsRequest)
        {
            Interlocked.Increment(ref requestsReceived[(int)info.Method]);
        }
        else if (info.StatusCode is >= 100 and <= 699)
        {
            Interlocked.Increment(ref responsesReceived[info.StatusCode / 100]);
        }
    }

    internal void CountSent(in SipMessagePeekInfo info)
    {
        if (info.IsRequest)
        {
            Interlocked.Increment(ref requestsSent[(int)info.Method]);
        }
        else if (info.StatusCode is >= 100 and <= 699)
        {
            Interlocked.Increment(ref responsesSent[info.StatusCode / 100]);
        }
    }

    internal void CountStateless(int statusCode)
    {
        if (statusCode is >= 100 and <= 699)
        {
            Interlocked.Increment(ref statelessResponses[statusCode]);
        }
    }

    internal void CountCoreResponse(int statusCode)
    {
        if (statusCode is >= 100 and <= 699)
        {
            Interlocked.Increment(ref coreResponses[statusCode]);
        }
    }

    internal void CountVerification(SipDigestVerificationStatus status) => Interlocked.Increment(ref verifications[(int)status]);

    internal void CountChallengeReceived() => Interlocked.Increment(ref authChallengesReceived);

    internal void CountChallengeAnswered() => Interlocked.Increment(ref authChallengesAnswered);

    internal void CountAuthenticationFailure() => Interlocked.Increment(ref authFailures);

    internal void CountRateLimited() => Interlocked.Increment(ref rateLimited);

    internal void CountFloodDropped() => Interlocked.Increment(ref floodDropped);

    internal void CountInboundQueueRejection() => Interlocked.Increment(ref inboundQueueRejections);

    internal void CountStrayResponse() => Interlocked.Increment(ref strayResponsesAcknowledged);

    internal void CountHandlerFailure() => Interlocked.Increment(ref handlerFailures);

    internal void SessionStarted() => Interlocked.Increment(ref sessionsCreated);

    internal void SessionEnded(SipSessionEndCause cause) => Interlocked.Increment(ref sessionsEnded[(int)cause]);

    internal void RegistrationStateChanged(SipRegistrationState? previous, SipRegistrationState? next)
    {
        if (previous is { } old)
        {
            Interlocked.Decrement(ref registrationStates[(int)old]);
        }

        if (next is { } current)
        {
            Interlocked.Increment(ref registrationStates[(int)current]);
        }
    }

    internal void CountRegistrationSuccess() => Interlocked.Increment(ref registrationRefreshes);

    internal void CountRegistrationFailure() => Interlocked.Increment(ref registrationFailures);

    internal void CountKeepAliveFailure() => Interlocked.Increment(ref keepAliveFailures);

    internal void CountOptionsPing() => Interlocked.Increment(ref optionsPings);

    internal void CountOptionsPingFailure() => Interlocked.Increment(ref optionsPingFailures);

    private static int CheckClass(int statusClass) =>
        statusClass is >= 1 and <= 6 ? statusClass : throw new ArgumentOutOfRangeException(nameof(statusClass), statusClass, "The status class is 1 to 6.");

    private static int CheckStatus(int statusCode) =>
        statusCode is >= 100 and <= 699 ? statusCode : throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "The status code is 100 to 699.");
}

/// <summary>The start-line facts the stack's transport decorator reads from a message for statistics.</summary>
/// <param name="IsRequest">Whether the message is a request.</param>
/// <param name="Method">The request method's telemetry value.</param>
/// <param name="StatusCode">The response status code, or 0.</param>
internal readonly record struct SipMessagePeekInfo(bool IsRequest, SipTelemetryMethod Method, int StatusCode)
{
    /// <summary>Reads the start line of <paramref name="message"/> without allocating; false when it is not a SIP start line.</summary>
    public static bool TryRead(ReadOnlySpan<byte> message, out SipMessagePeekInfo info)
    {
        info = default;
        int end = message.IndexOf((byte)'\r');
        if (end < 0)
        {
            end = message.IndexOf((byte)'\n');
        }

        ReadOnlySpan<byte> line = end < 0 ? message : message[..end];
        if (line.StartsWith("SIP/2.0 "u8))
        {
            ReadOnlySpan<byte> code = line["SIP/2.0 "u8.Length..];
            if (code.Length < 3 || !char.IsAsciiDigit((char)code[0]) || !char.IsAsciiDigit((char)code[1]) || !char.IsAsciiDigit((char)code[2]))
            {
                return false;
            }

            info = new SipMessagePeekInfo(false, SipTelemetryMethod.Other, ((code[0] - '0') * 100) + ((code[1] - '0') * 10) + (code[2] - '0'));
            return true;
        }

        int space = line.IndexOf((byte)' ');
        if (space <= 0 || !line.EndsWith(" SIP/2.0"u8))
        {
            return false;
        }

        info = new SipMessagePeekInfo(true, MethodOf(line[..space]), 0);
        return true;
    }

    private static SipTelemetryMethod MethodOf(ReadOnlySpan<byte> token) => token switch
    {
        _ when token.SequenceEqual("INVITE"u8) => SipTelemetryMethod.Invite,
        _ when token.SequenceEqual("ACK"u8) => SipTelemetryMethod.Ack,
        _ when token.SequenceEqual("BYE"u8) => SipTelemetryMethod.Bye,
        _ when token.SequenceEqual("CANCEL"u8) => SipTelemetryMethod.Cancel,
        _ when token.SequenceEqual("OPTIONS"u8) => SipTelemetryMethod.Options,
        _ when token.SequenceEqual("REGISTER"u8) => SipTelemetryMethod.Register,
        _ when token.SequenceEqual("PRACK"u8) => SipTelemetryMethod.Prack,
        _ when token.SequenceEqual("UPDATE"u8) => SipTelemetryMethod.Update,
        _ when token.SequenceEqual("INFO"u8) => SipTelemetryMethod.Info,
        _ when token.SequenceEqual("REFER"u8) => SipTelemetryMethod.Refer,
        _ when token.SequenceEqual("NOTIFY"u8) => SipTelemetryMethod.Notify,
        _ when token.SequenceEqual("SUBSCRIBE"u8) => SipTelemetryMethod.Subscribe,
        _ when token.SequenceEqual("MESSAGE"u8) => SipTelemetryMethod.Message,
        _ when token.SequenceEqual("PUBLISH"u8) => SipTelemetryMethod.Publish,
        _ => SipTelemetryMethod.Other
    };
}
