namespace HPD.Agent;

/// <summary>The activity of a thread's latest execution: its status, submitted report, and pending requests.</summary>
public sealed record ThreadActivity(string? ExecutionId, string Status, string? Report)
{
    public int UserQuestionCount { get; init; }
    public int ParentQuestionCount { get; init; }
    public int OtherRequestCount { get; init; }
}

/// <summary>Reads a thread's activity from its journal and live execution.</summary>
internal static class ThreadActivityReader
{
    private const string RuntimeUnavailable = "runtime unavailable";

    public static Task<ThreadActivity> ReadAsync(ISessionStore store, ThreadKey child,
        CancellationToken cancellationToken = default) => ReadCoreAsync(store, child, null, cancellationToken);

    internal static Task<ThreadActivity> ReadExecutionAsync(ISessionStore store, ThreadKey child,
        string execution, CancellationToken cancellationToken) => ReadCoreAsync(store, child, execution, cancellationToken);

    private static async Task<ThreadActivity> ReadCoreAsync(ISessionStore store, ThreadKey child,
        string? selectedExecution, CancellationToken cancellationToken)
    {
        var head = await store.GetThreadEventHeadAsync(child, cancellationToken).ConfigureAwait(false);
        if (head is null) return new(null, "unavailable", null);
        var events = await SubAgentResults.ReadAsync(store, child, head.Cursor, cancellationToken).ConfigureAwait(false);
        var live = await ThreadExecutionControllerRegistry.For(store).FindActiveAsync(child, cancellationToken)
            .ConfigureAwait(false);
        var activity = Project(events, live.ThreadExecutionId, selectedExecution);
        if (activity.Status != RuntimeUnavailable)
            return activity;

        // The execution may have committed its finish and given up the thread since the journal was read.
        head = await store.GetThreadEventHeadAsync(child, cancellationToken).ConfigureAwait(false);
        if (head is null) return new(null, "unavailable", null);
        events = await SubAgentResults.ReadAsync(store, child, head.Cursor, cancellationToken).ConfigureAwait(false);
        return Project(events, live.ThreadExecutionId, activity.ExecutionId);
    }

    internal static ThreadActivity Project(IReadOnlyList<AgentEvent> events, string? liveExecutionId, string? selectedExecution = null)
    {
        var execution = selectedExecution ?? events.OfType<ThreadExecutionStartedEvent>().LastOrDefault()?.ThreadExecutionId;
        if (execution is null) return new(null, "idle", null);
        var terminal = events.OfType<ThreadExecutionFinishedEvent>().LastOrDefault(e => e.ThreadExecutionId == execution);
        var report = events.OfType<SubAgentResultSubmittedEvent>().LastOrDefault(e => e.ThreadExecutionId == execution)?.Report;
        if (terminal is not null)
            return new(execution, terminal.Outcome switch
            {
                ThreadExecutionOutcome.Failed => "failed",
                ThreadExecutionOutcome.Cancelled => "cancelled",
                _ => report is null ? "stopped without result" : "completed"
            }, report);
        // A durable start alone cannot establish runtime liveness (e.g. after a process restart).
        if (liveExecutionId != execution) return new(execution, RuntimeUnavailable, report);
        if (report is not null) return new(execution, "finishing", report);
        var pending = AgentRequestProjector.ProjectPending(events, execution);
        var parentQuestions = pending.OfType<ParentQuestionRequestEvent>().Count();
        var userQuestions = pending.OfType<UserQuestionRequestEvent>().Count();
        return new(execution, parentQuestions > 0 ? "waiting for parent" : userQuestions > 0 ? "waiting for user" : pending.Count > 0 ? "waiting for input" : "running", null)
        { ParentQuestionCount = parentQuestions, UserQuestionCount = userQuestions, OtherRequestCount = pending.Count - parentQuestions - userQuestions };
    }
}
