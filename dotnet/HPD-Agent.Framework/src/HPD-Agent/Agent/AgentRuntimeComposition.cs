using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;

namespace HPD.Agent;

/// <summary>
/// What a runtime can run agents with: its providers, tool harnesses, middleware, events, and inputs. Captured once,
/// when <see cref="AgentRuntimeBuilder.BuildAsync"/> builds the runtime, from what the runtime was built with.
/// </summary>
/// <remarks>
/// Reading the composition builds no agent and reads no storage. Every definition the runtime registers or saves is
/// checked against it (<see cref="AgentCompositionErrorCodes"/>).
/// </remarks>
public sealed class AgentRuntimeComposition
{
    private readonly Dictionary<string, ProviderDescriptor> _providersByKey;

    internal AgentRuntimeComposition(
        IReadOnlyList<ProviderDescriptor> providers,
        AgentComponentCatalog components,
        AgentEventCatalog events,
        AgentInputCatalog inputs,
        IReadOnlyDictionary<string, HPD.Environment.Contracts.EnvironmentFeatures>? environments = null)
    {
        _environments = environments ?? new Dictionary<string, HPD.Environment.Contracts.EnvironmentFeatures>();
        Providers = providers;
        Components = components;
        ToolHarnesses = components.Harnesses.Values
            .OrderBy(static factory => factory.ActivationIdentity, StringComparer.Ordinal)
            .Select(factory => ToolHarnessDescriptor.From(components.Harnesses.Original(factory.ActivationIdentity)))
            .ToArray();
        Middleware = components.Middlewares.Values
            .OrderBy(static factory => factory.Name, StringComparer.Ordinal)
            .Select(factory => MiddlewareDescriptor.From(factory, components.States.Values))
            .ToArray();
        Events = events;
        Inputs = inputs;
        _providersByKey = new Dictionary<string, ProviderDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            _providersByKey.TryAdd(provider.Key, provider);
            foreach (var alias in provider.Aliases)
                _providersByKey.TryAdd(alias, provider);
        }
    }

    /// <summary>The providers agents can name in <c>clients.{family}.provider.key</c>, by key.</summary>
    public IReadOnlyList<ProviderDescriptor> Providers { get; }

    /// <summary>The tool harnesses agents can reference in <c>toolHarnesses[].name</c>, by activation identity.</summary>
    public IReadOnlyList<ToolHarnessDescriptor> ToolHarnesses { get; }

    /// <summary>The middleware agents can declare in <c>middlewares[].name</c>, by identity.</summary>
    public IReadOnlyList<MiddlewareDescriptor> Middleware { get; }

    /// <summary>
    /// What each of the runtime's environments offers, by the name agents use in <c>environment.name</c>: what it was declared with, and once
    /// the runtime runs also what was created since.
    /// </summary>
    public IReadOnlyDictionary<string, HPD.Environment.Contracts.EnvironmentFeatures> Environments => _running?.Offered() ?? _environments;

    /// <summary>What one of them was declared with; what it offers now when the composition does not have it.</summary>
    internal HPD.Environment.Contracts.EnvironmentFeatures DeclaredBy(string environment) =>
        _running?.TryGet(environment, out var running) == true ? running.Declared : _environments[environment];

    private readonly IReadOnlyDictionary<string, HPD.Environment.Contracts.EnvironmentFeatures> _environments;
    private RuntimeEnvironments? _running;

    /// <summary>Follows the environments of the runtime that was built from it.</summary>
    internal void Follow(RuntimeEnvironments environments) => _running = environments;

    /// <summary>The events the runtime's agents emit and its session store keeps.</summary>
    public AgentEventCatalog Events { get; }

    /// <summary>The inputs the runtime's agents accept.</summary>
    public AgentInputCatalog Inputs { get; }

    /// <summary>The generated registrations behind the harness and middleware descriptors, which agents are built from.</summary>
    internal AgentComponentCatalog Components { get; }

    /// <summary>Finds a provider by its key or one of its aliases, ignoring case.</summary>
    internal bool TryGetProvider(string keyOrAlias, out ProviderDescriptor provider) =>
        _providersByKey.TryGetValue(keyOrAlias, out provider!);
}

