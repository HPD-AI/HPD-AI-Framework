using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Abstractions.Execution;

/// <summary>
/// An approval a node's outputs need before the graph uses them. The node runs first; the graph then waits for an
/// answer, and nothing after the node starts until it has one.
/// </summary>
public sealed record NodeApproval
{
    public const string DefaultMessage = "Approval required";

    /// <summary>What the approver is asked.</summary>
    public string Message { get; init; } = DefaultMessage;

    public string? Description { get; init; }

    /// <summary>Asks only when this holds for the node's outputs. Without it, the approval is always asked.</summary>
    public Expressions.Expression? When { get; init; }

    /// <summary>How long to wait for an answer. Without it, the graph waits until it is answered or cancelled.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>What an unanswered approval counts as.</summary>
    public ApprovalTimeoutAction OnTimeout { get; init; }

    /// <summary>
    /// Passes the gate without asking anyone. When the approval applies (<see cref="When"/> holds or is absent) the graph
    /// uses the node's outputs as approved and reports a <see cref="Events.NodeAutoApprovedEvent"/>, so that the pass is
    /// visible. Nothing is asked, so a <see cref="Timeout"/> or <see cref="ApprovalTimeoutAction.Approve"/> does not go with it.
    /// </summary>
    public bool AutoApprove { get; init; }
}

public enum ApprovalTimeoutAction
{
    /// <summary>The node fails.</summary>
    Fail,

    /// <summary>The outputs are used as if approved.</summary>
    Approve
}

/// <summary>One approval to answer.</summary>
public sealed record NodeApprovalRequest(
    string RequestId,
    IGraphContext Graph,
    Node Node,
    NodeApproval Approval,
    IReadOnlyDictionary<string, object> Outputs);

/// <summary>The answer. A rejected node is skipped, so what depends on it does not run.</summary>
/// <param name="Outputs">Values that replace or add to the node's outputs when it is approved.</param>
public sealed record NodeApprovalDecision(
    bool Approved,
    string? Reason = null,
    IReadOnlyDictionary<string, object>? Outputs = null);

/// <summary>
/// Gets approvals answered. Register one in the graph's services to ask somewhere else than the graph's event
/// coordinator.
/// </summary>
public interface INodeApprover
{
    /// <summary>Waits for the answer. Throws <see cref="TimeoutException"/> when the approval's timeout passes.</summary>
    Task<NodeApprovalDecision> RequestAsync(NodeApprovalRequest request, CancellationToken cancellationToken);
}
