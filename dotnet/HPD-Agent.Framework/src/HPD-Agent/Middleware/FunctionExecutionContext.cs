using HPD.Events;
using HPD.Events.Struct;
using Microsoft.Extensions.AI;
using HPD.Agent;
using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Middleware;

internal sealed class FunctionOperationCommitGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentOperationReceipt? _committed;

    internal AgentOperationReceipt? CommittedReceipt => Volatile.Read(ref _committed);

    internal async ValueTask<AgentOperationReceipt> StartOperationAsync(
        Func<ValueTask<AgentOperationReceipt>> start,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_committed is not null)
                throw new InvalidOperationException("tool_body_operation_already_committed");
            var receipt = await start().ConfigureAwait(false);
            Volatile.Write(ref _committed, receipt);
            return receipt;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Exposes the immutable permission authority admitted for one function invocation.</summary>
public sealed class FunctionExecutionPermission
{
    internal FunctionExecutionPermission(bool isRequired, FunctionPermissionGrant? grant)
    {
        IsRequired = isRequired;
        Grant = grant;
    }

    /// <summary>Gets whether the effective function/action declaration required permission.</summary>
    public bool IsRequired { get; }

    /// <summary>Gets whether an invocation-bound approval grant is present.</summary>
    public bool IsApproved => Grant is not null;

    /// <summary>Gets the invocation-bound grant, when approval was required and issued.</summary>
    public FunctionPermissionGrant? Grant { get; }

    /// <summary>Returns the grant or throws when this invocation was not approved.</summary>
    public FunctionPermissionGrant DemandApproved() => Grant ??
        throw new InvalidOperationException("This invocation does not carry an approved permission grant.");

    /// <summary>Returns the grant only when it authorizes the exact expected authority.</summary>
    public FunctionPermissionGrant DemandAuthority(string expectedAuthority)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAuthority);
        var grant = DemandApproved();
        return string.Equals(grant.Key.Authority, expectedAuthority, StringComparison.Ordinal)
            ? grant
            : throw new InvalidOperationException($"The permission grant does not authorize authority '{expectedAuthority}'.");
    }

    /// <summary>Returns the grant only for the exact versioned policy descriptor.</summary>
    public FunctionPermissionGrant DemandPolicy(string policyDescriptorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyDescriptorId);
        var grant = DemandApproved();
        return string.Equals(grant.Key.PolicyDescriptorId, policyDescriptorId, StringComparison.Ordinal)
            ? grant : throw new InvalidOperationException("The grant was issued by a different policy.");
    }

}

/// <summary>
/// Narrow context exposed to AIFunction bodies during function execution.
/// </summary>
/// <remarks>
/// This context intentionally does not expose AgentContext, HookContext,
/// UpdateState, UpdateMiddlewareState, or raw mutable Session/Thread objects.
/// Function bodies may use runtime services, but live state mutation belongs to
/// scheduler-owned middleware phases.
/// </remarks>
public sealed partial class FunctionExecutionContext : IConfigContext
{
    public ConfigBinding? ComponentConfig { get; private init; }

    private readonly AgentLoopState _stateSnapshot;
    private readonly AgentChatClientHandle? _effectiveChatClient;
    private readonly AgentMetadata? _parentAgentMetadata;
    private readonly ISessionStore? _parentSessionStore;
    private readonly IAgentStore? _parentAgentStore;
    private readonly IContentStore? _contentStore;
    private readonly AgentConfig? _parentConfig;
    private readonly AgentClientSet? _clientSet;
    private readonly Providers.ProviderComposition? _providerComposition;
    private readonly ToolHarnessExecutionScope? _toolHarnessExecutionScope;
    private readonly IReadOnlyDictionary<Type, object> _agentResources;
    private readonly FunctionOperationCommitGate? _operationCommitGate;
    private readonly ContentRetrievalBudget _contentRetrievalBudget;
    private readonly FunctionContentOutputs _outputs;
    private readonly string? _threadForkedFrom;
    private readonly AgentEventComposition? _eventComposition;
    private readonly ExecutionSaidOutput? _saidOutput;
    private readonly ActiveRuntimeInput? _activeInput;
    private readonly AIFunction _function;
    // What the call was admitted with. An operation that outlives the call has none.
    private readonly HookContext? _admission;
    private readonly PermissionDecider? _decider;

