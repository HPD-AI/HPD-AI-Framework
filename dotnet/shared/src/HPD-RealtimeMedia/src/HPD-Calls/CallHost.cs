#nullable enable

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Calls;

/// <summary>
/// Handles one call. The call ends when the handler returns or throws; <paramref name="cancellationToken"/>
/// is cancelled when the call ends first.
/// </summary>
public delegate Task CallHandler(Call call, CancellationToken cancellationToken);

/// <summary>When <see cref="CallHost"/> starts a call's handler.</summary>
public enum CallHandlerStart
{
    /// <summary>
    /// Once the call connects. A call that fails or is hung up before it connects never runs the handler; it is still
    /// logged, counted, and reported through <see cref="CallHostOptions.CallEnded"/>. The default.
    /// </summary>
    Connected,

    /// <summary>
    /// As soon as the call is admitted, before it connects: for handlers that act on a call before it connects, such as
    /// answering a ringing SIP call later, starting early media, or bridging before the second leg answers.
    /// </summary>
    Admitted
}

/// <summary>Configures <see cref="CallHost"/>.</summary>
public sealed record CallHostOptions
{
    /// <summary>Gets how many calls may run at once, or null for no limit. A call beyond it is refused with <see cref="CallFailure.Busy"/>.</summary>
    public int? MaxCalls { get; init; }

    /// <summary>Gets when the handler starts: once the call connects (the default) or as soon as it is admitted.</summary>
    public CallHandlerStart HandlerStart { get; init; } = CallHandlerStart.Connected;

    /// <summary>
    /// Gets a callback that runs once for every admitted call after it has closed, whether or not its handler ran, with
    /// <see cref="Call.End"/> and <see cref="Call.Failure"/> set. Exceptions it throws are logged and ignored.
    /// </summary>
    public Action<Call>? CallEnded { get; init; }

    /// <summary>
    /// Gets what to do when a handler throws before its call ends; the call then ends with
    /// <see cref="CallEnd.HandlerFaulted"/>. Without it the exception is logged at Error.
    /// </summary>
    public Action<Call, Exception>? HandlerFailed { get; init; }

    /// <summary>Gets the logger factory for the host's logs (category <c>HPD.Calls.CallHost</c>), or null for none.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// Gets the meter factory the host's instruments are created through (<see cref="CallMetrics"/>), or null for the
    /// process-wide <c>HPD.RealtimeMedia</c> meter.
    /// </summary>
    public IMeterFactory? MeterFactory { get; init; }

    /// <summary>Gets the clock behind setup and call durations. The default is <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Runs one <see cref="CallHandler"/> per call, whatever signaling admitted the call. Signaling
/// front ends create calls through <see cref="AdmitAsync{TCall}(string, string, Func{CancellationToken, Task{TCall}}, CancellationToken)"/>; the host runs the handler (once the call connects, by
/// default: <see cref="CallHostOptions.HandlerStart"/>), ends the call when the handler returns, and removes it when
/// it ends.
/// </summary>
/// <remarks>
/// <para>
/// Admission reserves the call's slot (a unique id and room under <see cref="CallHostOptions.MaxCalls"/>) and then
/// creates the call outside any lock, so a slow creation on one route does not delay admissions on another.
/// </para>
/// <para>
/// The host does not wait for a handler that keeps running after its call ended, so such a handler
/// cannot hold up ending calls or disposing the host.
/// </para>
/// <para>
/// The host logs each call's admission, connection, and end, records the <see cref="CallMetrics"/> instruments, and
/// starts a <c>call.setup</c> span per call (<see cref="CallDiagnostics"/>). Each call's handler runs inside a log scope
/// with <c>CallId</c>, <c>Route</c>, and <c>Direction</c>.
/// </para>
/// </remarks>
public sealed partial class CallHost : IAsyncDisposable
{