/// <summary>One tool harness of a runtime's composition.</summary>
/// <param name="Identity">The exact activation identity a definition names it by (<c>Assembly:Namespace:Name</c>).</param>
/// <param name="Name">The harness name (its class name).</param>
/// <param name="Description">The harness description, when it is collapsed behind one.</param>
/// <param name="InheritedHarnessIdentities">The identities of the base harnesses whose behavior it inherits.</param>
/// <param name="Functions">The functions it declares.</param>
/// <param name="ConfigType">The full name of its settings type, when it takes settings.</param>
public sealed record ToolHarnessDescriptor(
    string Identity,
    string Name,
    string? Description,
    IReadOnlyList<string> InheritedHarnessIdentities,
    IReadOnlyList<ToolHarnessFunctionDescriptor> Functions,
    string? ConfigType)
{
    internal static ToolHarnessDescriptor From(ToolHarnessFactory factory)
    {
        IReadOnlyList<ToolHarnessFunctionDescriptor> functions = factory.FunctionDeclarations is { Count: > 0 } declarations
            ? declarations
                .Select(static declaration => new ToolHarnessFunctionDescriptor(
                    declaration.FunctionName, declaration.Description, declaration.RequiresPermission))
                .ToArray()
            : (factory.FunctionNames ?? [])
                .Select(static name => new ToolHarnessFunctionDescriptor(name, null, false))
                .ToArray();
        return new ToolHarnessDescriptor(
            factory.ActivationIdentity,
            factory.Name,
            factory.Description,
            factory.InheritedHarnessIdentities?.ToArray() ?? [],
            functions,
            factory.Configuration?.ConfigurationType.FullName);
    }
}

/// <summary>One function a tool harness declares.</summary>
/// <param name="Name">The model-facing function name.</param>
/// <param name="Description">The declared description, or null when it depends on harness metadata.</param>
/// <param name="RequiresApproval">Whether calling it needs permission (<c>[RequiresPermission]</c>).</param>
public sealed record ToolHarnessFunctionDescriptor(string Name, string? Description, bool RequiresApproval);

/// <summary>One middleware of a runtime's composition.</summary>
/// <param name="Identity">The identity a definition declares it by (<c>[Middleware("...")]</c>).</param>
/// <param name="Name">The middleware's type name.</param>
/// <param name="ConfigType">The full name of its settings type, when it takes <c>IConfig&lt;T&gt;</c>.</param>
/// <param name="KeepsSessionState">Whether it keeps persistent state shared by every thread of a session.</param>
/// <param name="KeepsThreadState">Whether it keeps persistent state per thread.</param>
public sealed record MiddlewareDescriptor(
    string Identity,
    string Name,
    string? ConfigType,
    bool KeepsSessionState,
    bool KeepsThreadState)
{
    internal static MiddlewareDescriptor From(MiddlewareFactory factory, IEnumerable<MiddlewareStateFactory> states)
    {
        var used = (factory.StateTypes ?? []).ToHashSet();
        var kept = states.Where(state => state.Persistent && used.Contains(state.StateType)).ToArray();
        return new MiddlewareDescriptor(
            factory.Name,
            factory.MiddlewareType.Name,
            factory.Config?.Contract.ConfigurationType.FullName,
            kept.Any(static state => state.Scope == StateScope.Session),
            kept.Any(static state => state.Scope == StateScope.Thread));
    }
}

/// <summary>The error codes of the checks a definition gets against the runtime's composition.</summary>
/// <remarks>
/// Each error that <see cref="AgentDefinitions.Validate"/> returns, or that a <see cref="Validation.ValidationException"/>
/// carries, starts with its code, then names the definition path and, where one exists, the closest valid name.
/// </remarks>
public static class AgentCompositionErrorCodes
{
    /// <summary><c>clients.{family}.provider.key</c> names no provider of the composition, by key or alias.</summary>
    public const string ProviderUnknown = "agent_provider_unknown";

    /// <summary><c>clients.{family}.provider.key</c> names a provider that does not implement the family.</summary>
    public const string ProviderFamilyUnsupported = "agent_provider_family_unsupported";

    /// <summary><c>toolHarnesses[].name</c> is not the exact activation identity of a harness of the composition.</summary>
    public const string HarnessUnknown = "agent_harness_unknown";

    /// <summary><c>toolHarnesses[].functions[]</c> names nothing the harness declares.</summary>
    public const string HarnessFunctionUnknown = "agent_harness_function_unknown";

    /// <summary><c>middlewares[].name</c> is not the identity of a middleware of the composition.</summary>
    public const string MiddlewareUnknown = "agent_middleware_unknown";
}
