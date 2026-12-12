using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>
/// Typed result of one invocation submitted through an <see cref="IToolInvocationScope"/>.
/// </summary>
public sealed record ToolInvocationResult
{
    public required string CallId { get; init; }

    /// <summary>
    /// Identity of the invocation: its runtime invocation id, its group and the parent invocation that submitted
    /// it, when there is one.
    /// </summary>
    public InvocationIdentity? Identity { get; init; }

    public string? FunctionName { get; init; }

    public object? Result { get; init; }

    public required HPD.Agent.ToolResultPayload Payload { get; init; }

    public Exception? Exception { get; init; }

    /// <summary>How the call ended.</summary>
    public required HPD.Agent.FunctionInvocationOutcome Outcome { get; init; }

    /// <summary>Whether the call's body is known to have stopped.</summary>
    public required HPD.Agent.FunctionBodySettlement Settlement { get; init; }

    /// <summary>True when the call ended <see cref="HPD.Agent.FunctionInvocationDisposition.Success"/>.</summary>
    public bool Succeeded => Outcome.Disposition == HPD.Agent.FunctionInvocationDisposition.Success;

    public ToolResultMetadata ResultMetadata { get; init; } = new();

    /// <summary>Notices attached to this invocation by completion hooks, in emission order.</summary>
    public IReadOnlyList<InvocationNotice> Notices { get; init; } = [];
}

/// <summary>Why a call in a replan-required group needs a new plan.</summary>
public enum ReplanTargetKind
{
    /// <summary>The call named an activation capability (a collapsed container, harness or function activation).</summary>
    ActivationCapability = 0,
    /// <summary>The call named a tool hidden behind a collapsed capability that is recoverable.</summary>
    HiddenTool
}

/// <summary>A call of a replan-required group that named a capability needing activation.</summary>
/// <param name="Identity">Invocation identity of the call.</param>
/// <param name="CallId">Call id as submitted.</param>
/// <param name="FunctionName">The name the call used.</param>
/// <param name="Capability">The activation capability that was (or was attempted to be) activated for the call.</param>
/// <param name="Kind">Whether the call named the activation capability itself or a hidden tool.</param>
public sealed record ReplanAffectedCall(
    InvocationIdentity? Identity,
    string CallId,
    string FunctionName,
    string Capability,
    ReplanTargetKind Kind);

/// <summary>Outcome of activating one capability for a group.</summary>
public enum ActivationStatus
{
    /// <summary>The capability was activated through the ordinary activation lifecycle.</summary>
    Activated = 0,
    /// <summary>Activation failed; <see cref="ActivationOutcome.ReasonCode"/> says why.</summary>
    Failed
}

/// <summary>Outcome of one deduplicated activation performed for a group.</summary>
/// <param name="Capability">The activated capability.</param>
/// <param name="Status">Whether it activated.</param>
/// <param name="ReasonCode">Stable failure code, set when <paramref name="Status"/> is <see cref="ActivationStatus.Failed"/>.</param>
public sealed record ActivationOutcome(string Capability, ActivationStatus Status, string? ReasonCode = null);

/// <summary>
/// Group-level result of collapsing recovery: the group named capabilities that are collapsed. They were activated
/// (once each, however many calls named them) and no call of the group started.
/// </summary>
public sealed record ReplanRequiredInfo
{
    /// <summary>Stable reason code, also the reason code of every call's not-run outcome.</summary>
    public const string ReasonCode = "replan_required";

    /// <summary>The calls that named a collapsed capability or a tool behind one, in group order.</summary>
    public required IReadOnlyList<ReplanAffectedCall> AffectedCalls { get; init; }

    /// <summary>One outcome per distinct activated capability, in a stable (ordinal) order.</summary>
    public required IReadOnlyList<ActivationOutcome> Activations { get; init; }
}

/// <summary>
/// The typed result of a submitted group: one <see cref="ToolInvocationResult"/> per call, in group order, plus the
/// group-level <see cref="ReplanRequired"/> information when collapsing recovery stopped the whole group.
/// </summary>
public sealed class InvocationGroupResult : IReadOnlyList<ToolInvocationResult>
{
    private readonly IReadOnlyList<ToolInvocationResult> _results;

    /// <summary>Creates a group result.</summary>
    public InvocationGroupResult(IReadOnlyList<ToolInvocationResult> results, ReplanRequiredInfo? replanRequired = null)
    {
        _results = results ?? throw new ArgumentNullException(nameof(results));
        ReplanRequired = replanRequired;
    }

    /// <summary>Set when no call started because the group named collapsed capabilities. Null otherwise.</summary>
    public ReplanRequiredInfo? ReplanRequired { get; }

    /// <inheritdoc />
    public int Count => _results.Count;

    /// <inheritdoc />
    public ToolInvocationResult this[int index] => _results[index];

    /// <inheritdoc />
    public IEnumerator<ToolInvocationResult> GetEnumerator() => _results.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Thrown when a function body submits through an invocation handle after the call that owns it completed.
/// </summary>
public sealed class InvocationScopeClosedException : InvalidOperationException
{
    /// <summary>Stable diagnostic code of this rejection.</summary>
    public const string ClosedCode = "invocation_scope_closed";

    internal InvocationScopeClosedException()
        : base($"{ClosedCode}: the invocation handle belongs to a call that has completed; nested groups can only be " +
               "submitted while the call is running.")
    {
    }

    /// <summary>Stable diagnostic code, <see cref="ClosedCode"/>.</summary>
    public string Code => ClosedCode;
}

/// <summary>The handle of a context that has no live call behind it: every submission is rejected.</summary>
internal sealed class ClosedInvocationScope : IToolInvocationScope
{
    public static readonly ClosedInvocationScope Instance = new();

    public Task<InvocationGroupResult> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls,
        AgentRunConfig? runConfig = null,
        InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default) =>
        throw new InvocationScopeClosedException();
}

/// <summary>
/// Capability for submitting tool invocations outside the chat protocol. The runtime-scoped instance runs a
/// submission's calls strictly sequentially in submission order, each as a single-call invocation group handled by the invocation
/// coordinator (admission through the scope's lane, body under the scope's body budget, serial completion) that
/// finishes before the next call starts. Concurrency for runtime callers is deferred. Every call goes through
/// the agent's middleware-owned function pipeline, and every call of one scope shares the same lane and budget.
/// The handle on <see cref="FunctionExecutionContext.Invocations"/> is the body-facing instance instead: it submits
/// one real group (calls run concurrently under the turn's body budget) linked to the owning call as its parent.
/// </summary>
/// <remarks>
/// Call this from function bodies or other runtime code. Calling it from inside an admission or completion hook
/// on the same scope is rejected with <see cref="InvocationLaneReentryException"/>.
/// </remarks>
public interface IToolInvocationScope
{
    /// <summary>
    /// Runs <paramref name="functionCalls"/> and returns one typed result per call, in submission order, plus group-level
    /// information. Results after a call that interrupted the execution are not returned.
    /// </summary>
    /// <param name="functionCalls">Calls that became ready together.</param>
    /// <param name="runConfig">Run configuration for the group; the runtime's current configuration when omitted.</param>
    /// <param name="parentInvocation">The invocation that spawned this group, when there is one.</param>
    /// <param name="cancellationToken">Cancels the submission.</param>
    /// <exception cref="InvocationLaneReentryException">The caller is inside an admission or completion hook of this scope.</exception>
    Task<InvocationGroupResult> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls,
        AgentRunConfig? runConfig = null,
        InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default);
}
