#nullable enable

using System.Collections.Concurrent;
using System.Security.Cryptography;
using HPD.Calls;
using HPD.Media.Sip;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Calls.Sip;

/// <summary>
/// A SIP user agent that answers and places phone calls through trunks (providers such as Twilio Elastic SIP Trunking,
/// Telnyx, Plivo, Vonage, Bandwidth, and SignalWire; PBXs such as Asterisk and FreeSWITCH; proxies such as Kamailio) and runs
/// every call through a <see cref="CallHost"/>, the same handler as other call kinds.
/// </summary>
/// <remarks>
/// <para>
/// <b>Incoming calls</b> (design section 6.1) go through, in order: the trunk match (403 for an unknown source, 404 for a
/// number no trunk accepts, unless <see cref="SipEndpointOptions.AcceptCallsWithoutTrunk"/>), the trunk's digest challenge
/// (401 with <c>WWW-Authenticate</c>, <c>stale=true</c> for an expired nonce, 403 after a failed retry; a source past
/// <see cref="SipEndpointOptions.AuthenticationLimits"/> gets 403 without a challenge), the caller filter
/// (403), capacity (503 with <c>Retry-After: 5</c> when the host or the trunk is full, so providers fail over), the offer
/// check (488 with a <c>Warning</c> when no media both sides support), and the <see cref="SipEndpointOptions.IncomingCall"/>
/// decision (500 when it takes longer than <see cref="SipEndpointOptions.DecisionTimeout"/>). An answered or ringing call is
/// then admitted to the host with its media already bound, so the host's admission is never held by ringing or answering.
/// Final rejections are replayed for 32 s to retries of the same INVITE (Call-ID and From tag).
/// </para>
/// <para>
/// <b>Outbound calls</b> (<see cref="PlaceCallAsync"/>, design section 6.2) take a slot of the trunk's limiter (concurrency,
/// calls-per-second pacing with a bounded wait), bind media, are admitted to the host like any call, then send the INVITE.
/// </para>
/// <para>
/// <b>Transfers.</b> A peer's REFER is offered to <see cref="SipEndpointOptions.TransferRequested"/> (refused with 603 by
/// default); an accepted transfer places a new outbound call through the same trunk, reports its progress by NOTIFY, and ends
/// the original call with <see cref="CallEnd.Transferred"/> when the new call connects. An INVITE with Replaces (RFC
/// 3891) for one of the endpoint's calls is answered at once and ends the replaced call with <see cref="CallEnd.Transferred"/>.
/// </para>
/// <para>
/// <b>Lifecycle.</b> <see cref="StartAsync"/> starts the stack and the trunks' registrations (whose failures are reported in
/// <see cref="Trunks"/> and retried, never thrown), logs a summary of the configuration, and warns about configurations
/// that connect calls without audio or expose the endpoint (configuration only, nothing is sent). <see cref="DisposeAsync"/>
/// stops accepting calls, ends the endpoint's own calls with <see cref="CallEnd.HostStopped"/> (BYE with
/// <c>Reason: Q.850;cause=16</c>, 503 for unanswered incoming calls), unregisters, and disposes the stack. One endpoint owns
/// its stack; several endpoints may share one host.
/// </para>
/// <para>
/// <b>Placing calls the same way on every route.</b> The endpoint is an <see cref="ICallDialer"/> for its routes:
/// <c>sip:</c> and the name of each trunk that can place calls, and <c>sip</c> for SIP URIs dialed without a trunk
/// (<see cref="Routes"/>).
/// </para>
/// <para>
/// <b>Observability.</b> Logs go to <see cref="SipEndpointOptions.LoggerFactory"/> (event ids 3000-3299), and metrics to the
/// <c>HPD.RealtimeMedia</c> meter: <c>hpd.sip.trunk.registered</c> (1 while a registration trunk is registered, else 0;
/// tags <c>endpoint</c>, <c>trunk</c>), <c>hpd.sip.authentication.refused</c> (INVITEs refused for failed or rate-limited
/// authentication; tags <c>endpoint</c>, <c>limited</c>), and <c>hpd.calls.refused</c> for the calls the endpoint refuses
/// before admission (tags <c>route</c>, <c>reason</c>).
/// </para>
/// </remarks>
public sealed partial class SipEndpoint : IAsyncDisposable, ICallDialer
{
    private const int StateCreated = 0;
    private const int StateStarting = 1;
    private const int StateStarted = 2;
    private const int StateStopping = 3;

