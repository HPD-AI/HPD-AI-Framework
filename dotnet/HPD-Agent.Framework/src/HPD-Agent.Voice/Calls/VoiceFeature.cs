using System.Collections.Concurrent;
using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using HPD.Calls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Agent.Voice;

/// <summary>
/// Voice on one runtime: its options, the call host and routes it owns when no application hosts the calls, the calls
/// in progress, and when each caller's last call ended.
/// </summary>
internal sealed partial class VoiceFeature : IAgentRuntimeFeature
{
    private readonly object _gate = new();
    private readonly List<Action<VoiceOptions>> _configure = [];
    private readonly List<(Type Type, Func<CallHost, IVoiceCallRoute> Create)> _routeFactories = [];
    private readonly List<IVoiceCallRoute> _routes = [];
    private readonly ConcurrentDictionary<ChannelKey, Call> _active = new();
    private readonly ConcurrentDictionary<string, Task> _sessions = new(StringComparer.Ordinal);
    // What calls left behind when they ended: provider sessions that did not close in time, and the clients held for them.
    private readonly ConcurrentDictionary<Task, byte> _finishing = new();
    private readonly ConcurrentDictionary<ChannelKey, long> _lastCallEnded = new();
    private readonly ConcurrentDictionary<string, ChannelBinding> _dialBindings = new(StringComparer.Ordinal);
    // Calls placed for a bridge (ICallControl.BridgeAsync): their handler holds them up and runs no agent on them.
    private readonly ConcurrentDictionary<string, byte> _bridgeLegs = new(StringComparer.Ordinal);
    // Dials in flight on a dialer that assigns the call's id (CallIdAssigningDialer): an outbound call admitted meanwhile
    // waits for them, so its binding or bridge-leg mark is known when it is answered.
    private readonly ConcurrentDictionary<Task, byte> _idAssigningDials = new();
    private readonly CancellationTokenSource _stopping = new();
    private AgentRuntimeFeatureContext? _context;
    private CallHost? _host;
    private bool _disposed;

    /// <summary>The options, once the runtime is built.</summary>
    public VoiceOptions Options { get; private set; } = new();

    public VoiceFeature()
    {
        Pipeline = new DefaultVoicePipeline(() => TimeProvider);
        TurnGate = new CallTurnGate(TimeProvider.System);
    }

    /// <summary>Holds back the turns of calls that ended.</summary>
    public CallTurnGate TurnGate { get; }

    /// <summary>Creates each call's pipeline parts: <see cref="DefaultVoicePipeline"/> unless replaced (tests use fakes).</summary>
    public IVoicePipeline Pipeline { get; set; }

    /// <summary>The clock for call durations and the time since a caller's last call.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;


    /// <summary>
    /// The first route of type <typeparamref name="TRoute"/> on the call host voice owns, once the runtime is built; null
    /// when none was added. Each route's extension reaches its own handle through it, such as <c>runtime.WebRtcCalls</c>.
    /// </summary>
    public TRoute? Route<TRoute>()
        where TRoute : class, IVoiceCallRoute
    {
        lock (_gate)
            return _routes.OfType<TRoute>().FirstOrDefault();
    }

    public AgentRuntimeFeatureContext Context =>
        _context ?? throw new InvalidOperationException("Voice is not part of a built runtime yet.");

    public ILogger Logger { get; private set; } = NullLogger.Instance;

    public CancellationToken Stopping => _stopping.Token;

    public void Configure(Action<VoiceOptions>? configure)
    {
        lock (_gate)
        {
            ThrowIfBuilt();
            if (configure is not null)
                _configure.Add(configure);
        }
    }

    private bool _middlewareAdded;

    /// <summary>True the first time: the caller adds the voice middleware to the builder, once per runtime.</summary>
    public bool TryClaimMiddleware()
    {
        lock (_gate)
        {
            ThrowIfBuilt();
            if (_middlewareAdded)
                return false;
            _middlewareAdded = true;
            return true;
        }
    }

    /// <summary>
    /// Adds a route on the call host voice owns, built with the host when the runtime is built, started when it starts
    /// and disposed with it. A route that may be added once (<paramref name="once"/>) refuses a second.
    /// </summary>
    /// <exception cref="InvalidOperationException">A route of this type was added already and <paramref name="once"/> is true.</exception>
    public void AddRoute<TRoute>(Func<CallHost, TRoute> create, bool once = false)
        where TRoute : class, IVoiceCallRoute
    {
        ArgumentNullException.ThrowIfNull(create);
        lock (_gate)
        {
            ThrowIfBuilt();
            if (once && _routeFactories.Exists(route => route.Type == typeof(TRoute)))
                throw new InvalidOperationException(
                    $"A {typeof(TRoute).Name} was already added to this runtime, and a runtime has one.");
            _routeFactories.Add((typeof(TRoute), create));
        }
    }

