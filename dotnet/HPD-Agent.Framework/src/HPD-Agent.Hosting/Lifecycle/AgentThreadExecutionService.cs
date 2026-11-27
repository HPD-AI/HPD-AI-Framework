using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentThreadExecutionService : IAgentThreadExecutionService
{
    private readonly HPDAgentHost _host;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ThreadExecutionProjectionCache> _projections = new();

    // Threads whose last execution was cancelled through this service; reported until queued work is started.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ThreadKey, string> _pausedAfterCancellation = new();

    public AgentThreadExecutionService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var executions = await LoadProjectedExecutionsAsync(sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);

        return executions == null
            ? AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.NotFound
            : AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>.Success(executions);
    }

    public async Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        var executions = await LoadProjectedExecutionsAsync(sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (executions == null)
            return AgentServiceResult<ThreadExecutionDto>.NotFound;

        var execution = executions.FirstOrDefault(candidate => candidate.ThreadExecutionId == threadExecutionId);
        return execution == null
            ? AgentServiceResult<ThreadExecutionDto>.NotFound
            : AgentServiceResult<ThreadExecutionDto>.Success(execution);
    }

    public async Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        var projected = await GetExecutionAsync(
                sessionId, threadId, threadExecutionId, cancellationToken)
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
                _host.Agent, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (active is null ||
            !string.Equals(active.ThreadExecutionId, threadExecutionId, StringComparison.Ordinal))
        {
            return AgentServiceResult<ThreadExecutionCancellationDto>.ConflictWith(
                "ThreadExecutionOwnershipMismatch",
                "The execution is no longer owned by the addressed active runtime.");
        }

        _pausedAfterCancellation[new ThreadKey(sessionId, threadId)] = threadExecutionId;
        var cancelled = await _host.Agent.RunAsync(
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
        {
            return AgentServiceResult<ThreadExecutionCancellationDto>.ConflictWith(
                "ThreadExecutionCancellationRace",
                $"Cancellation lost an ownership race: {disposition}.");
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observed = await GetExecutionAsync(
                    sessionId, threadId, threadExecutionId, cancellationToken)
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

        var executions = await LoadProjectedExecutionsAsync(sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (executions is null)
            return AgentServiceResult<ThreadExecutionDto>.NotFound;
        var latest = executions.OrderByDescending(static execution => execution.StartedAt).FirstOrDefault();
        return latest is null
            ? AgentServiceResult<ThreadExecutionDto>.NotFound
            : AgentServiceResult<ThreadExecutionDto>.Success(latest);
    }

    private async Task<IReadOnlyList<ThreadExecutionDto>?> LoadProjectedExecutionsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        var events = await GetThreadExecutionProjectionEventsAsync(sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);
        if (events is null)
            return null;

        var active = await HostedThreadExecutions.FindActiveAsync(
                _host.Agent, sessionId, threadId, cancellationToken)
            .ConfigureAwait(false);

        // A thread has no agent of its own: project every agent that has run on it.
        var executions = events
            .OfType<ThreadExecutionStartedEvent>()
            .Select(static started => started.AgentId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .SelectMany(id => ThreadExecutionProjector.Project(
                id!,
                sessionId,
                threadId,
                events,
                active?.AgentId == id ? active.ThreadExecutionId : null))
            .ToList();

        if (active is not null &&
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

        return executions
            .OrderBy(static execution => execution.StartedAt)
            .Select(ToDto)
            .ToList();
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

    private async ValueTask<IReadOnlyList<AgentEvent>?> GetThreadExecutionProjectionEventsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        var key = new ThreadKey(sessionId, threadId);
        var cacheKey = $"{sessionId}:{threadId}";
        var cache = _projections.GetOrAdd(cacheKey, static _ => new ThreadExecutionProjectionCache());
        await cache.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var head = await _host.Store.GetThreadEventHeadAsync(key, cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                cache.Events.Clear();
                cache.AppliedCursor = default;
                return null;
            }

            if (cache.AppliedCursor.Generation != head.Generation)
            {
                cache.Events.Clear();
                cache.AppliedCursor = ThreadJournalCursor.Start(head.Generation);
            }

            if (head.ThreadSequenceNumber > cache.AppliedCursor.SequenceNumber)
            {
                await foreach (var batch in _host.Store.ReadThreadEventsAsync(
                    key,
                    new ThreadEventReadRequest(cache.AppliedCursor, head.ThreadSequenceNumber),
                    cancellationToken).ConfigureAwait(false))
                {
                    cache.Events.AddRange(batch.Events.Where(ThreadExecutionProjector.IsProjectionEvent));
                    cache.AppliedCursor = new ThreadJournalCursor(batch.Generation, batch.LastThreadSequenceNumber);
                }
            }

            return cache.Events.ToArray();
        }
        finally
        {
            cache.Gate.Release();
        }
    }

}

internal sealed class ThreadExecutionProjectionCache : IDisposable
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public List<AgentEvent> Events { get; } = [];
    public ThreadJournalCursor AppliedCursor { get; set; }

    public void Dispose() => Gate.Dispose();
}
