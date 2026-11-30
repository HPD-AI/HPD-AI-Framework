using System.Runtime.CompilerServices;

namespace HPD.Agent.Workflows;

/// <summary>How a workflow run ended.</summary>
public enum WorkflowOutcome
{
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>What is known as soon as a run starts.</summary>
public sealed record WorkflowRunStart(string RunId, string SessionId, string RootThreadId);

/// <summary>A thread a node of the run used.</summary>
public sealed record WorkflowNodeThread(string NodeId, string AgentId, string ThreadId, ThreadRetention Retention);

/// <summary>The end of a workflow run.</summary>
public sealed record WorkflowRunResult
{
    public required string RunId { get; init; }

    public required WorkflowOutcome Outcome { get; init; }

    public bool Success => Outcome == WorkflowOutcome.Succeeded;

    /// <summary>The answer of the output node, or each labelled answer when several output nodes ran.</summary>
    public string? Output { get; init; }

    public string? Error { get; init; }

    public required string SessionId { get; init; }

    public required string RootThreadId { get; init; }

    /// <summary>The last answer of each node that ran.</summary>
    public required IReadOnlyDictionary<string, string> NodeOutputs { get; init; }

    /// <summary>The threads of the agent nodes that ran. Deleted threads are not listed.</summary>
    public required IReadOnlyList<WorkflowNodeThread> Threads { get; init; }

    public required TimeSpan Duration { get; init; }
}

/// <summary>A running workflow. Awaiting it awaits <see cref="Completion"/>.</summary>
public sealed class WorkflowRun
{
    internal WorkflowRun(Task<WorkflowRunStart> started, Task<WorkflowRunResult> completion)
    {
        Started = started;
        Completion = completion;
    }

    public Task<WorkflowRunStart> Started { get; }

    /// <summary>
    /// The result. A failed workflow completes with <see cref="WorkflowOutcome.Failed"/>; cancellation cancels the task.
    /// </summary>
    public Task<WorkflowRunResult> Completion { get; }

    public TaskAwaiter<WorkflowRunResult> GetAwaiter() => Completion.GetAwaiter();

    public ConfiguredTaskAwaitable<WorkflowRunResult> ConfigureAwait(bool continueOnCapturedContext) =>
        Completion.ConfigureAwait(continueOnCapturedContext);
}
