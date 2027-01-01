using HPD.Agent.Middleware;

namespace HPD.Agent;

/// <summary>Identifies the component responsible for disposing an activated middleware instance.</summary>
public enum ToolHarnessMiddlewareOwnership
{
    /// <summary>The accepted input execution owns and disposes the instance.</summary>
    Execution,
    /// <summary>The accepted input's child service scope owns and disposes the instance.</summary>
    Services
}

/// <summary>Declares that a ToolHarness middleware type must resolve from the input child scope.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ToolHarnessMiddlewareLifetimeAttribute(ToolHarnessMiddlewareOwnership ownership) : Attribute
{
    /// <summary>Gets the explicitly selected ownership.</summary>
    public ToolHarnessMiddlewareOwnership Ownership { get; } = ownership;
}

/// <summary>Declares an Agent-owned resource. A declaration on a harness registers the
/// concrete type directly. A declaration on an interface supplies the implementation
/// for that interface when used by a harness middleware constructor.</summary>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ToolHarnessAgentResourceAttribute(Type implementationType) : Attribute
{
    /// <summary>Gets the concrete async resource type created once per built Agent.</summary>
    public Type ImplementationType { get; } = implementationType ?? throw new ArgumentNullException(nameof(implementationType));
}

/// <summary>Creates one resource owned by the built Agent rather than application DI.</summary>
public sealed record ToolHarnessAgentResourceDescriptor
{
    /// <summary>Gets the exact service contract exposed during middleware activation.</summary>
    public required Type ResourceType { get; init; }
    /// <summary>Gets the concrete implementation type used to detect conflicting declarations.</summary>
    public required Type ImplementationType { get; init; }
    /// <summary>Gets the concrete resource factory emitted by source generation.</summary>
    public required Func<object> Factory { get; init; }
}

/// <summary>Describes one activated middleware and its explicit disposal owner.</summary>
public sealed record ToolHarnessMiddlewareActivation
{
    private ToolHarnessMiddlewareActivation(
        IToolHarnessMiddleware middleware,
        ToolHarnessMiddlewareOwnership ownership)
    {
        Middleware = middleware;
        Ownership = ownership;
    }

    /// <summary>Gets the exact activated middleware instance.</summary>
    public IToolHarnessMiddleware Middleware { get; }

    /// <summary>Gets the component that must dispose the activated instance.</summary>
    public ToolHarnessMiddlewareOwnership Ownership { get; }

    /// <summary>Creates an execution-owned activation.</summary>
    public static ToolHarnessMiddlewareActivation ExecutionOwned(IToolHarnessMiddleware middleware) =>
        new(middleware ?? throw new ArgumentNullException(nameof(middleware)), ToolHarnessMiddlewareOwnership.Execution);

    /// <summary>Marks middleware resolved through the activation context's input child scope as services-owned.</summary>
    public static ToolHarnessMiddlewareActivation ServicesOwned(IToolHarnessMiddleware middleware) =>
        new(middleware ?? throw new ArgumentNullException(nameof(middleware)), ToolHarnessMiddlewareOwnership.Services);
}

/// <summary>Creates one middleware activation for an accepted input execution.</summary>
public delegate ToolHarnessMiddlewareActivation ToolHarnessMiddlewareFactory(ToolHarnessActivationContext context);

/// <summary>Generated immutable declaration for one ordered ToolHarness middleware position.</summary>
public sealed record ToolHarnessMiddlewareDescriptor
{
    /// <summary>Gets the generated configuration definition, when the middleware takes <see cref="IConfig{T}"/>.</summary>
    public ConfigDefinition? Config { get; init; }
    /// <summary>Gets which component owns deterministic middleware disposal.</summary>
    public ToolHarnessMiddlewareOwnership Ownership { get; init; } = ToolHarnessMiddlewareOwnership.Execution;
    /// <summary>Gets whether activation requires the canonical workspace identity.</summary>
    public bool RequiresCanonicalWorkspaceIdentity { get; init; }
    /// <summary>Gets the exact declared middleware type.</summary>
    public required Type MiddlewareType { get; init; }

    /// <summary>Gets the reflection-free per-execution activation factory.</summary>
    public required ToolHarnessMiddlewareFactory Factory { get; init; }

}