    /// <summary>
    /// Creates the child context of one invocation. Construction is coordinator-only: this factory is the single
    /// way a context comes into being, and it is internal, so tools cannot create contexts. Every invocation gets
    /// its own context with its own invocation identity (and parent link), its own permission grant, its own
    /// <see cref="ResultMetadata"/> and its own <see cref="Outputs"/>; nothing is shared with a sibling or parent call.
    /// </summary>
    /// <param name="hookContext">The admission context of the invocation.</param>
    /// <param name="request">The frozen request the body runs with.</param>
    /// <param name="identity">
    /// The invocation identity assigned by the coordinator. When omitted, the identity published on
    /// <paramref name="hookContext"/> by the coordinator is used.
    /// </param>
    internal static FunctionExecutionContext CreateChild(
        HookContext hookContext,
        FunctionRequest request,
        InvocationIdentity? identity = null,
        IToolInvocationScope? invocations = null)
    {
        ArgumentNullException.ThrowIfNull(hookContext);
        ArgumentNullException.ThrowIfNull(request);
        identity ??= (hookContext as BeforeFunctionContext)?.Group.Current.Identity
            ?? new InvocationIdentity(
                Guid.NewGuid().ToString("N"),
                hookContext.ThreadExecutionId ?? string.Empty,
                null,
                request.CallId,
                Guid.NewGuid().ToString("N"),
                0);
        return new FunctionExecutionContext(hookContext, request, identity, invocations);
    }

    private FunctionExecutionContext(
        HookContext hookContext,
        FunctionRequest request,
        InvocationIdentity identity,
        IToolInvocationScope? invocations)
    {
        InvocationIdentity = identity;
        Invocations = invocations ?? ClosedInvocationScope.Instance;

        InvocationSnapshot = new FunctionInvocationSnapshot
        {
            AgentName = hookContext.AgentName,
            AgentId = hookContext.AgentId,
            SessionId = hookContext.SessionId,
            ThreadId = hookContext.ThreadId,
            TraceId = hookContext.TraceId,
            ThreadExecutionId = hookContext.ThreadExecutionId,
            CallId = request.CallId,
            FunctionName = request.FunctionName,
            Invocation = request.Invocation
        };
        _stateSnapshot = request.State;
        _function = request.Function;
        _admission = hookContext;
        _decider = (hookContext as BeforeFunctionContext)?.Decider;
        RunConfig = request.RunConfig;
        var owner = request.Function.AdditionalProperties?.TryGetValue(HPDCapabilityMetadata.AdditionalPropertiesKey, out var descriptor) == true &&
            descriptor is HPDCapabilityMetadata { OwnerHarnessIdentity: { Length: > 0 } harness } ? harness : null;
        ComponentConfig = request.RunConfig.HarnessConfiguration?.ForOwner(owner);
        SubAgentRunConfigs = request.SubAgentRunConfigs;
        InvocationMode = request.InvocationMode;
        Permission = new FunctionExecutionPermission(request.PermissionRequired, request.PermissionGrant);
        ResultMetadata = request.ResultMetadata;
        EventCoordinator = request.EventCoordinator;
        ThreadEvents = hookContext.Base.ThreadEvents;
        StructEvents = request.StructEvents;
        Services = hookContext.Services;
        RuntimeCapabilities = hookContext.RuntimeCapabilities;
        _contentStore = hookContext.ContentStore;
        _effectiveChatClient = hookContext.Base.EffectiveChatClient;
        _parentAgentMetadata = hookContext.GetParentAgentMetadata();
        _parentSessionStore = hookContext.Session?.Store;
        _parentAgentStore = hookContext.GetParentAgentStore();
        _parentConfig = hookContext.AgentConfig;
        _eventComposition = hookContext.EventComposition;
        _clientSet = hookContext.Base.ClientSet;
        _providerComposition = hookContext.Base.ChatClientResolver?.Composition
            ?? hookContext.Services?.GetService(typeof(Providers.ProviderComposition))
                as Providers.ProviderComposition;
        _toolHarnessExecutionScope = hookContext.Base.ToolHarnessExecutionScope;
        _agentResources = hookContext.Base.AgentResources;
        _operationCommitGate = request.OperationCommitGate;
        _contentRetrievalBudget = request.ExecutionContext?.ContentRetrievalBudget ?? new();
        _outputs = new FunctionContentOutputs(hookContext.ContentStore, hookContext.SessionId, hookContext.ThreadId, request.CallId, request.FunctionName);
        _threadForkedFrom = hookContext.Thread?.ForkedFrom;
        _saidOutput = hookContext.Base.SaidOutput;
        _activeInput = hookContext.Base.ActiveInput;
        Channel = hookContext.Channel;
        Labels = AgentEventRoutes.ScopeOf(hookContext.Base.EventCoordinator, hookContext.ThreadExecutionId)?.Labels;
    }

