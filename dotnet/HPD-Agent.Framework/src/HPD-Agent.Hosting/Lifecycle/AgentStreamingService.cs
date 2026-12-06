using HPD.Agent;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Serialization;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentStreamingService : IAgentStreamingService
{
    private readonly HPDAgentHost _host;
    private readonly ILogger<AgentStreamingService>? _logger;
    private readonly AgentInputComposition _inputComposition;

    public AgentStreamingService(
        HPDAgentHost host,
        ILogger<AgentStreamingService>? logger = null,
        AgentInputComposition? inputComposition = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger;
        _inputComposition = inputComposition ?? AgentInputCompositionHost.ResolveDefault();
    }

    /// <inheritdoc />
    public async Task<AgentServiceResult<ThreadEventObservationLease>> ObserveThreadEventsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(anchor.SessionId) || string.IsNullOrWhiteSpace(anchor.ThreadId))
            return AgentServiceResult<ThreadEventObservationLease>.Validation(
                "InvalidThreadKey",
                "A complete non-empty session/thread key is required.");
        if (hierarchy is < AgentEventHierarchy.ExactThread or > AgentEventHierarchy.ThreadAndDescendants)
            return AgentServiceResult<ThreadEventObservationLease>.Validation(
                "InvalidEventHierarchy",
                $"Unknown agent event hierarchy value '{(int)hierarchy}'.");

        if (await _host.Store.LoadSessionAsync(anchor.SessionId, cancellationToken) == null)
            return AgentServiceResult<ThreadEventObservationLease>.NotFound;

        if (await _host.Store.GetThreadAsync(anchor, cancellationToken).ConfigureAwait(false) == null)
            return AgentServiceResult<ThreadEventObservationLease>.NotFound;

        // Every agent in the runtime publishes under the default agent's events.
        var liveEvents = _host.Runtime.Subscribe(
            anchor,
            hierarchy,
            HPD.Events.EventInboxOptions.Deterministic());
        return AgentServiceResult<ThreadEventObservationLease>.Success(
            new ThreadEventObservationLease(_host.Store, anchor, hierarchy, liveEvents));
    }

    public async Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        if (!_inputComposition.IsPublic(input.GetType()))
            return AgentServiceResult<InputSubmissionDto>.Validation("InternalInput", "This input is reserved for the internal runtime.");

        // Inside the runtime a user message with an execution id resumes reserved work; callers
        // outside it never name one.
        if (input is UserMessagesInputEvent { ThreadExecutionId: not null })
            return AgentServiceResult<InputSubmissionDto>.Validation(
                "ThreadExecutionIdNotAllowed",
                "A user message names no execution; it joins the running turn or starts one.");

        var route = await ValidateExecutionRouteAsync(input.AgentId, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (route.Status != AgentServiceStatus.Success)
            return new AgentServiceResult<InputSubmissionDto>(route.Status, default, route.ErrorCode, route.ErrorMessage, route.ErrorMessages);

        // Work outlives the request, and HTTP does not wait on a busy thread: a user message joins the
        // running turn or starts; anything that cannot do either is queued and starts after the active turn.
        // Control input completes within the request.
        var work = AgentInputEvent.GetRoutingClass(input.GetType()) == AgentInputRoutingClass.Work;
        var message = input is UserMessagesInputEvent;
        var run = _host.Runtime.RunAsync(
            ApplyRouteScope(input, sessionId, threadId),
            work && !message ? new AgentRunOptions { WhenBusy = AgentBusyBehavior.Queue } : null,
            work ? CancellationToken.None : cancellationToken);
        if (work)
            _ = ObserveExecutionAsync(run);

        AgentAdmission admission;
        try
        {
            admission = await run.Started.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NoDefaultAgentException exception)
        {
            // A runtime with no code agents has no default agent; its inputs name their agent.
            return AgentServiceResult<InputSubmissionDto>.Validation("AgentIdRequired", exception.Message);
        }
        var result = admission is AgentAdmission.NoExecution
            ? await run.Completion.WaitAsync(cancellationToken).ConfigureAwait(false)
            : null;

        return admission switch
        {
            AgentAdmission.Started started => AgentServiceResult<InputSubmissionDto>.Success(
                new InputSubmissionDto("started", started.ThreadExecutionId, started.StartedAt)),
            AgentAdmission.Interrupted interrupted => AgentServiceResult<InputSubmissionDto>.Success(
                new InputSubmissionDto("started", interrupted.ThreadExecutionId, interrupted.StartedAt)),
            AgentAdmission.Joined joined => AgentServiceResult<InputSubmissionDto>.Success(
                new InputSubmissionDto("steered", joined.ThreadExecutionId)),
            AgentAdmission.Queued queued => AgentServiceResult<InputSubmissionDto>.Success(
                new InputSubmissionDto("queued", ActiveThreadExecutionId: queued.ActiveThreadExecutionId)),
            AgentAdmission.Rejected rejected => AgentServiceResult<InputSubmissionDto>.ConflictWith(
                "ThreadExecutionActive",
                $"Thread '{threadId}' in session '{sessionId}' already has an active execution '{rejected.ActiveThreadExecutionId}'."),
            _ => AgentServiceResult<InputSubmissionDto>.Success(result switch
            {
                AgentInputResult.Control control => new InputSubmissionDto(
                    ToWireDisposition(control.Disposition), control.ThreadExecutionId ?? input.ThreadExecutionId),
                _ => new InputSubmissionDto("completed", input.ThreadExecutionId, Result: result)
            })
        };
    }

    private async Task ObserveExecutionAsync(AgentRun run)
    {
        // The execution's lease commits its finish; this only observes the run's outcome.
        try
        {
            _ = await run.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Hosted thread execution ended with an exception.");
        }
    }

    private static string ToWireDisposition(AgentInputDisposition disposition) => disposition switch
    {
        AgentInputDisposition.Completed => "completed",
        AgentInputDisposition.Started => "started",
        AgentInputDisposition.Accepted => "accepted",
        AgentInputDisposition.NoActiveExecution => "no_active_execution",
        AgentInputDisposition.ActiveExecutionMismatch => "active_execution_mismatch",
        AgentInputDisposition.ActiveInputNotSteerable => "active_input_not_steerable",
        AgentInputDisposition.ExecutionFinishing => "execution_finishing",
        AgentInputDisposition.Queued => "queued",
        _ => throw new ArgumentOutOfRangeException(nameof(disposition), disposition, null)
    };

    public async Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var key = new ThreadKey(sessionId, threadId);
        // Reading the state finishes executions interrupted without a live owner.
        var state = await _host.Runtime.Executions.GetStateAsync(key, cancellationToken).ConfigureAwait(false);
        if (state is null)
            return AgentServiceResult<ThreadRuntimeStateDto>.NotFound;
        var journal = await _host.Store.CollectThreadEventsAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{sessionId}/{threadId}' lost its journal during state reconciliation.");
        // The thread's active execution, whichever agent runs it.
        var activeExecution = ToExecutionDto(state.Active, sessionId, threadId);

        var pendingRequests = AgentRequestProjector
            .ProjectPending(journal, activeExecution?.ThreadExecutionId)
            .Select(item => new PendingAgentRequestDto(item, item.Timestamp))
            .ToArray();

        return AgentServiceResult<ThreadRuntimeStateDto>.Success(new ThreadRuntimeStateDto(
            state.Head,
            activeExecution,
            pendingRequests));
    }

    public async Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
        string sessionId,
        string threadId,
        AgentRunConfig? runConfig,
        CancellationToken cancellationToken = default)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken) == null)
            return AgentServiceResult<ThreadContextUsage>.NotFound;

        var thread = await _host.Store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ThreadHistory, cancellationToken)
            .ConfigureAwait(false);
        if (thread == null)
            return AgentServiceResult<ThreadContextUsage>.NotFound;

        var estimator = new ThreadContextUsageEstimator();
        var usage = await estimator.EstimateAsync(thread, runConfig ?? new AgentRunConfig(), cancellationToken)
            .ConfigureAwait(false);
        return AgentServiceResult<ThreadContextUsage>.Success(usage);
    }

    public AgentInputEvent ApplyRouteScope(
        AgentInputEvent input,
        string sessionId,
        string threadId,
        string? threadExecutionId = null)
    {
        return input with
        {
            SessionId = sessionId,
            ThreadId = threadId,
            ThreadExecutionId = threadExecutionId ?? input.ThreadExecutionId
        };
    }

    private static ThreadExecutionDto? ToExecutionDto(ActiveThreadExecutionLookup active, string sessionId, string threadId) =>
        active is { IsActive: true, ThreadExecutionId: { } executionId, AgentId: { } agentId }
            ? new(
                executionId,
                agentId,
                sessionId,
                threadId,
                ThreadExecutionStatus.Active,
                active.StartedAt ?? DateTimeOffset.UtcNow,
                null,
                null,
                [],
                [])
            : null;

    /// <summary>
    /// Checks that the session, the thread, and a named agent exist. An input that names no agent runs on the thread's
    /// running execution or the default agent; in a runtime without one it is refused as <c>AgentIdRequired</c>.
    /// </summary>
    private async Task<AgentServiceResult> ValidateExecutionRouteAsync(
        string? agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) == null)
            return AgentServiceResult.NotFound;
        if (await _host.Store.GetThreadAsync(new ThreadKey(sessionId, threadId), cancellationToken)
                .ConfigureAwait(false) == null)
            return AgentServiceResult.NotFound;
        if (agentId is not null &&
            await _host.Runtime.Agents.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
            return AgentServiceResult.NotFound;
        return AgentServiceResult.Success;
    }

}
