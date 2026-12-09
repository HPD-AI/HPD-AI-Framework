using System.Collections.Concurrent;

namespace HPD.Agent;

// Requests the runtime owns: no agent raised them and no turn waits on them. Features use them, for example to ask for
// approval between two agent runs.
public sealed partial class AgentRuntime
{
    private readonly ConcurrentDictionary<string, RuntimeRequest> _runtimeRequests = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _requestCancellation = new();

    // Recently ended ids, so a late answer is reported as such instead of being routed to an agent.
    private const int RememberedRequests = 1024;
    private readonly ConcurrentDictionary<string, byte> _endedRuntimeRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _endedRuntimeRequestOrder = new();

    private sealed record RuntimeRequest(ThreadKey Thread, string? ThreadExecutionId);

    /// <summary>Publishes an event on a thread: committed first when its type is durable.</summary>
    internal async ValueTask<AgentEvent> PublishOnThreadAsync(
        ThreadKey thread,
        AgentEvent evt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ThrowIfClosed();
        var scoped = ThreadEventValidation.PrepareForAppend(thread.SessionId, thread.ThreadId, evt);
        await LoadThreadLineageAsync(thread, cancellationToken).ConfigureAwait(false);
        return await CreateRuntimePublisher().PublishAsync(thread, scoped, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes a request on a thread and waits for its response, which arrives as a <see cref="RespondInputEvent"/>.
    /// </summary>
    internal async Task<TResponse> RequestOnThreadAsync<TRequest, TResponse>(
        ThreadKey thread,
        TRequest request,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
        where TRequest : AgentEvent, IAgentRequestEvent<TResponse>
        where TResponse : AgentEvent, IAgentResponseEvent
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposed();
        var scoped = (TRequest)ThreadEventValidation.PrepareForAppend(thread.SessionId, thread.ThreadId, request);
        await LoadThreadLineageAsync(thread, cancellationToken).ConfigureAwait(false);
        if (!_runtimeRequests.TryAdd(scoped.RequestId, new RuntimeRequest(thread, scoped.ThreadExecutionId)))
            throw new InvalidOperationException($"Duplicate request ID: {scoped.RequestId}");

        _endedRuntimeRequests.TryRemove(scoped.RequestId, out _);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _requestCancellation.Token);
        var published = false;
        HPD.Events.RequestHandle? handle = null;
        try
        {
            var route = AgentEventRoutes.Create(_eventCoordinator, scoped);
            handle = _eventCoordinator.RegisterRequest<TRequest, TResponse>(
                scoped,
                route,
                new HPD.Events.RequestOptions { Timeout = timeout, CancellationToken = lifetime.Token });
            await CreateRuntimePublisher().PublishAsync(thread, scoped, lifetime.Token).ConfigureAwait(false);
            published = true;
            return (TResponse)await handle.Response.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (published && !lifetime.IsCancellationRequested && timeout is not null)
        {
            // The coordinator cancels an expired request; nobody asked for it to be withdrawn.
            await EndRuntimeRequestAsync(
                thread, scoped, AgentRequestTerminalKind.Expired, "The request deadline elapsed.").ConfigureAwait(false);
            throw new TimeoutException($"Request '{scoped.RequestId}' was not answered within {timeout}.");
        }
        catch when (published)
        {
            await EndRuntimeRequestAsync(
                thread, scoped, AgentRequestTerminalKind.Cancelled, "The request was cancelled.").ConfigureAwait(false);
            throw;
        }
        catch
        {
            handle?.Cancel("Request publication failed.");
            throw;
        }
        finally
        {
            RememberEnded(scoped.RequestId);
        }
    }

    private void RememberEnded(string requestId)
    {
        if (_endedRuntimeRequests.TryAdd(requestId, 0))
            _endedRuntimeRequestOrder.Enqueue(requestId);
        _runtimeRequests.TryRemove(requestId, out _);
        while (_endedRuntimeRequestOrder.Count > RememberedRequests &&
               _endedRuntimeRequestOrder.TryDequeue(out var oldest))
            _endedRuntimeRequests.TryRemove(oldest, out _);
    }

    private async ValueTask EndRuntimeRequestAsync(
        ThreadKey thread,
        IAgentRequestEvent request,
        AgentRequestTerminalKind kind,
        string reason)
    {
        // The store may already be going away with the runtime.
        if (Volatile.Read(ref _disposeState) != 0)
            return;
        await CreateRuntimePublisher().PublishAsync(
            thread,
            ThreadEventValidation.PrepareForAppend(
                thread.SessionId,
                thread.ThreadId,
                new AgentRequestTerminatedEvent(
                    request.RequestId, request.SourceName, kind, reason, DateTimeOffset.UtcNow)),
            CancellationToken.None).ConfigureAwait(false);
    }

    private bool IsRuntimeResponse(AgentInputEvent input) =>
        input is RespondInputEvent { Response: IAgentResponseEvent response } &&
        (_runtimeRequests.ContainsKey(response.RequestId) || _endedRuntimeRequests.ContainsKey(response.RequestId));

    private async Task<AgentInputResult> RespondToRuntimeRequestAsync(
        RespondInputEvent input,
        CancellationToken cancellationToken)
    {
        var response = (IAgentResponseEvent)input.Response;
        if (!_runtimeRequests.TryGetValue(response.RequestId, out var request))
            return Responded(AgentRespondStatus.AlreadyResolved, response.RequestId, "The request already ended.");

        // A response may omit its address; one it states must be the request's.
        var supplied = input.Response;
        if ((supplied.SessionId is not null && supplied.SessionId != request.Thread.SessionId) ||
            (supplied.ThreadId is not null && supplied.ThreadId != request.Thread.ThreadId) ||
            (input.SessionId is not null && input.SessionId != request.Thread.SessionId) ||
            (input.ThreadId is not null && input.ThreadId != request.Thread.ThreadId))
            return Responded(AgentRespondStatus.TargetMismatch, response.RequestId,
                "The response does not target the request's thread.");

        var scoped = RespondInputEvent.WithResponder(
            supplied with
            {
                SessionId = request.Thread.SessionId,
                ThreadId = request.Thread.ThreadId,
                ThreadExecutionId = request.ThreadExecutionId
            },
            input.ResponderId,
            runLabels: null);
        var publisher = CreateRuntimePublisher();
        var result = await _eventCoordinator.RespondAsync(
            response.RequestId,
            scoped,
            async (accepted, _) => await publisher.PublishAsync(
                request.Thread,
                ThreadEventValidation.PrepareForAppend(
                    request.Thread.SessionId, request.Thread.ThreadId, (AgentEvent)accepted),
                CancellationToken.None).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return new AgentInputResult.Responded(result.ToAgentResult());

        static AgentInputResult Responded(AgentRespondStatus status, string requestId, string message) =>
            new AgentInputResult.Responded(new AgentRespondResult(status, requestId, message));
    }

    private AgentEventPublisher CreateRuntimePublisher() =>
        new(SessionStore, _eventCoordinator, _eventContentArchiver);
}