    private readonly Func<Call, (CallHandler Handler, IAsyncDisposable? Scope)> handlers;
    private readonly CallHostOptions options;
    private readonly ILogger logger;
    private readonly CallMetrics metrics;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<string, Running> calls = new(StringComparer.Ordinal);
    private readonly HashSet<string> reserved = new(StringComparer.Ordinal);

    // Runs that have not reported their call's end yet. A run leaves `calls` as soon as its call ends, freeing the id and the
    // slot, and stays here until the end is logged, counted and given to CallEnded.
    private readonly HashSet<Running> unreported = [];
    private readonly object gate = new();
    private int creating;
    private TaskCompletionSource? created;
    private volatile bool disposed;

    /// <summary>Initializes a host that runs <paramref name="handler"/> for each call.</summary>
    /// <param name="handler">The handler for every call.</param>
    /// <param name="options">The host options, or null for the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="CallHostOptions.MaxCalls"/> is not positive.</exception>
    public CallHost(CallHandler handler, CallHostOptions? options = null)
        : this(Single(handler ?? throw new ArgumentNullException(nameof(handler))), options)
    {
    }

    /// <summary>Initializes a host that runs <paramref name="handler"/> for each call.</summary>
    /// <param name="handler">The handler for every call.</param>
    /// <param name="options">The host options, or null for the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="CallHostOptions.MaxCalls"/> is not positive.</exception>
    public CallHost(ICallHandler handler, CallHostOptions? options = null)
        : this(Single((handler ?? throw new ArgumentNullException(nameof(handler))).HandleAsync), options)
    {
    }

    /// <summary>
    /// Initializes a host that gets a handler for each call from <paramref name="handlerFactory"/>, together with a scope the
    /// host disposes once the call has closed and the handler has returned, such as a dependency injection scope per call.
    /// </summary>
    /// <param name="handlerFactory">
    /// Creates the handler of a call and, optionally, the scope that owns it. It runs once per call that starts its
    /// handler, outside any lock, right before the handler starts; a call that never starts its handler never calls it.
    /// An exception it throws ends the call with <see cref="CallEnd.HandlerFaulted"/>.
    /// </param>
    /// <param name="options">The host options, or null for the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="CallHostOptions.MaxCalls"/> is not positive.</exception>
    public CallHost(Func<Call, (CallHandler Handler, IAsyncDisposable? Scope)> handlerFactory, CallHostOptions? options = null)
    {
        handlers = handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory));
        this.options = options ?? new CallHostOptions();
        if (this.options.MaxCalls is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxCalls must be positive.");
        }

        if (this.options.HandlerStart is not (CallHandlerStart.Connected or CallHandlerStart.Admitted))
        {
            throw new ArgumentOutOfRangeException(nameof(options), this.options.HandlerStart, "HandlerStart must be Connected or Admitted.");
        }

