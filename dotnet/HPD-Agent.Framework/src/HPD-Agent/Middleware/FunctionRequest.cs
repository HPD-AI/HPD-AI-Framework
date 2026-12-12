using Microsoft.Extensions.AI;
using HPD.Events.Struct;

namespace HPD.Agent.Middleware;

/// <summary>
/// Immutable request object for function/tool calls.
/// </summary>
/// <remarks>
/// <para><b>Design Philosophy:</b></para>
/// <para>
/// FunctionRequest is immutable to preserve the original request for debugging,
/// logging, and retry logic. Middleware can create modified copies using the
/// <see cref="Override"/> method without affecting the original request.
/// </para>
/// <para><b>Use Cases:</b></para>
/// <list type="bullet">
/// <item>Function RetryMiddleware  (preserve original args for retry)</item>
/// <item>Argument transformation middleware (sanitize PII)</item>
/// <item>Timeout middleware (wrap execution)</item>
/// <item>Permission middleware (inspect args before execution)</item>
/// </list>
/// <para><b>Example:</b></para>
/// <code>
/// public async Task&lt;object?&gt; WrapFunctionCallAsync(
///     FunctionRequest request,
///     Func&lt;FunctionRequest, Task&lt;object?&gt;&gt; handler,
///     CancellationToken ct)
/// {
///     // Retry logic with exponential backoff
///     for (int attempt = 0; attempt &lt; 3; attempt++)
///     {
///         try
///         {
///             return await handler(request);  // Original request preserved!
///         }
///         catch (Exception ex) when (ShouldRetry(ex) &amp;&amp; attempt &lt; 2)
///         {
///             await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
///         }
///     }
///
///     return await handler(request);
/// }
/// </code>
/// </remarks>
public sealed record FunctionRequest
{
    /// <summary>Gets the permission grant issued for this exact invocation.</summary>
    public HPD.Agent.Permissions.FunctionPermissionGrant? PermissionGrant { get; init; }
    /// <summary>Gets whether permission was effectively required after all typed overrides.</summary>
    public bool PermissionRequired { get; init; }
    /// <summary>Optional invocation cancellation override supplied by wrapping middleware.</summary>
    public CancellationToken? CancellationToken { get; init; }
    internal AgentContext? ExecutionContext { get; init; }
    internal FunctionOperationCommitGate? OperationCommitGate { get; init; }
    internal FunctionBodyDisposition? BodyDisposition { get; init; }
    /// <summary>
    /// The function being invoked.
    ///   Always available (never NULL)
    /// </summary>
    public required AIFunction Function { get; init; }

    /// <summary>
    /// Unique call ID for this function invocation.
    ///   Always available (never NULL)
    /// </summary>
    public required string CallId { get; init; }

    /// <summary>
    /// Arguments to pass to the function.
    ///   Always available (never NULL, but may be empty)
    /// Immutable dictionary - use Override() to create modified copy
    /// </summary>
    public required IReadOnlyDictionary<string, object?> Arguments { get; init; }

    /// <summary>
    /// Current agent state at time of request.
    ///   Always available (never NULL)
    /// </summary>
    public required AgentLoopState State { get; init; }

    /// <summary>
    /// Run options for the turn that requested this function.
    /// Exposes per-run configuration to wrapping middleware and function bodies without
    /// requiring mutable global state or rebuilding the agent.
    /// </summary>
    public AgentRunConfig RunConfig { get; init; } = new();

    /// <summary>Gets the captured targeted configuration for subagents invoked by this function.</summary>
    public IReadOnlyList<SubAgentRunConfig>? SubAgentRunConfigs { get; init; }

    /// <summary>
    /// Runtime-assigned invocation metadata, if this request belongs to a model tool-call batch.
    /// </summary>
    public ToolInvocationInfo? Invocation { get; init; }

    /// <summary>Gets the immutable action and invocation-mode facts resolved before admission.</summary>
    public ResolvedFunctionInvocation? InvocationMode { get; init; }

    /// <summary>
    /// Per-call structured metadata recorded during function execution.
    /// </summary>
    public ToolResultMetadata ResultMetadata { get; init; } = new();

    /// <summary>
    /// Name of the ToolHarness that contains this function, if any.
    /// May be NULL if function is not part of a ToolHarness.
    /// </summary>
    public string? ToolHarnessName { get; init; }