    private FunctionExecutionContext(FunctionExecutionContext source, string operationId)
    {
        InvocationIdentity = source.InvocationIdentity;
        // An operation projection outlives the call, so it never carries the call's invocation handle. A call with a live
        // handle gets the operation-owned one instead: it ends with the operation, not with the call or the turn.
        Invocations = source.BodyInvocations?.ForOperation(operationId) ?? (IToolInvocationScope)ClosedInvocationScope.Instance;
        InvocationSnapshot = source.InvocationSnapshot;
        InvocationMode = source.InvocationMode;
        Permission = source.Permission;
        _stateSnapshot = source._stateSnapshot;
        _function = source._function;
        _decider = source._decider;
        RunConfig = source.RunConfig;
        ComponentConfig = source.ComponentConfig;
        SubAgentRunConfigs = source.SubAgentRunConfigs;
        ResultMetadata = new ToolResultMetadata();
        EventCoordinator = source.EventCoordinator;
        ThreadEvents = source.ThreadEvents;
        StructEvents = source.StructEvents;
        Services = source._toolHarnessExecutionScope?.Services;
        RuntimeCapabilities = source.RuntimeCapabilities;
        _contentStore = null;
        _parentAgentMetadata = null;
        _parentSessionStore = null;
        _parentAgentStore = null;
        _parentConfig = source._parentConfig;
        _clientSet = source._clientSet;
        _providerComposition = source._providerComposition;
        _effectiveChatClient = source._effectiveChatClient;
        _toolHarnessExecutionScope = null;
        _agentResources = source._agentResources;
        _operationCommitGate = source._operationCommitGate;
        _contentRetrievalBudget = source._contentRetrievalBudget;
        _outputs = source._outputs;
        _threadForkedFrom = source._threadForkedFrom;
        _eventComposition = source._eventComposition;
        _saidOutput = source._saidOutput;
        Channel = source.Channel;
        Labels = source.Labels;
    }

    /// <summary>Gets the captured targeted configuration for direct subagents invoked during this input.</summary>
    public IReadOnlyList<SubAgentRunConfig>? SubAgentRunConfigs { get; }

    /// <summary>Creates an operation-owned context projection and acquires its client lifetime lease.</summary>
    /// <param name="operationId">The id the operation will be registered under.</param>
    /// <param name="executionOwner">Receives the lease that must be owned by the operation; disposing it also ends the projection's invocation handle.</param>
    internal FunctionExecutionContext CreateOperationProjection(string operationId, out IAsyncDisposable? executionOwner)
    {
        var lease = AcquireOperationExecutionOwner();
        var projection = new FunctionExecutionContext(this, operationId);
        executionOwner = projection.BodyInvocations is { } handle ? new OperationHandleOwner(handle, lease) : lease;
        return projection;
    }

