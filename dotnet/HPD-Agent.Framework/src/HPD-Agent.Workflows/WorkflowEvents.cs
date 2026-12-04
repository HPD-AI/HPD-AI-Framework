using HPD.Agent;
using HPD.Events;
using HPD.Agent.Serialization;

namespace HPD.Agent.Workflows;

/// <summary>
/// Event emitted when a multi-agent workflow starts execution.
/// Wraps the internal graph execution start event in agent-idiomatic form.
/// </summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_STARTED")]
public sealed record WorkflowStartedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the workflow being executed.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// Number of agent nodes in the workflow.
    /// </summary>
    public required int NodeCount { get; init; }

    /// <summary>
    /// Number of execution layers (null if not layer-based).
    /// </summary>
    public int? LayerCount { get; init; }

    /// <summary>
    /// Override Kind to Lifecycle.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Lifecycle;
}

/// <summary>
/// Event emitted when a multi-agent workflow completes execution.
/// </summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_COMPLETED")]
public sealed record WorkflowCompletedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the workflow that completed.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// Total execution duration.
    /// </summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>
    /// Number of agent nodes that completed successfully.
    /// </summary>
    public int SuccessfulNodes { get; init; }

    /// <summary>
    /// Number of agent nodes that failed.
    /// </summary>
    public int FailedNodes { get; init; }

    /// <summary>
    /// Number of agent nodes that were skipped.
    /// </summary>
    public int SkippedNodes { get; init; }

    /// <summary>How the run ended.</summary>
    public WorkflowOutcome Outcome { get; init; }

    /// <summary>The workflow's result, when it succeeded.</summary>
    public string? Output { get; init; }

    /// <summary>Why the run did not succeed.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Whether the workflow succeeded.</summary>
    public bool Success => Outcome == WorkflowOutcome.Succeeded && FailedNodes == 0;

    /// <summary>
    /// Override Kind to Lifecycle.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Lifecycle;
}

/// <summary>
/// Event emitted when an agent in a workflow starts execution.
/// </summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_AGENT_STARTED")]
public sealed record WorkflowAgentStartedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// ID of the workflow agent that started.
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Name of the agent being executed.
    /// </summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// Layer index (null for nodes outside layer-based execution).
    /// </summary>
    public int? LayerIndex { get; init; }

    /// <summary>
    /// Override Kind to Lifecycle.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Lifecycle;
}

/// <summary>
/// Event emitted when an agent in a workflow completes execution.
/// </summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_AGENT_COMPLETED")]
public sealed record WorkflowAgentCompletedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// ID of the workflow agent that completed.
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Name of the agent that executed at this node.
    /// </summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// Whether the agent completed successfully.
    /// </summary>
    public required bool Success { get; init; }

    /// <summary>
    /// Time taken to execute the agent.
    /// </summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>
    /// Progress percentage (0.0 to 1.0) based on completed nodes / total nodes.
    /// </summary>
    public float Progress { get; init; }

    /// <summary>
    /// Outputs from the completed agent, if available.
    /// </summary>
    public IReadOnlyDictionary<string, object>? Outputs { get; init; }

    /// <summary>
    /// Error message if the node failed.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Override Kind to Lifecycle.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Lifecycle;
}

/// <summary>
/// Event emitted when an agent in a workflow is skipped.
/// </summary>
[EventType("WORKFLOW_AGENT_SKIPPED")]
public sealed record WorkflowAgentSkippedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// ID of the workflow agent that was skipped.
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Reason for skipping.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>
    /// Override Kind to Diagnostic.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Diagnostic;
}

/// <summary>
/// A workflow node waits for approval of its output. Answer it with <see cref="Approve"/> or <see cref="Reject"/>,
/// passed to <c>runtime.RunAsync</c>.
/// </summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_APPROVAL_REQUESTED")]
public sealed record WorkflowApprovalRequestedEvent : AgentWorkflowEvent, IAgentRequestEvent<WorkflowApprovalResponseEvent>
{
    public required string WorkflowName { get; init; }

    public required string RequestId { get; init; }

    public required string SourceName { get; init; }

    /// <summary>The node that waits.</summary>
    public required string AgentId { get; init; }

    public required string Message { get; init; }

    public string? Description { get; init; }

    /// <summary>The node's output that is being approved.</summary>
    public string? Output { get; init; }

    public new EventKind Kind { get; init; } = EventKind.Control;

    /// <summary>The input that approves this request.</summary>
    public RespondInputEvent Approve(string? reason = null) => Respond(true, reason);

    /// <summary>The input that rejects this request. What depends on the node does not run.</summary>
    public RespondInputEvent Reject(string? reason = null) => Respond(false, reason);

    private RespondInputEvent Respond(bool approved, string? reason) => new()
    {
        Response = new WorkflowApprovalResponseEvent
        {
            RequestId = RequestId,
            SourceName = SourceName,
            Approved = approved,
            Reason = reason
        }
    };
}