/// <summary>Runtime-only facts available while activating one ToolHarness pipeline.</summary>
public sealed class ToolHarnessActivationContext : IConfigContext
{
    public ConfigBinding? ComponentConfig => RunConfig.HarnessConfiguration?.ForOwner(HarnessIdentity);

    /// <summary>Creates the configuration handle for a middleware this harness declares. Used by generated code.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public IConfig<T> CreateMiddlewareConfig<T>(ConfigDefinition definition) where T : class
    {
        ArgumentNullException.ThrowIfNull(definition);
        var execution = RunConfig.HarnessConfiguration
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses", "No execution configuration binding is available.");
        var defaults = execution.AgentValues.TryGetValue(HarnessIdentity, out var value) && value is ComposedHarnessConfig composed &&
                       composed.MiddlewareConfigs.TryGetValue(definition.Identity, out var config)
            ? config
            : throw ConfigContract.Error("MiddlewareNotDeclared", "harnesses",
                $"Harness '{HarnessIdentity}' has no configuration for middleware '{definition.Identity}'.");
        return (IConfig<T>)definition.Contract.CreateHarnessMiddlewareHandle(execution.AgentToken, HarnessIdentity, definition.Identity, defaults);
    }

    /// <summary>Creates the handle of the harness's own configuration for a middleware it declares. Used by generated code.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public IConfig<T> CreateHarnessConfig<T>() where T : class
    {
        var execution = RunConfig.HarnessConfiguration
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses", "No execution configuration binding is available.");
        execution.AgentValues.TryGetValue(HarnessIdentity, out var value);
        var defaults = (value is ComposedHarnessConfig composed ? composed.OwnerConfig : value) as T
            ?? throw ConfigContract.Error("HarnessConfigurationUnbound", "harnesses",
                $"Harness '{HarnessIdentity}' has no configuration of type '{typeof(T)}'.");
        return new ConfigHandle<T>(execution.AgentToken, HarnessIdentity, defaults);
    }

    private readonly IReadOnlyDictionary<Type, object> _agentResources;
    private readonly Type? _middlewareType;
    private readonly string? _activationHook;
    private readonly HashSet<object> _resolvedServices = new(ReferenceEqualityComparer.Instance);

    internal ToolHarnessActivationContext(
        string harnessIdentity,
        string inputExecutionId,
        IServiceProvider? services,
        AgentRunConfig runConfig,
        IReadOnlyDictionary<Type, object>? agentResources = null,
        string? sessionId = null,
        string? threadId = null,
        string? canonicalWorkspaceIdentity = null,
        Type? middlewareType = null,
        string? activationHook = null,
        AgentClientSet? clientSet = null)
    {
        ClientSet = clientSet;
        HarnessIdentity = harnessIdentity;
        InputExecutionId = inputExecutionId;
        Services = services;
        RunConfig = runConfig;
        SessionId = sessionId;
        ThreadId = threadId;
        CanonicalWorkspaceIdentity = canonicalWorkspaceIdentity;
        _middlewareType = middlewareType;
        _activationHook = activationHook;
        _agentResources = agentResources ?? new Dictionary<Type, object>();
    }

    internal AgentClientSet? ClientSet { get; }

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

    /// <summary>Gets the stable generated harness identity.</summary>
    public string HarnessIdentity { get; }
    /// <summary>Gets the unique accepted-input execution identity.</summary>
    public string InputExecutionId { get; }
    /// <summary>Gets the input child-scope provider, or null when DI is unavailable.</summary>
    public IServiceProvider? Services { get; }
    /// <summary>Gets the captured run configuration.</summary>
    public AgentRunConfig RunConfig { get; }
    /// <summary>Gets the session identity, when available.</summary>
    public string? SessionId { get; }
    /// <summary>Gets the thread identity, when available.</summary>
    public string? ThreadId { get; }
    internal string? CanonicalWorkspaceIdentity { get; }

    /// <summary>Gets an optional child-scope service.</summary>
    public T? GetService<T>()
    {
        if (Services?.GetService(typeof(T)) is not T value)
            return default;
        lock (_resolvedServices) _resolvedServices.Add(value);
        return value;
    }

    /// <summary>Gets a required child-scope service and fails closed when no scope exists.</summary>
    public T GetRequiredService<T>() where T : notnull => GetService<T>() ??
        throw Failure($"required child-scope service '{typeof(T).FullName}' is unavailable");

