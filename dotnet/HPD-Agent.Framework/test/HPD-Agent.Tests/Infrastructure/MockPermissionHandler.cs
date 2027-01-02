namespace HPD.Agent.Tests.Infrastructure;
using HPD.Agent;
/// <summary>
/// Mock permission handler that automatically responds to permission requests during tests.
/// Allows programmatic control over approval/denial decisions.
/// </summary>
public sealed class MockPermissionHandler : IDisposable
{
    private readonly Agent _agent;
    private readonly Task _handlerTask;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<IDisposable> _subscriptions = new();
    private readonly List<PermissionRequestEvent> _capturedRequests = new();
    private readonly List<AgentEvent> _capturedEvents = new();
    private readonly Queue<PermissionResponse> _queuedResponses = new();
    private readonly HashSet<string> _handledPermissionRequests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _capturedMiddlewareEvents = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private bool _autoApprove = false;
    private bool _autoDeny = false;

    /// <summary>
    /// Permission response configuration.
    /// </summary>
    public record PermissionResponse(
        bool Approved,
        string? DenialReason = null,
        string? ChoiceId = null);

    /// <summary>Handles the requests of the runtime's default agent, which the caller has already built.</summary>
    internal MockPermissionHandler(
        AgentRuntime runtime, IAsyncEnumerable<AgentEvent> eventStream, Action<MockPermissionHandler>? answers = null)
        : this(runtime.GetAgentAsync().GetAwaiter().GetResult(), eventStream, answers)
    {
    }

    /// <param name="answers">
    /// Sets the answers before the first request can arrive. A request that finds none is approved, so answers set after
    /// construction can come too late.
    /// </param>
    internal MockPermissionHandler(
        Agent agent, IAsyncEnumerable<AgentEvent> eventStream, Action<MockPermissionHandler>? answers = null)
    {
        _agent = agent;
        answers?.Invoke(this);
        _subscriptions.Add(agent.EventCoordinator.Subscribe<PermissionRequestEvent>(
            evt => new ValueTask(HandleEventAsync(evt))));
        _subscriptions.Add(agent.EventCoordinator.Subscribe<InterruptionHandledEvent>(
            evt => new ValueTask(HandleEventAsync(evt))));
        _subscriptions.Add(agent.EventCoordinator.Subscribe<PermissionResolvedEvent>(
            evt => new ValueTask(HandleEventAsync(evt))));
        _handlerTask = Task.Run(async () => await HandleEventsAsync(eventStream));
    }

    /// <summary>
    /// Gets all permission requests that were captured.
    /// </summary>
    public IReadOnlyList<PermissionRequestEvent> CapturedRequests
    {
        get
        {
            lock (_lock)
            {
                return _capturedRequests.ToList();
            }
        }
    }

    /// <summary>
    /// Gets all events that were captured.
    /// </summary>
    public IReadOnlyList<AgentEvent> CapturedEvents
    {
        get
        {
            lock (_lock)
            {
                return _capturedEvents.ToList();
            }
        }
    }

    /// <summary>
    /// Configures handler to automatically approve all permission requests.
    /// </summary>
    public MockPermissionHandler AutoApproveAll()
    {
        lock (_lock)
        {
            _autoApprove = true;
            _autoDeny = false;
        }
        return this;
    }

    /// <summary>
    /// Configures handler to automatically deny all permission requests.
    /// </summary>
    public MockPermissionHandler AutoDenyAll(string reason = "Denied by test")
    {
        lock (_lock)
        {
            _autoApprove = false;
            _autoDeny = true;
        }
        return this;
    }

    /// <summary>
    /// Queues a specific response for the next permission request.
    /// </summary>
    public MockPermissionHandler EnqueueResponse(bool approved, string? denialReason = null, string? choiceId = null)
    {
        lock (_lock)
        {
            _queuedResponses.Enqueue(new PermissionResponse(approved, denialReason, choiceId));
        }
        return this;
    }

    /// <summary>
    /// Queues multiple responses.
    /// </summary>
    public MockPermissionHandler EnqueueResponses(params PermissionResponse[] responses)
    {
        lock (_lock)
        {
            foreach (var response in responses)
            {
                _queuedResponses.Enqueue(response);
            }
        }
        return this;
    }