    /// <summary>How long disposal waits for the endpoint's calls to finish their teardown (each is bounded by its own signaling wait).</summary>
    private static readonly TimeSpan CallTeardownWait = TimeSpan.FromSeconds(15);

    private readonly CallHost host;
    private readonly CallGroup group;
    private readonly SipEndpointOptions options;
    private readonly SipTrunkMatcher matcher;
    private readonly TrunkState[] trunkStates;
    private readonly Dictionary<SipTrunk, TrunkState> trunkLookup = new(ReferenceEqualityComparer.Instance);
    private readonly SipCallOptions directCallOptions;
    private readonly SipStackOptions stackOptions;
    private readonly TimeProvider time;
    private readonly SipRejectionCache rejections;
    private readonly SipAuthenticationLimiter authenticationLimiter;
    private readonly ConcurrentDictionary<SipCall, TrackedCall> calls = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly ILogger logger;
    private readonly ILogger callLogger;
    private readonly SipEndpointMetrics metrics;
    private readonly CallMetrics callMetrics;
    private readonly string name;
    private readonly List<Task> registrationWatchers = [];
    private int ringRefusals;
    private SipStack? stack;
    private int state;
    private Task? disposal;
    private long challengesSent;
    private long authenticationFailures;
    private long authenticationRateLimited;

    /// <summary>Creates an endpoint; <see cref="StartAsync"/> starts it.</summary>
    /// <param name="host">The host that runs every call of the endpoint, incoming and outbound; it may be shared with other endpoints.</param>
    /// <param name="options">The listeners, trunks, call options, and policies.</param>
    /// <exception cref="ArgumentException">An option or trunk is invalid, or two trunks can match the same call with equal specificity.</exception>
    public SipEndpoint(CallHost host, SipEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        options = SipPublicAddress.Apply(options);
        this.host = host;
        group = host.CreateGroup();
        this.options = options;
        name = options.Name;
        ILoggerFactory loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        logger = loggerFactory.CreateLogger(SipEndpointLog.EndpointCategory);
        callLogger = loggerFactory.CreateLogger(SipEndpointLog.CallCategory);
        metrics = SipEndpointMetrics.Get(options.MeterFactory);
        callMetrics = CallMetrics.Get(options.MeterFactory);
        matcher = new SipTrunkMatcher(options.Trunks);
        time = options.Calls.TimeProvider;
        rejections = new SipRejectionCache(time);
        authenticationLimiter = new SipAuthenticationLimiter(options.AuthenticationLimits, time, logger, name);
        directCallOptions = options.MaxCallDuration is { } limit ? options.Calls with { MaxCallDuration = limit } : options.Calls;

        byte[] digestKey = options.DigestKey is { } key ? key.ToArray() : RandomNumberGenerator.GetBytes(32);
        trunkStates = new TrunkState[matcher.Trunks.Count];
        for (int i = 0; i < trunkStates.Length; i++)
        {
            SipTrunk trunk = matcher.Trunks[i];
            var trunkState = new TrunkState(trunk, CallOptionsFor(trunk), CreateLimiter(trunk), CreateDigest(trunk, digestKey));
            trunkStates[i] = trunkState;
            trunkLookup[trunk] = trunkState;
        }

        stackOptions = CreateStackOptions(options);
        stackOptions.Validate();
        routes = CreateRoutes();
    }

    /// <summary>Gets the endpoint's name (<see cref="SipEndpointOptions.Name"/>): the <c>endpoint</c> tag of its metrics.</summary>
    public string Name => name;

    /// <summary>Gets the SIP stack, for what the endpoint does not cover: <see cref="SipStack.MapRequest"/>, OPTIONS pings, statistics.</summary>
    /// <exception cref="InvalidOperationException">The endpoint is not started.</exception>
    public SipStack Stack => Volatile.Read(ref stack) ?? throw new InvalidOperationException("The endpoint is not started.");