    /// <summary>Resolves exact middleware from the input child scope and marks that scope as its disposal owner.</summary>
    /// <typeparam name="TMiddleware">The exact generated middleware type.</typeparam>
    /// <returns>An activation whose instance and disposal are both owned by the input child scope.</returns>
    public ToolHarnessMiddlewareActivation GetRequiredServicesOwned<TMiddleware>()
        where TMiddleware : class, IToolHarnessMiddleware =>
        ToolHarnessMiddlewareActivation.ServicesOwned(GetRequiredService<TMiddleware>());

    internal bool WasResolvedFromServices(object instance)
    {
        lock (_resolvedServices) return _resolvedServices.Contains(instance);
    }

    /// <summary>Gets a required resource owned by the built Agent.</summary>
    public T GetRequiredAgentResource<T>() where T : notnull =>
        _agentResources.TryGetValue(typeof(T), out var value) && value is T typed
            ? typed
            : throw Failure($"required Agent resource '{typeof(T).FullName}' is unavailable");

    /// <summary>Gets the canonical workspace identity required by workspace-owned middleware.</summary>
    public string GetCanonicalWorkspaceIdentity() =>
        !string.IsNullOrWhiteSpace(CanonicalWorkspaceIdentity)
            ? CanonicalWorkspaceIdentity
            : throw Failure("canonical workspace identity is unavailable");

    internal ToolHarnessActivationContext ForMiddleware(Type middlewareType, string activationHook) => new(
        HarnessIdentity, InputExecutionId, Services, RunConfig, _agentResources,
        SessionId, ThreadId, CanonicalWorkspaceIdentity,
        middlewareType ?? throw new ArgumentNullException(nameof(middlewareType)),
        string.IsNullOrWhiteSpace(activationHook) ? throw new ArgumentException("Activation hook is required.", nameof(activationHook)) : activationHook);

    private InvalidOperationException Failure(string message) => new(
        $"ToolHarness '{HarnessIdentity}' middleware '{_middlewareType?.FullName ?? "<unbound>"}' " +
        $"activation hook '{_activationHook ?? "<unbound>"}' for input '{InputExecutionId}' failed: {message}.");
}

/// <summary>Reason supplied to deterministic ToolHarness middleware deactivation.</summary>
public enum ToolHarnessDeactivationReason
{
    /// <summary>The accepted execution completed successfully.</summary>
    Completed,
    /// <summary>The accepted execution failed.</summary>
    Failed,
    /// <summary>The accepted execution was cancelled.</summary>
    Cancelled,
    /// <summary>The owning Agent is shutting down.</summary>
    Shutdown
}

/// <summary>Runtime-only facts supplied during deterministic middleware deactivation.</summary>
public sealed record ToolHarnessDeactivationContext(
    /// <summary>Gets the stable generated ToolHarness identity.</summary>
    string HarnessIdentity,
    /// <summary>Gets the accepted input execution identity.</summary>
    string InputExecutionId,
    /// <summary>Gets the reason teardown began.</summary>
    ToolHarnessDeactivationReason Reason);

/// <summary>Explains why a ToolHarness became visible.</summary>
public enum ToolHarnessExpansionReason
{
    /// <summary>The model invoked the ToolHarness container.</summary>
    ContainerCall,
    /// <summary>A hidden member call recovered by expanding its owner.</summary>
    HiddenFunctionRecovery,
    /// <summary>A qualified member call recovered by expanding its owner.</summary>
    QualifiedFunctionRecovery,
    /// <summary>Durable expansion state was restored into this accepted-input execution.</summary>
    RestoredExpansion
}

/// <summary>Runtime-only facts supplied after a ToolHarness expansion commits.</summary>
public sealed record ToolHarnessExpansionContext(
    /// <summary>Gets the stable generated ToolHarness identity.</summary>
    string HarnessIdentity,
    /// <summary>Gets the accepted input execution identity.</summary>
    string InputExecutionId,
    /// <summary>Gets the reason the ToolHarness became visible.</summary>
    ToolHarnessExpansionReason Reason,
    /// <summary>Gets the activating or recovering call identity when available.</summary>
    string? ExpansionCallId,
    /// <summary>Gets the member functions revealed by this expansion.</summary>
    IReadOnlyList<string> RevealedFunctions);