    /// <summary>
    /// Name of the skill that referenced this function, if any.
    /// May be NULL if function is not part of a skill.
    /// </summary>
    public string? SkillName { get; init; }

    //
    // MIDDLEWARE CAPABILITIES
    //

    /// <summary>
    /// Event coordinator for emitting events during function execution.
    /// Middleware can emit retry events, timeout warnings, etc.
    ///   May be NULL in test scenarios
    /// </summary>
    /// <remarks>
    /// <para>
    /// Middleware can use this to emit observability events during function execution.
    /// For example, RetryMiddleware emits <c>FunctionRetryEvent</c> when retrying failed functions.
    /// </para>
    /// <para><b>Example (RetryMiddleware):</b></para>
    /// <code>
    /// await request.PublishAsync(new FunctionRetryEvent(
    ///     FunctionName: request.FunctionName,
    ///     Attempt: attempt,
    ///     MaxRetries: maxRetries,
    ///     Delay: delay,
    ///     Exception: ex,
    ///     ExceptionType: ex.GetType().Name,
    ///     ErrorMessage: ex.Message
    /// ), cancellationToken);
    /// </code>
    /// </remarks>
    public HPD.Events.IEventCoordinator? EventCoordinator { get; init; }

    /// <summary>
    /// Canonical AgentEvent publication boundary for this invocation. Middleware must use
    /// this delegate instead of emitting scoped AgentEvents through the raw coordinator.
    /// </summary>
    public Func<AgentEvent, CancellationToken, ValueTask<AgentEvent>>? EventPublisher { get; init; }

    /// <summary>
    /// Process-local struct event hub available to function bodies for realtime sample lanes.
    /// May be null for direct/test execution paths that are not running inside an agent runtime.
    /// </summary>
    public IStructEventHub? StructEvents { get; init; }


    /// <summary>
    /// Creates a modified copy of this request.
    /// </summary>
    /// <param name="function">Optional new function (null = keep original)</param>
    /// <param name="arguments">Optional new arguments (null = keep original)</param>
    /// <returns>A new FunctionRequest with specified properties overridden</returns>
    /// <remarks>
    /// <para>
    /// This method preserves the original request intact while creating a modified copy.
    /// Useful for argument transformation, PII sanitization, or function substitution.
    /// </para>
    /// <para><b>Example:</b></para>
    /// <code>
    /// // Sanitize PII from arguments
    /// var sanitizedArgs = request.Arguments
    ///     .Where(kvp => !IsPII(kvp.Key))
    ///     .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
    ///
    /// var newRequest = request.Override(arguments: sanitizedArgs);
    ///
    /// // Or transform specific argument
    /// var newArgs = new Dictionary&lt;string, object?&gt;(request.Arguments)
    /// {
    ///     ["apiKey"] = "***REDACTED***"
    /// };
    /// var newRequest = request.Override(arguments: newArgs);
    /// </code>
    /// </remarks>
    public FunctionRequest Override(
        AIFunction? function = null,
        IReadOnlyDictionary<string, object?>? arguments = null)
    {
        return this with
        {
            Function = function ?? Function,
            Arguments = arguments ?? Arguments
        };
    }

    //
    // HELPERS
    //

    /// <summary>
    /// Convenience property for function name.
    /// </summary>
    public string FunctionName => Function.Name;

    /// <summary>
    /// True if this function is part of a ToolHarness.
    /// </summary>
    public bool IsToolHarnessFunction => ToolHarnessName != null;

    /// <summary>
    /// True if this function is part of a skill.
    /// </summary>
    public bool IsSkillFunction => SkillName != null;
}

/// <summary>
/// Lets a function body (or a middleware that stands in for one) end the invocation with a typed outcome other than
/// plain success, for example a client tool the client rejected or timed out. Without a recorded disposition a body
/// that returns is a settled success and one that throws is classified from the exception.
/// </summary>
internal sealed class FunctionBodyDisposition
{
    private volatile FunctionInvocationOutcome? _outcome;
    private volatile int _settlement;

    internal FunctionInvocationOutcome? Outcome => _outcome;
    internal FunctionBodySettlement Settlement => (FunctionBodySettlement)_settlement;

    internal void Set(FunctionInvocationOutcome outcome, FunctionBodySettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        _settlement = (int)settlement;
        _outcome = outcome;
    }
}
