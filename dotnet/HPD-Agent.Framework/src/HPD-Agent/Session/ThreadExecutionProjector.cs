namespace HPD.Agent;

/// <summary>Defines stable thread-execution projection states.</summary>
public static class ThreadExecutionStatus
{
    /// <summary>The execution remains live.</summary>
    public const string Active = "active";
    /// <summary>The execution completed successfully.</summary>
    public const string Succeeded = "succeeded";
    /// <summary>The execution was cancelled.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>The execution failed.</summary>
    public const string Failed = "failed";
    /// <summary>The execution is no longer live and has no terminal fact.</summary>
    public const string Interrupted = "interrupted";
}

/// <summary>One execution of a thread, as <see cref="AgentExecutions"/> reads it.</summary>
/// <param name="ThreadExecutionId">The execution id.</param>
/// <param name="AgentId">The agent that ran the execution.</param>
/// <param name="SessionId">The session of the thread.</param>
/// <param name="ThreadId">The thread the execution owned.</param>
/// <param name="Status">One of the <see cref="ThreadExecutionStatus"/> values.</param>
/// <param name="StartedAt">When the execution started.</param>
/// <param name="FinishedAt">When the execution finished, or null while it is live or was interrupted.</param>
/// <param name="Error">The failure, when the execution failed.</param>
/// <param name="Operations">The operations the execution registered, oldest first.</param>
/// <param name="Models">
/// The models the execution called: the distinct provider and model pairs of its model calls and provider operations,
/// in the order it first used them.
/// </param>
public sealed record ThreadExecution(
    string ThreadExecutionId,
    string AgentId,
    string SessionId,
    string ThreadId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    ThreadExecutionError? Error,
    IReadOnlyList<AgentOperationSnapshot> Operations,
    IReadOnlyList<ThreadExecutionModel> Models)
{
    /// <summary>Whether the execution has ended: it finished, or it was interrupted with no live owner.</summary>
    public bool IsTerminal => Status != ThreadExecutionStatus.Active;
}

/// <summary>One model an execution called.</summary>
/// <param name="ProviderKey">The provider that served the call, or null when the client did not report one.</param>
/// <param name="ModelId">The model that answered, or null when the client did not report one.</param>
public sealed record ThreadExecutionModel(string? ProviderKey, string? ModelId);

/// <summary>Folds canonical execution and operation journal facts.</summary>
internal static class ThreadExecutionProjector
{
    /// <summary>Reports whether an event participates in execution projection.</summary>
    public static bool IsProjectionEvent(AgentEvent evt) => evt is
        ThreadExecutionStartedEvent or ThreadExecutionFinishedEvent or
        AgentOperationRegisteredEvent or AgentOperationTransitionedEvent or
        AgentOperationTombstonedEvent or
        AgentTurnFinishedEvent or ProviderOperationUsageEvent;

    /// <summary>Projects ordered journal facts for one agent thread.</summary>
    public static IReadOnlyList<ThreadExecution> Project(
        string agentId,
        string sessionId,
        string threadId,
        IEnumerable<AgentEvent> events,
        string? activeThreadExecutionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(events);
        var runs = new List<Builder>();
        foreach (var evt in events.OrderBy(static evt => evt.ThreadSequenceNumber))
        {
            switch (evt)
            {
                case ThreadExecutionStartedEvent started when started.AgentId == agentId:
                    runs.Add(new Builder(started, sessionId, threadId));
                    break;
                case ThreadExecutionFinishedEvent finished when finished.AgentId == agentId:
                    runs.LastOrDefault(run => run.ThreadExecutionId == finished.ThreadExecutionId)?.Complete(finished);
                    break;
                case AgentOperationRegisteredEvent registered:
                    FindRun(runs, registered.ThreadExecutionId, agentId)?.SetOperation(registered.Operation);
                    break;
                case AgentOperationTransitionedEvent transitioned:
                    FindRun(runs, transitioned.ThreadExecutionId, agentId)?.SetOperation(transitioned.Operation);
                    break;
                case AgentOperationTombstonedEvent tombstoned:
                    FindRun(runs, tombstoned.ThreadExecutionId, agentId)
                        ?.RemoveOperation(tombstoned.Tombstone.OperationId);
                    break;
                // Model calls (chat and realtime) finish as agent turns; every other provider operation reports usage.
                case AgentTurnFinishedEvent turn:
                    FindRun(runs, turn.ThreadExecutionId, agentId)?.UseModel(turn.ProviderKey, turn.ModelId);
                    break;
                case ProviderOperationUsageEvent usage:
                    FindRun(runs, usage.ThreadExecutionId, agentId)?.UseModel(usage.ProviderKey, usage.ModelId);
                    break;
            }
        }
        foreach (var run in runs)
            run.MarkInterruptedIfNotLive(activeThreadExecutionId);
        return runs.Select(static run => run.Build()).ToArray();
    }

