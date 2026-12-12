using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

/// <summary>
/// Typed result of one invocation submitted through an <see cref="IToolInvocationScope"/>.
/// </summary>
public sealed record ToolInvocationResult
{
    public required string CallId { get; init; }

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
/// Runtime-scoped capability for submitting tool invocations outside the chat protocol. A submission runs its calls
/// strictly sequentially in submission order, each as a single-call invocation group handled by the invocation
/// coordinator (admission through the scope's lane, body under the scope's body budget, serial completion) that
/// finishes before the next call starts. Concurrency for runtime callers is deferred. Every call goes through
/// the agent's middleware-owned function pipeline, and every call of one scope shares the same lane and budget.
/// </summary>
/// <remarks>
/// Call this from function bodies or other runtime code. Calling it from inside an admission or completion hook
/// on the same scope is rejected with <see cref="InvocationLaneReentryException"/>.
/// </remarks>
public interface IToolInvocationScope
{
    /// <summary>
    /// Runs <paramref name="functionCalls"/> sequentially in submission order and returns one typed result per call.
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