    /// <summary>Ends the operation's invocation handle when the operation releases its execution owner (its terminal transition).</summary>
    private sealed class OperationHandleOwner(BodyInvocationScope handle, IAsyncDisposable? inner) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            handle.EndOperation();
            if (inner is not null)
                await inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private IAsyncDisposable? AcquireOperationExecutionOwner()
    {
        var clientSetLease = _clientSet?.AcquireBorrowedLease();
        AgentChatClientLease? chatLease = null;
        try
        {
            chatLease = _effectiveChatClient?.AcquireLease();
            return (clientSetLease, chatLease) switch
            {
                (null, null) => null,
                (not null, null) => clientSetLease,
                (null, not null) => chatLease,
                _ => new CompositeExecutionOwner(clientSetLease!, chatLease!)
            };
        }
        catch
        {
            if (clientSetLease is not null)
                clientSetLease.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    public FunctionInvocationSnapshot InvocationSnapshot { get; }

    public string AgentName => InvocationSnapshot.AgentName;

    /// <summary>Stable id of the agent running this function, when the context has one.</summary>
    public string? AgentId => InvocationSnapshot.AgentId;

    public string? SessionId => InvocationSnapshot.SessionId;

    public string? ThreadId => InvocationSnapshot.ThreadId;

    public string? TraceId => InvocationSnapshot.TraceId;

    public string? ThreadExecutionId => InvocationSnapshot.ThreadExecutionId;

    public string CallId => InvocationSnapshot.CallId;

    /// <summary>
    /// Whether the user sent a message to this turn that the model has not read yet: it reads it after the calls it is
    /// waiting for. A function that runs long, or does several things that cannot be undone, looks at this between them and
    /// ends early with what it has done. Notifications do not count. Always false in a background operation, which does not
    /// hold the turn up.
    /// </summary>
    public bool UserInputWaiting => _activeInput?.UserInputWaiting == true;

    public string FunctionName => InvocationSnapshot.FunctionName;

    public ToolInvocationInfo? Invocation => InvocationSnapshot.Invocation;

    /// <summary>
    /// Gets the identity of this invocation: its runtime invocation id, the group it was released in and its
    /// parent invocation, when it was spawned by one. Distinct for every invocation.
    /// </summary>
    public InvocationIdentity InvocationIdentity { get; }

    /// <summary>
    /// Gets the handle a function body uses to submit nested groups. Submissions go through the same coordinator,
    /// invocation lane and body budget as this call's turn, are linked to this call as their parent invocation and
    /// resolve against the catalog captured for this call. Submitting after this call completes is rejected with
    /// <see cref="InvocationScopeClosedException"/>.
    /// </summary>
    public IToolInvocationScope Invocations { get; }

    /// <summary>
    /// The internal view of this call's live handle: the outer call's tool list as a name lookup, activation of
    /// collapsed capabilities, and nested groups with an explicit kind and plan links. Null when the call has no live
    /// handle (contexts built outside the coordinator, operation projections).
    /// </summary>
    internal BodyInvocationScope? BodyInvocations => Invocations as BodyInvocationScope;

    /// <summary>Gets the immutable action and invocation-mode facts resolved for this call.</summary>
    public ResolvedFunctionInvocation? InvocationMode { get; }

    /// <summary>Gets the defense-in-depth permission view for this invocation.</summary>
    public FunctionExecutionPermission Permission { get; }

    /// <summary>Gets the resolved execution mode, or synchronous for an uncontracted legacy call.</summary>
    public AgentInvocationMode ResolvedInvocationMode => InvocationMode?.Mode ?? AgentInvocationMode.Synchronous;

    /// <summary>Gets the resolved action discriminator, when this is a compound function.</summary>
    public string? ResolvedAction => InvocationMode?.Action;

    public ToolResultMetadata ResultMetadata { get; }

    public AgentRunConfig RunConfig { get; }


    public int? ToolCallIndex => InvocationSnapshot.ToolCallIndex;

    public IEventCoordinator? EventCoordinator { get; }
    public IAgentEventPublisher? ThreadEvents { get; }

    public IEventFlowRegistry? EventFlows => EventCoordinator?.EventFlows;

    public IStructEventHub? StructEvents { get; }

    public IServiceProvider? Services { get; }

    public IRuntimeCapabilityRegistry RuntimeCapabilities { get; }

    public IContentStore? ContentStore => _contentStore;

    internal AgentClientSet? ClientSet => _clientSet;

    /// <summary>
    /// Describes the model a client family uses in this run (<see cref="AgentClientSet.GetModelAsync"/>): limits,
    /// capabilities, pricing, and lifecycle, each with its source. Null when the run has no client set, the family
    /// has no client, or no model is known.
    /// </summary>
    /// <param name="family">The family whose model is described.</param>
    /// <param name="modelName">The model, when it differs from the family's resolved model.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public ValueTask<HPD.Agent.Providers.ModelDescriptor?> GetModelAsync(
        HPD.Agent.Providers.ProviderClientFamily family,
        string? modelName = null,
        CancellationToken cancellationToken = default) =>
        ClientSet is { } clients
            ? clients.GetModelAsync(family, modelName, cancellationToken)
            : ValueTask.FromResult<HPD.Agent.Providers.ModelDescriptor?>(null);
    internal AgentConfig? ParentConfig => _parentConfig;

    /// <summary>
    /// Gets the security controls in force for this call: the calling agent's <see cref="AgentConfig.Security"/> layered with the run's
    /// <see cref="AgentRunConfig.Security"/> and its resets. Read this, not <see cref="RunConfig"/>, to learn what the call may do.
    /// </summary>
    public AgentSecuritySettings EffectiveSecurity => RunSections.Security.Resolve(_parentConfig?.Security, RunConfig);

    internal Providers.ProviderComposition? ProviderComposition => _providerComposition;
    internal ToolHarnessExecutionScope? ToolHarnessExecutionScope => _toolHarnessExecutionScope;

    /// <summary>
    /// Gets an agent-owned resource registered for the built agent, or null when absent.
    /// </summary>
    /// <remarks>
    /// Resources are shared across executions of the agent and are disposed with it.
    /// The caller must not dispose the returned resource.
    /// </remarks>
    public T? GetAgentResource<T>() where T : class =>
        _agentResources.TryGetValue(typeof(T), out var resource) ? (T)resource : null;
    internal ContentRetrievalBudget ContentRetrievalBudget => _contentRetrievalBudget;

    /// <summary>
    /// The channel the run answers: its key, scope, sender and capabilities. Null when no channel started the run.
    /// A child agent run during a channel turn sees its parent's channel.
    /// </summary>
    public Channels.IChannelContext? Channel { get; }

    /// <summary>
    /// The labels of the run that called this function (<see cref="AgentRunOptions.Labels"/>), which a child agent
    /// inherits from its parent's run. Null when the run has none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Labels { get; }

    /// <summary>
    /// Adds <paramref name="text"/> as an assistant message to the execution that called this function, without a
    /// model call. It is committed before the model reply that follows the call. Returns when staged.
    /// </summary>
    /// <exception cref="InvalidOperationException">The execution has ended, or the function runs outside one.</exception>
    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (_saidOutput ?? ExecutionSaidOutput.CreateClosed()).Stage(text);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Gets a service of the environment the agent was given, such as a database, started when it was not. Every agent given it gets the same
    /// object. An agent is given what its harness needs (<see cref="UsesEnvironmentAttribute"/>), and what its definition names.
    /// </summary>
    /// <typeparam name="T">What the service's definition starts (<see cref="HPD.Environment.Contracts.ServiceDefinition{T}"/>), or a type it has.</typeparam>
    /// <param name="name">Its name; null when the agent was given only one of this type.</param>
    /// <param name="cancellationToken">A token that stops the start.</param>
    /// <exception cref="HPD.Environment.Contracts.AgentEnvironmentException">The agent was given no such service, or several and none was named.</exception>
    public async ValueTask<T> OpenServiceAsync<T>(string? name = null, CancellationToken cancellationToken = default) where T : class
    {
        var given = RuntimeCapabilities.TryGet<HPD.Environment.Contracts.IAgentEnvironmentAccess>(out var access) ? access.Services : [];
        var found = given.Where(service => service.Type.IsAssignableTo(typeof(T)) && (name is null || service.Name == name)).ToArray();
        return found.Length == 1
            ? (T)await found[0].OpenAsync(cancellationToken).ConfigureAwait(false)
            : throw new HPD.Environment.Contracts.AgentEnvironmentException(HPD.Environment.Contracts.EnvironmentErrorCodes.PartMissing,
                found.Length > 1
                    ? $"The agent was given several services of type '{typeof(T).Name}'. Name one of them: {string.Join(", ", found.Select(static service => service.Name))}."
                    : $"The agent was given no service of type '{typeof(T).Name}'{(name is null ? "" : $" named '{name}'")}. Its definition gives it one with UseEnvironment(e => e.Services(...)).");
    }

    /// <summary>Gets the capture surface owned by this function invocation.</summary>
    public FunctionContentOutputs Outputs => _outputs;

    /// <summary>Tests content ownership against the active thread and its direct immutable fork source.</summary>
    internal bool CanAccessContentOwnedBy(string ownerThreadId) =>
        string.Equals(ownerThreadId, ThreadId, StringComparison.Ordinal) ||
        string.Equals(ownerThreadId, _threadForkedFrom, StringComparison.Ordinal);

    /// <summary>Gets the unified operation registry owned by the active runtime.</summary>
    internal AgentOperationRegistry? OperationRegistry =>
        RuntimeCapabilities.TryGet<AgentOperationRegistry>(out var registry) ? registry : null;

    /// <summary>Gets whether this invocation can register unified operations.</summary>
    public bool CanStartOperations => OperationRegistry is not null &&
        !string.IsNullOrWhiteSpace(SessionId) && !string.IsNullOrWhiteSpace(ThreadId);

    /// <summary>Gets immutable snapshots of operations owned by the active agent runtime.</summary>
    public IReadOnlyList<AgentOperationSnapshot> ListOperations() =>
        OperationRegistry?.Snapshot() ?? [];

    /// <summary>Requests cancellation of an operation owned by the active agent runtime.</summary>
    /// <param name="operationId">The HPD-authoritative operation identifier.</param>
    /// <param name="cancellationToken">A token that cancels the control request.</param>
    public ValueTask CancelOperationAsync(
        string operationId,
        CancellationToken cancellationToken = default) =>
        (OperationRegistry ?? throw new InvalidOperationException(
            "Function execution does not have an active operation registry."))
        .RequestCancellationAsync(operationId, cancellationToken);

    /// <summary>Starts runtime-owned work as one unified local-tool operation.</summary>
    /// <param name="name">The stable operation name.</param>
    /// <param name="metadata">Bounded, non-secret operation metadata.</param>
    /// <param name="notification">The semantic notification policy.</param>
    /// <param name="work">The work body, which receives the operation ID and its lifetime token.</param>
    /// <param name="cancellationToken">A token linked to the operation lifetime.</param>
    /// <returns>The authoritative operation receipt.</returns>
    public ValueTask<AgentOperationReceipt> StartOperationAsync(
        string name,
        IReadOnlyDictionary<string, string>? metadata,
        AgentOperationNotificationPolicy notification,
        Func<string, CancellationToken, ValueTask<AgentOperationCompletion>> work,
        CancellationToken cancellationToken = default,
        string? operationId = null,
        AgentOperationSourceKind sourceKind = AgentOperationSourceKind.LocalTool)
    {
        var registry = OperationRegistry ?? throw new InvalidOperationException(
            "Function execution does not have an active operation registry.");
        if (string.IsNullOrWhiteSpace(SessionId) || string.IsNullOrWhiteSpace(ThreadId))
            throw new InvalidOperationException("Operations require a session and thread address.");
        async ValueTask<AgentOperationReceipt> StartAsync()
        {
            var clientExecutionOwner = AcquireOperationExecutionOwner();
            // The operation keeps them for the turn that reports it.
            using var limits = RunLimits.Enter(RunConfig);
            try
            {
                return await AgentLocalOperationScheduler.StartAsync(
                    registry,
                    sourceKind,
                    name,
                    AgentExecutionAddress.Of(AgentId, SessionId, ThreadId),
                    ThreadExecutionId,
                    InvocationSnapshot,
                    metadata,
                    notification,
                    WorkAsync,
                    _toolHarnessExecutionScope,
                    clientExecutionOwner,
                    cancellationToken,
                    operationId).ConfigureAwait(false);
            }
            catch
            {
                if (clientExecutionOwner is not null)
                    await clientExecutionOwner.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        // The work outlives the function that started it.
        async ValueTask<AgentOperationCompletion> WorkAsync(string id, CancellationToken token)
        {
            using var limits = RunLimits.Enter(RunConfig);
            // A subagent and a workflow run are runs of their own, wherever they work.
            using var use = sourceKind == AgentOperationSourceKind.LocalTool && RuntimeCapabilities.TryGet<EnvironmentUse>(out var run)
                ? run.For($"background work '{name}'")
                : null;
            return await work(id, token).ConfigureAwait(false);
        }
        return _operationCommitGate is null
            ? StartAsync()
            : _operationCommitGate.StartOperationAsync(StartAsync, cancellationToken);
    }

    private sealed class CompositeExecutionOwner(
        IAsyncDisposable clientSetLease,
        IAsyncDisposable chatLease) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await chatLease.DisposeAsync().ConfigureAwait(false);
            await clientSetLease.DisposeAsync().ConfigureAwait(false);
        }
    }



    public T Analyze<T>(Func<AgentLoopState, T> analyzer)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        return analyzer(_stateSnapshot);
    }

