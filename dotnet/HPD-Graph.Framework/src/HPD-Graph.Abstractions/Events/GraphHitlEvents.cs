using HPD.Events;

namespace HPD.Graph.Abstractions.Events;

/// <summary>
/// Node handler requests approval to proceed with an operation.
/// Handler should request approval using EventCoordinator.RequestAsync().
/// </summary>
/// <remarks>
/// <para>
/// Used for Human-in-the-Loop (HITL) scenarios where a node needs user approval
/// before executing a sensitive or irreversible operation.
/// </para>
/// <para><b>When to Use:</b></para>
/// <list type="bullet">
/// <item>Before deleting/modifying data</item>
/// <item>Before expensive operations (API calls, deployments)</item>
/// <item>Before irreversible actions (sending emails, charging credit cards)</item>
/// <item>Dynamic approval decisions within node logic</item>
/// </list>
/// <para><b>Pattern:</b></para>
/// <para>
/// 1. Node calls EventCoordinator.RequestAsync() with NodeApprovalRequestEvent<br/>
/// 2. The event coordinator emits the request and waits for a response<br/>
/// 3. User/UI receives event and prompts for approval<br/>
/// 4. User responds via NodeApprovalResponseEvent<br/>
/// 5. Node receives response and continues/skips
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // In node handler
/// var requestId = Guid.NewGuid().ToString();
///
/// var response = await context.EventCoordinator!.RequestAsync&lt;NodeApprovalRequestEvent, NodeApprovalResponseEvent&gt;(
///     new NodeApprovalRequestEvent
/// {
///     RequestId = requestId,
///     SourceName = "DeleteRecordsNode",
///     NodeId = context.CurrentNodeId,
///     Message = "Approve deletion of 1000 records?",
///     Description = "This will permanently delete all records matching the criteria.",
///     Metadata = new Dictionary&lt;string, object?&gt; { ["RecordCount"] = 1000 }
///     },
///     TimeSpan.FromMinutes(5),
///     cancellationToken
/// );
///
/// if (!response.Approved)
/// {
///     context.Log("DeleteRecordsNode", $"Operation denied: {response.Reason}");
///     return new NodeExecutionResult.Skipped(SkipReason.UserCancelled, response.Reason);
/// }
///
/// // Continue with deletion...
/// </code>
/// </example>
public sealed record NodeApprovalRequestEvent : GraphEvent, IGraphRequestEvent
{
    /// <summary>Unique identifier for this approval request</summary>
    public required string RequestId { get; init; }

    /// <summary>Source that emitted this event (node ID, handler name, etc.)</summary>
    public required string SourceName { get; init; }

    /// <summary>ID of the node requesting approval</summary>
    public required string NodeId { get; init; }

    /// <summary>Message to display to the user</summary>
    public required string Message { get; init; }

    /// <summary>Optional detailed description of the operation requiring approval</summary>
    public string? Description { get; init; }

    /// <summary>Additional metadata for the approval request (e.g., record counts, cost estimates)</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    /// <summary>Route approval prompts through the interactive channel.</summary>
    public override EventChannel Channel { get; init; } = EventChannel.Interactive;

    /// <summary>Override Kind to Control for prompt handling.</summary>
    public override EventKind Kind { get; init; } = EventKind.Control;
}

/// <summary>
/// A node's approval gate passed without asking anyone, because the approval auto-approves
/// (<see cref="HPD.Graph.Abstractions.Execution.NodeApproval.AutoApprove"/>).
/// </summary>
public sealed record NodeAutoApprovedEvent : GraphEvent
{
    /// <summary>The node whose outputs passed the gate.</summary>
    public required string NodeId { get; init; }

    /// <summary>The message the approval would have asked.</summary>
    public required string Message { get; init; }

    public string? Description { get; init; }
}

/// <summary>
/// Response to node approval request.
/// Sent by external handler back to waiting node.
/// </summary>
public sealed record NodeApprovalResponseEvent : GraphEvent, IGraphResponseEvent
{
    /// <summary>Unique identifier matching the request</summary>
    public required string RequestId { get; init; }

    /// <summary>Source that emitted this response (typically "User" or handler name)</summary>
    public required string SourceName { get; init; }

    /// <summary>Whether the operation was approved</summary>
    public required bool Approved { get; init; }

    /// <summary>Optional reason for approval/denial</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Optional data to pass back to the suspended node on approval.
    /// Stored in context channel "suspend_response:{nodeId}" for downstream access.
    /// </summary>
    public object? ResumeData { get; init; }

    /// <summary>Route approval responses through the interactive channel.</summary>
    public override EventChannel Channel { get; init; } = EventChannel.Interactive;

    /// <summary>Override Kind to Control for prompt handling.</summary>
    public override EventKind Kind { get; init; } = EventKind.Control;
}

