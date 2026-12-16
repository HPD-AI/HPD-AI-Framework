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
    public async Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(anchor.SessionId) || string.IsNullOrWhiteSpace(anchor.ThreadId))
            return AgentServiceResult<IThreadSetObservation>.Validation(
                "InvalidThreadKey",
                "A complete non-empty session/thread key is required.");
        if (hierarchy is < AgentEventHierarchy.ExactThread or > AgentEventHierarchy.ThreadAndDescendants)
            return AgentServiceResult<IThreadSetObservation>.Validation(
                "InvalidEventHierarchy",
                $"Unknown agent event hierarchy value '{(int)hierarchy}'.");

        // A thread in a missing session is a missing thread, the answer the thread route gives a remote caller.
        if (await _host.Store.GetThreadAsync(anchor, cancellationToken).ConfigureAwait(false) == null)
            return AgentServiceResult<IThreadSetObservation>.NotFoundWith(
                ThreadServiceErrorCodes.ThreadNotFound,
                $"Thread '{anchor.ThreadId}' was not found in session '{anchor.SessionId}'.");

        return AgentServiceResult<IThreadSetObservation>.Success(
            _host.Runtime.Observe(ThreadSetScope.Thread(anchor, hierarchy)));
    }

    public async Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default)
    {
        if (!_inputComposition.IsPublic(input.GetType()))
            return AgentServiceResult<InputSubmissionDto>.Validation("InternalInput", "This input is reserved for the internal runtime.");
        if (_host.Runtime.GetInputRoutingClass(input.GetType()) is not { } routingClass)
            return AgentServiceResult<InputSubmissionDto>.Validation(
                "UnsupportedInput", $"This runtime does not handle '{input.GetType().Name}' inputs.");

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

        if (input is CancelInputEvent cancel)
        {
            var target = await ResolveCancelTargetAsync(cancel, new ThreadKey(sessionId, threadId), cancellationToken)
                .ConfigureAwait(false);
            if (target.Status != AgentServiceStatus.Success)
                return new AgentServiceResult<InputSubmissionDto>(
                    target.Status, default, target.ErrorCode, target.ErrorMessage, target.ErrorMessages);
            if (target.Value is null)
                return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(
                    new AgentAdmission.NoExecution(),
                    new AgentInputResult.Control(AgentInputDisposition.NoActiveExecution, null)));
            input = target.Value;
        }

        // A caller may make the run's security stricter, never looser, unless the host's authorizer accepts it.
        var loosenings = RunSecurityLoosenings.Find(input.RunConfig, input.SubAgentRunConfigs);
        if (loosenings.Count > 0)
        {
            try
            {
                await _host.Runtime.AuthorizeRunSecurityAsync(new RunSecurityLooseningContext
                {
                    Source = HPD.Agent.Providers.ProviderSelectionSource.Hosting,
                    Loosenings = loosenings,
                    AgentId = input.AgentId
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (AgentRunConfigurationException exception)
            {
                return AgentServiceResult<InputSubmissionDto>.Validation(exception.Code, exception.Message);
            }
        }

        // Work outlives the request, and HTTP does not wait on a busy thread: a user message joins the
        // running turn or starts; anything that cannot do either is queued and starts after the active turn.
        // Control input completes within the request.
        var work = routingClass == AgentInputRoutingClass.Work;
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
        return AgentServiceResult<InputSubmissionDto>.Success(new InputSubmissionDto(admission, result));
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

    // The receipt that records which execution a targetless cancel found, so a retry cancels nothing that started later.
    private const string CancelTargetReceiptPrefix = "hosted-cancel-target:";

    /// <summary>
    /// The cancel to run on <paramref name="thread"/>, or null when it names no target and nothing runs there. A cancel
    /// reaches only its own thread: a named operation must belong to an execution of the thread.
    /// </summary>
    private async Task<AgentServiceResult<CancelInputEvent?>> ResolveCancelTargetAsync(
        CancelInputEvent cancel,
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        var hasExecution = !string.IsNullOrWhiteSpace(cancel.ThreadExecutionId);
        var hasOperation = !string.IsNullOrWhiteSpace(cancel.OperationId);
        if (hasExecution && hasOperation)
            return AgentServiceResult<CancelInputEvent?>.Validation(
                "CancelTargetAmbiguous",
                "A cancel names an execution or an operation, not both.");

        if (hasOperation)
        {
            var owned = _host.Runtime.ListOperations().Any(operation =>
                string.Equals(operation.OperationId, cancel.OperationId, StringComparison.Ordinal) &&
                operation.Address.Thread == thread);
            return owned
                ? AgentServiceResult<CancelInputEvent?>.Success(cancel)
                : AgentServiceResult<CancelInputEvent?>.NotFoundWith(
                    ThreadServiceErrorCodes.OperationNotFound,
                    $"Operation '{cancel.OperationId}' was not found on thread '{thread.ThreadId}'.");
        }
        if (hasExecution)
            return AgentServiceResult<CancelInputEvent?>.Success(cancel);

        string? target;
        if (cancel.ClientInputId is { Length: > 0 } clientInputId)
        {
            // The first arrival records the execution it found; a repeat reads it instead of whatever runs now.
            var active = await _host.Runtime.Executions.GetActiveAsync(thread, cancellationToken).ConfigureAwait(false);
            var recording = await _host.Store.RecordInputReceiptAsync(
                    thread.SessionId,
                    new InputReceipt(
                        CancelTargetReceiptPrefix + thread.ThreadId + ":" + clientInputId,
                        DateTimeOffset.UtcNow,
                        active.IsActive ? active.ThreadExecutionId : null),
                    _host.Runtime.SessionStoreOptions.InputReceipts,
                    cancellationToken)
                .ConfigureAwait(false);
            target = recording.Receipt.Result;
        }
        else
        {
            var active = await _host.Runtime.Executions.GetActiveAsync(thread, cancellationToken).ConfigureAwait(false);
            target = active.IsActive ? active.ThreadExecutionId : null;
        }
        return AgentServiceResult<CancelInputEvent?>.Success(
            target is null ? null : cancel with { ThreadExecutionId = target });
    }

    /// <inheritdoc />
    public async Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(anchor.SessionId) || string.IsNullOrWhiteSpace(anchor.ThreadId))
            return AgentServiceResult<ThreadRuntimeStateDto>.Validation(
                "InvalidThreadKey",
                "A complete non-empty session/thread key is required.");
        if (hierarchy is < AgentEventHierarchy.ExactThread or > AgentEventHierarchy.ThreadAndDescendants)
            return AgentServiceResult<ThreadRuntimeStateDto>.Validation(
                "InvalidEventHierarchy",
                $"Unknown agent event hierarchy value '{(int)hierarchy}'.");

        // Reading the state finishes executions interrupted without a live owner.
        var state = await _host.Runtime.Executions.GetStateAsync(anchor, cancellationToken).ConfigureAwait(false);
        if (state is null)
            return AgentServiceResult<ThreadRuntimeStateDto>.NotFoundWith(
                ThreadServiceErrorCodes.ThreadNotFound,
                $"Thread '{anchor.ThreadId}' was not found in session '{anchor.SessionId}'.");
        // The anchor's active execution, whichever agent runs it.
        var activeExecution = ToExecutionDto(state.Active, anchor.SessionId, anchor.ThreadId);

        var pendingRequests = new List<PendingAgentRequestDto>();
        foreach (var thread in await SelectThreadsAsync(anchor, hierarchy, cancellationToken).ConfigureAwait(false))
        {
            string? threadExecutionId;
            if (thread == anchor)
            {
                threadExecutionId = activeExecution?.ThreadExecutionId;
            }
            else
            {
                var threadState = await _host.Runtime.Executions.GetStateAsync(thread, cancellationToken).ConfigureAwait(false);
                if (threadState is null)
                    continue; // Deleted since it was listed.
                threadExecutionId = threadState.Active is { IsActive: true, ThreadExecutionId: { } id } ? id : null;
            }

            var journal = await _host.Store.CollectThreadEventsAsync(thread, cancellationToken).ConfigureAwait(false);
            if (journal is null)
            {
                if (thread == anchor)
                    throw new InvalidOperationException(
                        $"Thread '{anchor.SessionId}/{anchor.ThreadId}' lost its journal during state reconciliation.");
                continue;
            }
            pendingRequests.AddRange(AgentRequestProjector
                .ProjectPending(journal, threadExecutionId)
                .Select(item => new PendingAgentRequestDto(item, item.Timestamp, thread)));
        }

        return AgentServiceResult<ThreadRuntimeStateDto>.Success(new ThreadRuntimeStateDto(
            state.Head,
            activeExecution,
            pendingRequests));
    }

    /// <summary>
    /// The threads <paramref name="hierarchy"/> selects beneath <paramref name="anchor"/>, as an observation of the same
    /// scope replays them: from the parents the store records, oldest first.
    /// </summary>
    private async Task<IReadOnlyList<ThreadKey>> SelectThreadsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy,
        CancellationToken cancellationToken)
    {
        if (hierarchy == AgentEventHierarchy.ExactThread)
            return [anchor];

        var scope = ThreadSetScope.Thread(anchor, hierarchy);
        var descriptors = new List<ThreadDescriptor>();
        var parents = new Dictionary<ThreadKey, ThreadKey?>();
        await foreach (var descriptor in _host.Store
                           .ListThreadsAsync(anchor.SessionId, new ThreadListRequest(), cancellationToken)
                           .ConfigureAwait(false))
        {
            descriptors.Add(descriptor);
            parents[descriptor.Key] = descriptor.Parent;
        }

        var selected = new List<ThreadKey>();
        foreach (var descriptor in descriptors
                     .OrderBy(static descriptor => descriptor.CreatedAt)
                     .ThenBy(static descriptor => descriptor.Key.ThreadId, StringComparer.Ordinal))
        {
            var path = new List<ThreadKey> { descriptor.Key };
            var current = descriptor.Key;
            while (true)
            {
                if (!parents.TryGetValue(current, out var parent))
                {
                    parent = (await _host.Store.GetThreadAsync(current, cancellationToken).ConfigureAwait(false))?.Parent;
                    parents[current] = parent;
                }
                if (parent is not { } next)
                    break;
                if (path.Contains(next))
                    throw new InvalidOperationException("A cycle was detected in persisted runtime thread lineage.");
                path.Add(next);
                current = next;
            }
            path.Reverse();
            if (scope.Includes(path))
                selected.Add(descriptor.Key);
        }
        return selected;
    }

    public async Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
        string sessionId,
        string threadId,
        AgentRunConfig? runConfig,
        CancellationToken cancellationToken = default)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken) == null)
            return AgentServiceResult<ThreadContextUsage>.NotFoundWith(
                ThreadServiceErrorCodes.SessionNotFound,
                $"Session '{sessionId}' was not found.");

        // The model-context projection: a compacted thread measures what the model receives, not the history
        // compaction removed. The anchor is the newest anchoring model call in the journal; it applies only while
        // its recorded message prefix still matches that projection.
        var key = new ThreadKey(sessionId, threadId);
        var events = await _host.Store.CollectThreadEventsAsync(key, cancellationToken).ConfigureAwait(false);
        var thread = events is null
            ? null
            : await _host.Store.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.ModelContext, cancellationToken)
                .ConfigureAwait(false);
        if (thread == null)
            return AgentServiceResult<ThreadContextUsage>.NotFoundWith(
                ThreadServiceErrorCodes.ThreadNotFound,
                $"Thread '{threadId}' was not found in session '{sessionId}'.");

        var run = runConfig ?? new AgentRunConfig();
        var anchor = ContextMeasurer.FindLatestAnchor(events!);
        var usage = await ResolveAndEstimateAsync(thread, sessionId, threadId, run, anchor, cancellationToken)
            .ConfigureAwait(false);
        return AgentServiceResult<ThreadContextUsage>.Success(usage);
    }

    /// <summary>
    /// Measures the thread against the chat model of the agent running it, else the default agent, under
    /// <paramref name="run"/>, counting with the chat client's exact counter when it exposes one (the counter compaction's
    /// trigger uses). The client is resolved through the agent's client cache and released before returning; no run is
    /// started. The catalog never fails the endpoint: any failure other than cancellation becomes a null descriptor and
    /// a reason code, and the estimator and anchor are used.
    /// </summary>
    private async Task<ThreadContextUsage> ResolveAndEstimateAsync(
        Thread thread,
        string sessionId,
        string threadId,
        AgentRunConfig run,
        AgentTurnFinishedEvent? anchor,
        CancellationToken cancellationToken)
    {
        var estimator = new ThreadContextUsageEstimator();
        try
        {
            var state = await _host.Runtime.Executions
                .GetStateAsync(new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false);
            var agentId = state?.Active is { IsActive: true, AgentId: { Length: > 0 } active } ? active : null;
            return await _host.Runtime.MeasureWithChatModelAsync(
                agentId,
                run,
                (model, counter) => estimator.EstimateAsync(
                    thread, run, model, model is null ? "no-model-descriptor" : null, anchor, counter, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (NoDefaultAgentException)
        {
            return await estimator.EstimateAsync(thread, run, null, "no-agent", anchor, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception,
                "Model lookup for context usage of thread {ThreadId} in session {SessionId} failed.",
                threadId, sessionId);
            return await estimator.EstimateAsync(thread, run, null, "model-lookup-failed", anchor, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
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

    private static AgentServiceResult SessionMissing(string sessionId) =>
        AgentServiceResult.NotFoundWith(
            ThreadServiceErrorCodes.SessionNotFound,
            $"Session '{sessionId}' was not found.");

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
            return SessionMissing(sessionId);
        if (await _host.Store.GetThreadAsync(new ThreadKey(sessionId, threadId), cancellationToken)
                .ConfigureAwait(false) == null)
            return AgentServiceResult.NotFoundWith(
                ThreadServiceErrorCodes.ThreadNotFound,
                $"Thread '{threadId}' was not found in session '{sessionId}'.");
        if (agentId is not null &&
            await _host.Runtime.Agents.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
            return AgentServiceResult.NotFoundWith(
                ThreadServiceErrorCodes.AgentNotFound,
                $"Agent '{agentId}' was not found.");
        return AgentServiceResult.Success;
    }

}
