using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The body-facing invocation handle of one call (<see cref="FunctionExecutionContext.Invocations"/>). A nested
/// group submitted through it goes through the same coordinator, serialized lane and body budget as the call's
/// turn, is linked to the call as its parent invocation, and resolves every name against the catalog captured for
/// the call. It dies when the call's body returns.
/// </summary>
internal sealed class BodyInvocationScope : IToolInvocationScope
{
    private readonly InvocationCoordinator _coordinator;
    private readonly AgentContext _agentContext;
    private readonly AgentRunConfig _runConfig;
    private readonly InvocationIdentity _parent;
    private readonly InvocationCatalog _catalog;
    private int _closed;

    public BodyInvocationScope(
        InvocationCoordinator coordinator,
        AgentContext agentContext,
        AgentRunConfig runConfig,
        InvocationIdentity parent,
        InvocationCatalog catalog)
    {
        _coordinator = coordinator;
        _agentContext = agentContext;
        _runConfig = runConfig;
        _parent = parent;
        _catalog = catalog;
    }

    /// <summary>Ends the handle: later submissions are rejected.</summary>
    public void Close() => Interlocked.Exchange(ref _closed, 1);

    public async Task<InvocationGroupResult> SubmitGroupAsync(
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
            return new InvocationGroupResult([]);

        var group = new InvocationGroup(
            Guid.NewGuid().ToString("N"),
            functionCalls.Count == 1 ? InvocationGroupKind.Single : InvocationGroupKind.PlanLayer,
            functionCalls.Select(FunctionExecutionCore.NormalizeProviderFunctionCall).ToList(),
            _parent.ExecutionId,
            _parent)
        {
            Catalog = _catalog
        };
        var result = await _coordinator.ExecuteGroupWithResultAsync(
            group, options: null, runConfig ?? _runConfig, _agentContext, cancellationToken).ConfigureAwait(false);
        return new InvocationGroupResult(
            result.Outcomes.Select(InvocationCoordinator.ToPublicResult).ToList(),
            result.ReplanRequired);
    }
}
