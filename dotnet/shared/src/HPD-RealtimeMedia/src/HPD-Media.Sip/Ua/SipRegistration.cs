#nullable enable

using System.Globalization;
using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Whether a registration registers the public address its registrar saw instead of its own.</summary>
public enum SipContactRewrite
{
    /// <summary>
    /// When the 2xx's top Via <c>received</c>/<c>rport</c> differ from the Contact's host and port on UDP, register the public
    /// address and remove the old binding in the same REGISTER, at most twice per registration. Never for TCP/TLS (the
    /// registrar reaches us over the connection) or a listener with a configured public host.
    /// </summary>
    Auto = 0,

    /// <summary>Always register the advertised address.</summary>
    Never = 1
}

/// <summary>The state of a <see cref="SipRegistration"/>.</summary>
public enum SipRegistrationState
{
    /// <summary>Created, not started.</summary>
    Idle = 0,

    /// <summary>A REGISTER is in progress and no binding is known to be in place.</summary>
    Registering = 1,

    /// <summary>The registrar holds our binding; refreshes keep it (a refresh in progress stays Registered).</summary>
    Registered = 2,

    /// <summary>The last attempt failed; a retry is scheduled with backoff.</summary>
    Failed = 3,

    /// <summary>The REGISTER removing our binding is in progress.</summary>
    Unregistering = 4,

    /// <summary>Our binding was removed (or never existed) and nothing more is sent.</summary>
    Unregistered = 5
}

/// <summary>Configures a registration (RFC 3261 section 10).</summary>
public sealed record SipRegistrationOptions
{
    /// <summary>Gets the Request-URI of the REGISTER, normally <c>sip:domain</c>.</summary>
    public required SipUri Registrar { get; init; }

    /// <summary>Gets the address of record: the To, and with a tag the From, of every REGISTER.</summary>
    public required SipNameAddress AddressOfRecord { get; init; }

    /// <summary>Gets the credentials answering the registrar's (or proxy's) challenges, or null.</summary>
    public SipCredentials? Credentials { get; init; }

    /// <summary>Gets the requested binding lifetime, whole seconds; a 423 raises it to the registrar's Min-Expires.</summary>
    public TimeSpan Expires { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets the fraction of the granted lifetime after which the binding is refreshed, at least 5 s before it expires
    /// (<c>re/sipreg/reg.c:496</c>: 90 %).
    /// </summary>
    public double RefreshRatio { get; init; } = 0.9;

    /// <summary>Gets the only transport to register over, or null for RFC 3263 selection among the listeners' transports.</summary>
    public SipTransportProtocol? Transport { get; init; }

    /// <summary>Gets the outbound proxy (edge proxy) to send through, or null for the stack's.</summary>
    public SipUri? OutboundProxy { get; init; }

    /// <summary>Gets whether the Contact follows the public address the registrar saw (NAT).</summary>
    public SipContactRewrite ContactRewrite { get; init; } = SipContactRewrite.Auto;

    /// <summary>
    /// Gets the RFC 5626 instance identifier (<c>urn:uuid:...</c>, with or without angle brackets), or null. With
    /// <see cref="RegId"/> it enables client outbound: <c>+sip.instance</c>, <c>reg-id</c>, <c>ob</c>,
    /// <c>Supported: outbound, path</c>, and Flow-Timer keep-alives.
    /// </summary>
    public string? InstanceId { get; init; }

    /// <summary>Gets the RFC 5626 <c>reg-id</c> (1 or more), or null; set together with <see cref="InstanceId"/>.</summary>
    public int? RegId { get; init; }

    /// <summary>Gets when the flow sends keep-alives.</summary>
    public SipKeepAliveMode KeepAlive { get; init; } = SipKeepAliveMode.Auto;

    /// <summary>Gets extra Contact header parameters (feature tags, <c>q</c>).</summary>
    public IReadOnlyList<SipParameter> ContactParameters { get; init; } = [];

    /// <summary>Gets a callback that adjusts each REGISTER before it is sent (extra headers), or null.</summary>
    public Action<SipRequest>? Decorate { get; init; }

    internal bool UsesOutbound => InstanceId is not null && RegId is not null;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Registrar, nameof(Registrar));
        ArgumentNullException.ThrowIfNull(AddressOfRecord, nameof(AddressOfRecord));
        if (!Registrar.IsSip)
        {
            throw new ArgumentException("The registrar must be a sip or sips URI.", nameof(Registrar));
        }

        if (!AddressOfRecord.Uri.IsSip)
        {
            throw new ArgumentException("The address of record must be a sip or sips URI.", nameof(AddressOfRecord));
        }

