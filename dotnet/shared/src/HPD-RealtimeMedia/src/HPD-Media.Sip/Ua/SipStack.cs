#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// A SIP user agent stack: listeners, the RFC 3263 resolver, the transaction layer, the dialog layer,
/// INVITE sessions, registrations, OPTIONS pingers, the core responder, and diagnostics, composed and started together.
/// </summary>
/// <remarks>
/// <para>
/// <b>Inbound.</b> Every new request is admitted by the per-source rate limit, then offered to the dialog layer: requests in
/// a dialog go to that dialog's serial executor (481 when it does not exist). Out-of-dialog requests wait in a bounded
/// queue (503 when full) drained by a pool of workers, pass the core checks (501, 405, 481, 416, 404, 420,
/// inbound authentication, 415, 406), and go to <see cref="IncomingInvite"/> (INVITE), the handler mapped for their method
/// (<see cref="MapRequest"/>), or the core answer (200 to OPTIONS). A 2xx to INVITE that no dialog takes any more is
/// acknowledged and ended with BYE.
/// </para>
/// <para>
/// <b>Outbound.</b> <see cref="CreateRequest"/> builds an out-of-dialog request; <see cref="SendRequest"/> starts its
/// transaction; <see cref="SendRequestAsync"/> also answers digest challenges. <see cref="CreateRegistration"/> and
/// <see cref="CreateOptionsPinger"/> create the long-lived client objects. Out-of-dialog requests are preloaded with
/// <see cref="SipStackOptions.OutboundProxy"/>.
/// </para>
/// <para>
/// <b>Threading and lifetime</b>: no lock is held across an await; dialog state changes only on its
/// executor; queues are bounded. <see cref="DisposeAsync"/> stops admitting requests (503), unregisters registrations
/// and ends sessions in parallel within 5 s, finishes in-flight handlers, closes the listeners (draining stream writes for
/// up to 1 s), and releases every timer.
/// </para>
/// </remarks>
public sealed partial class SipStack : IAsyncDisposable
{
    private readonly ISipTransport innerTransport;
    private readonly bool ownsResolver;
    private readonly ConcurrentDictionary<SipMethod, SipRequestHandler> handlers = new();
    private readonly Channel<ISipServerTransaction> inbound;
    private readonly List<Task> workers = [];
    private readonly ConcurrentDictionary<Task, byte> handlerTasks = new();
    private readonly ConcurrentDictionary<SipRegistration, byte> registrations = new();
    private readonly ConcurrentDictionary<SipOptionsPinger, byte> pingers = new();
    private readonly ConcurrentDictionary<string, long> strayResponses = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource disposal = new();
    private readonly SipTracer tracer;
    private readonly ITimer sweepTimer;
    private int inFlightHandlers;
    private int disposing;
    private Task? disposeTask;

