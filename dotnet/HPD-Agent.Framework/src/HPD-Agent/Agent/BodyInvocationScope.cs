using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The body-facing invocation handle of one call (<see cref="FunctionExecutionContext.Invocations"/>). A nested
/// group submitted through it goes through the same coordinator, serialized lane and body budget as the call's
/// turn, is linked to the call as its parent invocation, and resolves every name against the tool list of the
/// outer call's turn. It dies when the call's body returns.
/// </summary>
internal sealed class BodyInvocationScope : IToolInvocationScope
{
    private readonly InvocationCoordinator _coordinator;
    private readonly ChatOptions? _options;
    private readonly AgentContext _agentContext;
    private readonly AgentRunConfig _runConfig;
    private readonly InvocationIdentity _parent;
    private int _closed;

    public BodyInvocationScope(
        InvocationCoordinator coordinator,
        ChatOptions? options,
        AgentContext agentContext,
        AgentRunConfig runConfig,
        InvocationIdentity parent)
    {
        _coordinator = coordinator;
        _options = options;
        _agentContext = agentContext;
        _runConfig = runConfig;
        _parent = parent;
    }

    /// <summary>Ends the handle: later submissions are rejected.</summary>
    public void Close() => Interlocked.Exchange(ref _closed, 1);

    public async Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls,
        AgentRunConfig? runConfig = null,
        InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(functionCalls);
        if (Volatile.Read(ref _closed) != 0)
            throw new InvocationScopeClosedException();
        if (parentInvocation is not null &&
            !string.Equals(parentInvocation.InvocationId, _parent.InvocationId, StringComparison.Ordinal))
            throw new ArgumentException(
                "A nested group is always parented to the call whose body submits it.", nameof(parentInvocation));
        if (functionCalls.Count == 0)
            return [];

        var group = new InvocationGroup(
            Guid.NewGuid().ToString("N"),
            functionCalls.Count == 1 ? InvocationGroupKind.Single : InvocationGroupKind.ModelBatch,
            functionCalls.Select(FunctionExecutionCore.NormalizeProviderFunctionCall).ToList(),
            _parent.ExecutionId,
            _parent);
        var outcomes = await _coordinator.ExecuteGroupAsync(
            group, _options, runConfig ?? _runConfig, _agentContext, cancellationToken).ConfigureAwait(false);
        return outcomes.Select(InvocationCoordinator.ToPublicResult).ToList();
    }
}