        if (Expires < TimeSpan.FromSeconds(1) || Expires.Ticks % TimeSpan.TicksPerSecond != 0 || Expires.TotalSeconds > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(Expires), Expires, "Expires must be whole seconds, at least 1.");
        }

        if (RefreshRatio is <= 0 or >= 1 || double.IsNaN(RefreshRatio))
        {
            throw new ArgumentOutOfRangeException(nameof(RefreshRatio), RefreshRatio, "The refresh ratio must be between 0 and 1.");
        }

        if (OutboundProxy is { IsSip: false })
        {
            throw new ArgumentException("The outbound proxy must be a sip or sips URI.", nameof(OutboundProxy));
        }

        if ((InstanceId is null) != (RegId is null))
        {
            throw new ArgumentException("InstanceId and RegId enable RFC 5626 outbound together; set both or neither.", nameof(InstanceId));
        }

        if (InstanceId is not null && (string.IsNullOrWhiteSpace(InstanceId) || InstanceId.AsSpan().IndexOfAny("\"\r\n ") >= 0))
        {
            throw new ArgumentException("The instance identifier must be a URN without quotes or spaces.", nameof(InstanceId));
        }

        if (RegId is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(RegId), RegId, "The reg-id must be 1 or more.");
        }

        if (!Enum.IsDefined(KeepAlive) || !Enum.IsDefined(ContactRewrite))
        {
            throw new ArgumentException("Unknown keep-alive or contact rewrite mode.");
        }

        ArgumentNullException.ThrowIfNull(ContactParameters, nameof(ContactParameters));
        Credentials?.Validate(nameof(Credentials));
    }
}

/// <summary>Thrown by <see cref="SipRegistration.StartAsync"/> when an attempt fails; the registration keeps retrying with backoff.</summary>
public sealed class SipRegistrationException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="statusCode">The final status of the attempt (a synthesized 408 or 503 for timeouts and transport failures).</param>
    /// <param name="message">The message.</param>
    /// <param name="response">The final response, or null.</param>
    /// <param name="innerException">The authentication failure or other cause, or null.</param>
    public SipRegistrationException(int statusCode, string message, SipResponse? response = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Response = response;
    }

    /// <summary>Gets the final status of the failed attempt.</summary>
    public int StatusCode { get; }

    /// <summary>Gets the final response, or null.</summary>
    public SipResponse? Response { get; }

    /// <summary>Gets the authentication failure when the credentials were rejected, or null.</summary>
    public SipAuthenticationFailedException? AuthenticationFailure => InnerException as SipAuthenticationFailedException;
}

/// <summary>
/// A registration of one Contact with a registrar (RFC 3261 section 10): register,
/// refresh, recover, and unregister, with digest authentication, Min-Expires, NAT Contact rewrite, RFC 5626 outbound,
/// Service-Route, and keep-alives on the registration flow (<see cref="SipRegistrationOptions.KeepAlive"/>).
/// </summary>
/// <remarks>
/// <para>
/// One Call-ID for the registration's life and CSeq + 1 per REGISTER (<c>pjua/sip_reg.c:541-547</c>). The binding is
/// refreshed at <see cref="SipRegistrationOptions.RefreshRatio"/> of the granted lifetime, no later than 5 s before it
/// expires. Failures (transport, timeout, 5xx, 403, 404, rejected credentials) retry after
/// <c>min(1800, 30·2^min(n, 6))</c> s × uniform(0.5, 1.0) (<c>re/sipreg/reg.c:178-181</c>), or the Retry-After of a 500/503
/// when larger. Targets fail over in RFC 3263 order on transport errors, timeouts, and 503; the flow that succeeded is
/// kept for refreshes. A pinned connection that closes or a keep-alive that fails re-registers at once.
/// </para>
/// <para>All work runs on one sequential loop, so attempts never overlap; timers and callbacks only post to it.</para>
/// <para>
/// The registration logs under <c>HPD.Media.Sip.SipRegistration</c> through the stack's
/// <see cref="SipStackOptions.LoggerFactory"/>: each failed attempt and its retry delay at Debug, every third failure in a
/// row as a warning naming the domain of the address of record (not its user part).
/// </para>
/// </remarks>
public sealed class SipRegistration : IAsyncDisposable
{
    private static readonly TimeSpan MinimumRefreshMargin = TimeSpan.FromSeconds(5);

    private readonly SipStack stack;
    private readonly SipRegistrationOptions options;
    private readonly ILogger logger;
    private readonly SipStateBroadcast<SipRegistrationState> state = new(SipRegistrationState.Idle);
    private readonly Channel<Command> commands = Channel.CreateUnbounded<Command>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SipDigestClient? digest;
    private readonly string callId;
    private readonly string fromTag;
    private readonly ITimer timer;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private Task? loop;
    private uint cseq;
    private TimeSpan requestedExpires;
    private SipUri? contact;
    private SipUri? publicContact;
    private SipUri? staleContact;
    private SipUri? originalContact;
    private int rewrites;
    private int failures;
    private int consecutive423;
    private SipTarget? flowTarget;
    private string? flowConnectionId;
    private SipTransportInfo? flowTransport;
    private bool natDetected;
    private bool outboundNegotiated;
    private TimeSpan? flowTimer;
    private SipKeepAlive? keepAlive;
    private KeepAliveKey? keepAliveKey;
    private TaskCompletionSource? pendingStart;
    private TimeSpan? granted;
    private IReadOnlyList<SipNameAddress> serviceRoute = [];
    private SipResponse? lastResponse;
    private int disposed;