    public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _context = context;
            Logger = context.LoggerFactory?.CreateLogger("HPD.Agent.Voice") ?? NullLogger.Instance;
            var options = new VoiceOptions();
            foreach (var configure in _configure)
                configure(options);
            if (options.CallStartedTimeout < TimeSpan.Zero)
                throw new InvalidOperationException("VoiceOptions.CallStartedTimeout cannot be negative.");
            Options = options;

            // Voice input types are registered here (context.AddInput) as the pipeline gains them; a caller's turn is
            // a plain channel input today, so there is none yet.

            if (_routeFactories.Count > 0)
            {
                var hostOptions = options.Host ?? new CallHostOptions();
                if (hostOptions.LoggerFactory is null)
                    hostOptions = hostOptions with { LoggerFactory = context.LoggerFactory };
                _host = new CallHost((call, token) => AnswerAsync(call, token), hostOptions);
                foreach (var (_, create) in _routeFactories)
                    _routes.Add(create(_host));
            }
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask OnStartedAsync(CancellationToken cancellationToken)
    {
        foreach (var route in _routes)
            await route.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs one call to its end: the handler of every call host voice answers for.</summary>
    public Task AnswerAsync(Call call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (call.Direction == CallDirection.Outbound && !_idAssigningDials.IsEmpty &&
            !_bridgeLegs.ContainsKey(call.Id) && !_dialBindings.ContainsKey(call.Id))
            return AnswerWhenDialedAsync(call, cancellationToken);
        return AnswerNowAsync(call, cancellationToken);
    }

    private async Task AnswerWhenDialedAsync(Call call, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAll(_idAssigningDials.Keys).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A dial that failed placed no call; this call is answered as it is.
        }
        await AnswerNowAsync(call, cancellationToken).ConfigureAwait(false);
    }

    private Task AnswerNowAsync(Call call, CancellationToken cancellationToken)
    {
        if (_bridgeLegs.TryRemove(call.Id, out _))
            return HoldBridgeLegAsync(call, cancellationToken);
        _dialBindings.TryRemove(call.Id, out var binding);
        var session = new VoiceCallSession(this, call, binding).RunAsync(cancellationToken);
        _sessions[call.Id] = session;
        return ForgetWhenDoneAsync(call.Id, session);
    }

    private async Task ForgetWhenDoneAsync(string callId, Task session)
    {
        try
        {
            await session.ConfigureAwait(false);
        }
        finally
        {
            _sessions.TryRemove(callId, out _);
        }
    }

