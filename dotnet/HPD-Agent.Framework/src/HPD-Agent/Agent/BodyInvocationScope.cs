using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>An invocation handle that can submit a group of an explicit kind with plan links: what a plan run needs besides <see cref="IToolInvocationScope"/>.</summary>
internal interface IPlanInvocationScope : IToolInvocationScope
{
    /// <summary>Submits a group of <paramref name="kind"/> with an optional plan link per call (same order as the calls).</summary>
    Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        InvocationGroupKind kind,
        IReadOnlyList<FunctionCallContent> functionCalls,
        IReadOnlyList<PlanLink?>? planLinks,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells <paramref name="changed"/> when a call of plan <paramref name="planId"/> starts (<c>true</c>) or stops (<c>false</c>) waiting for
    /// an approval, until the result is disposed.
    /// </summary>
    /// <param name="bodyStarting">Told the call id of a call of the plan just before its tool body runs (what resuming a plan needs to know: from then on the call's effect is unknown after a crash).</param>
    IDisposable WatchApprovalWaits(string planId, Func<bool, ValueTask> changed, CancellationToken ended, Func<string, ValueTask>? bodyStarting = null, Action<string, bool>? callWaiting = null);
}

/// <summary>
/// The body-facing invocation handle of one call (<see cref="FunctionExecutionContext.Invocations"/>). A nested
/// group submitted through it goes through the same coordinator, serialized lane and body budget as the call's
/// turn, is linked to the call as its parent invocation, and resolves every name against the tool list of the
/// outer call's turn. It dies when the call's body returns.
/// <para>
/// A call that runs as a background operation gets the operation-owned form of the same handle
/// (<see cref="ForOperation"/>): it submits through the same coordinator, hooks, permissions, events and per-call
/// timeout, but over a context of its own (copy of the turn's state, same thread and events) with its own lane and body
/// budget, parented to the same call, and it dies when the OPERATION ends, not when the turn does.
/// </para>
/// </summary>
internal sealed class BodyInvocationScope : IPlanInvocationScope
{
    private readonly InvocationCoordinator _coordinator;
    private readonly ChatOptions? _options;
    private readonly AgentContext _agentContext;
    private readonly AgentRunConfig _runConfig;
    private readonly InvocationIdentity _parent;
    private readonly CancellationTokenSource? _operationCancellation;
    private int _closed;

    public BodyInvocationScope(
        InvocationCoordinator coordinator,
        ChatOptions? options,
        AgentContext agentContext,
        AgentRunConfig runConfig,
        InvocationIdentity parent,
        string? operationId = null,
        CancellationTokenSource? operationCancellation = null)
    {
        _coordinator = coordinator;
        _options = options;
        _agentContext = agentContext;
        _runConfig = runConfig;
        _parent = parent;
        OperationId = operationId;
        _operationCancellation = operationCancellation;
    }

    /// <summary>The background operation that owns this handle, or null for the handle of a turn's call.</summary>
    internal string? OperationId { get; }

    /// <summary>The session store of the agent that runs the call: where a durable plan journals (<see cref="ToolGraph.ToolGraphJournals"/>).</summary>
    internal ISessionStore? SessionStore => _agentContext.SessionStore;

    /// <summary>
    /// The operation-owned form of this handle for a call that runs in the background as operation
    /// <paramref name="operationId"/>. The operation owns a lane and a body budget of the turn's size (the turn's own
    /// lane is serialized with the turn, which has ended or moved on by the time the operation submits), so steps of two
    /// operations run concurrently and steps within one keep the coordinator's rules. The tool list is the one the call
    /// was admitted against. It holds no state a restart could not rebuild from the operation id and a journal.
    /// </summary>
    /// <exception cref="InvocationScopeClosedException">This handle is already closed.</exception>
    internal BodyInvocationScope ForOperation(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ThrowIfClosed();
        var cancellation = new CancellationTokenSource();
        var context = _agentContext.ForkForOperation(cancellation.Token);
        context.GetInvocationScope(_agentContext.GetInvocationScope().MaxConcurrentBodies);
        return new BodyInvocationScope(_coordinator, _options, context, _runConfig, _parent, operationId, cancellation);
    }

