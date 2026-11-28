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
        var liveEvents = _host.Agent.Subscribe(
            anchor,
            hierarchy,
            HPD.Events.EventInboxOptions.Deterministic());
        return AgentServiceResult<ThreadEventObservationLease>.Success(
            new ThreadEventObservationLease(_host.Store, anchor, hierarchy, liveEvents));
    }

    public async Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string agentId,
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        if (!_inputComposition.IsPublic(input.GetType()))
            return AgentServiceResult<InputSubmissionDto>.Validation("InternalInput", "This input is reserved for the internal runtime.");

        var routingClass = AgentInputEvent.GetRoutingClass(input.GetType());
        if (routingClass == AgentInputRoutingClass.ActiveControl)
            return await SubmitActiveControlAsync(agentId, sessionId, threadId, input, cancellationToken)
                .ConfigureAwait(false);
        if (routingClass == AgentInputRoutingClass.SessionControl)
            return await SubmitSessionControlAsync(agentId, sessionId, threadId, input, cancellationToken)
                .ConfigureAwait(false);

        var route = await ValidateExecutionRouteAsync(agentId, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (route.Status != AgentServiceStatus.Success)
            return new AgentServiceResult<InputSubmissionDto>(route.Status, default, route.ErrorCode, route.ErrorMessage, route.ErrorMessages);

        if (input is UserMessagesInputEvent { ThreadExecutionId: not null })
            return AgentServiceResult<InputSubmissionDto>.Validation(
                "ThreadExecutionIdNotAllowed",
                "A user message names no execution; it joins the running turn or starts one.");

        // The run outlives the request. A user message joins the running turn or starts the next
        // one; other work on a busy thread is a conflict, not a wait.
        var message = input is UserMessagesInputEvent;
        var run = _host.Agent.RunAsync(
            ApplyRouteScope(input, agentId, sessionId, threadId),
            message ? null : new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject },
            CancellationToken.None);
        _ = ObserveExecutionAsync(run);
        var start = await run.Started.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (message && start is AgentRunStart.NoExecution &&
            await run.Completion.WaitAsync(cancellationToken).ConfigureAwait(false) is AgentInputResult.Steered steered)
        {
            return AgentServiceResult<InputSubmissionDto>.Success(
                new InputSubmissionDto("steered", steered.ThreadExecutionId));
        }
        return start switch
        {
            AgentRunStart.Started started => AgentServiceResult<InputSubmissionDto>.Success(
                new InputSubmissionDto("started", started.ThreadExecutionId, started.StartedAt)),
            AgentRunStart.Busy busy => AgentServiceResult<InputSubmissionDto>.ConflictWith(
                "ThreadExecutionActive",
                $"Thread '{threadId}' in session '{sessionId}' already has an active execution '{busy.ActiveThreadExecutionId}'."),
            _ => throw new InvalidOperationException($"Work input '{input.GetType().Name}' started no execution.")
        };
    }

    /// <inheritdoc />
    public async Task<AgentServiceResult<InputSubmissionDto>> SubmitSubAgentInputAsync(
        string controllerAgentId,
        string controllerSessionId,
        string controllerThreadId,
        SubAgentLocalId localId,
        string childAgentId,
        string childSessionId,
        string childThreadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        if (!_inputComposition.IsPublic(input.GetType()))
            return AgentServiceResult<InputSubmissionDto>.Validation("InternalInput", "This input is reserved for the trusted runtime.");

        if (string.IsNullOrWhiteSpace(controllerAgentId) ||
            string.IsNullOrWhiteSpace(childAgentId) ||
            string.IsNullOrWhiteSpace(controllerSessionId) ||
            string.IsNullOrWhiteSpace(controllerThreadId) ||
            string.IsNullOrWhiteSpace(childSessionId) ||
            string.IsNullOrWhiteSpace(childThreadId))
            return AgentServiceResult<InputSubmissionDto>.Validation(
                "SubAgentRouteRequired", "A complete controller and child route is required.");

        try
        {
            var controllerThread = new ThreadKey(controllerSessionId, controllerThreadId);
            var childThread = new ThreadKey(childSessionId, childThreadId);
            var subAgents = await _host.Store
                .GetSubAgentsAsync(controllerThread, cancellationToken)
                .ConfigureAwait(false);
            if (subAgents is null)
                return AgentServiceResult<InputSubmissionDto>.Validation(
                    "subagent_controller_route_mismatch",
                    "The controller thread does not exist.");

            // The route names the child by the controller's local id; the run names it by its thread.
            if (subAgents.FirstOrDefault(entry => entry.LocalId == localId) is not SubAgentAvailableChild { Child: var child })
                return AgentServiceResult<InputSubmissionDto>.Validation("subagent_unknown", "subagent_unknown");
            if (!string.Equals(child.ChildAgentId, childAgentId, StringComparison.Ordinal) || child.ChildThread != childThread)
                return AgentServiceResult<InputSubmissionDto>.Validation("subagent_route_mismatch", "subagent_route_mismatch");

            // The runtime checks that the controller is the child's parent or holds a grant for it.
            var run = _host.Agent.RunAsync(
                ApplyRouteScope(input, childAgentId, childSessionId, childThreadId),
                new AgentRunOptions { Controller = controllerThread },
                cancellationToken);
            var result = await run.ConfigureAwait(false);
            var control = result as AgentInputResult.Control
                ?? throw new InvalidOperationException($"Controlled subagent input returned '{result.GetType().Name}'.");
            return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(
                ToWireDisposition(control.Disposition),
                control.ThreadExecutionId,
                DateTimeOffset.UtcNow));
        }
        catch (InvalidOperationException exception) when (exception.Message is
            "subagent_unknown" or "subagent_route_mismatch" or "subagent_controller_grant_required")
        {
            return AgentServiceResult<InputSubmissionDto>.Validation(exception.Message, exception.Message);
        }
    }

    private async Task<AgentServiceResult<InputSubmissionDto>> SubmitActiveControlAsync(
        string routeAgentId,
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken)
    {
        var activeExecution = await HostedThreadExecutions.FindActiveAsync(
                _host.Agent, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (activeExecution is null)
        {
            return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(
                "no_active_execution",
                input.ThreadExecutionId));
        }

        if (!string.Equals(routeAgentId, activeExecution.AgentId, StringComparison.Ordinal))
        {
            return AgentServiceResult<InputSubmissionDto>.ConflictWith(
                "ActiveExecutionAgentMismatch",
                $"Active execution '{activeExecution.ThreadExecutionId}' belongs to agent '{activeExecution.AgentId}'.");
        }

        if (string.IsNullOrWhiteSpace(input.ThreadExecutionId))
        {
            return AgentServiceResult<InputSubmissionDto>.Validation(
                "ThreadExecutionIdRequired",
                "Active-control input requires ThreadExecutionId.");
        }

        if (!string.Equals(input.ThreadExecutionId, activeExecution.ThreadExecutionId, StringComparison.Ordinal))
        {
            return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(
                "active_execution_mismatch",
                input.ThreadExecutionId,
                ActiveExecution: ToExecutionDto(activeExecution)));
        }

        var agent = activeExecution.Agent;
        if (agent is null)
        {
            return AgentServiceResult<InputSubmissionDto>.ConflictWith(
                "ActiveRuntimeUnavailable",
                $"Active execution '{activeExecution.ThreadExecutionId}' has no cached runtime.");
        }

        var scoped = ApplyRouteScope(input, routeAgentId, sessionId, threadId);
        var result = await agent.RunAsync(scoped, cancellationToken).ConfigureAwait(false);
        var (disposition, executionId) = result switch
        {
            AgentInputResult.Control control => (control.Disposition, control.ThreadExecutionId),
            AgentInputResult.Steered steered => (AgentInputDisposition.Accepted, steered.ThreadExecutionId),
            AgentInputResult.Completed completed => (AgentInputDisposition.Completed, completed.ThreadExecutionId),
            _ => throw new InvalidOperationException($"Unsupported input result '{result.GetType().Name}'.")
        };
        return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(
            ToWireDisposition(disposition),
            executionId ?? activeExecution.ThreadExecutionId,
            ActiveExecution: ToExecutionDto(activeExecution)));
    }

    private async Task<AgentServiceResult<InputSubmissionDto>> SubmitSessionControlAsync(
        string agentId,
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken)
    {
        var route = await ValidateExecutionRouteAsync(agentId, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (route.Status != AgentServiceStatus.Success)
            return new AgentServiceResult<InputSubmissionDto>(
                route.Status, default, route.ErrorCode, route.ErrorMessage, route.ErrorMessages);

        var scoped = ApplyRouteScope(input, agentId, sessionId, threadId);
        var result = await _host.Agent.RunAsync(scoped, cancellationToken).ConfigureAwait(false);
        return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(
            "completed",
            Result: result));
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
        _ => throw new ArgumentOutOfRangeException(nameof(disposition), disposition, null)
    };

    public async Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var key = new ThreadKey(sessionId, threadId);
        // Reading the state finishes executions interrupted without a live owner.
        var state = await _host.Agent.Executions.GetStateAsync(key, cancellationToken).ConfigureAwait(false);
        if (state is null)
            return AgentServiceResult<ThreadRuntimeStateDto>.NotFound;
        var journal = await _host.Store.CollectThreadEventsAsync(key, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Thread '{sessionId}/{threadId}' lost its journal during state reconciliation.");
        var activeState = HostedThreadExecutions.ToState(state.Active, sessionId, threadId);
        // The thread's active execution, whichever agent runs it.
        ThreadExecutionDto? activeExecution = activeState is not null
            ? ToExecutionDto(activeState)
            : null;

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
        string agentId,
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
        string agentId,
        string sessionId,
        string threadId,
        string? threadExecutionId = null)
    {
        return input with
        {
            AgentId = agentId,
            SessionId = sessionId,
            ThreadId = threadId,
            ThreadExecutionId = threadExecutionId ?? input.ThreadExecutionId
        };
    }

    private static ThreadExecutionDto ToExecutionDto(ThreadExecutionState execution) => new(
        execution.ThreadExecutionId,
        execution.AgentId,
        execution.SessionId,
        execution.ThreadId,
        ThreadExecutionStatus.Active,
        execution.StartedAt,
        null,
        null,
        []);

    /// <summary>Checks that the session, thread, and agent exist; the runtime runs the input on that agent.</summary>
    private async Task<AgentServiceResult> ValidateExecutionRouteAsync(
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) == null)
            return AgentServiceResult.NotFound;
        if (await _host.Store.GetThreadAsync(new ThreadKey(sessionId, threadId), cancellationToken)
                .ConfigureAwait(false) == null)
            return AgentServiceResult.NotFound;
        if (await _host.Agent.Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
            return AgentServiceResult.NotFound;
        return AgentServiceResult.Success;
    }

}
