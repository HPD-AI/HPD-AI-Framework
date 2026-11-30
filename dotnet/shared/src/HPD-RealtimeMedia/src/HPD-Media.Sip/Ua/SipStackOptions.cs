#nullable enable

using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// Resource limits of a <see cref="SipStack"/>: parser limits, transaction, dialog and
/// connection caps, per-source rate limits, and queue capacities. Every limit hit is counted in
/// <see cref="SipStackStatistics"/> and logged as a warning once per source per minute.
/// </summary>
public sealed record SipLimits
{
    /// <summary>Gets the parser limits; <see cref="SipParserLimits.MaxMessageBytes"/> also bounds stream messages.</summary>
    public SipParserLimits Parser { get; init; } = new();

    /// <summary>Gets the most server transactions alive at once; new requests beyond it get 503 with Retry-After.</summary>
    public int MaxServerTransactions { get; init; } = 10_000;

    /// <summary>Gets the most client transactions alive at once; requests beyond it complete with a synthesized 503.</summary>
    public int MaxClientTransactions { get; init; } = 10_000;

    /// <summary>Gets the most dialogs in the table, lingering ones included; dialog-creating requests beyond it get 503.</summary>
    public int MaxDialogs { get; init; } = 10_000;

    /// <summary>Gets the most open TCP and TLS connections.</summary>
    public int MaxConnections { get; init; } = 1_024;

    /// <summary>Gets the most open connections to or from one remote IP address.</summary>
    public int MaxConnectionsPerRemoteAddress { get; init; } = 32;

    /// <summary>Gets the receive buffer limit of one connection; at least <see cref="SipParserLimits.MaxMessageBytes"/>.</summary>
    public int MaxConnectionReceiveBytes { get; init; } = 128 * 1024;

    /// <summary>Gets the bytes one connection may have queued for sending; a peer that does not read is disconnected.</summary>
    public int MaxConnectionWriteQueueBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Gets the sustained rate of new requests (server transactions) accepted from one source IP address. Requests over the
    /// limit get 503 with Retry-After while the error budget lasts and are dropped after that. Every message from a source
    /// also counts against a flood threshold of four times this rate (and burst), above which messages are dropped unparsed.
    /// </summary>
    public int NewRequestsPerSecondPerSource { get; init; } = 100;

    /// <summary>Gets the burst of new requests accepted from one source above the sustained rate.</summary>
    public int NewRequestBurstPerSource { get; init; } = 200;

    /// <summary>
    /// Gets the rate of error responses sent to one source without serving its request (stateless 400/481/482/503/513 and
    /// rate-limit 503s) and of inbound authentication rejections; beyond it the stack stays silent.
    /// </summary>
    public int StatelessErrorsPerSecondPerSource { get; init; } = 10;

    /// <summary>Gets the capacity of the queue of out-of-dialog requests waiting for a worker; when full, new ones get 503.</summary>
    public int InboundQueueCapacity { get; init; } = 4_096;

    /// <summary>Gets the capacity of each dialog's work queue; when full, new requests in the dialog get 500 with <c>Retry-After: 1</c>.</summary>
    public int DialogQueueCapacity { get; init; } = 256;

    /// <summary>Validates every value; throws naming the first invalid one.</summary>
    /// <exception cref="ArgumentException">A value is out of range.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Parser, nameof(Parser));
        Parser.Validate();
        Range(MaxServerTransactions, 1, 10_000_000, nameof(MaxServerTransactions));
        Range(MaxClientTransactions, 1, 10_000_000, nameof(MaxClientTransactions));
        Range(MaxDialogs, 1, 10_000_000, nameof(MaxDialogs));
        Range(MaxConnections, 1, 1_000_000, nameof(MaxConnections));
        Range(MaxConnectionsPerRemoteAddress, 1, MaxConnections, nameof(MaxConnectionsPerRemoteAddress));
        Range(MaxConnectionReceiveBytes, Parser.MaxMessageBytes, 64 * 1024 * 1024, nameof(MaxConnectionReceiveBytes));
        Range(MaxConnectionWriteQueueBytes, Parser.MaxMessageBytes, 1024 * 1024 * 1024, nameof(MaxConnectionWriteQueueBytes));
        Range(NewRequestsPerSecondPerSource, 1, 1_000_000, nameof(NewRequestsPerSecondPerSource));
        Range(NewRequestBurstPerSource, 1, 10_000_000, nameof(NewRequestBurstPerSource));
        Range(StatelessErrorsPerSecondPerSource, 1, 1_000_000, nameof(StatelessErrorsPerSecondPerSource));
        Range(InboundQueueCapacity, 1, 10_000_000, nameof(InboundQueueCapacity));
        Range(DialogQueueCapacity, 1, 1_000_000, nameof(DialogQueueCapacity));
    }

    private static void Range(int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be between {minimum} and {maximum}.");
        }
    }
}