    /// <summary>Cancels what an operation-owned handle has in flight (pending approvals, running steps' tokens). No effect on a call's handle.</summary>
    internal void CancelOperation()
    {
        try { _operationCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Ends an operation-owned handle: later submissions are rejected and what it still waits for is cancelled.</summary>
    internal void EndOperation()
    {
        Close();
        if (_operationCancellation is null) return;
        CancelOperation();
    }

    public IDisposable WatchApprovalWaits(string planId, Func<bool, ValueTask> changed, CancellationToken ended, Func<string, ValueTask>? bodyStarting = null, Action<string, bool>? callWaiting = null) =>
        _agentContext.ApprovalWaits.Watch(planId, changed, ended, bodyStarting, callWaiting);

    /// <summary>Whether the call's execution has ended (error tracking, a rejected permission): no further step should start.</summary>
    internal bool IsTerminated => _agentContext.State.IsTerminated;

    /// <summary>Ends the handle: later submissions are rejected.</summary>
    public void Close() => Interlocked.Exchange(ref _closed, 1);

    /// <summary>
    /// Resolves a tool of the outer call's tool list by exact name, the same merged list nested submissions resolve
    /// against, or null when the name is not in it. Returns the function itself (schema, return schema).
    /// </summary>
    /// <exception cref="InvocationScopeClosedException">The call's body has returned.</exception>
    internal AIFunction? FindTool(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        ThrowIfClosed();
        return FunctionExecutionCore.FindFunction(name, _coordinator.BuildToolMap(_options));
    }

    /// <summary>
    /// Activates the collapsed capabilities the names are hidden behind or name directly, through the ordinary
    /// activation lifecycle, and returns one outcome per capability. Unknown, ambiguous and merely qualified names do
    /// not expand anything. The new tools show in the next model iteration, not in this call's tool list.
    /// </summary>
    /// <exception cref="InvocationScopeClosedException">The call's body has returned.</exception>
    internal Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(
        IReadOnlyCollection<string> names, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        ThrowIfClosed();
        return _coordinator.ActivateAsync(names, _options, _runConfig, _agentContext, cancellationToken);
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new InvocationScopeClosedException();
    }

    public Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        IReadOnlyList<FunctionCallContent> functionCalls,
        AgentRunConfig? runConfig = null,
        InvocationIdentity? parentInvocation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(functionCalls);
        ThrowIfClosed();
        if (parentInvocation is not null &&
            !string.Equals(parentInvocation.InvocationId, _parent.InvocationId, StringComparison.Ordinal))
            throw new ArgumentException(
                "A nested group is always parented to the call whose body submits it.", nameof(parentInvocation));
        return SubmitGroupAsync(
            functionCalls.Count == 1 ? InvocationGroupKind.Single : InvocationGroupKind.ModelBatch,
            functionCalls, planLinks: null, runConfig, cancellationToken);
    }

    /// <summary>
    /// Submits a nested group of an explicit kind, with an optional plan link per call (same order as the calls) that
    /// the coordinator stamps onto the calls' identities. The group's parent invocation is this call.
    /// </summary>
    /// <exception cref="InvocationScopeClosedException">The call's body has returned.</exception>
    public async Task<IReadOnlyList<ToolInvocationResult>> SubmitGroupAsync(
        InvocationGroupKind kind,
        IReadOnlyList<FunctionCallContent> functionCalls,
        IReadOnlyList<PlanLink?>? planLinks,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(functionCalls);
        ThrowIfClosed();
        if (planLinks is not null && planLinks.Count != functionCalls.Count)
            throw new ArgumentException("Supply one plan link per call, or none.", nameof(planLinks));
        if (functionCalls.Count == 0)
            return [];

        var group = new InvocationGroup(
            Guid.NewGuid().ToString("N"),
            kind,
            functionCalls.Select(FunctionExecutionCore.NormalizeProviderFunctionCall).ToList(),
            _parent.ExecutionId,
            _parent)
        {
            PlanLinks = planLinks
        };
        var outcomes = await _coordinator.ExecuteGroupAsync(
            group, _options, runConfig ?? _runConfig, _agentContext, cancellationToken).ConfigureAwait(false);
        return outcomes.Select(InvocationCoordinator.ToPublicResult).ToList();
    }
}