    /// <summary>Gets a snapshot of every trunk: its registration state and last registration failure, and its calls against its limits.</summary>
    public IReadOnlyList<SipTrunkStatus> Trunks
    {
        get
        {
            var statuses = new SipTrunkStatus[trunkStates.Length];
            for (int i = 0; i < trunkStates.Length; i++)
            {
                TrunkState trunk = trunkStates[i];
                SipRegistration? registration = trunk.Registration;
                SipRegistrationState? registrationState = trunk.Trunk.Registration is null ? null : registration?.State ?? SipRegistrationState.Idle;
                int? failure = registrationState == SipRegistrationState.Failed ? registration?.LastResponse?.StatusCode : null;
                statuses[i] = SipTrunkStatus.Create(trunk.Trunk, trunk.Limiter, registrationState, failure);
            }

            return statuses;
        }
    }

    /// <summary>Gets a snapshot of the endpoint's counters: digest challenges, failed credentials, and sources over their authentication limit.</summary>
    public SipEndpointStatistics Statistics => new()
    {
        ChallengesSent = Interlocked.Read(ref challengesSent),
        AuthenticationFailures = Interlocked.Read(ref authenticationFailures),
        AuthenticationRateLimited = Interlocked.Read(ref authenticationRateLimited),
        TrackedSources = authenticationLimiter.TrackedSources
    };

    /// <summary>Gets the number of the endpoint's calls that have not finished their teardown (tests).</summary>
    internal int ActiveCallCount => calls.Count;

    /// <summary>Gets the options as the endpoint uses them, with <see cref="SipEndpointOptions.PublicAddress"/> applied (tests).</summary>
    internal SipEndpointOptions EffectiveOptions => options;

    /// <summary>Gets the call options of a trunk's calls as the endpoint uses them (tests).</summary>
    internal SipCallOptions CallOptionsOfTrunk(string trunk) =>
        trunkStates.First(state => string.Equals(state.Trunk.Name, trunk, StringComparison.OrdinalIgnoreCase)).CallOptions;

    /// <summary>Gets the number of cached rejections (tests).</summary>
    internal int CachedRejectionCount => rejections.Count;

    private bool IsStopping => Volatile.Read(ref state) == StateStopping;

    /// <summary>
    /// Starts the endpoint: binds the listeners, starts taking INVITEs, and starts registering the trunks that register. A
    /// registration that fails is retried with backoff and reported in <see cref="Trunks"/>; it never fails the start.
    /// </summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <exception cref="InvalidOperationException">The endpoint was already started.</exception>
    /// <exception cref="ObjectDisposedException">The endpoint is disposed.</exception>
    /// <exception cref="System.Net.Sockets.SocketException">A listener could not be bound.</exception>
    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        int previous = Interlocked.CompareExchange(ref state, StateStarting, StateCreated);
        ObjectDisposedException.ThrowIf(previous == StateStopping, this);
        if (previous != StateCreated)
        {
            throw new InvalidOperationException("The endpoint was already started.");
        }

        SipStack started;
        try
        {
            started = await SipStack.StartAsync(stackOptions, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.CompareExchange(ref state, StateCreated, StateStarting);
            throw;
        }

        started.IncomingInvite = OnIncomingInviteAsync;
        lock (gate)
        {
            stack = started;
            if (state == StateStopping)
            {
                // Disposed while starting: the disposal finds the stack and disposes it.
                throw new ObjectDisposedException(nameof(SipEndpoint));
            }

            foreach (TrunkState trunk in trunkStates)
            {
                if (trunk.Trunk.Registration is { } registration)
                {
                    trunk.Registration = started.CreateRegistration(registration.ToRegistrationOptions());
                }
            }

            state = StateStarted;
            foreach (TrunkState trunk in trunkStates)
            {
                if (trunk.Registration is { } registration)
                {
                    registrationWatchers.Add(Task.Run(() => WatchRegistrationAsync(trunk.Trunk, registration)));
                }
            }
        }

        metrics.Add(this);
        LogStartup(started);
        foreach (TrunkState trunk in trunkStates)
        {
            if (trunk.Registration is { } registration)
            {
                _ = Task.Run(() => RegisterAsync(trunk.Trunk, registration));
            }
        }
    }