/// <summary>
/// Inbound digest authentication applied by the stack before out-of-dialog requests reach their handler:
/// requests of <see cref="Methods"/> without valid credentials are challenged, rejections are rate limited per source.
/// </summary>
/// <remarks>
/// <c>Missing</c>, <c>StaleNonce</c>, and <c>AlgorithmNotAllowed</c> get a fresh challenge (<c>stale=true</c> for a stale
/// nonce); <c>Malformed</c> gets 400; <c>UnknownUser</c>, <c>WrongResponse</c>, <c>ForeignNonce</c>, and <c>Replayed</c>
/// get a new challenge while the source's rejection budget (<see cref="SipLimits.StatelessErrorsPerSecondPerSource"/>)
/// lasts, then 403 once, then silence. ACK and CANCEL are never challenged (RFC 3261 section 22.1).
/// </remarks>
public sealed record SipInboundAuthenticationOptions
{
    /// <summary>Gets the digest server that issues challenges and verifies credentials.</summary>
    public required SipDigestServer Server { get; init; }

    /// <summary>Gets the lookup of a user's password or HA1 values.</summary>
    public required SipDigestSecretLookup Lookup { get; init; }

    /// <summary>Gets the methods that require credentials; INVITE by default.</summary>
    public IReadOnlyList<SipMethod> Methods { get; init; } = [SipMethod.Invite];

    /// <summary>Gets a value indicating whether challenges are 407 with Proxy-Authenticate instead of 401 with WWW-Authenticate.</summary>
    public bool Proxy { get; init; }

    /// <summary>Gets a predicate that exempts a request from authentication (for example a trusted peer address), or null.</summary>
    public Func<SipRequest, SipTransportInfo, bool>? Exempt { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Server, nameof(Server));
        ArgumentNullException.ThrowIfNull(Lookup, nameof(Lookup));
        ArgumentNullException.ThrowIfNull(Methods, nameof(Methods));
        foreach (SipMethod method in Methods)
        {
            if (method.IsDefault || method == SipMethod.Ack || method == SipMethod.Cancel)
            {
                throw new ArgumentException("ACK and CANCEL are never challenged (RFC 3261 section 22.1).", nameof(Methods));
            }
        }
    }
}

/// <summary>
/// Configures a <see cref="SipStack"/>. Every value is validated when the stack starts.
/// </summary>
public sealed record SipStackOptions
{
    /// <summary>Gets the listeners to bind: at least one; UDP, TCP, and TLS, IPv4 and IPv6.</summary>
    public required IReadOnlyList<SipListenerOptions> Listeners { get; init; }

    /// <summary>Gets the <c>User-Agent</c> of requests and the <c>Server</c> of responses the stack builds.</summary>
    public string UserAgent { get; init; } = "HPD";

    /// <summary>Gets the transaction timer base values (RFC 3261 section 17); changeable later through <see cref="SipStack.Timers"/>.</summary>
    public SipTimerOptions Timers { get; init; } = new();

    /// <summary>Gets the resource limits.</summary>
    public SipLimits Limits { get; init; } = new();

    /// <summary>Gets the TLS client settings for connections the stack opens.</summary>
    public SipTlsClientOptions TlsClient { get; init; } = new();

    /// <summary>Gets the next-hop resolver, or null for a new <see cref="SipDnsResolver"/> (RFC 3263) owned by the stack.</summary>
    public ISipResolver? Resolver { get; init; }

    /// <summary>Gets an outbound proxy every out-of-dialog request is preloaded with, or null.</summary>
    public SipUri? OutboundProxy { get; init; }

    /// <summary>Gets the encoded size at or above which a request for a UDP target goes over TCP first (RFC 3261 section 18.1.1).</summary>
    public int UdpSizeThreshold { get; init; } = 1300;

    /// <summary>Gets a value indicating whether large requests switch from UDP to TCP, with UDP fallback.</summary>
    public bool SwitchLargeRequestsToTcp { get; init; } = true;