    private static Builder? FindRun(IReadOnlyList<Builder> runs, string? executionId, string agentId) =>
        !string.IsNullOrWhiteSpace(executionId)
            ? runs.LastOrDefault(run => run.ThreadExecutionId == executionId)
            : runs.LastOrDefault(run => run.AgentId == agentId && run.Status == ThreadExecutionStatus.Active);

    private sealed class Builder
    {
        private readonly string _sessionId;
        private readonly string _threadId;
        private readonly Dictionary<string, AgentOperationSnapshot> _operations = new(StringComparer.Ordinal);
        private readonly List<ThreadExecutionModel> _models = [];
        internal Builder(ThreadExecutionStartedEvent started, string sessionId, string threadId)
        {
            ThreadExecutionId = started.ThreadExecutionId;
            AgentId = started.AgentId;
            StartedAt = started.StartedAt;
            _sessionId = sessionId;
            _threadId = threadId;
        }
        internal string ThreadExecutionId { get; }
        internal string AgentId { get; }
        internal DateTimeOffset StartedAt { get; }
        internal DateTimeOffset? FinishedAt { get; private set; }
        internal string Status { get; private set; } = ThreadExecutionStatus.Active;
        internal ThreadExecutionError? Error { get; private set; }
        internal void Complete(ThreadExecutionFinishedEvent finished)
        {
            FinishedAt = finished.FinishedAt;
            Status = finished.Outcome switch
            {
                ThreadExecutionOutcome.Failed => ThreadExecutionStatus.Failed,
                ThreadExecutionOutcome.Cancelled => ThreadExecutionStatus.Cancelled,
                _ => ThreadExecutionStatus.Succeeded
            };
            Error = finished.Error;
        }
        internal void SetOperation(AgentOperationSnapshot operation)
        {
            if (!_operations.TryGetValue(operation.OperationId, out var current) || operation.Version > current.Version)
                _operations[operation.OperationId] = operation;
        }
        internal void RemoveOperation(string operationId) => _operations.Remove(operationId);
        internal void UseModel(string? providerKey, string? modelId)
        {
            if (string.IsNullOrWhiteSpace(providerKey) && string.IsNullOrWhiteSpace(modelId))
                return;
            var model = new ThreadExecutionModel(
                string.IsNullOrWhiteSpace(providerKey) ? null : providerKey,
                string.IsNullOrWhiteSpace(modelId) ? null : modelId);
            if (!_models.Contains(model))
                _models.Add(model);
        }
        internal void MarkInterruptedIfNotLive(string? activeExecutionId)
        {
            if (Status == ThreadExecutionStatus.Active && ThreadExecutionId != activeExecutionId)
                Status = ThreadExecutionStatus.Interrupted;
        }
        internal ThreadExecution Build() => new(
            ThreadExecutionId, AgentId, _sessionId, _threadId, Status, StartedAt, FinishedAt, Error,
            _operations.Values.OrderBy(static operation => operation.RegisteredAt)
                .ThenBy(static operation => operation.OperationId, StringComparer.Ordinal).ToArray(),
            _models.ToArray());
    }
}
