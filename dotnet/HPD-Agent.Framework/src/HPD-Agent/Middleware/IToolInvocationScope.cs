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

    public Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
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
    /// Runs <paramref name="functionCalls"/> and returns one typed result per call, in submission order.
    /// Results after a call that interrupted the execution are not returned.
    /// </summary>
    /// <param name="functionCalls">Calls that became ready together.</param>
    /// <param name="runConfig">Run configuration for the group; the runtime's current configuration when omitted.</param>
    /// <param name="parentInvocation">The invocation that spawned this group, when there is one.</param>
    /// <param name="cancellationToken">Cancels the submission.</param>
    /// <exception cref="InvocationLaneReentryException">The caller is inside an admission or completion hook of this scope.</exception>
    Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls,
        AgentRunConfig? runConfig = null,
        InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default);
}
