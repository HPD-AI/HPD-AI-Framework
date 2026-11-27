using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentThreadExecutionService : IAgentThreadExecutionService
{
    private readonly SessionManager _sessionManager;
    private readonly AgentManager _agentManager;

    // Threads whose last execution was cancelled through this service; reported until queued work is started.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ThreadKey, string> _pausedAfterCancellation = new();

    public AgentThreadExecutionService(SessionManager sessionManager, AgentManager agentManager)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _agentManager = agentManager ?? throw new ArgumentNullException(nameof(agentManager));
    }

    public async Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var executions = await LoadProjectedExecutionsAsync(agentId, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);

        return executions == null
            ? AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.NotFound
            : AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.Success(executions);
    }

    public async Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(
        string agentId,
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        var executions = await LoadProjectedExecutionsAsync(agentId, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (executions == null)
            return AgentServiceResult<ThreadExecutionDto>.NotFound;

        var execution = executions.FirstOrDefault(candidate => candidate.ThreadExecutionId == threadExecutionId);
        return execution == null
            ? AgentServiceResult<ThreadExecutionDto>.NotFound
            : AgentServiceResult<ThreadExecutionDto>.Success(execution);
    }

    public async Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(
        string agentId,
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        var projected = await GetExecutionAsync(
                agentId, sessionId, threadId, threadExecutionId, cancellationToken)
            .ConfigureAwait(false);
        if (projected.Status != AgentServiceStatus.Success)
            return new AgentServiceResult<ThreadExecutionCancellationDto>(
                projected.Status, default, projected.ErrorCode, projected.ErrorMessage, projected.ErrorMessages);

        if (projected.Value!.Status != ThreadExecutionStatus.Active)
        {
            return AgentServiceResult<ThreadExecutionCancellationDto>.Success(
                new ThreadExecutionCancellationDto(
                    threadExecutionId,
                    projected.Value.Status,
                    CancellationApplied: false,
                    _pausedAfterCancellation.ContainsKey(new ThreadKey(sessionId, threadId))
                        ? "pausedAfterCancellation"
                        : "running"));
        }

        var active = await HostedThreadExecutions.FindActiveAsync(
                _sessionManager.Store, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (active is null ||
            !string.Equals(active.AgentId, agentId, StringComparison.Ordinal) ||
            !string.Equals(active.ThreadExecutionId, threadExecutionId, StringComparison.Ordinal))
        {
            return AgentServiceResult<ThreadExecutionCancellationDto>.ConflictWith(
                "ThreadExecutionOwnershipMismatch",
                "The execution is no longer owned by the addressed active runtime.");
        }

        _pausedAfterCancellation[new ThreadKey(sessionId, threadId)] = threadExecutionId;
        var control = await ThreadExecutionControllerRegistry.For(_sessionManager.Store)
            .CancelAsync(new ThreadKey(sessionId, threadId), threadExecutionId, reason: null, cancellationToken)
            .ConfigureAwait(false);
        if (control.Disposition != AgentInputDisposition.Accepted)
        {
            return AgentServiceResult<ThreadExecutionCancellationDto>.ConflictWith(
                "ThreadExecutionCancellationRace",
                $"Cancellation lost an ownership race: {control.Disposition}.");
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observed = await GetExecutionAsync(
                    agentId, sessionId, threadId, threadExecutionId, cancellationToken)
                .ConfigureAwait(false);
            if (observed.Status != AgentServiceStatus.Success)
                return AgentServiceResult<ThreadExecutionCancellationDto>.NotFound;
            if (observed.Value!.Status != ThreadExecutionStatus.Active)
            {
                return AgentServiceResult<ThreadExecutionCancellationDto>.Success(
                    new ThreadExecutionCancellationDto(
                        threadExecutionId,
                        observed.Value.Status,
                        CancellationApplied: observed.Value.Status == ThreadExecutionStatus.Cancelled,
                        "pausedAfterCancellation"));
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<AgentServiceResult<ThreadExecutionDto>> StartQueuedWorkAsync(
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_pausedAfterCancellation.TryRemove(new ThreadKey(sessionId, threadId), out _))
        {
            return AgentServiceResult<ThreadExecutionDto>.ConflictWith(
                "QueuePromotionNotPaused",
                "The thread is not paused after cancellation.");
        }

        var executions = await LoadProjectedExecutionsAsync(agentId, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (executions is null)
            return AgentServiceResult<ThreadExecutionDto>.NotFound;
        var latest = executions.OrderByDescending(static execution => execution.StartedAt).FirstOrDefault();
        return latest is null
            ? AgentServiceResult<ThreadExecutionDto>.NotFound
            : AgentServiceResult<ThreadExecutionDto>.Success(latest);
    }

    private async Task<IReadOnlyList<ThreadExecutionDto>?> LoadProjectedExecutionsAsync(
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        var events = await _sessionManager.GetThreadExecutionProjectionEventsAsync(sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (events is null)
            return null;

        var active = await HostedThreadExecutions.FindActiveAsync(
                _sessionManager.Store, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        var activeThreadExecutionId = active?.AgentId == agentId
            ? active.ThreadExecutionId
            : null;

        var executions = ThreadExecutionProjector.Project(
                agentId,
                sessionId,
                threadId,
                events,
                activeThreadExecutionId)
            .ToList();

        if (active is not null &&
            active.AgentId == agentId &&
            executions.All(execution => execution.ThreadExecutionId != active.ThreadExecutionId))
        {
            executions.Add(new ThreadExecutionProjection(
                active.ThreadExecutionId,
                active.AgentId,
                sessionId,
                threadId,
                ThreadExecutionStatus.Active,
                active.StartedAt,
                null,
                null,
                []));
        }

        return executions.Select(ToDto).ToList();
    }

    private static ThreadExecutionDto ToDto(ThreadExecutionProjection execution) =>
        new(
            execution.ThreadExecutionId,
            execution.AgentId,
            execution.SessionId,
            execution.ThreadId,
            execution.Status,
            execution.StartedAt,
            execution.FinishedAt,
            execution.Error == null ? null : new ThreadExecutionErrorDto(execution.Error.Type, execution.Error.Message),
            execution.Operations.Select(operation => new ThreadExecutionOperationDto(
                operation.OperationId,
                operation.ProviderOperationId,
                operation.Name,
                operation.SourceKind.ToString().ToLowerInvariant(),
                operation.ProviderStatus.ToString().ToLowerInvariant(),
                operation.ObservationStatus.ToString().ToLowerInvariant(),
                operation.Control.Kind.ToString().ToLowerInvariant(),
                operation.Control.Capabilities.ToString().ToLowerInvariant(),
                operation.Control.HandleId,
                operation.Version,
                operation.RegisteredAt,
                operation.StartedAt,
                operation.UpdatedAt,
                operation.FinishedAt,
                operation.Completion?.Summary,
                operation.Completion?.ArtifactReferences,
                operation.Failure?.Code,
                operation.Failure?.Message,
                operation.Metadata)).ToList());
}