    private SipStack(SipStackOptions options, ISipTransport transport, ISipResolver resolver, bool ownsResolver)
    {
        Options = options;
        Time = options.TimeProvider;
        innerTransport = transport;
        Resolver = resolver;
        this.ownsResolver = ownsResolver;
        LoggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        Logger = LoggerFactory.CreateLogger(SipLogCategories.Stack);
        RegistrationLogger = LoggerFactory.CreateLogger(SipLogCategories.Registration);
        OptionsPingerLogger = LoggerFactory.CreateLogger(SipLogCategories.OptionsPinger);
        Statistics = new SipStackStatistics();
        Limiter = new SipLimiter(options.Limits, Time) { Logger = LoggerFactory.CreateLogger(SipLogCategories.Limiter) };
        tracer = new SipTracer(options.Trace, options.TraceRedaction, Time, LoggerFactory.CreateLogger(SipLogCategories.Trace));
        Transport = new SipStackTransport(transport, Statistics, Limiter, tracer, options.Limits.Parser)
        {
            ConnectionClosed = OnConnectionClosed
        };
        Transactions = new SipTransactionLayer(Transport, resolver, new SipTransactionLayerOptions
        {
            Timers = options.Timers,
            TimeProvider = Time,
            Parser = options.Limits.Parser,
            MaxServerTransactions = options.Limits.MaxServerTransactions,
            MaxClientTransactions = options.Limits.MaxClientTransactions,
            TryingDelay = options.TryingDelay,
            UserAgent = options.UserAgent,
            Telemetry = options.Telemetry,
            StatelessResponseFilter = AllowStatelessResponse,
            LoggerFactory = LoggerFactory
        });
        Dialogs = new SipDialogLayer(Transactions, new SipDialogLayerOptions
        {
            MaxDialogs = options.Limits.MaxDialogs,
            QueueCapacity = options.Limits.DialogQueueCapacity,
            Linger = options.Timers.T1 * 64,
            TimeProvider = Time,
            UnhandledException = exception => SipStackLog.DialogHandlerFailed(Logger, exception),
            LoggerFactory = LoggerFactory
        });
        Responder = new SipCoreResponder(options, () => (IReadOnlyCollection<SipMethod>)handlers.Keys, () => Transport.Listeners);
        inbound = Channel.CreateBounded<ISipServerTransaction>(new BoundedChannelOptions(options.Limits.InboundQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });

        Statistics.Transactions = Transactions.Statistics;
        Statistics.ServerTransactionCount = () => Transactions.ServerTransactionCount;
        Statistics.ClientTransactionCount = () => Transactions.ClientTransactionCount;
        Statistics.DialogCount = () => Dialogs.DialogCount;
        if (transport is SipTransportManager manager)
        {
            Statistics.Transport = manager.Counters;
            Statistics.OpenConnectionCount = () => manager.Connections.Count;
        }

        Statistics.DnsResolver = resolver as SipDnsResolver;
        InitializeSessions();
        sweepTimer = Time.CreateTimer(static state => ((SipStack)state!).Sweep(), this, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Gets the options the stack was started with.</summary>
    public SipStackOptions Options { get; }

    /// <summary>Gets the bound listeners: protocol, bound endpoint, and advertised host and port.</summary>
    public IReadOnlyList<SipListener> Listeners => Transport.Listeners;

    /// <summary>Gets the counters.</summary>
    public SipStackStatistics Statistics { get; }

    /// <summary>Gets the next-hop resolver (RFC 3263).</summary>
    public ISipResolver Resolver { get; }

    /// <summary>
    /// Gets or sets the transaction timer values (RFC 3261 section 17). Each new transaction reads the current value, so a
    /// change applies to transactions started afterwards.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public SipTimerOptions Timers
    {
        get => Transactions.Timers;
        set => Transactions.Timers = value;
    }

    internal TimeProvider Time { get; }

    /// <summary>Gets the factory of every logger in the stack (<see cref="NullLoggerFactory"/> when none is configured).</summary>
    internal ILoggerFactory LoggerFactory { get; }

    /// <summary>Gets the stack's own logger.</summary>
    internal ILogger Logger { get; }

    /// <summary>Gets the logger of the stack's registrations.</summary>
    internal ILogger RegistrationLogger { get; }

    /// <summary>Gets the logger of the stack's OPTIONS pingers.</summary>
    internal ILogger OptionsPingerLogger { get; }

    internal SipStackTransport Transport { get; }

    internal SipTransactionLayer Transactions { get; }

    internal SipDialogLayer Dialogs { get; }

    internal SipLimiter Limiter { get; }

    internal SipCoreResponder Responder { get; }

    internal CancellationToken DisposalToken => disposal.Token;

    internal bool IsDisposing => Volatile.Read(ref disposing) != 0;

    /// <summary>
    /// Validates <paramref name="options"/>, binds every listener, and starts the stack.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid.</exception>
    /// <exception cref="SocketException">A listener endpoint could not be bound.</exception>
    public static ValueTask<SipStack> StartAsync(SipStackOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        SipTransportManager transport = SipTransportManager.Create(options.ToTransportOptions());
        ISipResolver resolver;
        bool ownsResolver;
        if (options.Resolver is { } configured)
        {
            resolver = configured;
            ownsResolver = false;
        }
        else
        {
            resolver = new SipDnsResolver(new SipDnsResolverOptions { TimeProvider = options.TimeProvider });
            ownsResolver = true;
        }

        try
        {
            return ValueTask.FromResult(Start(options, transport, resolver, ownsResolver));
        }
        catch
        {
            transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (ownsResolver && resolver is IAsyncDisposable disposable)
            {
                disposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            throw;
        }
    }

    /// <summary>Starts a stack over a given transport and resolver (the loop transport in tests).</summary>
    internal static SipStack Start(SipStackOptions options, ISipTransport transport, ISipResolver resolver, bool ownsResolver = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(resolver);
        options.Validate();
        var stack = new SipStack(options, transport, resolver, ownsResolver);
        stack.Transactions.Start(new TransactionUser(stack));
        int count = Math.Clamp(Environment.ProcessorCount, 2, 32);
        for (int i = 0; i < count; i++)
        {
            stack.workers.Add(Task.Run(stack.RunWorkerAsync));
        }

        if (stack.Logger.IsEnabled(LogLevel.Debug))
        {
            SipStackLog.StackStarted(stack.Logger, string.Join(", ", stack.Listeners));
        }

        return stack;
    }

    // ---- inbound API ----

    /// <summary>
    /// Maps the handler of out-of-dialog requests of <paramref name="method"/> (OPTIONS to replace the core answer, MESSAGE,
    /// REFER, SUBSCRIBE, NOTIFY, INFO, REGISTER, PUBLISH, or an extension method). The method then appears in <c>Allow</c>.
    /// Not for INVITE (<see cref="IncomingInvite"/>), ACK, CANCEL, BYE, UPDATE, or PRACK, which the stack handles.
    /// </summary>
    /// <exception cref="ArgumentException">The method is one the stack handles itself.</exception>
    public void MapRequest(SipMethod method, SipRequestHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (method.IsDefault || method == SipMethod.Invite || method == SipMethod.Ack || method == SipMethod.Cancel ||
            method == SipMethod.Bye || method == SipMethod.Update || method == SipMethod.Prack)
        {
            throw new ArgumentException($"{method} is handled by the stack, not by a mapped handler.", nameof(method));
        }

        handlers[method] = handler;
    }

    /// <summary>Removes the handler of <paramref name="method"/>; afterwards the core responder answers it (405, or 200 for OPTIONS).</summary>
    /// <returns>True when a handler was removed.</returns>
    public bool UnmapRequest(SipMethod method) => handlers.TryRemove(method, out _);

    /// <summary>
    /// Finds the dialog a Replaces header names (RFC 3891 section 3, pjsip's rules): its Call-ID, with the header's to-tag as
    /// our tag and its from-tag as the peer's. Null when none matches, it has terminated, <c>early-only</c> names a
    /// confirmed dialog, or it is an early dialog we did not originate.
    /// </summary>
    public SipDialog? FindDialogForReplaces(SipReplaces replaces)
    {
        ArgumentNullException.ThrowIfNull(replaces);
        return Dialogs.TryFindForReplaces(replaces, out SipDialog? dialog, out _) ? dialog : null;
    }

    /// <summary>
    /// Finds the dialog an incoming INVITE's Replaces header names, with the status to reject the INVITE with when none may
    /// be replaced (<c>pjua/sip_replaces.c:249-318</c>): 400 for more than one or a malformed Replaces header, 481 when no
    /// dialog matches or it is an early dialog we did not originate, 603 when it has terminated, 486 when
    /// <c>early-only</c> names a confirmed dialog.
    /// </summary>
    /// <param name="invite">The INVITE.</param>
    /// <param name="dialog">The dialog to replace.</param>
    /// <param name="rejectStatus">The status to answer with when false is returned and the INVITE carries Replaces; 0 when it carries none.</param>
    public bool TryFindDialogForReplaces(SipRequest invite, [NotNullWhen(true)] out SipDialog? dialog, out int rejectStatus)
    {
        ArgumentNullException.ThrowIfNull(invite);
        dialog = null;
        int count = invite.Headers.CountOf(SipHeaderNames.Replaces);
        if (count == 0)
        {
            rejectStatus = 0;
            return false;
        }

        if (count > 1 || !invite.Headers.TryGet(SipHeaderFields.Replaces, out SipReplaces? replaces))
        {
            rejectStatus = 400;
            return false;
        }

        return Dialogs.TryFindForReplaces(replaces, out dialog, out rejectStatus);
    }

    // ---- outbound API ----

    /// <summary>
    /// Creates an out-of-dialog request (RFC 3261 section 8.1.1): a new Call-ID, a From tag, a random initial CSeq,
    /// Max-Forwards 70, <c>User-Agent</c>, and for INVITE, OPTIONS, REGISTER, SUBSCRIBE, REFER, NOTIFY, and UPDATE a Contact
    /// with the address advertised toward the Request-URI (an IP literal host gives the exact routed address; a name
    /// gives the listener's public or default address). Via is added when the request is sent.
    /// </summary>
    /// <exception cref="ArgumentException">The method is ACK or CANCEL.</exception>
    public SipRequest CreateRequest(SipMethod method, SipUri requestUri, SipNameAddress from, SipNameAddress to)
    {
        ArgumentNullException.ThrowIfNull(requestUri);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (method.IsDefault || method == SipMethod.Ack || method == SipMethod.Cancel)
        {
            throw new ArgumentException("ACK and CANCEL belong to the transaction they acknowledge or cancel.", nameof(method));
        }

        SipNameAddress tagged = from.Tag is { Length: > 0 } ? from : from.WithTag(SipDialogId.CreateTag());
        var request = SipRequest.Create(method, requestUri, tagged, to, SipDialogId.CreateCallId(null), new SipCSeq(SipDialogId.CreateInitialCSeq(), method));
        request.Headers.Add(SipHeaderNames.UserAgent, Options.UserAgent);
        if (CarriesContact(method))
        {
            request.Headers.Add(SipHeaderNames.Contact, new SipNameAddress(CreateContactUri(from.Uri.User, requestUri, null)).ToString());
        }

        return request;
    }

    /// <summary>
    /// Sends an out-of-dialog request and returns its client transaction to observe (RFC 3261 section 17.1). The request is
    /// preloaded with <see cref="SipSendOptions.Route"/> or the stack's outbound proxy. Challenges are not answered; use
    /// <see cref="SendRequestAsync"/> for that.
    /// </summary>
    /// <exception cref="ArgumentException">The request is ACK or was received.</exception>
    /// <exception cref="ObjectDisposedException">The stack is disposed.</exception>
    public SipOutgoingRequest SendRequest(SipRequest request, SipSendOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposing();
        SipSendOptions send = PrepareOutOfDialog(request, options, null);
        return new SipOutgoingRequest(Transactions.SendRequest(request, send));
    }

    /// <summary>
    /// Sends an out-of-dialog non-INVITE request and returns its final response: challenges (401, 407) are answered with
    /// <see cref="SipSendOptions.Credentials"/>, each retry a new transaction with CSeq + 1 (RFC 3261 section 22.2), and
    /// targets fail over per RFC 3263. A synthesized 408 or 503 reports a timeout or transport failure.
    /// </summary>
    /// <param name="request">The request (not INVITE, ACK, or CANCEL).</param>
    /// <param name="options">Credentials, route, and next-hop overrides; null for none.</param>
    /// <param name="cancellationToken">Abandons the wait; the transaction still completes its timers.</param>
    /// <returns>The final response; a 401 or 407 when no credentials answer it.</returns>
    /// <exception cref="SipAuthenticationFailedException">The credentials were rejected, or the stale-nonce or round limit was reached.</exception>
    public async ValueTask<SipResponse> SendRequestAsync(SipRequest request, SipSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method == SipMethod.Invite || request.Method == SipMethod.Ack || request.Method == SipMethod.Cancel)
        {
            throw new ArgumentException("INVITE is sent by an INVITE session; ACK and CANCEL by the transaction they belong to.", nameof(request));
        }

        ThrowIfDisposing();
        SipSendOptions send = PrepareOutOfDialog(request, options, null);
        SipDigestClient? digest = options?.Credentials is { } credentials ? new SipDigestClient(credentials) : null;
        SipAuthenticatedResult result = await SendAuthenticatedAsync(request, send, digest, NextRetry, cancellationToken).ConfigureAwait(false);
        return result.Response;
    }

    /// <summary>Creates a registration; call <see cref="SipRegistration.StartAsync"/> to register.</summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public SipRegistration CreateRegistration(SipRegistrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposing();
        var registration = new SipRegistration(this, options);
        registrations[registration] = 0;
        return registration;
    }

    /// <summary>Creates an OPTIONS pinger and starts pinging its target; dispose it to stop.</summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public SipOptionsPinger CreateOptionsPinger(SipOptionsPingerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposing();
        var pinger = new SipOptionsPinger(this, options);
        pingers[pinger] = 0;
        pinger.Start();
        return pinger;
    }