    /// <summary>Places a call; its handler answers it with <paramref name="binding"/>, or the voice options' binding.</summary>
    public async Task<Call> DialAsync(
        CallDialRequest request,
        ChannelBinding? binding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var dialer = Dialer() ?? throw new InvalidOperationException(
            "The runtime cannot place calls: add a route that dials (AddSipCalls, AddTwilioCalls, or AddLiveKitCalls with a SIP trunk), set VoiceOptions.Dialer, or host the " +
            "calls in ASP.NET with AddVoiceCalls and a route that dials.");
        if (dialer is CallIdAssigningDialer)
        {
            return await DialAssigningIdAsync(
                dialer, request, call => { if (binding is not null) _dialBindings[call.Id] = binding; }, cancellationToken)
                .ConfigureAwait(false);
        }

        var id = request.Id ?? "call-" + Guid.NewGuid().ToString("N");
        if (binding is not null && !_dialBindings.TryAdd(id, binding))
            throw new InvalidOperationException($"A call with id '{id}' is already being placed.");
        try
        {
            return await dialer.DialAsync(request with { Id = id }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _dialBindings.TryRemove(id, out _);
            throw;
        }
    }

    // Places a call whose id the dialer assigns; outbound calls admitted meanwhile wait until it is registered.
    private async Task<Call> DialAssigningIdAsync(
        ICallDialer dialer,
        CallDialRequest request,
        Action<Call> register,
        CancellationToken cancellationToken)
    {
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _idAssigningDials[registered.Task] = 0;
        try
        {
            var call = await dialer.DialAsync(request, cancellationToken).ConfigureAwait(false);
            register(call);
            return call;
        }
        finally
        {
            registered.TrySetResult();
            _idAssigningDials.TryRemove(registered.Task, out _);
        }
    }

    /// <summary>Whether the runtime can place calls: a bridge needs it.</summary>
    public bool CanDial => Dialer() is not null;

    /// <summary>
    /// Places the other leg of a bridge. Its handler (this feature's, when the dialer's host is voice's) runs no agent on it:
    /// it keeps the call up until it ends, and the bridge carries its audio.
    /// </summary>
    public async Task<Call> DialBridgeLegAsync(string to, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var dialer = Dialer() ?? throw new NotSupportedException(
            "The runtime cannot place calls, so it cannot bridge: add a route that dials (AddSipCalls, AddTwilioCalls, or AddLiveKitCalls with a SIP trunk), set " +
            "VoiceOptions.Dialer, or host the calls in ASP.NET with AddVoiceCalls and a route that dials.");
        if (dialer is CallIdAssigningDialer)
        {
            return await DialAssigningIdAsync(
                dialer, new CallDialRequest { To = to }, call => _bridgeLegs[call.Id] = 0, cancellationToken)
                .ConfigureAwait(false);
        }

        var id = "bridge-" + Guid.NewGuid().ToString("N");
        _bridgeLegs[id] = 0;
        try
        {
            return await dialer.DialAsync(new CallDialRequest { To = to, Id = id }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _bridgeLegs.TryRemove(id, out _);
            throw;
        }
    }

    /// <summary>Forgets a bridge leg whose handler never ran (a dialer that does not hand its calls to voice).</summary>
    public void ForgetBridgeLeg(string callId) => _bridgeLegs.TryRemove(callId, out _);

    // A bridge leg's handler: the call stays up until it ends; returning would end it.
    private static async Task HoldBridgeLegAsync(Call call, CancellationToken cancellationToken)
    {
        try
        {
            await call.WaitForEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The host stopped the call.
        }
    }

    private ICallDialer? Dialer() =>
        Options.Dialer
        ?? _routes.SelectMany(route => route.Dialers).FirstOrDefault()
        ?? Context.Services.GetService(typeof(ICallDialer)) as ICallDialer;

    /// <summary>Claims <paramref name="key"/> for <paramref name="call"/>; false when another call of that caller is live.</summary>
    public bool TryBeginCall(ChannelKey key, Call call) => _active.TryAdd(key, call);

    public void EndCall(ChannelKey key, Call call)
    {
        _active.TryRemove(new KeyValuePair<ChannelKey, Call>(key, call));
        _lastCallEnded[key] = TimeProvider.GetTimestamp();
    }

    /// <summary>Waits for <paramref name="rest"/>, which an ended call left behind, when voice stops. It must not fail.</summary>
    public void FinishLater(Task rest)
    {
        _finishing[rest] = 0;
        _ = rest.ContinueWith(
            done => _finishing.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>How long ago the caller's last call ended in this process, or null.</summary>
    public TimeSpan? SinceLastCall(ChannelKey key) =>
        _lastCallEnded.TryGetValue(key, out var ended) ? TimeProvider.GetElapsedTime(ended) : null;

    /// <summary>Opens the caller's channel and says whether this call opened it (its key was not stored or open).</summary>
    public async Task<(AgentChannel Channel, bool IsFirstCall)> OpenAsync(
        ChannelKey key,
        ChannelBinding? binding,
        CancellationToken cancellationToken)
    {
        var runtime = Context.Runtime;
        // Only one live call holds a key (TryBeginCall), so nothing voice does opens it between the check and the open.
        var existed = runtime.Channels.TryGet(key, out _)
            || await runtime.ChannelStore.GetKeyAsync(key, cancellationToken).ConfigureAwait(false) is not null;
        var channel = await runtime.Channels
            .GetOrOpenAsync(key, Options.ToChannelOptions(binding), cancellationToken)
            .ConfigureAwait(false);
        return (channel, !existed);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        foreach (var route in Enumerable.Reverse(_routes))
            await DisposeQuietlyAsync(route).ConfigureAwait(false);
        if (_host is not null)
            await DisposeQuietlyAsync(_host).ConfigureAwait(false);

        // Calls an application hosts end too: the runtime that answers them is going away.
        foreach (var call in _active.Values)
        {
            try
            {
                await call.HangUpAsync(CallEnd.HostStopped).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "Hanging up call {CallId} on shutdown failed.", call.Id);
            }
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await Task.WhenAll(_sessions.Values).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Calls did not end cleanly when voice stopped.");
        }
        try
        {
            await Task.WhenAll(_finishing.Keys).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "A provider session of an ended call was still open when voice stopped; it is left as it is.");
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }

    private async ValueTask DisposeQuietlyAsync(IAsyncDisposable disposable)
    {
        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Stopping {Route} failed.", disposable.GetType().Name);
        }
    }

    private void ThrowIfBuilt()
    {
        if (_context is not null)
            throw new InvalidOperationException(
                "Voice options and routes are set before the runtime is built: call AddVoice and the route extensions " +
                "on the AgentRuntimeBuilder.");
    }
}
