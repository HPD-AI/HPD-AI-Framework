using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentThreadExecutionService : IAgentThreadExecutionService
{
    private readonly HPDAgentHost _host;

    public AgentThreadExecutionService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var executions = await _host.Runtime.Executions
            .ListAsync(new ThreadKey(sessionId, threadId), cancellationToken)
            .ConfigureAwait(false);
        return executions is null
            ? AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.NotFoundWith(ThreadServiceErrorCodes.ThreadNotFound, $"Thread '{threadId}' was not found in session '{sessionId}'.")
            : AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.Success(executions.Select(ToDto).ToList());
    }

    public async Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> QueryExecutionsAsync(
        string agentId,
        string? sessionId,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            return AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.Validation(
                "ExecutionQueryAgentRequired", "The query must name an agent.");
        if (limit is <= 0)
            return AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.Validation(
                "ExecutionQueryLimitInvalid", "The limit must be positive.");

        var executions = await _host.Runtime.Executions
            .QueryAsync(
                new ThreadExecutionQuery(
                    agentId,
                    string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                    limit ?? int.MaxValue),
                cancellationToken)
            .ConfigureAwait(false);
        return AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.Success(executions.Select(ToDto).ToList());
    }

    public async Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        var execution = await _host.Runtime.Executions
            .GetAsync(new ThreadKey(sessionId, threadId), threadExecutionId, cancellationToken)
            .ConfigureAwait(false);
        return execution is null
            ? AgentServiceResult<ThreadExecutionDto>.NotFoundWith(ThreadServiceErrorCodes.ThreadExecutionNotFound, $"Thread execution '{threadExecutionId}' was not found in thread '{threadId}'.")
            : AgentServiceResult<ThreadExecutionDto>.Success(ToDto(execution));
    }

    public async Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        var thread = new ThreadKey(sessionId, threadId);
        var execution = await _host.Runtime.Executions
            .GetAsync(thread, threadExecutionId, cancellationToken)
            .ConfigureAwait(false);
        if (execution is null)
            return AgentServiceResult<ThreadExecutionCancellationDto>.NotFoundWith(ThreadServiceErrorCodes.ThreadExecutionNotFound, $"Thread execution '{threadExecutionId}' was not found in thread '{threadId}'.");
        if (execution.IsTerminal)
            return AgentServiceResult<ThreadExecutionCancellationDto>.Success(
                new ThreadExecutionCancellationDto(threadExecutionId, execution.Status, CancellationApplied: false));

        var cancelled = await _host.Runtime.RunAsync(
                new CancelInputEvent
                {
                    SessionId = sessionId,
                    ThreadId = threadId,
                    ThreadExecutionId = threadExecutionId
                },
                cancellationToken)
            .ConfigureAwait(false);
        var disposition = cancelled is AgentInputResult.Control control
            ? control.Disposition
            : throw new InvalidOperationException($"Cancellation returned '{cancelled.GetType().Name}'.");
        if (disposition != AgentInputDisposition.Accepted)
            return AgentServiceResult<ThreadExecutionCancellationDto>.ConflictWith(
                "ThreadExecutionNotActive",
                $"The execution no longer owns the thread: {disposition}.");

        var finished = await _host.Runtime.Executions
            .WaitForFinishAsync(thread, threadExecutionId, cancellationToken)
            .ConfigureAwait(false);
        return finished is null
            ? AgentServiceResult<ThreadExecutionCancellationDto>.NotFoundWith(ThreadServiceErrorCodes.ThreadExecutionNotFound, $"Thread execution '{threadExecutionId}' was not found in thread '{threadId}'.")
            : AgentServiceResult<ThreadExecutionCancellationDto>.Success(new ThreadExecutionCancellationDto(
                threadExecutionId,
                finished.Status,
                CancellationApplied: finished.Status == ThreadExecutionStatus.Cancelled));
    }

    private static ThreadExecutionDto ToDto(ThreadExecution execution) =>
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
                operation.Metadata)).ToList(),
            execution.Models
                .Select(static model => new ThreadExecutionModelDto(model.ProviderKey, model.ModelId))
                .ToList());
}
