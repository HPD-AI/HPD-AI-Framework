using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>Identifies how a set of ready tool calls came to be released together.</summary>
public enum InvocationGroupKind
{
    /// <summary>A single call: a group of one.</summary>
    Single = 0,
    /// <summary>The calls of one model response, in model order.</summary>
    ModelBatch,
    /// <summary>One parallel layer of a plan.</summary>
    PlanLayer,
    /// <summary>The items of an <c>each</c> released together.</summary>
    EachItems
}

/// <summary>
/// Identity of one invocation. The runtime invocation id is distinct from the provider call id.
/// Identity lives on invocations only; threads carry no invocation or agent identity.
/// </summary>
/// <param name="InvocationId">Runtime-assigned invocation id, unique per invocation.</param>
/// <param name="ExecutionId">Id of the execution (turn) the invocation belongs to.</param>
/// <param name="ParentInvocationId">Invocation that spawned this one, when there is one.</param>
/// <param name="ProviderCallId">The id the model provider assigned to the call, when the call came from a model.</param>
/// <param name="GroupId">Stable id of the group this invocation was released in.</param>
/// <param name="GroupOrder">Zero-based position within the group.</param>
public sealed record InvocationIdentity(
    string InvocationId,
    string ExecutionId,
    string? ParentInvocationId,
    string? ProviderCallId,
    string GroupId,
    int GroupOrder)
{
    /// <summary>Plan this invocation belongs to. Not set yet.</summary>
    public string? PlanId { get; init; }
    /// <summary>Plan step this invocation belongs to. Not set yet.</summary>
    public string? StepId { get; init; }
    /// <summary>Item of an <c>each</c> this invocation belongs to. Not set yet.</summary>
    public string? ItemId { get; init; }
    /// <summary>Attempt number within a step. Not set yet.</summary>
    public int? Attempt { get; init; }
}

/// <summary>One call of an invocation group as seen by admission middleware.</summary>
/// <param name="Identity">Invocation identity, including group id and order.</param>
/// <param name="CallId">Provider call id.</param>
/// <param name="FunctionName">Requested function name.</param>
/// <param name="Function">Resolved function, or null when the call did not resolve.</param>
/// <param name="Arguments">Frozen arguments after canonical input binding.</param>
/// <param name="ResolvedInvocation">Resolved action and invocation-mode facts, when the function has them.</param>
public sealed record InvocationGroupCall(
    InvocationIdentity Identity,
    string CallId,
    string? FunctionName,
    AIFunction? Function,
    IReadOnlyDictionary<string, object?> Arguments,
    ResolvedFunctionInvocation? ResolvedInvocation);

/// <summary>
/// Read-only view of the group a call is admitted in. A middleware that acts on the whole set
/// (one combined approval, a quota, conflict detection) decides when it admits the group's first call
/// and records the decision in middleware state; later calls in the group read it.
/// </summary>
public sealed class InvocationGroupView
{
    internal InvocationGroupView(
        string groupId,
        InvocationGroupKind kind,
        IReadOnlyList<InvocationGroupCall> calls,
        int position,
        InvocationIdentity? parentInvocation)
    {
        GroupId = groupId;
        Kind = kind;
        Calls = calls;
        Position = position;
        ParentInvocation = parentInvocation;
    }

    /// <summary>Stable group id.</summary>
    public string GroupId { get; }
    /// <summary>How the group was formed.</summary>
    public InvocationGroupKind Kind { get; }
    /// <summary>All calls of the group in group order, including this one.</summary>
    public IReadOnlyList<InvocationGroupCall> Calls { get; }
    /// <summary>Zero-based position of this call in <see cref="Calls"/>.</summary>
    public int Position { get; }
    /// <summary>True for the first call of the group, where set-level decisions are made.</summary>
    public bool IsFirst => Position == 0;
    /// <summary>The plan invocation that released this group, when there is one. Not set yet.</summary>
    public InvocationIdentity? ParentInvocation { get; }
    /// <summary>This call's entry in <see cref="Calls"/>.</summary>
    public InvocationGroupCall Current => Calls[Position];

    internal InvocationGroupView WithPosition(int position) =>
        new(GroupId, Kind, Calls, position, ParentInvocation);
}