    /// <summary>
    /// Stops the endpoint: new INVITEs get 503, the endpoint's calls end with <see cref="CallEnd.HostStopped"/> (BYE with
    /// <c>Reason: Q.850;cause=16</c> once connected, CANCEL while an outbound call rings, 503 for an unanswered incoming call),
    /// the trunks unregister, and the stack is disposed. Calls of other endpoints on the same host are untouched.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposal ??= Task.Run(DisposeCoreAsync);
            return new ValueTask(disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        TrackedCall[] own;
        lock (gate)
        {
            state = StateStopping;
            own = [.. calls.Values];
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        await EndCallsAsync(own).ConfigureAwait(false);

        // Calls admitted while the snapshot was taken hang themselves up (Track); wait for them too.
        if (!calls.IsEmpty)
        {
            await EndCallsAsync([.. calls.Values]).ConfigureAwait(false);
        }

        // Every call's end reported, also of those that ended just before the stop and are no longer in `calls`: a route
        // stopped after this one then has its calls reported after these.
        try
        {
            await group.EndAsync(CallEnd.HostStopped).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipEndpointLog.CallsEndedUncleanly(logger, exception, name);
        }

        var unregistering = new List<Task>();
        foreach (TrunkState trunk in trunkStates)
        {
            if (trunk.Registration is { } registration)
            {
                unregistering.Add(DisposeQuietlyAsync(registration.DisposeAsync(), "unregistering trunk " + trunk.Trunk.Name));
            }
        }

        await Task.WhenAll(unregistering).ConfigureAwait(false);
        SipStack? started;
        lock (gate)
        {
            started = stack;
        }

        if (started is not null)
        {
            started.IncomingInvite = null;
            await DisposeQuietlyAsync(started.DisposeAsync(), "disposing the SIP stack").ConfigureAwait(false);
        }

        metrics.Remove(this);
        Task[] watchers;
        lock (gate)
        {
            watchers = [.. registrationWatchers];
        }

        try
        {
            // The registrations are disposed, so their state feeds have ended; this only lets the last events be logged.
            await Task.WhenAll(watchers).WaitAsync(CallTeardownWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        if (started is not null)
        {
            SipEndpointLog.Stopped(logger, name);
        }
    }

    private async Task EndCallsAsync(TrackedCall[] own)
    {
        if (own.Length == 0)
        {
            return;
        }

        var ending = new Task[own.Length];
        for (int i = 0; i < own.Length; i++)
        {
            ending[i] = own[i].Call.HangUpAsync(CallEnd.HostStopped).AsTask();
        }

        try
        {
            await Task.WhenAll(ending).ConfigureAwait(false);
            await Task.WhenAll(own.Select(static tracked => tracked.Monitor)).WaitAsync(CallTeardownWait).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipEndpointLog.CallsEndedUncleanly(logger, exception, name);
        }
    }

    private async Task DisposeQuietlyAsync(ValueTask disposing, string what)
    {
        try
        {
            await disposing.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipEndpointLog.ShutdownStepFailed(logger, exception, name, what);
        }
    }

    private async Task RegisterAsync(SipTrunk trunk, SipRegistration registration)
    {
        try
        {
            await registration.StartAsync().ConfigureAwait(false);
        }
        catch (SipRegistrationException exception)
        {
            // The registration retries with backoff; the failure shows in Trunks and in hpd.sip.trunk.registered.
            SipEndpointLog.TrunkRegistrationFailed(logger, name, trunk.Name, exception.StatusCode);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Logs a registration trunk's transitions until its registration is disposed: registered and unregistered at
    /// Information, a lost registration (registered, then failed) at Warning.
    /// </summary>
    private async Task WatchRegistrationAsync(SipTrunk trunk, SipRegistration registration)
    {
        bool registered = false;
        try
        {
            await foreach (SipRegistrationState current in registration.ReadStateChangesAsync().ConfigureAwait(false))
            {
                switch (current)
                {
                    case SipRegistrationState.Registered when !registered:
                        registered = true;
                        SipEndpointLog.TrunkRegistered(logger, name, trunk.Name);
                        break;
                    case SipRegistrationState.Failed when registered:
                        registered = false;
                        SipEndpointLog.TrunkRegistrationLost(logger, name, trunk.Name, registration.LastResponse?.StatusCode);
                        break;
                    case SipRegistrationState.Unregistered when registered:
                        registered = false;
                        SipEndpointLog.TrunkUnregistered(logger, name, trunk.Name);
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>Reports whether each registration trunk is registered, for <c>hpd.sip.trunk.registered</c>.</summary>
    internal void ObserveRegistrations(List<System.Diagnostics.Metrics.Measurement<int>> measurements)
    {
        foreach (TrunkState trunk in trunkStates)
        {
            if (trunk.Trunk.Registration is null)
            {
                continue;
            }

            int registered = trunk.Registration?.State == SipRegistrationState.Registered ? 1 : 0;
            measurements.Add(new System.Diagnostics.Metrics.Measurement<int>(
                registered,
                new KeyValuePair<string, object?>("endpoint", name),
                new KeyValuePair<string, object?>("trunk", trunk.Trunk.Name)));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Calls the endpoint owns
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes an admitted call into the endpoint's care: its REFER handler, and the watch that releases its trunk slot and
    /// forgets it when its teardown is done. A call admitted while the endpoint stops is hung up at once.
    /// </summary>
    private TrackedCall Track(SipCall call, TrunkState? trunk, SipCallLease? lease)
    {
        var tracked = new TrackedCall(call, trunk, lease);
        call.SipSession.ReferHandler = (refer, _) =>
        {
            // Runs on the session's executor: the transfer runs outside it (design section 5.1, finding 13).
            OnReferReceived(tracked, refer);
            return ValueTask.CompletedTask;
        };

        bool stoppingNow;
        lock (gate)
        {
            stoppingNow = state == StateStopping;
            calls[call] = tracked;
        }

        tracked.Monitor = Task.Run(() => WatchAsync(tracked));
        if (stoppingNow)
        {
            _ = call.HangUpAsync(CallEnd.HostStopped);
        }

        return tracked;
    }

    private async Task WatchAsync(TrackedCall tracked)
    {
        SipCall call = tracked.Call;
        try
        {
            await call.WaitForEndAsync().ConfigureAwait(false);

            // A failed call is still tearing down (its BYE, its media); HangUpAsync returns that teardown, keeping the end reason.
            await call.HangUpAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SipEndpointLog.CallEndedUncleanly(logger, exception, name, call.Id);
        }
        finally
        {
            tracked.Lease?.Dispose();
            calls.TryRemove(call, out _);
            RememberRejection(call);
        }
    }

    /// <summary>
    /// Caches the final response of an admitted incoming call the endpoint refused before answering (a ring that the handler
    /// rejected or redirected, or that timed out with 480), so a retry of the same INVITE gets it again. 503 (host stopped,
    /// capacity) is transient and never cached.
    /// </summary>
    private void RememberRejection(SipCall call)
    {
        if (call.Direction != CallDirection.Inbound ||
            call.Termination is not { Cause: SipSessionEndCause.LocalReject, StatusCode: { } status } termination ||
            status is < 300 or 503 || !SipRejectionCache.TryGetKey(call.Info.Request, out var key))
        {
            return;
        }

        var headers = new List<SipHeader>();
        if (termination.Response is { } response)
        {
            foreach (string name in (ReadOnlySpan<string>)[SipHeaderNames.Contact, SipHeaderNames.Warning])
            {
                foreach (string value in response.Headers.GetAll(name))
                {
                    headers.Add(new SipHeader(name, value));
                }
            }
        }

        rejections.Add(key, new SipRejection(status, termination.Response?.ReasonPhrase, headers));
    }

    /// <summary>Finds the endpoint's call whose session has <paramref name="dialog"/> (confirmed, or early for an outbound call).</summary>
    private SipCall? FindCall(SipDialog dialog)
    {
        foreach (SipCall call in calls.Keys)
        {
            SipInviteSession session = call.SipSession;
            if (ReferenceEquals(session.Dialog, dialog))
            {
                return call;
            }

            foreach (SipDialog early in session.EarlyDialogs)
            {
                if (ReferenceEquals(early, dialog))
                {
                    return call;
                }
            }
        }

        return null;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Configuration
    // ---------------------------------------------------------------------------------------------------------------

    private SipCallOptions CallOptionsFor(SipTrunk trunk)
    {
        if (trunk.Media is not { } media)
        {
            return directCallOptions;
        }

        if (options.PublicAddress is { } publicAddress)
        {
            media = SipPublicAddress.ApplyToCalls(media, publicAddress, $"Trunk '{trunk.Name}' Media");
        }

        // The trunk's own longest call wins; otherwise the endpoint's applies.
        return media.MaxCallDuration is null && options.MaxCallDuration is { } limit ? media with { MaxCallDuration = limit } : media;
    }

    // Every trunk counts its calls in both directions; only an outbound part sets limits.
    private SipCallLimiter CreateLimiter(SipTrunk trunk) =>
        trunk.Outbound is { } outbound ? new SipCallLimiter(outbound, time) : new SipCallLimiter(null, null, TimeSpan.Zero, time);

    private TrunkDigest? CreateDigest(SipTrunk trunk, byte[] key)
    {
        if (trunk.Inbound?.Authentication is not { } credentials)
        {
            return null;
        }

        string realm = trunk.Inbound.Realm ?? (credentials.Realm is { Length: > 0 } named && named != "*" ? named : options.DigestRealm);
        var algorithms = new List<SipDigestAlgorithm>();
        foreach (SipDigestAlgorithm algorithm in credentials.Algorithms)
        {
            // Offer only what the secret can verify: every algorithm with a password, the HA1 algorithms otherwise.
            if (!algorithms.Contains(algorithm) && (credentials.Password is not null || credentials.Ha1?.ContainsKey(algorithm) == true))
            {
                algorithms.Add(algorithm);
            }
        }

        if (algorithms.Count == 0)
        {
            throw new ArgumentException($"Trunk '{trunk.Name}': Inbound.Authentication allows no algorithm its secret can verify.", "trunk.Inbound.Authentication");
        }

        var server = new SipDigestServer(new SipDigestServerOptions { Realm = realm, Key = key, Algorithms = algorithms, TimeProvider = time });
        var secret = new SipDigestSecret { Password = credentials.Password, Ha1 = credentials.Ha1 };
        string user = credentials.UserName;
        SipDigestSecretLookup lookup = (name, _, _) => ValueTask.FromResult(string.Equals(name, user, StringComparison.Ordinal) ? secret : null);
        return new TrunkDigest(server, lookup);
    }

    private static SipStackOptions CreateStackOptions(SipEndpointOptions options)
    {
        SipStackOptions configured = options.Stack ?? new SipStackOptions { Listeners = options.Listeners };
        SipTimerOptions timers = configured.Timers;
        if (options.Stack is null || timers.ProvisionalRefreshInterval == DefaultTimers.ProvisionalRefreshInterval)
        {
            // RFC 3261 section 13.3.1.1: a ringing call refreshes its 180 every minute or so; 150 s keeps under Timer C (3 min).
            timers = timers with { ProvisionalRefreshInterval = TimeSpan.FromSeconds(150) };
        }

        return configured with
        {
            Listeners = options.Listeners,
            Timers = timers,
            LoggerFactory = configured.LoggerFactory ?? options.LoggerFactory
        };
    }

    private static readonly SipTimerOptions DefaultTimers = new();

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static string NewCallId() => "sip-" + Guid.NewGuid().ToString("N");

    private void Observe(Task task, string operation, string callId) =>
        _ = task.ContinueWith(
            (completed, _) => SipEndpointLog.CallOperationFailed(logger, completed.Exception?.GetBaseException(), name, operation, callId),
            null,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>A trunk's runtime: its call options, limiter, digest server, and registration.</summary>
    private sealed class TrunkState(SipTrunk trunk, SipCallOptions callOptions, SipCallLimiter limiter, TrunkDigest? digest)
    {
        public SipTrunk Trunk { get; } = trunk;

        public SipCallOptions CallOptions { get; } = callOptions;

        public SipCallLimiter Limiter { get; } = limiter;

        public TrunkDigest? Digest { get; } = digest;

        public SipRegistration? Registration { get; set; }
    }

    /// <summary>The digest server and secret lookup of a trunk that authenticates its calls.</summary>
    private sealed record TrunkDigest(SipDigestServer Server, SipDigestSecretLookup Lookup);

    /// <summary>One of the endpoint's calls: its trunk and trunk slot, the watch of its end, and its incoming transfer.</summary>
    private sealed class TrackedCall(SipCall call, TrunkState? trunk, SipCallLease? lease)
    {
        public SipCall Call { get; } = call;

        public TrunkState? Trunk { get; } = trunk;

        public SipCallLease? Lease { get; } = lease;

        public Task Monitor { get; set; } = Task.CompletedTask;

        /// <summary>1 while an incoming REFER of this call is being decided or carried out.</summary>
        public int Transferring;
    }
}