        ArgumentNullException.ThrowIfNull(this.options.TimeProvider, "options.TimeProvider");
        logger = (this.options.LoggerFactory ?? NullLoggerFactory.Instance).CreateLogger("HPD.Calls.CallHost");
        metrics = CallMetrics.Get(this.options.MeterFactory);
        time = this.options.TimeProvider;
    }

    /// <summary>Gets the number of calls in progress.</summary>
    public int ActiveCalls => calls.Count;

    /// <summary>
    /// Gets how many calls may run at once, or null for no limit. Signaling front ends compare it with
    /// <see cref="ActiveCalls"/> to refuse a call before it is set up.
    /// </summary>
    public int? MaxCalls => options.MaxCalls;

    /// <summary>Gets when the handler starts (<see cref="CallHostOptions.HandlerStart"/>).</summary>
    public CallHandlerStart HandlerStart => options.HandlerStart;

    /// <summary>Gets a value indicating whether the host has been disposed and admits no more calls.</summary>
    public bool IsDisposed => disposed;

    /// <summary>Gets a running call by id. A call being created is not visible until it exists.</summary>
    public bool TryGetCall(string id, [NotNullWhen(true)] out Call? call)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (calls.TryGetValue(id, out Running? running))
        {
            call = running.Call;
            return true;
        }

        call = null;
        return false;
    }

    /// <summary>Creates a group for one front end's calls, to end them together (<see cref="CallGroup"/>).</summary>
    public CallGroup CreateGroup() => new(this);

    /// <summary>
    /// Creates a call and runs the handler for it. The id and capacity are reserved before <paramref name="create"/> runs,
    /// and <paramref name="create"/> runs outside the host's lock; when it throws, the reservation is released. A call
    /// created while the host is being disposed is admitted and then ended with <see cref="CallEnd.HostStopped"/>.
    /// </summary>
    /// <param name="id">The call id; <paramref name="create"/> must create a call with it.</param>
    /// <param name="route">The route the call arrives on (<see cref="Call.Route"/>), for the refusal metric and log when the host is full.</param>
    /// <param name="create">Creates the call.</param>
    /// <param name="cancellationToken">A token passed to <paramref name="create"/>.</param>
    /// <exception cref="CallException">The host is full (<see cref="CallFailure.Busy"/>) or already runs or creates a call with the id (<see cref="CallFailure.InvalidState"/>).</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    /// <exception cref="InvalidOperationException">The created call has another id; it is disposed.</exception>
    public Task<TCall> AdmitAsync<TCall>(string id, string route, Func<CancellationToken, Task<TCall>> create, CancellationToken cancellationToken = default)
        where TCall : Call =>
        AdmitAsync(id, route, create, handler: null, cancellationToken);

    /// <summary>
    /// Creates a call and runs <paramref name="handler"/> for it instead of the host's handler, for a front end whose
    /// request says how this one call is handled; see <see cref="AdmitAsync{TCall}(string, string, Func{CancellationToken, Task{TCall}}, CancellationToken)"/>.
    /// </summary>
    /// <param name="id">The call id; <paramref name="create"/> must create a call with it.</param>
    /// <param name="route">The route the call arrives on (<see cref="Call.Route"/>).</param>
    /// <param name="create">Creates the call.</param>
    /// <param name="handler">
    /// Handles this call, started as the host's handler would be (<see cref="CallHostOptions.HandlerStart"/>), with no
    /// per-call scope; null for the host's handler.
    /// </param>
    /// <param name="cancellationToken">A token passed to <paramref name="create"/>.</param>
    /// <exception cref="CallException">The host is full (<see cref="CallFailure.Busy"/>) or already runs or creates a call with the id (<see cref="CallFailure.InvalidState"/>).</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    /// <exception cref="InvalidOperationException">The created call has another id; it is disposed.</exception>
    public Task<TCall> AdmitAsync<TCall>(string id, string route, Func<CancellationToken, Task<TCall>> create, CallHandler? handler, CancellationToken cancellationToken = default)
        where TCall : Call =>
        AdmitAsync(id, route, create, handler, group: null, cancellationToken);

    internal async Task<TCall> AdmitAsync<TCall>(string id, string route, Func<CancellationToken, Task<TCall>> create, CallHandler? handler, CallGroup? group, CancellationToken cancellationToken)
        where TCall : Call
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(route);
        ArgumentNullException.ThrowIfNull(create);
        long admittedAt = time.GetTimestamp();
        int? full = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ObjectDisposedException.ThrowIf(group is { Closed: true }, typeof(CallGroup));
            if (calls.ContainsKey(id) || reserved.Contains(id))
            {
                throw new CallException(CallFailure.InvalidState, $"A call '{id}' is already running.");
            }

            if (options.MaxCalls is { } max && calls.Count + reserved.Count >= max)
            {
                full = max;
            }
            else
            {
                reserved.Add(id);
                creating++;
                if (group is not null)
                {
                    group.Creating++;
                }
            }
        }

        if (full is { } limit)
        {
            metrics.RecordRefused(route, CallRefusalReasons.HostFull);
            Log.CallRefused(logger, id, limit);
            throw new CallException(CallFailure.Busy, limit == 1 ? "A call is already in progress." : $"The host already runs {limit} calls.");
        }

        TCall call;
        try
        {
            call = await create(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(call.Id, id, StringComparison.Ordinal))
            {
                await call.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"The created call has id '{call.Id}', not '{id}'.");
            }
        }
        catch
        {
            Release(id, admitted: null, group);
            throw;
        }

        var running = new Running(call, admittedAt) { Handler = handler, Group = group };
        StartSetup(running);
        metrics.ActiveCalls.Add(1, running.RouteTag, running.DirectionTag);
        metrics.AdmittedCalls.Add(1, running.RouteTag, running.DirectionTag);
        using (logger.BeginScope(new CallScope(call)))
        {
            Log.CallAdmitted(logger, call.Id, call.Route, call.Direction);
        }

        // The run exists before the call is visible, so EndAsync and DisposeAsync always wait for a real run.
        running.Run = RunAsync(running);
        Release(id, running, group);
        running.Registered.TrySetResult();
        return call;
    }

    /// <summary>
    /// Ends a call and waits until the host has removed it and reported its end (<see cref="CallHostOptions.CallEnded"/>). A
    /// call that is already ending is waited for and keeps its reason. Does nothing for an unknown id.
    /// </summary>
    public async ValueTask EndAsync(string id, CallEnd reason)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (calls.TryGetValue(id, out Running? running))
        {
            await running.Call.HangUpAsync(reason).ConfigureAwait(false);
        }
        else
        {
            lock (gate)
            {
                running = unreported.FirstOrDefault(ending => string.Equals(ending.Call.Id, id, StringComparison.Ordinal));
            }
        }

        if (running is not null)
        {
            await running.Run.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends every call with <see cref="CallEnd.HostStopped"/>; no call is admitted afterwards. Calls still being created
    /// are waited for and then ended the same way. It returns once every admitted call's end has been reported, including
    /// calls that were already ending.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task? pending = null;
        lock (gate)
        {
            disposed = true;
            if (creating > 0)
            {
                created ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = created.Task;
            }
        }

        if (pending is not null)
        {
            await pending.ConfigureAwait(false);
        }

        foreach (string id in calls.Keys)
        {
            await EndAsync(id, CallEnd.HostStopped).ConfigureAwait(false);
        }

        // Calls that left `calls` on their own and are still being reported.
        Task[] ending;
        lock (gate)
        {
            ending = [.. unreported.Select(static running => running.Run)];
        }

        await Task.WhenAll(ending).ConfigureAwait(false);
    }

    internal int CountActive(CallGroup group)
    {
        lock (gate)
        {
            return unreported.Count(running => running.Group == group && IsActive(running));
        }
    }

    /// <summary><see cref="CallGroup.EndAsync"/>.</summary>
    internal async ValueTask EndAsync(CallGroup group, CallEnd reason)
    {
        Task? pending = null;
        lock (gate)
        {
            group.Closed = true;
            if (group.Creating > 0)
            {
                group.Created ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = group.Created.Task;
            }
        }

        if (pending is not null)
        {
            await pending.ConfigureAwait(false);
        }

        Running[] own;
        lock (gate)
        {
            own = [.. unreported.Where(running => running.Group == group)];
        }

        await Task.WhenAll(own.Select(async running =>
        {
            // A call that has left `calls` is ending already: it is only waited for.
            if (IsActive(running))
            {
                await running.Call.HangUpAsync(reason).ConfigureAwait(false);
            }

            await running.Run.ConfigureAwait(false);
        })).ConfigureAwait(false);
    }

    private bool IsActive(Running running) => calls.TryGetValue(running.Call.Id, out Running? active) && ReferenceEquals(active, running);

    private static Func<Call, (CallHandler, IAsyncDisposable?)> Single(CallHandler handler) =>
        _ => (handler, null);

    /// <summary>Ends a reservation: the call is registered when it exists, and a dispose waiting for creations is released.</summary>
    private void Release(string id, Running? admitted, CallGroup? group)
    {
        TaskCompletionSource? drained = null;
        TaskCompletionSource? groupDrained = null;
        lock (gate)
        {
            reserved.Remove(id);
            if (admitted is not null)
            {
                calls[id] = admitted;
                unreported.Add(admitted);
            }

            creating--;
            if (creating == 0 && created is not null)
            {
                drained = created;
            }

            if (group is not null && --group.Creating == 0)
            {
                groupDrained = group.Created;
            }
        }

        drained?.TrySetResult();
        groupDrained?.TrySetResult();
    }

    private void StartSetup(Running running)
    {
        Call call = running.Call;
        Activity? activity = CallDiagnostics.ActivitySource.StartActivity(CallDiagnostics.CallSetupActivityName, ActivityKind.Internal);
        if (activity is not null)
        {
            activity.SetTag("hpd.call.id", call.Id);
            activity.SetTag("hpd.call.route", call.Route);
            activity.SetTag("hpd.call.direction", CallMetrics.DirectionName(call.Direction));
            call.SetupActivityContext = activity.Context;

            // The span covers setup only; it must not become the parent of whatever runs on this flow next.
            Activity.Current = activity.Parent;
        }

        running.Setup = activity;
        running.Connected = ObserveSetupAsync(running);
    }

    /// <summary>Records the setup outcome once the call connects or fails: span, histogram, and log.</summary>
    private async Task<bool> ObserveSetupAsync(Running running)
    {
        Call call = running.Call;
        bool connected;
        CallFailure? failure = null;
        try
        {
            await call.WaitForConnectedAsync().ConfigureAwait(false);
            connected = true;
        }
        catch (CallException exception)
        {
            connected = false;
            failure = call.Failure ?? exception.Reason;
        }

        string outcome = connected ? "connected" : failure is { } reason ? CallMetrics.FailureName(reason) : "closed";
        metrics.SetupDuration.Record(
            time.GetElapsedTime(running.AdmittedAt).TotalSeconds,
            running.RouteTag,
            running.DirectionTag,
            new KeyValuePair<string, object?>("outcome", outcome));
        if (running.Setup is { } activity)
        {
            activity.SetTag("hpd.call.outcome", outcome);
            activity.SetStatus(connected ? ActivityStatusCode.Ok : ActivityStatusCode.Error, connected ? null : outcome);
            activity.Dispose();
        }

        if (connected)
        {
            using (logger.BeginScope(new CallScope(call)))
            {
                Log.CallConnected(logger, call.Id, call.Route, time.GetElapsedTime(running.AdmittedAt).TotalMilliseconds);
            }
        }

        return connected;
    }

    private async Task RunAsync(Running running)
    {
        // Starts once the call is registered, and lets AdmitAsync return the call before the handler starts using it.
        await running.Registered.Task.ConfigureAwait(false);
        Call call = running.Call;
        using IDisposable? scope = logger.BeginScope(new CallScope(call));
        Task? handled = null;
        IAsyncDisposable? handlerScope = null;
        CallEnd reason = CallEnd.HungUp;
        try
        {
            if (options.HandlerStart == CallHandlerStart.Connected && !await running.Connected.ConfigureAwait(false))
            {
                // Failed or hung up before it connected: the handler never runs.
                return;
            }

            CallHandler handler;
            try
            {
                (handler, handlerScope) = running.Handler is { } own ? (own, null) : handlers(call);
            }
            catch (Exception exception)
            {
                reason = CallEnd.HandlerFaulted;
                Report(call, exception);
                return;
            }

            handled = Task.Run(() => handler(call, running.Ending.Token));
            Task ended = call.WaitForEndAsync();
            Task first = await Task.WhenAny(handled, ended).ConfigureAwait(false);
            if (ReferenceEquals(first, handled) && handled.IsFaulted && !ended.IsCompleted)
            {
                reason = CallEnd.HandlerFaulted;
                Report(call, handled.Exception!.InnerExceptions.Count == 1 ? handled.Exception.InnerException! : handled.Exception);
            }
        }
        finally
        {
            running.Ending.Cancel();
            lock (gate)
            {
                if (calls.TryGetValue(call.Id, out Running? stored) && ReferenceEquals(stored, running))
                {
                    calls.TryRemove(call.Id, out _);
                }
            }

            try
            {
                await call.HangUpAsync(reason).ConfigureAwait(false);
                await running.Connected.ConfigureAwait(false);
                Ended(running);
            }
            finally
            {
                lock (gate)
                {
                    unreported.Remove(running);
                }
            }

            if (handled is null)
            {
                await DisposeScopeAsync(handlerScope).ConfigureAwait(false);
            }
            else
            {
                // A handler that throws after its call ended, for example on a closed source, is not reported. Its scope
                // outlives it, so the handler never sees its services disposed under it.
                _ = FinishHandlerAsync(handled, handlerScope);
            }
        }
    }

    private void Ended(Running running)
    {
        Call call = running.Call;
        CallEnd end = call.End ?? CallEnd.HungUp;
        CallFailure? failure = call.Failure;
        double seconds = time.GetElapsedTime(running.AdmittedAt).TotalSeconds;
        KeyValuePair<string, object?> endTag = new("end", CallMetrics.EndName(end));
        metrics.ActiveCalls.Add(-1, running.RouteTag, running.DirectionTag);
        metrics.EndedCalls.Add(
            1,
            running.RouteTag,
            running.DirectionTag,
            endTag,
            new KeyValuePair<string, object?>("failure", failure is { } reason ? CallMetrics.FailureName(reason) : "none"));
        metrics.CallDuration.Record(seconds, running.RouteTag, running.DirectionTag, endTag);
        try
        {
            long dropped = call.Audios.Sum(static audio => audio.Statistics.DroppedPackets);
            if (dropped > 0)
            {
                metrics.AudioPacketsLost.Add(dropped, running.RouteTag);
            }
        }
        catch (Exception)
        {
            // Statistics of a closed call kind that cannot report them are not worth failing the end over.
        }

        if (failure is { } failed)
        {
            Log.CallEndedWithFailure(logger, call.Id, call.Route, end, failed, seconds);
        }
        else
        {
            Log.CallEnded(logger, call.Id, call.Route, end, seconds);
        }

        if (options.CallEnded is { } callEnded)
        {
            try
            {
                callEnded(call);
            }
            catch (Exception exception)
            {
                Log.CallEndedCallbackFailed(logger, call.Id, exception);
            }
        }
    }

    private async Task FinishHandlerAsync(Task handled, IAsyncDisposable? handlerScope)
    {
        try
        {
            await handled.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Reported already when it mattered; a handler failing after its call ended is not.
        }

        await DisposeScopeAsync(handlerScope).ConfigureAwait(false);
    }

    private async ValueTask DisposeScopeAsync(IAsyncDisposable? handlerScope)
    {
        if (handlerScope is null)
        {
            return;
        }

        try
        {
            await handlerScope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.HandlerScopeDisposeFailed(logger, exception);
        }
    }

    private void Report(Call call, Exception exception)
    {
        if (options.HandlerFailed is { } report)
        {
            try
            {
                report(call, exception);
            }
            catch (Exception callbackFailure)
            {
                // A failing report must not stop the call from ending.
                Log.HandlerFailedCallbackFailed(logger, call.Id, callbackFailure);
            }

            return;
        }

        Log.HandlerFailed(logger, call.Id, call.Route, exception);
    }

    private sealed class Running(Call call, long admittedAt)
    {
        public Call Call { get; } = call;

        public long AdmittedAt { get; } = admittedAt;

        public KeyValuePair<string, object?> RouteTag { get; } = new("route", call.Route);

        public KeyValuePair<string, object?> DirectionTag { get; } = new("direction", CallMetrics.DirectionName(call.Direction));

        public CancellationTokenSource Ending { get; } = new();

        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Activity? Setup { get; set; }

        public Task<bool> Connected { get; set; } = Task.FromResult(false);

        public Task Run { get; set; } = Task.CompletedTask;

        /// <summary>The front end's group that admitted the call, or null.</summary>
        public CallGroup? Group { get; init; }

        /// <summary>The handler the front end gave this call, or null for the host's.</summary>
        public CallHandler? Handler { get; init; }
    }

    /// <summary>The log scope of one call: <c>CallId</c>, <c>Route</c>, and <c>Direction</c>.</summary>
    private sealed class CallScope(Call call) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => 3;

        public KeyValuePair<string, object?> this[int index] => index switch
        {
            0 => new("CallId", call.Id),
            1 => new("Route", call.Route),
            2 => new("Direction", call.Direction),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            for (int i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"CallId:{call.Id} Route:{call.Route} Direction:{call.Direction}";
    }

    // Event ids: HPD.Calls owns 1000-1199 (the host uses 1000-1099, CallVideo 1100-1199). HPD.Media.Sip owns 2000-2999.
    private static partial class Log
    {
        [LoggerMessage(EventId = 1000, EventName = "CallAdmitted", Level = LogLevel.Information, Message = "Call {CallId} admitted on route {Route} ({Direction}).")]
        public static partial void CallAdmitted(ILogger logger, string callId, string route, CallDirection direction);

        [LoggerMessage(EventId = 1001, EventName = "CallConnected", Level = LogLevel.Information, Message = "Call {CallId} on route {Route} connected after {SetupMilliseconds:F0} ms.")]
        public static partial void CallConnected(ILogger logger, string callId, string route, double setupMilliseconds);

        [LoggerMessage(EventId = 1002, EventName = "CallEnded", Level = LogLevel.Information, Message = "Call {CallId} on route {Route} ended: {End} after {DurationSeconds:F1} s.")]
        public static partial void CallEnded(ILogger logger, string callId, string route, CallEnd end, double durationSeconds);

        [LoggerMessage(EventId = 1003, EventName = "CallEndedWithFailure", Level = LogLevel.Information, Message = "Call {CallId} on route {Route} ended: {End} ({Failure}) after {DurationSeconds:F1} s.")]
        public static partial void CallEndedWithFailure(ILogger logger, string callId, string route, CallEnd end, CallFailure failure, double durationSeconds);

        [LoggerMessage(EventId = 1004, EventName = "HandlerFailed", Level = LogLevel.Error, Message = "The handler for call {CallId} on route {Route} failed.")]
        public static partial void HandlerFailed(ILogger logger, string callId, string route, Exception exception);

        [LoggerMessage(EventId = 1005, EventName = "CallRefused", Level = LogLevel.Warning, Message = "Call {CallId} refused: the host already runs {MaxCalls} calls.")]
        public static partial void CallRefused(ILogger logger, string callId, int maxCalls);

        [LoggerMessage(EventId = 1006, EventName = "CallEndedCallbackFailed", Level = LogLevel.Warning, Message = "The CallEnded callback for call {CallId} failed.")]
        public static partial void CallEndedCallbackFailed(ILogger logger, string callId, Exception exception);

        [LoggerMessage(EventId = 1007, EventName = "HandlerFailedCallbackFailed", Level = LogLevel.Warning, Message = "The HandlerFailed callback for call {CallId} failed.")]
        public static partial void HandlerFailedCallbackFailed(ILogger logger, string callId, Exception exception);

        [LoggerMessage(EventId = 1008, EventName = "HandlerScopeDisposeFailed", Level = LogLevel.Warning, Message = "Disposing a call handler's scope failed.")]
        public static partial void HandlerScopeDisposeFailed(ILogger logger, Exception exception);
    }
}