/// <summary>The answer to a <see cref="WorkflowApprovalRequestedEvent"/>.</summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_APPROVAL_RESPONSE")]
public sealed record WorkflowApprovalResponseEvent : AgentWorkflowEvent, IAgentResponseEvent
{
    public required string RequestId { get; init; }

    public required string SourceName { get; init; }

    public required bool Approved { get; init; }

    public string? Reason { get; init; }

    public new EventKind Kind { get; init; } = EventKind.Control;
}

/// <summary>Event emitted when a workflow approval request times out.</summary>
[DurableEvent(Required = true)]
[EventType("WORKFLOW_APPROVAL_TIMED_OUT")]
public sealed record WorkflowApprovalTimedOutEvent : AgentWorkflowEvent
{
    public required string WorkflowName { get; init; }
    public required string RequestId { get; init; }
    public required string SourceName { get; init; }
    public required string AgentId { get; init; }
    public required TimeSpan WaitedFor { get; init; }
    public new EventKind Kind { get; init; } = EventKind.Control;
}

/// <summary>
/// Event emitted when an edge is traversed in a workflow (routing between nodes).
/// Useful for debugging workflow routing decisions.
/// </summary>
[EventType("WORKFLOW_EDGE_TRAVERSED")]
public sealed record WorkflowEdgeTraversedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// ID of the source node.
    /// </summary>
    public required string FromNodeId { get; init; }

    /// <summary>
    /// ID of the target node.
    /// </summary>
    public required string ToNodeId { get; init; }

    /// <summary>
    /// Whether this edge had a condition that was evaluated.
    /// </summary>
    public bool HasCondition { get; init; }

    /// <summary>
    /// Description of the condition (if any).
    /// </summary>
    public string? ConditionDescription { get; init; }

    /// <summary>
    /// Override Kind to Diagnostic.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Diagnostic;
}

/// <summary>
/// Event emitted when a workflow layer starts executing (for parallel execution).
/// </summary>
[EventType("WORKFLOW_LAYER_STARTED")]
public sealed record WorkflowLayerStartedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// Layer index (0-based).
    /// </summary>
    public required int LayerIndex { get; init; }

    /// <summary>
    /// Number of nodes in this layer.
    /// </summary>
    public required int NodeCount { get; init; }

    /// <summary>
    /// Override Kind to Lifecycle.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Lifecycle;
}

/// <summary>
/// Event emitted when a workflow layer completes executing.
/// </summary>
[EventType("WORKFLOW_LAYER_COMPLETED")]
public sealed record WorkflowLayerCompletedEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// Layer index (0-based).
    /// </summary>
    public required int LayerIndex { get; init; }

    /// <summary>
    /// Time taken to execute this layer.
    /// </summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>
    /// Number of nodes successfully completed in this layer.
    /// </summary>
    public int SuccessfulNodes { get; init; }

    /// <summary>
    /// Override Kind to Lifecycle.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Lifecycle;
}

/// <summary>
/// Diagnostic event emitted during workflow execution.
/// Wraps internal graph diagnostic events.
/// </summary>
[EventType("WORKFLOW_DIAGNOSTIC")]
public sealed record WorkflowDiagnosticEvent : AgentWorkflowEvent
{
    /// <summary>
    /// Name of the parent workflow.
    /// </summary>
    public required string WorkflowName { get; init; }

    /// <summary>
    /// Log level for filtering.
    /// </summary>
    public required LogLevel Level { get; init; }

    /// <summary>
    /// Source of the diagnostic (e.g., node name, "Orchestrator").
    /// </summary>
    public required string Source { get; init; }

    /// <summary>
    /// The diagnostic message.
    /// </summary>
    public required string Message { get; init; }

    /// <summary>
    /// Node ID if this diagnostic is related to a specific node.
    /// </summary>
    public string? NodeId { get; init; }

    /// <summary>
    /// Override Kind to Diagnostic.
    /// </summary>
    public new EventKind Kind { get; init; } = EventKind.Diagnostic;
}

/// <summary>
/// Log level for workflow diagnostic events.
/// Matches Microsoft.Extensions.Logging.LogLevel for consistency.
/// </summary>
public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Information = 2,
    Warning = 3,
    Error = 4,
    Critical = 5
}

[EventType("WORKFLOW_RECOVERY")]
public sealed record WorkflowRecoveryEvent : AgentWorkflowEvent
{
    public required string WorkflowName { get; init; }
    public required string ExecutionId { get; init; }
    public required string PrimaryAgentId { get; init; }
    public required string RecoveryAgentId { get; init; }
    public required string State { get; init; }
    public int Attempt { get; init; }
}

[EventType("WORKFLOW_ATTEMPT_COMPLETED")]
public sealed record WorkflowAttemptCompletedEvent : AgentWorkflowEvent
{
    public required string WorkflowName { get; init; }
    public required string ExecutionId { get; init; }
    public required string LogicalAgentId { get; init; }
    public required string AgentId { get; init; }
    public int Attempt { get; init; }
    public bool IsRecovery { get; init; }
    public required string Outcome { get; init; }
    public bool IsTransient { get; init; }
}