    internal SipRegistration(SipStack stack, SipRegistrationOptions options)
    {
        options.Validate();
        this.stack = stack;
        this.options = options;
        logger = stack.RegistrationLogger;
        digest = options.Credentials is { } credentials ? new SipDigestClient(credentials) : null;
        callId = SipDialogId.CreateCallId(null);
        fromTag = SipDialogId.CreateTag();
        cseq = SipDialogId.CreateInitialCSeq();
        requestedExpires = options.Expires;
        timer = stack.Time.CreateTimer(static s => ((SipRegistration)s!).Post(new Command(CommandKind.Register)), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        stack.Statistics.RegistrationStateChanged(null, SipRegistrationState.Idle);
    }

    /// <summary>Gets the current state.</summary>
    public SipRegistrationState State => state.Current;

    /// <summary>Gets the lifetime the registrar granted in the last 2xx, or null before the first.</summary>
    public TimeSpan? Granted
    {
        get
        {
            lock (gate)
            {
                return granted;
            }
        }
    }

    /// <summary>Gets the Contact URI registered (or being registered), or null before the first attempt.</summary>
    public SipUri? Contact
    {
        get
        {
            lock (gate)
            {
                return contact;
            }
        }
    }

    /// <summary>Gets the Service-Route of the last 2xx (RFC 3608), to preload on requests made on behalf of this registration.</summary>
    public IReadOnlyList<SipNameAddress> ServiceRoute
    {
        get
        {
            lock (gate)
            {
                return serviceRoute;
            }
        }
    }

    /// <summary>Gets the last final response, or null.</summary>
    public SipResponse? LastResponse
    {
        get
        {
            lock (gate)
            {
                return lastResponse;
            }
        }
    }

    /// <summary>Gets a value indicating whether the registrar saw a different source address than our Contact (NAT).</summary>
    public bool BehindNat
    {
        get
        {
            lock (gate)
            {
                return natDetected;
            }
        }
    }

    /// <summary>Gets a value indicating whether the registrar confirmed RFC 5626 outbound (<c>Require: outbound</c>).</summary>
    public bool OutboundNegotiated
    {
        get
        {
            lock (gate)
            {
                return outboundNegotiated;
            }
        }
    }

    /// <summary>Gets or sets the uniform [0, 1) source of backoff jitter (deterministic in tests).</summary>
    internal Func<double> JitterSource { get; set; } = Random.Shared.NextDouble;

    /// <summary>Gets the keep-alive flow running for the registration, or null (tests).</summary>
    internal SipKeepAlive? KeepAliveFlow
    {
        get
        {
            lock (gate)
            {
                return keepAlive;
            }
        }
    }

    /// <summary>Gets the number of consecutive failures (tests).</summary>
    internal int Failures => Volatile.Read(ref failures);

    /// <summary>
    /// Reads the current state, then every change (broadcast, starts at the current state); ends when the
    /// registration is disposed.
    /// </summary>
    public IAsyncEnumerable<SipRegistrationState> ReadStateChangesAsync(CancellationToken cancellationToken = default) =>
        state.ReadAllAsync(cancellationToken);

    /// <summary>
    /// Registers and waits for the outcome of the attempt: completes when the binding is in place, or throws
    /// <see cref="SipRegistrationException"/> when it fails (the registration keeps retrying with backoff in the background).
    /// Calling it while registered completes at once.
    /// </summary>
    /// <param name="cancellationToken">Abandons the wait; the registration continues.</param>
    /// <exception cref="SipRegistrationException">The attempt failed.</exception>
    /// <exception cref="ObjectDisposedException">The registration was disposed.</exception>
    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (State == SipRegistrationState.Registered)
        {
            return;
        }

        Task wait;
        lock (gate)
        {
            pendingStart ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = pendingStart.Task;
            loop ??= Task.Run(RunAsync);
        }

        Post(new Command(CommandKind.Register, Restart: true));
        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes our binding (<c>Expires: 0</c> with our Contact only, never <c>Contact: *</c>, so other devices of the address
    /// of record stay registered) and stops refreshing. A later <see cref="StartAsync"/> registers again.
    /// </summary>
    public async ValueTask UnregisterAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            loop ??= Task.Run(RunAsync);
        }

        Post(new Command(CommandKind.Unregister, done));
        await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Unregisters (bounded by 64·T1), stops the keep-alive and timers, and ends every state reader.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Task? running;
        lock (gate)
        {
            running = loop;
        }

        if (running is not null)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(new Command(CommandKind.Unregister, done));
            await Task.WhenAny(done.Task, Task.Delay(stack.Timers.T1 * 64, stack.Time)).ConfigureAwait(false);
        }

