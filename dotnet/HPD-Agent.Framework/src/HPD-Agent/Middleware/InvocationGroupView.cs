using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>Identifies how a set of ready tool calls came to be released together.</summary>
public enum InvocationGroupKind
{
    /// <summary>A single call: a group of one.</summary>
    Single = 0,
    /// <summary>Several calls released together in order: the calls of one model response, or a group a function body submits.</summary>
    ModelBatch,
    /// <summary>The steps of one plan layer: the plan steps that became ready together.</summary>
    PlanLayer,
    /// <summary>The items of one plan <c>each</c> step released together.</summary>
    EachItems
}

/// <summary>
/// Links an invocation to the plan step that produced it. Set only by the plan runtime; ordinary calls have none.
/// </summary>
/// <param name="PlanId">Id of the plan run.</param>
/// <param name="StepId">Id of the step within the plan.</param>
/// <param name="ItemId">Id of the <c>each</c> item, when the step runs once per item.</param>
/// <param name="Attempt">Zero-based attempt of the step or item, for repeated or retried runs.</param>
public sealed record PlanLink(string PlanId, string StepId, string? ItemId, int Attempt);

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
/// <param name="Plan">The plan step that produced this invocation, or null for an ordinary call.</param>
public sealed record InvocationIdentity(
    string InvocationId,
    string ExecutionId,
    string? ParentInvocationId,
    string? ProviderCallId,
    string GroupId,
    int GroupOrder,
    PlanLink? Plan = null);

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
    /// <summary>The invocation that released this group (a body that submitted it), when there is one.</summary>
    public InvocationIdentity? ParentInvocation { get; }
    /// <summary>This call's entry in <see cref="Calls"/>.</summary>
    public InvocationGroupCall Current => Calls[Position];

    internal InvocationGroupView WithPosition(int position) =>
        new(GroupId, Kind, Calls, position, ParentInvocation);
}