    /// <summary>
    /// Stops the stack: new requests get 503; pingers stop; registrations unregister and sessions end in parallel within
    /// 5 s; in-flight handlers are cancelled and awaited; transactions, dialogs, listeners, connections (draining writes for
    /// up to 1 s), the owned resolver, and every timer are released.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposing, 1) == 0)
        {
            disposeTask = DisposeCoreAsync();
        }

        return new ValueTask(disposeTask ?? Task.CompletedTask);
    }

    private async Task DisposeCoreAsync()
    {
        SipStackLog.StackStopping(Logger, registrations.Count, CountActiveSessions(), Volatile.Read(ref inFlightHandlers));
        sweepTimer.Dispose();
        foreach (SipOptionsPinger pinger in pingers.Keys)
        {
            await pinger.DisposeAsync().ConfigureAwait(false);
        }

        var endings = new List<Task>();
        foreach (SipRegistration registration in registrations.Keys)
        {
            endings.Add(registration.DisposeAsync().AsTask());
        }

        endings.AddRange(EndSessionsForDisposal());
        await WhenAllWithin(endings, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        inbound.Writer.TryComplete();
        disposal.Cancel();
        await WhenAllWithin([.. workers, .. handlerTasks.Keys], TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        while (inbound.Reader.TryRead(out ISipServerTransaction? pending))
        {
            Respond(pending, 503, static response => response.Headers.Set(SipHeaderNames.RetryAfter, SipLimiter.OverloadRetryAfter()));
        }

        await DisposeSessionsAsync().ConfigureAwait(false);
        await Dialogs.DisposeAsync().ConfigureAwait(false);
        await Transactions.DisposeAsync().ConfigureAwait(false);
        await Transport.DisposeAsync().ConfigureAwait(false);
        if (ownsResolver && Resolver is IAsyncDisposable resolver)
        {
            await resolver.DisposeAsync().ConfigureAwait(false);
        }

        disposal.Dispose();
    }

    private static async Task WhenAllWithin(IReadOnlyCollection<Task> tasks, TimeSpan limit)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        Task all = Task.WhenAll(tasks);
        await Task.WhenAny(all, Task.Delay(limit)).ConfigureAwait(false);
        if (all.IsFaulted)
        {
            _ = all.Exception;
        }
    }

    // ---- internals used by registrations, pingers, and sessions ----

    internal void Forget(SipRegistration registration) => registrations.TryRemove(registration, out _);

    internal void Forget(SipOptionsPinger pinger) => pingers.TryRemove(pinger, out _);

    internal void ThrowIfDisposing() => ObjectDisposedException.ThrowIf(IsDisposing, this);

    /// <summary>
    /// Builds the Contact URI for traffic toward <paramref name="target"/>: the advertised host and port of the listener
    /// that serves the target's transport and address family, <c>transport=tcp</c>/<c>tls</c> for streams, <c>sips</c>
    /// for a sips target. Never an unspecified address.
    /// </summary>
    internal SipUri CreateContactUri(string? user, SipUri target, SipTarget? resolved)
    {
        SipTransportProtocol protocol;
        IPAddress destination;
        if (resolved is { } fixedTarget)
        {
            protocol = fixedTarget.Protocol;
            destination = fixedTarget.EndPoint.Address;
        }
        else
        {
            protocol = target.IsSecure ? SipTransportProtocol.Tls : ProtocolOf(target.Transport) ?? PreferredProtocol();
            destination = target.HostKind is SipHostKind.IPv4 or SipHostKind.IPv6 && IPAddress.TryParse(target.Host, out IPAddress? literal)
                ? literal
                : DefaultDestination();
        }

        SipAdvertisedAddress advertised = Transport.GetAdvertisedAddress(protocol, destination);
        return ContactUri(user, advertised.Host, advertised.Port, protocol, target.IsSecure);
    }

    /// <summary>Formats a Contact URI for a host and port reached over <paramref name="protocol"/>.</summary>
    internal static SipUri ContactUri(string? user, string host, int port, SipTransportProtocol protocol, bool secure)
    {
        SipParameters? parameters = protocol switch
        {
            SipTransportProtocol.Tcp => new SipParameters([new SipParameter("transport", "tcp")]),
            SipTransportProtocol.Tls when !secure => new SipParameters([new SipParameter("transport", "tls")]),
            _ => null
        };
        return SipUri.Create(secure ? SipUriScheme.Sips : SipUriScheme.Sip, user, host, port, parameters);
    }

    /// <summary>
    /// Preloads an out-of-dialog request with its route set: the per-request <see cref="SipSendOptions.Route"/>
    /// or the stack's outbound proxy, then <paramref name="serviceRoute"/> (RFC 3608), written as Route headers with
    /// strict-route treatment for a non-<c>lr</c> first hop; the next hop is recorded in the returned options. A request
    /// that already carries Route headers and no per-request route is sent as written.
    /// </summary>
    internal SipSendOptions PrepareOutOfDialog(SipRequest request, SipSendOptions? options, IReadOnlyList<SipNameAddress>? serviceRoute)
    {
        options ??= new SipSendOptions();
        lock (request)
        {
            if (!request.Headers.Contains(SipHeaderNames.UserAgent))
            {
                request.Headers.Add(SipHeaderNames.UserAgent, Options.UserAgent);
            }

            if (options.NextHop is not null || options.Target is not null)
            {
                return options;
            }

            IReadOnlyList<SipUri>? local = options.Route ?? (Options.OutboundProxy is { } proxy ? [proxy] : null);
            if (options.Route is null && request.Headers.Contains(SipHeaderNames.Route))
            {
                return options;
            }

            if ((local is null || local.Count == 0) && (serviceRoute is null || serviceRoute.Count == 0))
            {
                return options;
            }

            SipRouteSet routeSet = SipRouteSet.CreatePreloaded(local, serviceRoute);
            SipUri nextHop = routeSet.Apply(request, request.RequestUri);
            return options with { Route = null, NextHop = nextHop };
        }
    }

    /// <summary>
    /// Sends a request and answers its digest challenges (RFC 3261 section 22.2): each 401 or 407 is processed
    /// by <paramref name="digest"/>, and a retry is sent as a new transaction built by <paramref name="nextRequest"/> (same
    /// Call-ID and tags, CSeq + 1) and authorized. Outcomes are counted and emitted as client authentication samples.
    /// </summary>
    /// <exception cref="SipAuthenticationFailedException">The credentials were rejected, or a limit was reached.</exception>
    internal async ValueTask<SipAuthenticatedResult> SendAuthenticatedAsync(
        SipRequest request,
        SipSendOptions options,
        SipDigestClient? digest,
        Func<SipRequest, SipRequest> nextRequest,
        CancellationToken cancellationToken)
    {
        digest?.BeginRequest();
        SipRequest current = request;
        if (digest is { HasChallenges: true })
        {
            digest.Authorize(current);
        }

        while (true)
        {
            ISipClientTransaction transaction = Transactions.SendRequest(current, options);
            SipResponse response = await transaction.FinalResponse.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is not (401 or 407) || transaction.Failure != SipClientTransactionFailure.None)
            {
                return new SipAuthenticatedResult(response, transaction, current);
            }

            Statistics.CountChallengeReceived();
            EmitAuthentication(SipAuthenticationDirection.Client, SipAuthenticationStatus.Challenged);
            if (digest is null)
            {
                Statistics.CountAuthenticationFailure();
                EmitAuthentication(SipAuthenticationDirection.Client, SipAuthenticationStatus.NoCredentials);
                return new SipAuthenticatedResult(response, transaction, current);
            }

            SipDigestChallengeResult result = digest.HandleChallenges(response);
            switch (result.Outcome)
            {
                case SipDigestChallengeOutcome.Retry:
                    current = nextRequest(current);
                    digest.Authorize(current);
                    Statistics.CountChallengeAnswered();
                    EmitAuthentication(SipAuthenticationDirection.Client, SipAuthenticationStatus.Answered);
                    continue;
                case SipDigestChallengeOutcome.NoCredentials:
                    Statistics.CountAuthenticationFailure();
                    EmitAuthentication(SipAuthenticationDirection.Client, SipAuthenticationStatus.NoCredentials);
                    return new SipAuthenticatedResult(response, transaction, current);
                case SipDigestChallengeOutcome.NoUsableChallenge:
                    Statistics.CountAuthenticationFailure();
                    EmitAuthentication(SipAuthenticationDirection.Client, SipAuthenticationStatus.UnsupportedAlgorithm);
                    return new SipAuthenticatedResult(response, transaction, current);
                default:
                    Statistics.CountAuthenticationFailure();
                    EmitAuthentication(
                        SipAuthenticationDirection.Client,
                        result.Outcome == SipDigestChallengeOutcome.StaleLimit ? SipAuthenticationStatus.Stale : SipAuthenticationStatus.Rejected);
                    throw result.ToException()!;
            }
        }
    }

    /// <summary>Builds the retry of an out-of-dialog request: a copy without Via and with CSeq + 1 (RFC 3261 section 22.2).</summary>
    internal static SipRequest NextRetry(SipRequest previous)
    {
        SipRequest retry = previous.Clone();
        retry.Headers.Remove(SipHeaderNames.Via);
        retry.Headers.Set(SipHeaderNames.CSeq, new SipCSeq(previous.CSeq.Number + 1, previous.Method).ToString());
        return retry;
    }

    /// <summary>
    /// Adds what every response the stack's handlers send carries: <c>Server</c>, and <c>Allow</c> (and for
    /// OPTIONS <c>Accept</c> and <c>Supported</c>) on a 2xx to OPTIONS or INVITE and on 405, when missing.
    /// </summary>
    internal void Decorate(SipResponse response, SipRequest request)
    {
        if (!response.Headers.Contains(SipHeaderNames.Server))
        {
            response.Headers.Add(SipHeaderNames.Server, Options.UserAgent);
        }

        bool capabilities = response.StatusCode == 405 ||
                            (response.IsSuccess && (request.Method == SipMethod.Options || request.Method == SipMethod.Invite));
        if (capabilities && !response.Headers.Contains(SipHeaderNames.Allow))
        {
            response.Headers.Set(SipHeaderNames.Allow, Responder.Allow);
        }

        if (response.IsSuccess && request.Method == SipMethod.Options)
        {
            if (!response.Headers.Contains(SipHeaderNames.Accept))
            {
                response.Headers.Set(SipHeaderNames.Accept, Responder.Accept);
            }

            if (!response.Headers.Contains(SipHeaderNames.Supported) && Responder.Supported is { } supported)
            {
                response.Headers.Set(SipHeaderNames.Supported, supported);
            }
        }
    }

    internal void EmitAuthentication(SipAuthenticationDirection direction, SipAuthenticationStatus status)
    {
        if (Options.Telemetry is { } telemetry)
        {
            _ = telemetry.Authentication.Emit(new SipAuthenticationSample { Direction = direction, Status = status });
        }
    }

    internal void EmitRejected(SipRejectReason reason, int statusCode)
    {
        if (Options.Telemetry is { } telemetry)
        {
            _ = telemetry.MessageRejected.Emit(new SipMessageRejectedSample { Reason = reason, StatusCode = statusCode });
        }
    }

    private static bool CarriesContact(SipMethod method) =>
        method == SipMethod.Invite || method == SipMethod.Options || method == SipMethod.Register || method == SipMethod.Subscribe ||
        method == SipMethod.Refer || method == SipMethod.Notify || method == SipMethod.Update;

    private static SipTransportProtocol? ProtocolOf(string? transport) => transport?.ToLowerInvariant() switch
    {
        "udp" => SipTransportProtocol.Udp,
        "tcp" => SipTransportProtocol.Tcp,
        "tls" => SipTransportProtocol.Tls,
        _ => null
    };

    private SipTransportProtocol PreferredProtocol()
    {
        IReadOnlyList<SipListener> listeners = Transport.Listeners;
        foreach (SipListener listener in listeners)
        {
            if (listener.Protocol == SipTransportProtocol.Udp)
            {
                return SipTransportProtocol.Udp;
            }
        }

        return listeners.Count > 0 ? listeners[0].Protocol : SipTransportProtocol.Udp;
    }

    private IPAddress DefaultDestination()
    {
        IReadOnlyList<SipListener> listeners = Transport.Listeners;
        foreach (SipListener listener in listeners)
        {
            if (listener.AddressFamily == AddressFamily.InterNetwork)
            {
                return IPAddress.Any;
            }
        }

        return IPAddress.IPv6Any;
    }

    // ---- receive path ----

    private bool AllowStatelessResponse(IPEndPoint source, int statusCode)
    {
        if (!Limiter.TryTake(SipLimitKind.StatelessErrors, source.Address))
        {
            return false;
        }

        Statistics.CountStateless(statusCode);
        return true;
    }

    private void OnRequest(ISipServerTransaction transaction)
    {
        IPAddress source = transaction.Source.RemoteEndPoint.Address;
        if (IsDisposing)
        {
            Respond(transaction, 503, static response => response.Headers.Set(SipHeaderNames.RetryAfter, SipLimiter.OverloadRetryAfter()));
            return;
        }

        if (!Limiter.TryTake(SipLimitKind.NewRequests, source))
        {
            Statistics.CountRateLimited();
            EmitRejected(SipRejectReason.RateLimited, 503);
            if (Limiter.TryTake(SipLimitKind.StatelessErrors, source))
            {
                Respond(transaction, 503, static response => response.Headers.Set(SipHeaderNames.RetryAfter, SipLimiter.OverloadRetryAfter()));
            }
            else if (transaction is SipServerTransaction concrete)
            {
                // Over the error budget too: stay silent and release the transaction (design 6.4).
                concrete.Terminate();
            }

            return;
        }

        if (Dialogs.TryHandleRequest(transaction))
        {
            return;
        }

        if (Volatile.Read(ref inFlightHandlers) >= Options.Limits.InboundQueueCapacity || !inbound.Writer.TryWrite(transaction))
        {
            Statistics.CountInboundQueueRejection();
            EmitRejected(SipRejectReason.Overloaded, 503);
            Respond(transaction, 503, static response => response.Headers.Set(SipHeaderNames.RetryAfter, SipLimiter.OverloadRetryAfter()));
        }
    }

    private async Task RunWorkerAsync()
    {
        try
        {
            while (await inbound.Reader.WaitToReadAsync(disposal.Token).ConfigureAwait(false))
            {
                while (inbound.Reader.TryRead(out ISipServerTransaction? transaction))
                {
                    try
                    {
                        await DispatchAsync(transaction).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        Statistics.CountHandlerFailure();
                        SipStackLog.RequestDispatchFailed(Logger, exception, transaction.Request.Method, transaction.Request.CallId);
                        RespondIfUnanswered(transaction, 500);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Runs the core checks on an out-of-dialog request and hands it to its handler.</summary>
    private async ValueTask DispatchAsync(ISipServerTransaction transaction)
    {
        SipRequest request = transaction.Request;
        if (IsDisposing)
        {
            Respond(transaction, 503, static response => response.Headers.Set(SipHeaderNames.RetryAfter, SipLimiter.OverloadRetryAfter()));
            return;
        }

        handlers.TryGetValue(request.Method, out SipRequestHandler? handler);
        int status = Responder.Inspect(request, handler is not null, out Action<SipResponse>? decorate);
        if (status != 0)
        {
            RespondCore(transaction, status, decorate);
            return;
        }

        string? authenticatedUser = null;
        if (Options.InboundAuthentication is { } authentication && RequiresAuthentication(authentication, transaction))
        {
            SipDigestVerification verification;
            try
            {
                verification = await authentication.Server.VerifyAsync(request, authentication.Lookup, authentication.Proxy, disposal.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (disposal.IsCancellationRequested)
            {
                Respond(transaction, 503, static response => response.Headers.Set(SipHeaderNames.RetryAfter, SipLimiter.OverloadRetryAfter()));
                return;
            }

            if (!HandleVerification(authentication, transaction, verification))
            {
                return;
            }

            authenticatedUser = verification.UserName;
        }

        status = Responder.InspectContent(request, out decorate);
        if (status != 0)
        {
            RespondCore(transaction, status, decorate);
            return;
        }

        if (request.Method == SipMethod.Invite)
        {
            await DispatchInviteAsync(transaction).ConfigureAwait(false);
            return;
        }

        if (handler is not null)
        {
            RunHandler(transaction, handler, authenticatedUser);
            return;
        }

        if (request.Method == SipMethod.Options)
        {
            SipResponse answer = transaction.CreateResponse(200);
            Responder.FillOptionsAnswer(answer);
            Decorate(answer, request);
            Statistics.CountCoreResponse(200);
            await SendSafelyAsync(transaction, answer).ConfigureAwait(false);
            return;
        }

        RespondCore(transaction, 405, response => response.Headers.Set(SipHeaderNames.Allow, Responder.Allow));
    }

    private static bool RequiresAuthentication(SipInboundAuthenticationOptions authentication, ISipServerTransaction transaction)
    {
        SipRequest request = transaction.Request;
        return authentication.Methods.Contains(request.Method) && authentication.Exempt?.Invoke(request, transaction.Source) != true;
    }

    /// <summary>
    /// Answers a failed inbound verification: challenge, 400, or, past the source's rejection budget, 403 once
    /// and then silence. Returns true when the request may proceed.
    /// </summary>
    private bool HandleVerification(SipInboundAuthenticationOptions authentication, ISipServerTransaction transaction, SipDigestVerification verification)
    {
        Statistics.CountVerification(verification.Status);
        EmitAuthentication(SipAuthenticationDirection.Server, ServerStatus(verification.Status));
        switch (verification.Status)
        {
            case SipDigestVerificationStatus.Valid:
                return true;
            case SipDigestVerificationStatus.Malformed:
                RespondCore(transaction, 400, null);
                return false;
            case SipDigestVerificationStatus.Missing:
            case SipDigestVerificationStatus.StaleNonce:
            case SipDigestVerificationStatus.AlgorithmNotAllowed:
                SendChallenge(authentication, transaction, stale: verification.Status == SipDigestVerificationStatus.StaleNonce);
                return false;
            default:
                if (Limiter.TryTake(SipLimitKind.AuthenticationRejections, transaction.Source.RemoteEndPoint.Address))
                {
                    SendChallenge(authentication, transaction, stale: false);
                }
                else if (Limiter.TryTake(SipLimitKind.StatelessErrors, transaction.Source.RemoteEndPoint.Address))
                {
                    RespondCore(transaction, 403, null);
                }
                else if (transaction is SipServerTransaction concrete)
                {
                    Statistics.CountRateLimited();
                    concrete.Terminate();
                }

                return false;
        }
    }

    private void SendChallenge(SipInboundAuthenticationOptions authentication, ISipServerTransaction transaction, bool stale)
    {
        SipResponse challenge = authentication.Server.CreateChallenge(transaction.Request, authentication.Proxy, stale);
        SipResponse response = transaction.CreateResponse(challenge.StatusCode);
        string header = authentication.Proxy ? SipHeaderNames.ProxyAuthenticate : SipHeaderNames.WwwAuthenticate;
        foreach (string value in challenge.Headers.GetAll(header))
        {
            response.Headers.Add(header, value);
        }

        Decorate(response, transaction.Request);
        Statistics.CountCoreResponse(response.StatusCode);
        EmitAuthentication(SipAuthenticationDirection.Server, SipAuthenticationStatus.Challenged);
        _ = SendSafelyAsync(transaction, response);
    }

    private static SipAuthenticationStatus ServerStatus(SipDigestVerificationStatus status) => status switch
    {
        SipDigestVerificationStatus.Valid => SipAuthenticationStatus.Accepted,
        SipDigestVerificationStatus.Missing => SipAuthenticationStatus.NoCredentials,
        SipDigestVerificationStatus.StaleNonce => SipAuthenticationStatus.Stale,
        SipDigestVerificationStatus.ForeignNonce => SipAuthenticationStatus.ForeignNonce,
        SipDigestVerificationStatus.Replayed => SipAuthenticationStatus.Replayed,
        SipDigestVerificationStatus.UnknownUser => SipAuthenticationStatus.UnknownUser,
        SipDigestVerificationStatus.AlgorithmNotAllowed => SipAuthenticationStatus.UnsupportedAlgorithm,
        _ => SipAuthenticationStatus.Rejected
    };

    /// <summary>Runs a mapped handler off the worker, so a slow handler holds only its own request.</summary>
    private void RunHandler(ISipServerTransaction transaction, SipRequestHandler handler, string? authenticatedUser)
    {
        Interlocked.Increment(ref inFlightHandlers);
        Task task = RunAsync();
        handlerTasks[task] = 0;
        _ = task.ContinueWith(
            static (completed, state) => ((SipStack)state!).handlerTasks.TryRemove(completed, out _),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        async Task RunAsync()
        {
            await Task.Yield();
            CancellationTokenSource? linked = null;
            try
            {
                CancellationToken token = disposal.Token;
                if (transaction.Cancelled.CanBeCanceled)
                {
                    linked = CancellationTokenSource.CreateLinkedTokenSource(disposal.Token, transaction.Cancelled);
                    token = linked.Token;
                }

                await handler(new SipIncomingRequest(transaction, this, authenticatedUser), token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Statistics.CountHandlerFailure();
                if (exception is not OperationCanceledException || !disposal.IsCancellationRequested)
                {
                    SipStackLog.RequestHandlerFailed(Logger, exception, transaction.Request.Method, transaction.Request.CallId);
                }

                RespondIfUnanswered(transaction, 500);
            }
            finally
            {
                linked?.Dispose();
                Interlocked.Decrement(ref inFlightHandlers);
            }
        }
    }

    /// <summary>Sends a core response and counts it.</summary>
    private void RespondCore(ISipServerTransaction transaction, int status, Action<SipResponse>? decorate)
    {
        Statistics.CountCoreResponse(status);
        EmitRejected(RejectReasonOf(status), status);
        Respond(transaction, status, decorate);
    }

    private static SipRejectReason RejectReasonOf(int status) => status switch
    {
        400 => SipRejectReason.Malformed,
        404 or 481 => SipRejectReason.DoesNotExist,
        405 => SipRejectReason.MethodNotAllowed,
        406 => SipRejectReason.NotAcceptable,
        415 => SipRejectReason.UnsupportedMediaType,
        416 => SipRejectReason.UnsupportedUriScheme,
        420 => SipRejectReason.BadExtension,
        501 => SipRejectReason.NotImplemented,
        _ => SipRejectReason.Overloaded
    };

    private void Respond(ISipServerTransaction transaction, int status, Action<SipResponse>? decorate)
    {
        SipResponse response;
        try
        {
            response = transaction.CreateResponse(status);
        }
        catch (Exception exception)
        {
            SipStackLog.ResponseBuildFailed(Logger, exception, status, transaction.Request.Method, transaction.Request.CallId);
            return;
        }

        Decorate(response, transaction.Request);
        decorate?.Invoke(response);
        _ = SendSafelyAsync(transaction, response);
    }

    private void RespondIfUnanswered(ISipServerTransaction transaction, int status)
    {
        if (transaction.LastResponse is null or { IsProvisional: true })
        {
            Respond(transaction, status, null);
        }
    }

    private static async Task SendSafelyAsync(ISipServerTransaction transaction, SipResponse response)
    {
        try
        {
            await transaction.SendResponseAsync(response, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // A final response was already sent (the peer cancelled, or the handler deadline answered 500).
        }
        catch (Exception exception) when (SipTransactionLayer.IsTransportError(exception))
        {
        }
    }

    // ---- unmatched responses: stray 2xx to INVITE ----

    /// <summary>
    /// Acknowledges a 2xx to INVITE that no dialog takes any more (its dialog set already ended) and ends that dialog with
    /// BYE (RFC 3261 section 13.2.2.4; <c>pjsua/pjsua_call.c:6986-7025</c>, <c>lk/outbound.go:699-735</c>).
    /// A retransmission of the same 2xx within 64·T1 is acknowledged again without a second BYE. Only responses whose top
    /// Via carries a branch of ours are considered, within the source's error budget, so a forged 2xx cannot turn the
    /// stack into a reflector.
    /// </summary>
    private bool HandleStrayResponse(SipResponse response)
    {
        if (!response.IsSuccess || response.CSeq.Method != SipMethod.Invite || response.To.Tag is not { Length: > 0 } toTag ||
            response.From.Tag is not { Length: > 0 } fromTag || response.TopVia?.Branch is not { } branch || !IsOurBranch(branch))
        {
            return false;
        }

        if (SipDialog.ReadContact(response, out SipUri? remoteTarget) != ContactRead.Valid || remoteTarget is null ||
            !SipRouteSet.TryFromResponse(response, out SipRouteSet? routeSet))
        {
            return false;
        }

        IPAddress? source = response.Transport?.RemoteEndPoint.Address;
        if (source is not null && !Limiter.TryTake(SipLimitKind.StatelessErrors, source))
        {
            return false;
        }

        string key = response.CallId + "\n" + fromTag + "\n" + toTag;
        long now = Time.GetTimestamp();
        bool first = strayResponses.TryAdd(key, now);
        Statistics.CountStrayResponse();
        _ = AcknowledgeStrayAsync(response, remoteTarget, routeSet, sendBye: first);
        return true;
    }

    private static bool IsOurBranch(string branch) =>
        branch.Length == SipVia.MagicCookie.Length + 26 && branch.StartsWith(SipVia.MagicCookie, StringComparison.Ordinal);

    private async Task AcknowledgeStrayAsync(SipResponse response, SipUri remoteTarget, SipRouteSet routeSet, bool sendBye)
    {
        try
        {
            SipRequest ack = BuildStrayRequest(SipMethod.Ack, response, remoteTarget, routeSet, response.CSeq.Number, out SipUri nextHop);
            await Transactions.SendAckAsync(ack, new SipSendOptions { NextHop = nextHop }, disposal.Token).ConfigureAwait(false);
            if (!sendBye)
            {
                return;
            }

            SipRequest bye = BuildStrayRequest(SipMethod.Bye, response, remoteTarget, routeSet, response.CSeq.Number + 1, out nextHop);
            bye.Headers.Add(SipHeaderNames.Reason, "SIP;cause=200;text=\"Call completed elsewhere\"");
            _ = Transactions.SendRequest(bye, new SipSendOptions { NextHop = nextHop });
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException || SipTransactionLayer.IsTransportError(exception))
        {
        }
        catch (Exception exception)
        {
            SipStackLog.StrayResponseAckFailed(Logger, exception, response.CallId);
        }
    }

    private SipRequest BuildStrayRequest(SipMethod method, SipResponse response, SipUri remoteTarget, SipRouteSet routeSet, uint cseq, out SipUri nextHop)
    {
        var request = SipRequest.Create(method, remoteTarget, response.From, response.To, response.CallId, new SipCSeq(cseq, method));
        request.Headers.Add(SipHeaderNames.UserAgent, Options.UserAgent);
        nextHop = routeSet.Apply(request, remoteTarget);
        return request;
    }

    // ---- connections and housekeeping ----

    private void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason)
    {
        foreach (SipRegistration registration in registrations.Keys)
        {
            registration.OnConnectionClosed(connection.Id);
        }
    }

    private void Sweep()
    {
        Limiter.Sweep();
        long now = Time.GetTimestamp();
        TimeSpan lifetime = Timers.T1 * 64;
        foreach ((string key, long added) in strayResponses)
        {
            if (Time.GetElapsedTime(added, now) >= lifetime)
            {
                strayResponses.TryRemove(key, out _);
            }
        }
    }

    /// <summary>The transaction user (RFC 3261 section 17): the dialog layer first, then the stack's out-of-dialog path.</summary>
    private sealed class TransactionUser(SipStack stack) : ISipTransactionUser
    {
        public void OnRequest(ISipServerTransaction transaction) => stack.OnRequest(transaction);

        public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction) => stack.Dialogs.OnAck(ack, inviteTransaction);

        public bool OnUnmatchedResponse(SipResponse response) =>
            stack.Dialogs.OnUnmatchedResponse(response) || stack.HandleStrayResponse(response);

        public void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure)
        {
            if (!stack.Dialogs.TryHandleServerTransactionFailed(transaction, failure) && failure != SipServerTransactionFailure.AckTimeout)
            {
                SipStackLog.ResponseUndeliverable(stack.Logger, transaction.Request.Method, transaction.Request.CallId, failure);
            }
        }
    }
}

/// <summary>The outcome of <see cref="SipStack.SendAuthenticatedAsync"/>: the final response, its transaction, and the request as last sent.</summary>
internal readonly record struct SipAuthenticatedResult(SipResponse Response, ISipClientTransaction Transaction, SipRequest Request);