    /// <summary>Gets a value indicating whether our Via on connections we open carries <c>;alias</c> (RFC 5923).</summary>
    public bool AdvertiseAlias { get; init; } = true;

    /// <summary>Gets the delay before an INVITE server transaction sends 100 Trying itself; zero sends it at once.</summary>
    public TimeSpan TryingDelay { get; init; } = TimeSpan.Zero;

    /// <summary>Gets the send idleness after which a pinned TCP or TLS connection sends a CRLF ping (RFC 5626 section 4.4.1).</summary>
    public TimeSpan StreamKeepAliveInterval { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Gets the interval of CRLF keep-alives on UDP registration flows behind NAT.</summary>
    public TimeSpan UdpKeepAliveInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets a value indicating whether STUN Binding requests on a SIP UDP port are answered (RFC 5626 section 8).</summary>
    public bool RespondToStunBindingRequests { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether requests are accepted whatever host their Request-URI names (trunks address a UA by
    /// number at their own domain). With false, a Request-URI whose host is not a listener address, a public host, or one of
    /// <see cref="LocalDomains"/> gets 404 (RFC 3261 section 8.2.2.1).
    /// </summary>
    public bool AcceptAnyRequestUri { get; init; } = true;

    /// <summary>Gets additional host names the stack answers for when <see cref="AcceptAnyRequestUri"/> is false.</summary>
    public IReadOnlyList<string> LocalDomains { get; init; } = [];

    /// <summary>
    /// Gets the session description types incoming INVITEs may carry, in preference order; an INVITE with another body type
    /// gets 415 with <c>Accept</c>, and one whose <c>Accept</c> excludes all of them gets 406 (RFC 3261 section 8.2.3).
    /// <c>multipart/mixed</c> is always accepted in addition (RFC 5621). OPTIONS answers list them in <c>Accept</c>.
    /// </summary>
    public IReadOnlyList<string> SessionContentTypes { get; init; } = ["application/sdp"];

    /// <summary>
    /// Gets when incoming INVITEs get reliable provisional responses (RFC 3262): when the INVITE requires
    /// 100rel by default.
    /// </summary>
    public SipReliableProvisionals ReliableProvisionals { get; init; } = SipReliableProvisionals.WhenRequired;

    /// <summary>Gets a value indicating whether INVITEs the stack sends carry <c>Supported: 100rel</c>.</summary>
    public bool OfferReliableProvisionals { get; init; } = true;

    /// <summary>Gets the session timer policy (RFC 4028): honor the peer, request nothing, by default.</summary>
    public SipSessionTimerOptions SessionTimers { get; init; } = new();

    /// <summary>Gets the inbound digest authentication of out-of-dialog requests, or null for none.</summary>
    public SipInboundAuthenticationOptions? InboundAuthentication { get; init; }

    /// <summary>
    /// Gets the message trace handler, or null for none. It runs on transport threads and must return quickly. The
    /// <c>HPD.Media.Sip.SipTrace</c> log category also carries every message at Trace level when that level is enabled.
    /// </summary>
    public Action<SipTraceEntry>? Trace { get; init; }

    /// <summary>
    /// Gets what <see cref="Trace"/> entries hide; credentials and SDES keys by default. Messages written to the log always
    /// hide both (<see cref="SipRedaction.Default"/>), whatever this value says.
    /// </summary>
    public SipRedaction TraceRedaction { get; init; } = SipRedaction.Default;

    /// <summary>
    /// Gets the factory of the stack's loggers, or null for <see cref="NullLoggerFactory"/> (no logging). Every component
    /// the stack creates (transports, transactions, dialogs, sessions, registrations, OPTIONS pingers) logs through it,
    /// under a category named after its type, such as <c>HPD.Media.Sip.SipStack</c> or
    /// <c>HPD.Media.Sip.SipRegistration</c>; <c>HPD.Media.Sip.SipTrace</c> carries the redacted messages at Trace level.
    /// Event ids are in the range 2000-2999. URIs appear only at Debug and Trace; secrets never appear.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the telemetry emitters (created with <c>SipTelemetry.CreateEmitters</c>), or null.</summary>
    public SipTelemetryEmitters? Telemetry { get; init; }

    /// <summary>Gets the clock of every timer in the stack.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Validates every value; throws <see cref="ArgumentException"/> naming the first invalid one.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Listeners, nameof(Listeners));
        if (Listeners.Count == 0)
        {
            throw new ArgumentException("At least one SIP listener is required.", nameof(Listeners));
        }

        for (int i = 0; i < Listeners.Count; i++)
        {
            SipListenerOptions listener = Listeners[i] ?? throw new ArgumentException($"Listener {i} is null.", nameof(Listeners));
            listener.Validate($"{nameof(Listeners)}[{i}]");
        }

        if (string.IsNullOrWhiteSpace(UserAgent) || UserAgent.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("The user agent must be non-empty text without CR or LF.", nameof(UserAgent));
        }

        ArgumentNullException.ThrowIfNull(Timers, nameof(Timers));
        Timers.Validate();
        ArgumentNullException.ThrowIfNull(Limits, nameof(Limits));
        Limits.Validate();
        ArgumentNullException.ThrowIfNull(TlsClient, nameof(TlsClient));
        TlsClient.Validate(nameof(TlsClient));
        if (OutboundProxy is { IsSip: false })
        {
            throw new ArgumentException("The outbound proxy must be a sip or sips URI.", nameof(OutboundProxy));
        }

        if (UdpSizeThreshold is < 1 or > 65_535)
        {
            throw new ArgumentOutOfRangeException(nameof(UdpSizeThreshold), UdpSizeThreshold, "The UDP size threshold must be between 1 and 65535.");
        }

        if (TryingDelay < TimeSpan.Zero || TryingDelay == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(TryingDelay), TryingDelay, "The Trying delay must be zero or a positive, finite duration.");
        }

        Positive(StreamKeepAliveInterval, nameof(StreamKeepAliveInterval));
        Positive(UdpKeepAliveInterval, nameof(UdpKeepAliveInterval));
        ArgumentNullException.ThrowIfNull(LocalDomains, nameof(LocalDomains));
        foreach (string domain in LocalDomains)
        {
            if (string.IsNullOrWhiteSpace(domain))
            {
                throw new ArgumentException("A local domain must be a host name.", nameof(LocalDomains));
            }
        }

        ArgumentNullException.ThrowIfNull(SessionContentTypes, nameof(SessionContentTypes));
        if (SessionContentTypes.Count == 0)
        {
            throw new ArgumentException("At least one session description type is required.", nameof(SessionContentTypes));
        }

        foreach (string type in SessionContentTypes)
        {
            if (!SipMediaType.TryParse(type, out _))
            {
                throw new ArgumentException($"'{type}' is not a media type.", nameof(SessionContentTypes));
            }
        }

        if (!Enum.IsDefined(ReliableProvisionals))
        {
            throw new ArgumentException($"Unknown reliable provisional policy {ReliableProvisionals}.", nameof(ReliableProvisionals));
        }

        ArgumentNullException.ThrowIfNull(SessionTimers, nameof(SessionTimers));
        SessionTimers.Validate();
        InboundAuthentication?.Validate();
        ArgumentNullException.ThrowIfNull(TraceRedaction, nameof(TraceRedaction));
        ArgumentNullException.ThrowIfNull(TimeProvider, nameof(TimeProvider));
    }

    /// <summary>Maps the stack options onto the transport layer's options.</summary>
    internal SipTransportOptions ToTransportOptions() => new()
    {
        Listeners = Listeners,
        TlsClient = TlsClient,
        MaxMessageBytes = Limits.Parser.MaxMessageBytes,
        MaxConnections = Limits.MaxConnections,
        MaxConnectionsPerRemoteAddress = Limits.MaxConnectionsPerRemoteAddress,
        MaxConnectionReceiveBytes = Limits.MaxConnectionReceiveBytes,
        MaxConnectionWriteQueueBytes = Limits.MaxConnectionWriteQueueBytes,
        UdpSizeThreshold = UdpSizeThreshold,
        SwitchLargeRequestsToTcp = SwitchLargeRequestsToTcp,
        AdvertiseAlias = AdvertiseAlias,
        StreamKeepAliveInterval = StreamKeepAliveInterval,
        UdpKeepAliveInterval = UdpKeepAliveInterval,
        RespondToStunBindingRequests = RespondToStunBindingRequests,
        Telemetry = Telemetry,
        TimeProvider = TimeProvider,
        LoggerFactory = LoggerFactory ?? NullLoggerFactory.Instance
    };

    private static void Positive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be a positive, finite duration.");
        }
    }
}