    public async ValueTask<AgentEvent> PublishAsync(
        AgentEvent evt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (EventCoordinator is null)
            throw new InvalidOperationException("Function execution context does not have an event coordinator.");

        var scoped = WithInvocationScope(evt);
        if (!string.IsNullOrWhiteSpace(scoped.SessionId) &&
            !string.IsNullOrWhiteSpace(scoped.ThreadId) &&
            ThreadEvents is not null)
        {
            return await ThreadEvents.PublishAsync(
                new ThreadKey(scoped.SessionId, scoped.ThreadId),
                scoped,
                cancellationToken).ConfigureAwait(false);
        }

        return await PublishLiveAsync(scoped, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AgentEvent> PublishLiveAsync(
        AgentEvent evt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (ThreadEvents is not null)
            return await ThreadEvents.PublishLiveAsync(WithInvocationScope(evt), cancellationToken).ConfigureAwait(false);
        if (EventCoordinator is null)
            throw new InvalidOperationException("Function execution context does not have an event coordinator.");
        var codec = _eventComposition?.Codec
            ?? throw new InvalidOperationException("Function execution context has no event composition authority.");
        var scoped = WithInvocationScope(evt);
        if (!codec.TryGetByType(scoped.GetType(), out _))
            throw new InvalidOperationException($"Agent event type '{scoped.GetType().FullName}' is not present in codec '{codec.Digest}'.");
        scoped = scoped with { ThreadSequenceNumber = 0 };
        scoped = AgentEventRoutes.Label(EventCoordinator, scoped);
        await EventCoordinator.EmitAsync(scoped, AgentEventRoutes.Create(EventCoordinator, scoped), cancellationToken).ConfigureAwait(false);
        return scoped;
    }

    public async ValueTask<bool> TryPublishAsync(
        AgentEvent evt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (EventCoordinator is null)
            return false;

        await PublishAsync(evt, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<TResponse> RequestAsync<TRequest, TResponse>(
        TRequest request,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        Func<TRequest, CancellationToken, ValueTask>? onPublished = null)
        where TRequest : AgentEvent, IAgentRequestEvent<TResponse>
        where TResponse : AgentEvent, IAgentResponseEvent
    {
        ArgumentNullException.ThrowIfNull(request);

        if (EventCoordinator is null)
            throw new InvalidOperationException("Function execution context does not have an event coordinator.");

        var tracedRequest = WithInvocationScope(request);
        tracedRequest = AgentEventRoutes.Label(EventCoordinator, tracedRequest);
        var route = AgentEventRoutes.Create(EventCoordinator, tracedRequest);
        var handle = EventCoordinator.RegisterRequest<TRequest, TResponse>(
            tracedRequest,
            route,
            new RequestOptions
            {
                Timeout = timeout,
                CancellationToken = cancellationToken
            });

        var durableRequestPublished = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(tracedRequest.SessionId) &&
                !string.IsNullOrWhiteSpace(tracedRequest.ThreadId) &&
                ThreadEvents is not null)
            {
                await ThreadEvents.CommitAndPublishAsync(
                    new ThreadKey(tracedRequest.SessionId, tracedRequest.ThreadId),
                    tracedRequest,
                    cancellationToken).ConfigureAwait(false);
                durableRequestPublished = true;
            }
            else
            {
                await EventCoordinator.EmitAsync(tracedRequest, route, cancellationToken).ConfigureAwait(false);
            }

            if (onPublished is not null)
                await onPublished(tracedRequest, cancellationToken).ConfigureAwait(false);
            return (TResponse)await handle.Response.ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (durableRequestPublished)
                await CommitRequestTerminalAsync(tracedRequest, AgentRequestTerminalKind.Expired, "The request deadline elapsed.").ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (durableRequestPublished)
                await CommitRequestTerminalAsync(tracedRequest, AgentRequestTerminalKind.Cancelled, "The owning function execution was cancelled.").ConfigureAwait(false);
            throw;
        }
        catch
        {
            handle.Cancel("Request publication or wait failed.");
            if (durableRequestPublished)
                await CommitRequestTerminalAsync(tracedRequest, AgentRequestTerminalKind.Cancelled, "Request publication or wait failed.").ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask CommitRequestTerminalAsync(
        AgentEvent requestEvent,
        AgentRequestTerminalKind terminalKind,
        string reason)
    {
        if (ThreadEvents is null ||
            string.IsNullOrWhiteSpace(requestEvent.SessionId) ||
            string.IsNullOrWhiteSpace(requestEvent.ThreadId) ||
            requestEvent is not IAgentRequestEvent request)
        {
            return;
        }

        await ThreadEvents.CommitAndPublishAsync(
            new ThreadKey(requestEvent.SessionId, requestEvent.ThreadId),
            new AgentRequestTerminatedEvent(
                request.RequestId,
                request.SourceName,
                terminalKind,
                reason,
                DateTimeOffset.UtcNow)
            {
                ThreadExecutionId = requestEvent.ThreadExecutionId,
                TraceId = requestEvent.TraceId
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The runtime running this invocation's agent, or null when the agent runs outside one. Packages that provide
    /// tools use it to reach their runtime feature.
    /// </summary>
    public AgentRuntime? GetAgentRuntime() =>
        (Services?.GetService(typeof(IAgentRuntimeResolver)) as AgentRuntimeCatalog.CatalogResolver)?.Catalog.Runtime;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public IEventCoordinator? GetParentEventCoordinator()
        => EventCoordinator;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public IChatClient? GetParentChatClient()
        => _effectiveChatClient?.Client;

    internal AgentChatClientHandle? GetEffectiveChatClientHandle()
        => _effectiveChatClient;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public AgentMetadata? GetParentAgentMetadata()
        => _parentAgentMetadata ?? Agent.RootAgent?.AgentMetadata;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public ISessionStore? GetParentSessionStore()
        => _parentSessionStore;

    [EditorBrowsable(EditorBrowsableState.Never)]
    public IAgentStore? GetParentAgentStore()
        => _parentAgentStore;

    /// <summary>The parent's maximum subagent depth, read without snapshotting runtime-only configuration.</summary>
    internal int? ParentMaxSubAgentDepth => _parentConfig?.MaxSubAgentDepth;

    private TEvent WithInvocationScope<TEvent>(TEvent evt)
        where TEvent : AgentEvent
    {
        if ((TraceId is null || evt.TraceId is not null) &&
            (ThreadExecutionId is null || evt.ThreadExecutionId is not null) &&
            (SessionId is null || evt.SessionId is not null) &&
            (ThreadId is null || evt.ThreadId is not null))
        {
            return evt;
        }

        return (TEvent)(evt with
        {
            TraceId = evt.TraceId ?? TraceId,
            ThreadExecutionId = evt.ThreadExecutionId ?? ThreadExecutionId,
            SessionId = evt.SessionId ?? SessionId,
            ThreadId = evt.ThreadId ?? ThreadId
        });
    }
}