        stopping.Cancel();
        commands.Writer.TryComplete();
        if (running is not null)
        {
            try
            {
                await running.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        timer.Dispose();
        StopKeepAlive();
        lock (gate)
        {
            pendingStart?.TrySetException(new ObjectDisposedException(nameof(SipRegistration)));
            pendingStart = null;
        }

        SipRegistrationState last = state.Current;
        state.Complete();
        stack.Statistics.RegistrationStateChanged(last, null);
        stack.Forget(this);
        stopping.Dispose();
    }

    /// <summary>
    /// Creates send options for out-of-dialog requests made on behalf of this registration: the outbound proxy
    /// and the Service-Route as preloaded route, the credentials, and the registration's flow connection when RFC 5626
    /// outbound is negotiated or the flow is a connection.
    /// </summary>
    public SipSendOptions CreateSendOptions()
    {
        lock (gate)
        {
            var route = new List<SipUri>();
            if ((options.OutboundProxy ?? stack.Options.OutboundProxy) is { } proxy)
            {
                route.Add(proxy);
            }

            foreach (SipNameAddress hop in serviceRoute)
            {
                route.Add(hop.Uri);
            }

            return new SipSendOptions
            {
                Credentials = options.Credentials,
                Route = route.Count == 0 ? null : route,
                ConnectionId = flowConnectionId
            };
        }
    }

    // ---- notifications from the stack ----

    internal void OnConnectionClosed(string connectionId)
    {
        bool pinned;
        lock (gate)
        {
            pinned = flowConnectionId == connectionId;
        }

        if (pinned)
        {
            Post(new Command(CommandKind.FlowFailed, LostConnectionId: connectionId));
        }
    }

    private void OnKeepAliveFailed(SipKeepAlive flow, SipKeepAliveFailure failure)
    {
        stack.Statistics.CountKeepAliveFailure();
        SipRegistrationLog.KeepAliveFailed(logger, Domain, flow.Options.RemoteEndPoint, failure);
        Post(new Command(CommandKind.FlowFailed, LostConnectionId: flow.Options.ConnectionId));
    }

    private void Post(Command command)
    {
        if (!commands.Writer.TryWrite(command))
        {
            command.Done?.TrySetResult();
        }
    }

    // ---- the loop ----

    private async Task RunAsync()
    {
        CancellationToken token = stopping.Token;
        try
        {
            await foreach (Command command in commands.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    switch (command.Kind)
                    {
                        case CommandKind.Register when State is not (SipRegistrationState.Unregistering or SipRegistrationState.Unregistered) || command.Restart:
                            await RegisterAsync(token).ConfigureAwait(false);
                            break;
                        case CommandKind.FlowFailed when State is SipRegistrationState.Registered or SipRegistrationState.Registering or SipRegistrationState.Failed:
                            lock (gate)
                            {
                                // One lost connection is reported by its close and by its keep-alive: once the
                                // registration runs on another connection, the second report is about the past.
                                if (command.LostConnectionId is { } lost && flowConnectionId is { } current && lost != current)
                                {
                                    break;
                                }

                                flowConnectionId = null;
                                flowTarget = null;
                            }

                            StopKeepAlive();
                            await RegisterAsync(token).ConfigureAwait(false);
                            break;
                        case CommandKind.Unregister:
                            await UnregisterCoreAsync(token).ConfigureAwait(false);
                            break;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    command.Done?.TrySetResult();
                    throw;
                }
                catch (Exception exception)
                {
                    SipRegistrationLog.RegistrationFaulted(logger, exception, Domain);
                }

                command.Done?.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task RegisterAsync(CancellationToken token)
    {
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (State is SipRegistrationState.Idle or SipRegistrationState.Unregistered)
        {
            SetState(SipRegistrationState.Registering);
        }

        // Each pass sends one REGISTER (with failover across targets); 423 and a Contact rewrite run another pass at once.
        while (true)
        {
            Attempt attempt = await SendRegisterAsync(requestedExpires, removeOnly: false, token).ConfigureAwait(false);
            Next next = Evaluate(attempt);
            if (next == Next.Again)
            {
                continue;
            }

            return;
        }
    }

    private async Task UnregisterCoreAsync(CancellationToken token)
    {
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        StopKeepAlive();
        bool bound;
        lock (gate)
        {
            bound = contact is not null && State is SipRegistrationState.Registered or SipRegistrationState.Registering or SipRegistrationState.Failed;
        }

        if (bound)
        {
            SetState(SipRegistrationState.Unregistering);
            try
            {
                Attempt attempt = await SendRegisterAsync(TimeSpan.Zero, removeOnly: true, token).ConfigureAwait(false);
                lock (gate)
                {
                    lastResponse = attempt.Response ?? lastResponse;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                SipRegistrationLog.UnregistrationFailed(logger, exception, Domain);
            }
        }

        lock (gate)
        {
            granted = null;
            flowConnectionId = null;
            flowTarget = null;
            publicContact = null;
            staleContact = null;
            originalContact = null;
            rewrites = 0;
            failures = 0;
        }

        SetState(SipRegistrationState.Unregistered);
        lock (gate)
        {
            pendingStart?.TrySetException(new SipRegistrationException(0, "The registration was unregistered before it completed."));
            pendingStart = null;
        }
    }

    /// <summary>Sends one REGISTER, failing over across resolved targets (RFC 3263 section 4.3) unless a flow is pinned.</summary>
    private async Task<Attempt> SendRegisterAsync(TimeSpan expires, bool removeOnly, CancellationToken token)
    {
        IReadOnlyList<SipTarget> targets;
        string? connectionId;
        lock (gate)
        {
            connectionId = flowConnectionId;
            targets = flowTarget is { } pinned ? [pinned] : [];
        }

        if (connectionId is not null && (!stack.Transport.TryGetConnection(connectionId, out SipStreamConnection? connection) || !connection.IsOpen))
        {
            connectionId = null;
        }

        if (targets.Count == 0)
        {
            try
            {
                targets = await ResolveAsync(token).ConfigureAwait(false);
            }
            catch (SipResolutionException exception)
            {
                return new Attempt(null, null, null, new SipRegistrationException(503, $"The registrar could not be resolved: {exception.Message}", null, exception));
            }
        }

        Attempt last = default;
        foreach (SipTarget target in targets)
        {
            token.ThrowIfCancellationRequested();
            SipUri contactUri;
            SipUri? stale;
            lock (gate)
            {
                contactUri = publicContact ?? WithOutbound(stack.CreateContactUri(options.AddressOfRecord.Uri.User, NextHopUri(), target));
                stale = removeOnly ? null : staleContact;
                if (!removeOnly)
                {
                    contact = contactUri;
                }
                else
                {
                    contactUri = contact ?? contactUri;
                }
            }

            SipRequest request = BuildRegister(contactUri, stale, expires);
            SipSendOptions send = stack.PrepareOutOfDialog(request, ProxyRoute(), null) with
            {
                Target = target,
                ConnectionId = connectionId,
                Transport = null
            };

            SipAuthenticatedResult result;
            try
            {
                result = await stack.SendAuthenticatedAsync(request, send, digest, NextRegister, token).ConfigureAwait(false);
            }
            catch (SipAuthenticationFailedException exception)
            {
                return new Attempt(null, null, contactUri, new SipRegistrationException(exception.StatusCode, exception.Message, null, exception));
            }

            SipResponse response = result.Response;
            last = new Attempt(response, result.Transaction, contactUri, null) { Target = target };
            bool failover = result.Transaction.Failure != SipClientTransactionFailure.None || response.StatusCode == 503;
            if (!failover)
            {
                return last;
            }

            TimeSpan? retryAfter = response.Headers.TryGet(SipHeaderFields.RetryAfter, out SipRetryAfter? after) ? TimeSpan.FromSeconds(after.Seconds) : null;
            stack.Resolver.ReportFailure(target, retryAfter);
            connectionId = null;
        }

        return last;
    }

    private async Task<IReadOnlyList<SipTarget>> ResolveAsync(CancellationToken token)
    {
        SipUri nextHop = NextHopUri();
        IReadOnlyList<SipTransportProtocol> available = options.Transport is { } only
            ? [only]
            : stack.Listeners.Select(static listener => listener.Protocol).Distinct().ToArray();
        IReadOnlyList<SipTarget> targets = await stack.Resolver.ResolveAsync(
            nextHop,
            new SipResolveRequest(available, options.Registrar.IsSecure || nextHop.IsSecure),
            token).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            throw new SipResolutionException(SipResolutionFailure.NotFound, nextHop.Host, "The registrar resolved to no target.");
        }

        return targets;
    }

    private SipUri NextHopUri() => (options.OutboundProxy ?? stack.Options.OutboundProxy) is { } proxy
        ? proxy
        : options.Registrar;

    private SipSendOptions ProxyRoute() => (options.OutboundProxy ?? stack.Options.OutboundProxy) is { } proxy
        ? new SipSendOptions { Route = [proxy] }
        : new SipSendOptions();

    private SipUri WithOutbound(SipUri uri) => options.UsesOutbound ? uri.WithParameter("ob", null) : uri;

    private SipRequest BuildRegister(SipUri contactUri, SipUri? stale, TimeSpan expires)
    {
        uint number;
        lock (gate)
        {
            number = ++cseq;
        }

        SipNameAddress aor = options.AddressOfRecord;
        var to = new SipNameAddress(aor.Uri, aor.DisplayName);
        SipRequest request = SipRequest.Create(SipMethod.Register, options.Registrar, to.WithTag(fromTag), to, callId, new SipCSeq(number, SipMethod.Register));
        request.Headers.Add(SipHeaderNames.UserAgent, stack.Options.UserAgent);
        string seconds = ((uint)expires.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        request.Headers.Add(SipHeaderNames.Contact, ContactValue(contactUri, seconds));
        if (stale is not null && !stale.Equals(contactUri))
        {
            // The old binding goes in the same REGISTER as the new one (re/sipreg/reg.c:396-405).
            request.Headers.Add(SipHeaderNames.Contact, ContactValue(stale, "0"));
        }

        request.Headers.Add(SipHeaderNames.Expires, seconds);
        if (options.UsesOutbound)
        {
            request.Headers.Add(SipHeaderNames.Supported, "outbound, path");
        }

        options.Decorate?.Invoke(request);
        return request;
    }

    private string ContactValue(SipUri uri, string expires)
    {
        SipNameAddress address = new SipNameAddress(uri).WithParameter("expires", expires);
        foreach (SipParameter parameter in options.ContactParameters)
        {
            address = address.WithParameter(parameter.Name, parameter.Value);
        }

        if (options.UsesOutbound)
        {
            string instance = options.InstanceId!.Trim('<', '>');
            address = address
                .WithParameter("reg-id", options.RegId!.Value.ToString(CultureInfo.InvariantCulture))
                .WithParameter("+sip.instance", "\"<" + instance + ">\"");
        }

        return address.ToString();
    }

    private SipRequest NextRegister(SipRequest previous)
    {
        uint number;
        lock (gate)
        {
            number = ++cseq;
        }

        SipRequest retry = previous.Clone();
        retry.Headers.Remove(SipHeaderNames.Via);
        retry.Headers.Set(SipHeaderNames.CSeq, new SipCSeq(number, SipMethod.Register).ToString());
        return retry;
    }

    // ---- outcomes ----

    private Next Evaluate(Attempt attempt)
    {
        if (attempt.Error is { } error)
        {
            if (error.AuthenticationFailure is not null)
            {
                digest?.Clear();
            }

            Fail(error, null);
            return Next.Done;
        }

        SipResponse response = attempt.Response!;
        lock (gate)
        {
            lastResponse = response;
        }

        if (response.IsSuccess)
        {
            return OnSuccess(attempt, response);
        }

        if (response.StatusCode == 423)
        {
            consecutive423++;
            if (consecutive423 <= 2)
            {
                // 423: retry with Min-Expires (pjua/sip_reg.c:1581-1669); without it, double the request (SIPSorcery).
                requestedExpires = response.Headers.TryGet(SipHeaderFields.MinExpires, out uint minimum) && minimum > requestedExpires.TotalSeconds
                    ? TimeSpan.FromSeconds(minimum)
                    : requestedExpires * 2;
                return Next.Again;
            }
        }

        if (response.StatusCode is 401 or 403 or 407)
        {
            // The challenge state is reset so the next attempt starts fresh (re/sipreg/reg.c:330-332).
            digest?.Clear();
        }

        Fail(new SipRegistrationException(response.StatusCode, $"REGISTER failed: {response.StatusCode} {response.ReasonPhrase}.", response), response);
        return Next.Done;
    }

    private Next OnSuccess(Attempt attempt, SipResponse response)
    {
        consecutive423 = 0;
        SipUri sent = attempt.Contact!;
        SipTransportInfo? transport = attempt.Transaction?.Transport;
        SipTransportProtocol protocol = transport?.Protocol ?? attempt.Target?.Protocol ?? SipTransportProtocol.Udp;

        // NAT: the registrar saw another source than our Contact (re/sipreg/reg.c:71-134; pjsua_acc.c:2424).
        SipVia? via = response.TopVia;
        bool natSeen = false;
        string? publicHost = null;
        int publicPort = 0;
        if (via is not null)
        {
            int ourPort = sent.Port ?? SipTransportNames.DefaultPort(protocol);
            publicHost = via.Received ?? sent.Host;
            publicPort = via.Rport ?? ourPort;
            natSeen = !HostsEqual(publicHost, sent.Host) || publicPort != ourPort;
        }

        bool rewrite;
        lock (gate)
        {
            // A Contact we already rewrote to the public address means NAT even when the registrar now sees what we sent.
            natDetected = natSeen || (publicContact is not null && publicContact.Equals(sent));
            rewrite = natSeen && options.ContactRewrite == SipContactRewrite.Auto && protocol == SipTransportProtocol.Udp &&
                      rewrites < 2 && !ListenerHasPublicHost(transport);
            if (rewrite)
            {
                rewrites++;
                staleContact = sent;
                originalContact ??= sent;
                publicContact = WithOutbound(SipStack.ContactUri(sent.User, publicHost!, publicPort, protocol, sent.IsSecure));
            }
        }

        if (rewrite)
        {
            return Next.Again;
        }

        IReadOnlyList<SipContact> bindings = response.Contact;
        SipContact? ours = FindOurBinding(bindings, sent);
        SipUri? previous;
        lock (gate)
        {
            previous = originalContact;
        }

        // After a Contact rewrite, a registrar that stores the source address it saw (Asterisk rewrite_contact=yes keeps
        // the original in x-ast-orig-host) goes on listing the Contact of our first REGISTER. That binding is ours: take
        // its lifetime, on the rewrite's 2xx and on every refresh after it. Any other list after a rewrite falls back to Expires, as pjsip (pjsip-ua/sip_reg.c:1099-1273) and
        // libre (re/src/sipreg/reg.c:225-266) do.
        bool afterRewrite = previous is not null;
        if (ours is null && afterRewrite)
        {
            ours = FindOurBinding(bindings, previous!);
        }

        if (bindings.Count > 0 && ours is null && !afterRewrite)
        {
            Fail(new SipRegistrationException(response.StatusCode, "The registrar's 2xx lists bindings but not ours.", response), response);
            return Next.Done;
        }

        uint seconds = ours?.Expires ??
                       (response.Headers.TryGet(SipHeaderFields.Expires, out uint header) ? header : (uint)requestedExpires.TotalSeconds);
        if (seconds == 0)
        {
            Fail(new SipRegistrationException(response.StatusCode, "The registrar granted no lifetime to our binding.", response), response);
            return Next.Done;
        }

        TimeSpan lifetime = TimeSpan.FromSeconds(seconds);
        bool outbound = options.UsesOutbound && response.Headers.TryGet(SipHeaderFields.Require, out IReadOnlyList<string>? required) &&
                        required.Contains("outbound", StringComparer.OrdinalIgnoreCase);
        TimeSpan? flow = response.Headers.Get(SipHeaderNames.FlowTimer) is { } flowValue &&
                         uint.TryParse(flowValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint flowSeconds) && flowSeconds > 0
            ? TimeSpan.FromSeconds(flowSeconds)
            : null;
        TaskCompletionSource? start;
        lock (gate)
        {
            granted = lifetime;
            serviceRoute = response.Headers.TryGet(SipHeaderFields.ServiceRoute, out IReadOnlyList<SipNameAddress>? routes) ? routes : [];
            staleContact = null;
            outboundNegotiated = outbound;
            flowTimer = flow;
            flowTarget = attempt.Target;
            flowTransport = transport;
            flowConnectionId = transport?.ConnectionId;
            failures = 0;
            start = pendingStart;
            pendingStart = null;
        }

        stack.Statistics.CountRegistrationSuccess();
        SipRegistrationLog.Registered(logger, options.AddressOfRecord.Uri, lifetime);
        SetState(SipRegistrationState.Registered);
        UpdateKeepAlive();
        timer.Change(RefreshDelay(lifetime), Timeout.InfiniteTimeSpan);
        start?.TrySetResult();

        // A connection that closed after it carried the 2xx, before the flow was recorded above, was not reported as ours.
        if (transport?.ConnectionId is { } used && (!stack.Transport.TryGetConnection(used, out SipStreamConnection? connection) || !connection.IsOpen))
        {
            Post(new Command(CommandKind.FlowFailed, LostConnectionId: used));
        }

        return Next.Done;
    }

    private SipContact? FindOurBinding(IReadOnlyList<SipContact> bindings, SipUri sent)
    {
        string? instance = options.InstanceId?.Trim('<', '>');
        foreach (SipContact binding in bindings)
        {
            if (binding.Address is not { } address)
            {
                continue;
            }

            if (address.Uri.Equals(sent))
            {
                return binding;
            }

            if (instance is not null && address.Parameters.GetUnquoted("+sip.instance") is { } theirs &&
                string.Equals(theirs.Trim('<', '>'), instance, StringComparison.OrdinalIgnoreCase))
            {
                return binding;
            }
        }

        return null;
    }

    private void Fail(SipRegistrationException error, SipResponse? response)
    {
        int count = Interlocked.Increment(ref failures);
        stack.Statistics.CountRegistrationFailure();
        StopKeepAlive();
        TaskCompletionSource? start;
        lock (gate)
        {
            start = pendingStart;
            pendingStart = null;
            flowConnectionId = null;
            if (error.StatusCode is 408 or 503 || response is null)
            {
                flowTarget = null;
            }
        }

        SetState(SipRegistrationState.Failed);
        TimeSpan delay = Backoff(count);
        if (response is { StatusCode: 500 or 503 } && response.Headers.TryGet(SipHeaderFields.RetryAfter, out SipRetryAfter? retryAfter) &&
            TimeSpan.FromSeconds(retryAfter.Seconds) > delay)
        {
            delay = TimeSpan.FromSeconds(retryAfter.Seconds);
        }

        SipRegistrationLog.RetryScheduled(logger, options.AddressOfRecord.Uri, error.StatusCode, count, delay);
        if (count % 3 == 0)
        {
            SipRegistrationLog.RegistrationFailingRepeatedly(logger, Domain, count, error.StatusCode, delay);
        }

        if (Volatile.Read(ref disposed) == 0)
        {
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }

        start?.TrySetException(error);
    }

    /// <summary>The failure backoff: <c>min(1800, 30·2^min(n, 6))</c> s × uniform(0.5, 1.0) (<c>re/sipreg/reg.c:178-181</c>).</summary>
    internal TimeSpan Backoff(int failureCount)
    {
        double seconds = Math.Min(1800, 30 * (1 << Math.Min(failureCount, 6)));
        double factor = 0.5 + (0.5 * Math.Clamp(JitterSource(), 0.0, 1.0));
        return TimeSpan.FromSeconds(seconds * factor);
    }

    /// <summary>The refresh delay: <see cref="SipRegistrationOptions.RefreshRatio"/> of the lifetime, at least 5 s before expiry.</summary>
    internal TimeSpan RefreshDelay(TimeSpan lifetime)
    {
        TimeSpan byRatio = lifetime * options.RefreshRatio;
        TimeSpan byMargin = lifetime - MinimumRefreshMargin;
        TimeSpan delay = byRatio < byMargin ? byRatio : byMargin;
        return delay > TimeSpan.Zero ? delay : lifetime / 2;
    }

    // ---- keep-alive policy (design 4.6, decision 12) ----

    private void UpdateKeepAlive()
    {
        KeepAliveKey? wanted = null;
        lock (gate)
        {
            if (options.KeepAlive != SipKeepAliveMode.Never && flowTransport is { } transport)
            {
                bool stream = transport.Protocol != SipTransportProtocol.Udp;
                if (outboundNegotiated)
                {
                    wanted = new KeepAliveKey(transport.Protocol, transport.RemoteEndPoint, transport.ConnectionId,
                        stream ? SipKeepAliveKind.Crlf : SipKeepAliveKind.Stun, flowTimer, Jitter: true);
                }
                else if (stream || options.KeepAlive == SipKeepAliveMode.Always || natDetected)
                {
                    wanted = new KeepAliveKey(transport.Protocol, transport.RemoteEndPoint, transport.ConnectionId, SipKeepAliveKind.Crlf, null, Jitter: false);
                }
            }

            if (wanted == keepAliveKey && (keepAlive is null) == (wanted is null) && keepAlive?.IsFailed != true)
            {
                return;
            }
        }

        StopKeepAlive();
        if (wanted is not { } key)
        {
            return;
        }

        SipListener? listener = key.Protocol == SipTransportProtocol.Udp ? FindListener(flowTransport!) : null;
        SipKeepAlive started;
        try
        {
            started = stack.Transport.StartKeepAlive(new SipKeepAliveOptions
            {
                Protocol = key.Protocol,
                RemoteEndPoint = key.Remote,
                ConnectionId = key.ConnectionId,
                Listener = listener,
                Kind = key.Kind,
                Interval = key.Interval,
                Jitter = key.Jitter,
                Failed = OnKeepAliveFailed
            });
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or SipTransportException or ObjectDisposedException)
        {
            SipRegistrationLog.KeepAliveNotStarted(logger, exception, Domain);
            return;
        }

        lock (gate)
        {
            keepAlive = started;
            keepAliveKey = key;
        }
    }

    private void StopKeepAlive()
    {
        SipKeepAlive? running;
        lock (gate)
        {
            running = keepAlive;
            keepAlive = null;
            keepAliveKey = null;
        }

        running?.Dispose();
    }

    private SipListener? FindListener(SipTransportInfo transport)
    {
        foreach (SipListener listener in stack.Listeners)
        {
            if (listener.Protocol == transport.Protocol && listener.BoundEndPoint.Port == transport.LocalEndPoint.Port &&
                listener.AddressFamily == transport.LocalEndPoint.AddressFamily)
            {
                return listener;
            }
        }

        return null;
    }

    private bool ListenerHasPublicHost(SipTransportInfo? transport)
    {
        if (transport is null)
        {
            return false;
        }

        SipListener? listener = FindListener(transport);
        return listener?.PublicHost is not null;
    }

    private static bool HostsEqual(string a, string b)
    {
        if (IPAddress.TryParse(a.AsSpan().Trim("[]"), out IPAddress? left) && IPAddress.TryParse(b.AsSpan().Trim("[]"), out IPAddress? right))
        {
            return SipLocalAddresses.Normalize(left).Equals(SipLocalAddresses.Normalize(right));
        }

        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Gets the domain of the address of record: how warnings name the registration without its user part.</summary>
    private string Domain => options.AddressOfRecord.Uri.Host;

    private void SetState(SipRegistrationState next)
    {
        if (state.Set(next) is { } previous)
        {
            stack.Statistics.RegistrationStateChanged(previous, next);
        }
    }

    private enum CommandKind
    {
        Register,
        FlowFailed,
        Unregister
    }

    private enum Next
    {
        Done,
        Again
    }

    private readonly record struct Command(CommandKind Kind, TaskCompletionSource? Done = null, bool Restart = false, string? LostConnectionId = null);

    private readonly record struct Attempt(SipResponse? Response, ISipClientTransaction? Transaction, SipUri? Contact, SipRegistrationException? Error)
    {
        public SipTarget? Target { get; init; }
    }

    private readonly record struct KeepAliveKey(
        SipTransportProtocol Protocol,
        IPEndPoint Remote,
        string? ConnectionId,
        SipKeepAliveKind Kind,
        TimeSpan? Interval,
        bool Jitter);
}