    private async Task HandleEventsAsync(IAsyncEnumerable<AgentEvent> eventStream)
    {
        try
        {
            await foreach (var evt in eventStream.WithCancellation(_cts.Token))
            {
                await HandleEventAsync(evt);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when disposed
        }
    }

    private Task CaptureMiddlewareEventAsync(AgentEvent evt)
    {
        lock (_lock)
        {
            if (_capturedMiddlewareEvents.Add(GetMiddlewareEventKey(evt)))
                _capturedEvents.Add(evt);
        }

        return Task.CompletedTask;
    }

    private async Task HandleEventAsync(AgentEvent evt)
    {
        // Capture ALL events from the run stream.
        lock (_lock)
        {
            _capturedEvents.Add(evt);
        }

        if (evt is PermissionRequestEvent permissionRequest)
        {
            PermissionResponse response;
            lock (_lock)
            {
                if (!_handledPermissionRequests.Add(permissionRequest.RequestId))
                    return;

                _capturedRequests.Add(permissionRequest);

                if (_queuedResponses.Count > 0)
                {
                    response = _queuedResponses.Dequeue();
                }
                else if (_autoApprove)
                {
                    response = new PermissionResponse(true);
                }
                else if (_autoDeny)
                {
                    response = new PermissionResponse(false, "Denied by test");
                }
                else
                {
                    response = new PermissionResponse(true);
                }
            }

            await _agent.AnswerRequestAsync(new PermissionResponseEvent(
                permissionRequest.RequestId,
                permissionRequest.SourceName,
                response.ChoiceId ?? permissionRequest.Choices.First(choice => choice.Kind == (response.Approved ? HPD.Agent.Permissions.PermissionDecisionKind.Allow : HPD.Agent.Permissions.PermissionDecisionKind.Deny)).Id,
                response.DenialReason));
        }
    }

    private static string GetMiddlewareEventKey(AgentEvent evt) =>
        $"{evt.GetType().FullName}:{evt.GetHashCode()}";

    /// <summary>
    /// Waits for a specific number of permission requests to be captured.
    /// </summary>
    public async Task<bool> WaitForRequestsAsync(int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);

        while (DateTime.UtcNow < deadline)
        {
            lock (_lock)
            {
                if (_capturedRequests.Count >= count)
                    return true;
            }

            await Task.Delay(10);
        }

        return false;
    }

    /// <summary>
    /// Waits for the event stream to complete (agent loop finished).
    /// </summary>
    public async Task WaitForCompletionAsync(TimeSpan timeout)
    {
        var completed = await Task.WhenAny(_handlerTask, Task.Delay(timeout));
        if (completed != _handlerTask)
        {
            int requestCount;
            int eventCount;
            lock (_lock)
            {
                requestCount = _capturedRequests.Count;
                eventCount = _capturedEvents.Count;
            }
            string eventTypes;
            lock (_lock)
            {
                eventTypes = string.Join(", ", _capturedEvents.Select(e => e.GetType().Name).TakeLast(12));
            }

            throw new TimeoutException(
                $"MockPermissionHandler did not complete within {timeout.TotalSeconds} seconds. " +
                $"Captured {requestCount} permission request(s) and {eventCount} event(s). " +
                $"Recent events: {eventTypes}.");
        }
    }

    /// <summary>
    /// Waits until an event of this kind was captured. What is published during a run reaches its subscribers by itself, each kind in its own
    /// time, and so perhaps only after the run has ended.
    /// </summary>
    public async Task WaitForEventAsync<TEvent>(Func<TEvent, bool>? which = null) where TEvent : AgentEvent
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); !CapturedEvents.OfType<TEvent>().Any(which ?? (static _ => true)); await Task.Delay(5))
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException($"No {typeof(TEvent).Name} was captured.");
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        foreach (var subscription in _subscriptions)
            subscription.Dispose();
        try
        {
            _handlerTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Expected - task was cancelled
        }
        _cts.Dispose();
    }
}
