#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 10.11 while adopting its experimental realtime and media contracts.
using HPD.Agent.Providers;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HPD.Agent.Validation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Caching.Distributed;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Secrets;
using HPD.Agent.Serialization;
using HPD.Agent.MCP;
using HPD.Agent.Permissions;

namespace HPD.Agent;

// NOTE: Project Middleware classes are defined in the global namespace with the Project class

/// <summary>
/// Dependencies needed for agent construction
/// </summary>
internal record AgentBuildDependencies(
    AgentClientSet ClientSet,
    ChatOptions? MergedOptions,
    ErrorHandling.IProviderErrorHandler ErrorHandler,
    /// <summary>
    /// HttpClients created by the agent build for OpenAPI sources that did not provide their own.
    /// Transferred to Agent and disposed when Agent.Dispose() is called.
    /// </summary>
    IReadOnlyList<HttpClient>? OwnedHttpClients = null);

internal record AgentToolBuildResult(
    ChatOptions? MergedOptions,
    IReadOnlyList<HttpClient>? OwnedHttpClients = null);

/// <summary>
/// Builds one <see cref="Agent"/> from one definition and the parts its <see cref="AgentRuntime"/> shares: the
/// stores, services, providers and secrets, events, and shared middleware. The runtime creates one builder for
/// each agent it materializes. The definition supplies the harnesses and middleware it implies and its
/// process-local parts, so a definition from code, a file, the store, or Studio gets the same parts.
/// </summary>
internal sealed partial class AgentInstanceBuilder
{
    private sealed class CompositeDisposable(params IDisposable[] disposables) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            foreach (var disposable in disposables)
                disposable.Dispose();
        }
    }

    private readonly AgentRuntime _runtime;
    private readonly AgentConfig _config;
    private readonly AgentRuntimeOptions _runtimeOptions;
    private readonly IProviderRegistry _providerRegistry;

    /// <summary>
    /// Supplied harness instances for this build, read from the definition's harness references
    /// (<see cref="ToolHarnessReference.Instance"/>) when the build resolves them.
    /// </summary>
    internal readonly List<ToolInstanceRegistration> _instanceRegistrations = new();
    // Harness metadata for this build, read from the definition's harness references.
    internal readonly Dictionary<string, IToolMetadata?> _toolharnessContexts = new();
    //  Unified content store for all agent content (skills, knowledge, memory, uploads, artifacts)
    internal IContentStore? _contentStore;
    private int _buildState;
    internal ISkillStore? _skillStore;
    // Track explicitly registered ToolHarnesses (for Collapsing manager)
    internal readonly HashSet<string> _explicitlyRegisteredToolHarnesses = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<Middleware.IAgentMiddleware> _middlewares = new(); // Unified middleware list

    // Logging configuration - stored here and applied LAST in RegisterAutoMiddleware
    // Function Collapse tracking for middleware Collapsing
    internal readonly Dictionary<string, string> _functionToToolHarnessMap = new(); // functionName -> toolTypeName
    internal readonly Dictionary<string, string> _functionToSkillMap = new(); // functionName -> skillName

    // Internal subscriptions for agent-level observability (developer-only, hidden from users)
    private readonly List<Func<HPD.Events.IEventCoordinator, IDisposable>> _eventSubscriptionFactories = new();
    private bool _loggingLayersRegistered;
    // Chat client wrappers this build derives from the definition, applied after the definition's own.
    private readonly List<Func<IChatClient, IServiceProvider?, IChatClient>> _derivedChatClientMiddleware = [];
    internal IServiceProvider? _serviceProvider;
    private JsonSerializerOptions? _toolSerializerOptions;
    internal ILoggerFactory? _logger;

    //
    // AOT-COMPATIBLE ToolHarness REGISTRY (Phase: AOT ToolHarness Registry Hybrid)
    //
    // These fields enable reflection-free ToolHarness instantiation in hot paths.
    // The source generator creates a ToolRegistry.All array with direct delegates.

    /// <summary>
    /// ToolHarness catalog loaded from generated ToolHarnessRegistry.All.
    /// Starts with the calling assembly's registry and lazily loads additional assemblies
    /// when ToolHarnesses from other assemblies are requested via WithToolHarness&lt;T&gt;().
    /// </summary>
    private readonly Dictionary<string, object> _harnessInstances = new(StringComparer.Ordinal);
    private readonly ToolHarnessOwnerLifetime _harnessOwnerLifetime = new();
    private readonly object _builtAgentToken = new();
    private HarnessConfigurationCatalog? _harnessConfigurationCatalog;
    private SubAgentDeclarationCatalog? _subAgentDeclarationCatalog;
    private readonly Dictionary<string, ToolHarnessReference> _harnessConfigurationSources = new(StringComparer.Ordinal);
    // Borrowed harness dependencies for this build, read from the definition's harness references.
    internal readonly Dictionary<string, IReadOnlyDictionary<Type, object>> _harnessDependencies = new(StringComparer.Ordinal);

    private object GetOrActivateOwner(ToolHarnessFactory factory)
    {
        if (_harnessInstances.TryGetValue(factory.ActivationIdentity, out var existing)) return existing;
        var supplied = _instanceRegistrations.Where(registration =>
            registration.ToolTypeName == factory.ActivationIdentity || registration.ToolTypeName == factory.Name).ToArray();
        if (supplied.Length > 1)
            throw new InvalidOperationException($"Harness '{factory.ActivationIdentity}' has duplicate instance registrations.");
        _harnessDependencies.TryGetValue(factory.ActivationIdentity, out var dependencies);
        JsonElement? config = _toolharnessConfigs.TryGetValue(factory.ActivationIdentity, out var exact) ? exact
            : _toolharnessConfigs.TryGetValue(factory.Name, out var alias) ? alias : null;
        if (config is not null && factory.Configuration is null)
            throw new InvalidOperationException($"Harness '{factory.ActivationIdentity}' has no typed settings contract.");
        _harnessConfigurationSources.TryGetValue(factory.ActivationIdentity, out var configurationSource);
        object instance;
        if (supplied.Length == 1)
        {
            if (config is not null || dependencies?.Count > 0)
                throw new InvalidOperationException($"Supplied harness '{factory.ActivationIdentity}' cannot replace constructor configuration or dependencies.");
            instance = supplied[0].Instance;
            if (factory.Configuration is not null)
                (_harnessConfigurationCatalog ??= new(_builtAgentToken)).MarkSupplied(factory);
        }
        else
        {
            if (factory.Activate is null)
                throw new InvalidOperationException($"Harness '{factory.ActivationIdentity}' has no generated activation contract. Rebuild its library with the source generator.");
            var entry = factory.Configuration is null ? null
                : (_harnessConfigurationCatalog ??= new(_builtAgentToken)).Bind(
                    factory, config, null, configurationSource);
            var construction = new ToolHarnessConstructionContext(factory.ActivationIdentity,
                _serviceProvider, dependencies ?? new Dictionary<Type, object>(), _secretResolver,
                factory.Configuration is ComposedHarnessConfigurationContract ? null : config,
                factory.DependencyDefaults ?? [], _harnessOwnerLifetime, entry?.Handle);
            instance = factory.Activate(construction);
            _harnessOwnerLifetime.Own(instance);
            construction.ValidateConsumedInputs();
        }
        _harnessInstances.Add(factory.ActivationIdentity, instance);
        return instance;
    }

    private readonly Dictionary<string, IReadOnlyList<AIFunction>> _dependencyFunctions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ToolHarnessFactory Factory, IReadOnlyList<GeneratedSkillDefinition> Definitions)> _nativeSkills = new(StringComparer.Ordinal);

    internal readonly ToolHarnessCatalog _availableToolHarnesses = new();

    /// <summary>
    /// Tracks which assemblies have already been scanned for ToolHarness registries.
    /// Used to avoid repeated reflection calls for the same assembly.
    /// </summary>
    internal readonly HashSet<Assembly> _loadedAssemblies = new();

    // Secret resolution
    private ISecretResolver? _secretResolver;

    /// <summary>
    /// Selected ToolHarnesses for this agent (from WithToolHarness calls).
    /// Only ToolHarnesses in this list will have their functions created during Build().
    /// </summary>
    internal readonly List<ToolHarnessFactory> _selectedToolHarnessFactories = new();


    /// <summary>
    /// Exact-type activation overrides for ToolHarness-scoped middleware for this build, read from the
    /// definition's harness references (<see cref="ToolHarnessReference.MiddlewareOverrides"/>).
    /// Substituted into the immutable generated descriptor position at execution activation time.
    /// </summary>
    internal readonly Dictionary<string, Dictionary<Type, ToolHarnessMiddlewareFactory>> _toolHarnessMiddlewareOverrides
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runtime skill sources of this build, grouped by their owning harness, read from the definition's harness
    /// references (<see cref="ToolHarnessReference.SkillSources"/>, <see cref="ToolHarnessReference.StoredSkills"/>,
    /// and <see cref="ToolHarnessReference.SkillStores"/>).
    /// </summary>
    internal readonly Dictionary<string, List<ISkillSource>> _skillSources
        = new(StringComparer.OrdinalIgnoreCase);
    private AgentCapabilityCatalog? _capabilityCatalog;


    /// <summary>
    /// Tracks middleware types that were resolved from config.
    /// Used to detect override vs extend scenarios.
    /// </summary>
    internal readonly HashSet<Type> _configMiddlewareTypes = new();

    /// <summary>
    /// Function filters for Phase 4.5 selective registration.
    /// Maps ToolHarness name -> array of function names to include.
    /// When a ToolHarness is auto-registered as a skill dependency, only these functions are included.
    /// </summary>
    internal readonly Dictionary<string, string[]> _toolFunctionFilters = new(StringComparer.OrdinalIgnoreCase);

    //
    // AOT-COMPATIBLE MIDDLEWARE REGISTRY (Phase: Config Serialization)
    //
    // These fields enable reflection-free middleware instantiation in hot paths.
    // The source generator creates a MiddlewareRegistry.All array with direct delegates.

    /// <summary>
    /// Middleware catalog loaded from generated MiddlewareRegistry.All.
    /// Starts with the calling assembly's registry and lazily loads additional assemblies.
    /// </summary>
    internal readonly Dictionary<string, Middleware.MiddlewareFactory> _availableMiddlewares = new(StringComparer.Ordinal);

    //
    // AOT-COMPATIBLE MIDDLEWARE STATE REGISTRY (Phase: Cross-Assembly State Discovery)
    //
    // These fields enable cross-assembly middleware state discovery following the ToolHarnessRegistry pattern.
    // Each assembly generates a MiddlewareStateRegistry.All array with factories for [MiddlewareState] types.

    /// <summary>
    /// Middleware state catalog loaded from generated MiddlewareStateRegistry.All.
    /// Starts with the calling assembly's registry and lazily loads additional assemblies
    /// when toolharnesses from other assemblies are registered via WithToolHarness&lt;T&gt;().
    /// </summary>
    internal readonly Dictionary<string, MiddlewareStateFactory> _stateFactories = new(StringComparer.Ordinal);

    /// <summary>
    /// Tracks which assemblies have already been scanned for state registries.
    /// Used to avoid repeated reflection calls for the same assembly.
    /// </summary>
    internal readonly HashSet<Assembly> _loadedStateAssemblies = new();

    /// <summary>
    /// ToolHarness configs from config ToolHarnesses list.
    /// Maps exact owner identity to the portable construction configuration.
    /// </summary>
    internal readonly Dictionary<string, System.Text.Json.JsonElement> _toolharnessConfigs = new(StringComparer.OrdinalIgnoreCase);

    // ==========  OpenAPI Support  ==========

    /// <summary>
    /// Static singleton set by OpenApiAutoDiscovery.Initialize() via [ModuleInitializer].
    /// Null until HPD-Agent.OpenApi is loaded. Same pattern as provider modules.
    /// </summary>
    private static IOpenApiLoader? s_openApiLoader;

    /// <summary>
    /// OpenAPI sources registered via WithOpenApi() or [OpenApi] toolharness attribute.
    /// Resolved and loaded in BuildDependenciesAsync() after MCP tool loading.
    /// </summary>
    internal readonly List<OpenApiSourceRegistration> _openApiSources = new();
    // Capability sources of this build: the definition's (AgentConfig.CapabilitySources) plus those derived from its
    // MCP configuration and harnesses.
    internal readonly List<AgentCapabilitySourceRegistration> _capabilitySourceRegistrations = [];
    private readonly HashSet<CapabilitySourceId> _collectedToolHarnessCapabilitySources = [];
    private readonly List<IAgentCapabilitySource> _ownedCapabilitySources = [];
    private readonly IPermissionDescriptorCatalog _permissionDescriptorCatalog =
        PermissionDescriptorComposition.CreateCatalog();
    private bool _configuredMcpSourcesResolved;
    internal IPermissionDescriptorCatalog PermissionDescriptorCatalog => _permissionDescriptorCatalog;

    /// <summary>
    /// Registers the OpenAPI loader hook. Called by OpenApiAutoDiscovery via [ModuleInitializer].
    /// Thread-safe — [ModuleInitializer] methods are called at most once.
    /// </summary>
    internal static void RegisterOpenApiLoader(IOpenApiLoader loader)
    {
        s_openApiLoader = loader;
    }

    /// <summary>Gets the OpenAPI loader registered by HPD-Agent.OpenApi, or <see langword="null"/> when it is not loaded.</summary>
    internal static IOpenApiLoader? OpenApiLoader => s_openApiLoader;

    /// <summary>Adds a capability source this build derives (from the definition, its MCP configuration, or its harnesses).</summary>
    private void AddBuildCapabilitySource(AgentCapabilitySourceRegistration registration)
    {
        if (_capabilitySourceRegistrations.Any(existing => existing.Factory.Id == registration.Factory.Id))
            throw new InvalidOperationException($"Capability source '{registration.Factory.Id}' is already registered.");
        _capabilitySourceRegistrations.Add(registration);
    }

    /// <summary>Prepares the build of <paramref name="agentId"/> from a copy of its definition.</summary>
    /// <param name="config">The definition; the builder owns it (the runtime passes a copy).</param>
    /// <param name="runtime">The runtime whose shared parts the agent receives.</param>
    /// <param name="agentId">The id the runtime knows the agent by.</param>
    /// <param name="sourceDirectory">The directory the definition was read from, for its relative paths.</param>
    internal AgentInstanceBuilder(AgentConfig config, AgentRuntime runtime, string agentId, string? sourceDirectory)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        _providerRegistry = runtime.ProviderRegistry;
        _serviceProvider = runtime.Services;
        _logger = runtime.LoggerFactory;
        _secretResolver = runtime.SecretResolver;
        _contentStore = runtime.ContentStore;
        _skillStore = runtime.SkillStore;
        _toolSerializerOptions = runtime.ToolSerializerOptions;
        _runtimeOptions = new AgentRuntimeOptions
        {
            AgentId = agentId,
            SourceDirectory = sourceDirectory,
            SessionStore = runtime.SessionStore,
            SessionStoreOptions = runtime.SessionStoreOptions,
            EventComposition = runtime.EventComposition,
            AgentStore = runtime.AgentStore,
            DefinitionValidationLimits = runtime.ValidationLimits,
            RuntimeEventOwner = runtime.EventCoordinator,
            ClientOverrides = runtime.ClientOverrides
        };
        // An agent known by its id carries that name unless its definition names it.
        if (_config.Name == new AgentConfig().Name)
            _config.Name = agentId;

        LoadGeneratedRegistries();
        foreach (var assembly in runtime.CatalogAssemblies)
            LoadCatalogAssembly(assembly);
        // State types the runtime registered explicitly (WithStateAssembly) persist for every agent.
        foreach (var (name, factory) in runtime.StateFactories)
            _stateFactories.TryAdd(name, factory);
        _derivedChatClientMiddleware.AddRange(runtime.ChatClientMiddleware);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "WithToolHarnessCatalogFrom<T> loaded the assembly with RequiresUnreferencedCode at its call site.")]
    private void LoadCatalogAssembly(Assembly assembly) => LoadToolRegistryFromAssembly(assembly);

    internal void LoadGeneratedRegistries()
    {
        var (toolharnesses, middlewares, states) = AgentGeneratedRegistry.Snapshot();

        foreach (var factory in toolharnesses)
            _availableToolHarnesses.Register(factory);

        foreach (var factory in middlewares)
            RegisterMiddlewareFactory(factory);

        foreach (var factory in states)
            _stateFactories.TryAdd(factory.FullyQualifiedName, factory);
    }

    /// <summary>
    /// Loads ToolHarnesses, Middlewares, and Middleware States from the generated registries in the specified assembly
    /// and merges them into the _availableToolHarnesses, _availableMiddlewares, and _stateFactories dictionaries.
    /// Uses minimal reflection (GetType calls per assembly) to discover the catalogs.
    /// Thread-safe: tracks loaded assemblies to avoid duplicate processing.
    /// WARNING: Requires source-generated registry types to be preserved in AOT.
    /// </summary>
    /// <param name="assembly">The assembly to search for the generated registries</param>
    [RequiresUnreferencedCode("Registry lookup via Assembly.GetType requires ToolHarnessRegistry, MiddlewareRegistry, and MiddlewareStateRegistry types to be preserved during AOT compilation.")]
    internal void LoadToolRegistryFromAssembly(Assembly assembly)
    {
        // Skip if already loaded
        if (!_loadedAssemblies.Add(assembly))
        {
            return;
        }

        // Load ToolHarness registry
        LoadToolHarnessRegistryFromAssembly(assembly);

        // Load Middleware registry
        LoadMiddlewareRegistryFromAssembly(assembly);

        // Load Middleware State registry (cross-assembly state discovery)
        LoadStateRegistryFromAssembly(assembly);
    }

    /// <summary>
    /// Loads ToolHarnesses from the generated ToolHarnessRegistry.All in the specified assembly.
    /// </summary>
    [RequiresUnreferencedCode("ToolHarness registry lookup via Assembly.GetType requires ToolHarnessRegistry type to be preserved during AOT compilation.")]
    private void LoadToolHarnessRegistryFromAssembly(Assembly assembly)
    {
        try
        {
            // ONE reflection call: Look for generated registry in the specified assembly
            // This type name is a constant known at compile time, making it AOT-safe
            var registryType = assembly.GetType("HPD.Agent.Generated.ToolHarnessRegistry");

            if (registryType == null)
            {
                // No registry found - no ToolHarnesses available from this assembly
                return;
            }

            // Get the All field (static readonly array - NOT a property!)
            var allField = registryType.GetField("All", BindingFlags.Public | BindingFlags.Static);
            if (allField == null)
            {
                return;
            }

            // Get the ToolHarnessFactory array
            var factories = allField.GetValue(null) as ToolHarnessFactory[];
            if (factories == null || factories.Length == 0)
            {
                return;
            }

            // Add to dictionary (new ToolHarnesses from this assembly)
            foreach (var factory in factories)
            {
                // Use TryAdd to avoid overwriting if ToolHarness with same name already exists
                _availableToolHarnesses.Register(factory);
            }
        }
        catch (Exception ex)
        {
            // Log warning but don't crash - no ToolHarnesses from this assembly
            _logger?.CreateLogger<AgentInstanceBuilder>()
                .LogWarning(ex, "Failed to load ToolHarnessRegistry.All from assembly {Assembly}", assembly.FullName);
        }
    }

    /// <summary>
    /// Loads Middlewares from the generated MiddlewareRegistry.All in the specified assembly.
    /// </summary>
    [RequiresUnreferencedCode("Middleware registry lookup via Assembly.GetType requires MiddlewareRegistry type to be preserved during AOT compilation.")]
    internal void LoadMiddlewareRegistryFromAssembly(Assembly assembly)
    {
        try
        {
            // Look for generated middleware registry in the specified assembly
            var registryType = assembly.GetType("HPD.Agent.Generated.MiddlewareRegistry");

            if (registryType == null)
            {
                // No middleware registry found - no middlewares available from this assembly
                return;
            }

            // Get the All field (static readonly array)
            var allField = registryType.GetField("All", BindingFlags.Public | BindingFlags.Static);
            if (allField == null)
            {
                return;
            }

            // Get the MiddlewareFactory array
            var factories = allField.GetValue(null) as Middleware.MiddlewareFactory[];
            if (factories == null || factories.Length == 0)
            {
                return;
            }

            // Add to dictionary (new middlewares from this assembly)
            foreach (var factory in factories)
            {
                RegisterMiddlewareFactory(factory);
            }
        }
        catch (AgentRunConfigurationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Log warning but don't crash - no middlewares from this assembly
            _logger?.CreateLogger<AgentInstanceBuilder>()
                .LogWarning(ex, "Failed to load MiddlewareRegistry.All from assembly {Assembly}", assembly.FullName);
        }
    }

    private void RegisterMiddlewareFactory(Middleware.MiddlewareFactory factory)
    {
        if (_availableMiddlewares.TryGetValue(factory.Name, out var existing))
        {
            if (existing.MiddlewareType != factory.MiddlewareType)
                throw new AgentRunConfigurationException("middleware_identity_conflict", "middlewares",
                    $"Middleware identity '{factory.Name}' is declared by both '{existing.MiddlewareType.FullName}' and '{factory.MiddlewareType.FullName}'.");
            return;
        }
        _availableMiddlewares.Add(factory.Name, factory);
    }

    /// <summary>
    /// Loads middleware state factories from the generated MiddlewareStateRegistry.All in the specified assembly.
    /// This enables cross-assembly state discovery following the ToolHarnessRegistry pattern.
    /// </summary>
    [RequiresUnreferencedCode("State registry lookup via Assembly.GetType requires MiddlewareStateRegistry type to be preserved during AOT compilation.")]
    internal void LoadStateRegistryFromAssembly(Assembly assembly)
    {
        // Skip if already loaded for this builder instance
        if (!_loadedStateAssemblies.Add(assembly))
            return;

        try
        {
            // Look for generated state registry in the specified assembly
            var registryType = assembly.GetType("HPD.Agent.Generated.MiddlewareStateRegistry");

            if (registryType == null)
            {
                // No state registry found - no middleware states in this assembly
                return;
            }

            // Get the internal All field (static readonly array)
            var allField = registryType.GetField(
                "All",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (allField == null)
            {
                return;
            }

            // Get the MiddlewareStateFactory array
            var factories = allField.GetValue(null) as MiddlewareStateFactory[];
            if (factories == null || factories.Length == 0)
            {
                return;
            }

            // Add to dictionary (new state factories from this assembly)
            foreach (var factory in factories)
            {
                // Use TryAdd to avoid overwriting if state with same key already exists
                _stateFactories.TryAdd(factory.FullyQualifiedName, factory);
            }
        }
        catch (Exception ex)
        {
            // Log warning but don't crash - no states from this assembly
            _logger?.CreateLogger<AgentInstanceBuilder>()
                .LogWarning(ex, "Failed to load MiddlewareStateRegistry.All from assembly {Assembly}", assembly.FullName);
        }
    }

    /// <summary>
    /// Creates AIFunctions from selected ToolHarnesses using the catalog (zero reflection in hot path).
    /// Also handles instance-based registrations for DI ToolHarnesses.
    /// Phase 4.5: Applies function filters for selective registration.
    /// </summary>
    /// <returns>List of AIFunctions from all selected ToolHarnesses</returns>
    private List<AIFunction> CreateFunctionsFromCatalog()
    {
        var allFunctions = new List<AIFunction>();
        var subAgentActions = new List<SubAgentActionDescriptor>();

        // Every selected or explicitly supplied owner uses the same projection and activation.
        var owners = _selectedToolHarnessFactories.ToList();
        foreach (var registration in _instanceRegistrations)
        {
            if (!_availableToolHarnesses.TryGetValue(registration.ToolTypeName, out var registered))
                throw new InvalidOperationException($"Harness '{registration.ToolTypeName}' has no generated registration.");
            if (owners.Any(owner => owner.ActivationIdentity == registered.ActivationIdentity))
                throw new InvalidOperationException($"Harness '{registered.ActivationIdentity}' is registered as both generated and supplied.");
            owners.Add(registered);
        }
        foreach (var factory in owners)
        {
            try
            {
                if (TryGetHarnessFilter(factory, out var initialFilter) && initialFilter.Length == 0)
                    continue;
                var ctx = GetRequiredHarnessMetadata(factory);

                var instance = GetOrActivateOwner(factory);
                CaptureNativeSkills(factory, instance, ctx);
                if (factory.CreateSubAgentActions is not null)
                    subAgentActions.AddRange(CaptureSubAgentActions(factory, instance, ctx));

                if (factory.CollectMcpServers != null)
                {
                    factory.CollectMcpServers(instance, ctx,
                        name => ShouldAdmitSource(factory, name), source =>
                    {
                        var sourceFactory = source.FactoryProvider(instance);
                        if (sourceFactory is not null)
                        {
                            if (!_collectedToolHarnessCapabilitySources.Add(sourceFactory.Id))
                                return;
                            AddBuildCapabilitySource(new AgentCapabilitySourceRegistration(
                                sourceFactory,
                                CapabilitySourceInitialLoadPolicy.Required,
                                CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood));
                        }
                    });
                }

                // Collect OpenAPI sources from [OpenApi] toolharness methods (ZERO REFLECTION!)
                // Config is stored as object; cast to OpenApiConfig happens in OpenApiLoader.
                // CollapseWithinToolHarness placeholder is false — loader reads it from config directly.
                if (factory.CollectOpenApiSources != null)
                {
                    factory.CollectOpenApiSources(instance, ctx,
                        name => ShouldAdmitSource(factory, name), (name, config, parentContainer) =>
                    {
                        _openApiSources.Add(new OpenApiSourceRegistration(
                            Name: name,
                            ParentContainer: parentContainer,
                            CollapseWithinToolHarness: false,   // placeholder — loader reads from config
                            Config: config));
                    });
                }

                // Call CreateFunctions delegate (ZERO REFLECTION!)
                var functions = factory.CreateFunctions(instance, ctx, CreateToolSerializationOptions());

                // Phase 4.5: Apply function filter if this ToolHarness has selective registration
                if (TryGetHarnessFilter(factory, out var functionFilter))
                {
                    var selectedNames = functionFilter
                        .Select(ContainerFunctionProjection.Unqualify)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var unfilteredFunctions = functions;
                    functions = ContainerFunctionProjection.Project(
                            functions,
                            function => selectedNames.Contains(ContainerFunctionProjection.Unqualify(function.Name)))
                        .ToList();
                    if (_nativeSkills.TryGetValue(factory.ActivationIdentity, out var native) &&
                        native.Definitions.Any(definition => selectedNames.Contains(definition.DeclarationMemberName) ||
                            selectedNames.Contains(definition.Definition.Name)))
                    {
                        var container = unfilteredFunctions.FirstOrDefault(function =>
                            TryGetCapabilityMetadata(function, out var metadata) && metadata.Kind == HPDCapabilityKind.ToolHarnessActivation);
                        if (container is not null && !functions.Any(function =>
                            TryGetCapabilityMetadata(function, out var metadata) && metadata.Id == GetCapabilityMetadata(container).Id))
                            functions.Insert(0, container);
                    }
                }

                allFunctions.AddRange(functions);
            }
            catch (AgentRunConfigurationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to construct harness '{factory.ActivationIdentity}'.", ex);
            }
        }

        if (subAgentActions.Count > 0)
        {
            _subAgentDeclarationCatalog = SubAgentDeclarationCatalog.Create(subAgentActions);
            if (allFunctions.Any(static function =>
                    string.Equals(function.Name, SubAgentsFunctionFactory.FunctionName, StringComparison.Ordinal)))
                throw new InvalidOperationException("'SubAgents' is reserved while subagent roles are active.");
            allFunctions.Add((AIFunction)SubAgentsFunctionFactory.Create(subAgentActions));
        }

        return allFunctions;
    }

    internal bool TryGetHarnessFilter(ToolHarnessFactory factory, out string[] filter) =>
        _toolFunctionFilters.TryGetValue(factory.ActivationIdentity, out filter!) ||
        _toolFunctionFilters.TryGetValue(factory.Name, out filter!);

    private bool ShouldAdmitSource(ToolHarnessFactory factory, string sourceName)
    {
        if (!TryGetHarnessFilter(factory, out var selected)) return true;
        return selected.Any(value =>
            string.Equals(value, sourceName, StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith(sourceName + ".", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith(sourceName + ":", StringComparison.OrdinalIgnoreCase));
    }

    private ToolHarnessCatalog CreateSelectedHarnessCatalog()
    {
        var catalog = new ToolHarnessCatalog();
        foreach (var factory in _selectedToolHarnessFactories) catalog.Register(factory);
        foreach (var instance in _instanceRegistrations)
            if (_availableToolHarnesses.TryGetValue(instance.ToolTypeName, out var factory) &&
                !catalog.ContainsKey(factory.ActivationIdentity))
                catalog.Register(factory);
        foreach (var identity in _harnessInstances.Keys)
            if (_availableToolHarnesses.TryGetValue(identity, out var factory) &&
                !catalog.ContainsKey(factory.ActivationIdentity))
                catalog.Register(factory);
        return catalog;
    }

    private IReadOnlyList<AgentToolHarnessInspection> InspectSelectedHarnesses() =>
        CreateSelectedHarnessCatalog().Values
            .Select(static factory => new AgentToolHarnessInspection
            {
                Id = factory.ActivationIdentity,
                Name = factory.Name,
                Description = factory.Description ?? "",
                Collapsed = factory.HasDescription,
                SubAgents = DistinctNames(factory.SubAgentDeclarationNames),
                McpServers = DistinctNames(factory.McpSourceNames),
                Skills = DistinctNames(factory.SkillDeclarationNames)
            })
            .OrderBy(static harness => harness.Name, StringComparer.Ordinal)
            .ThenBy(static harness => harness.Id, StringComparer.Ordinal)
            .ToArray();

    private static IReadOnlyList<string> DistinctNames(IReadOnlyList<string>? names) =>
        names is null ? [] : names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private IReadOnlySet<string>? GetAdmittedFactoryMembers(ToolHarnessFactory factory, IReadOnlyList<string>? members)
    {
        if (!TryGetHarnessFilter(factory, out var selected)) return null;
        var known = (factory.FunctionNames ?? []).Concat(factory.SkillDeclarationNames ?? [])
            .Concat(factory.SubAgentDeclarationNames ?? []).ToHashSet(StringComparer.Ordinal);
        return selected.All(known.Contains)
            ? (members ?? []).Where(name => selected.Contains(name, StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal)
            : null; // Resolving returned names requires inspecting candidate definitions once.
    }

    private IReadOnlyList<SubAgentActionDescriptor> CaptureSubAgentActions(ToolHarnessFactory factory,
        object instance, IToolMetadata? metadata)
    {
        var actions = factory.CreateSubAgentActions!(instance, metadata,
            GetAdmittedFactoryMembers(factory, factory.SubAgentDeclarationNames));
        var projected = actions.Select(action =>
        {
            if (string.IsNullOrWhiteSpace(action.DeclarationMemberName))
                throw new InvalidOperationException(
                    $"Subagent declaration '{action.Action}' from '{factory.ActivationIdentity}' has no declaration member.");
            var identity = new SubAgentDeclarationIdentity
            {
                OwnerHarnessIdentity = factory.StableIdentity,
                MemberName = action.DeclarationMemberName
            };
            return action with
            {
                DeclarationIdentity = identity,
                CapabilityId = identity.CreateCapabilityId()
            };
        }).ToArray();
        return TryGetHarnessFilter(factory, out var selected)
            ? projected.Where(action => selected.Contains(action.Action, StringComparer.Ordinal) ||
                selected.Contains(action.DeclarationMemberName, StringComparer.Ordinal)).ToArray()
            : projected;
    }

    private void CaptureNativeSkills(ToolHarnessFactory factory, object instance, IToolMetadata? metadata)
    {
        if (factory.CreateSkills is null || _nativeSkills.ContainsKey(factory.ActivationIdentity)) return;
        if (TryGetHarnessFilter(factory, out var filter) && filter.Length == 0) return;
        var definitions = factory.CreateSkills(instance, metadata,
            GetAdmittedFactoryMembers(factory, factory.SkillDeclarationNames));
        _nativeSkills.Add(factory.ActivationIdentity, (factory, definitions));
    }

    private IToolMetadata? GetRequiredHarnessMetadata(ToolHarnessFactory factory)
    {
        var metadata = GetToolHarnessContext(factory);
        if (factory.MetadataType is not null && (metadata is null || !factory.MetadataType.IsInstanceOfType(metadata)))
            throw new InvalidOperationException($"Harness '{factory.ActivationIdentity}' requires metadata assignable to '{factory.MetadataType}'.");
        return metadata;
    }

    private IToolMetadata? GetToolHarnessContext(ToolHarnessFactory factory) =>
        _toolharnessContexts.TryGetValue(factory.ActivationIdentity, out var context)
            ? context
            : _toolharnessContexts.GetValueOrDefault(factory.Name);

    private HPDToolSerializationOptions? CreateToolSerializationOptions()
    {
        return _toolSerializerOptions is null
            ? null
            : new HPDToolSerializationOptions(_toolSerializerOptions);
    }

    /// <summary>
    /// Resolves toolharnesses from config ToolHarnesses list and adds them to _selectedToolHarnessFactories.
    /// Implements Config = Base, Builder = Override/Extend pattern:
    /// - Config toolharnesses are registered first (in order)
    /// - Builder calls can override (replace same name) or extend (add new)
    /// - Every input is normalized by exact owner identity before common activation.
    /// </summary>
    internal void ResolveConfigToolHarnesses()
    {
        LoadGeneratedRegistries();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < (_config.ToolHarnesses?.Count ?? 0); index++)
        {
            var reference = _config.ToolHarnesses![index];
            if (!_availableToolHarnesses.TryGetValue(reference.Name, out var factory))
                throw new AgentRunConfigurationException("HarnessNotRegistered", $"toolHarnesses[{index}].name",
                    $"Harness '{reference.Name}' has no generated registration.");
            var identity = factory.ActivationIdentity;
            if (!seen.Add(identity))
                throw new AgentRunConfigurationException("DuplicateHarness", $"toolHarnesses[{index}].name",
                    $"Harness '{identity}' appears more than once in configuration.");
            // A supplied instance that binds to each agent completes itself from this agent's services.
            var suppliedInstance = reference.Instance;
            var suppliedContext = reference.Context;
            if (suppliedInstance is IAgentBoundToolHarness bound)
            {
                var (boundInstance, boundContext) = bound.BindToAgent(
                    _serviceProvider ?? throw new InvalidOperationException("The agent's services are not available."));
                suppliedInstance = boundInstance;
                suppliedContext = boundContext ?? suppliedContext;
            }
            // Document and builder inputs normalize to one exact owner registration. A supplied instance
            // replaces activation through the generated registration.
            if (suppliedInstance is { } supplied)
            {
                if (!_instanceRegistrations.Any(instance => instance.ToolTypeName == identity))
                    _instanceRegistrations.Add(new ToolInstanceRegistration(supplied, identity));
            }
            else if (!_selectedToolHarnessFactories.Any(selected => selected.ActivationIdentity == identity))
                _selectedToolHarnessFactories.Add(factory);
            if (reference.Dependencies is { Count: > 0 } dependencies)
                _harnessDependencies[identity] = dependencies;
            if (reference.MiddlewareOverrides is { Count: > 0 } middlewareOverrides)
                _toolHarnessMiddlewareOverrides[identity] = new Dictionary<Type, ToolHarnessMiddlewareFactory>(middlewareOverrides);
            _explicitlyRegisteredToolHarnesses.Add(factory.Name);
            if (reference.Functions is not null) _toolFunctionFilters[identity] = reference.Functions.ToArray();
            if (reference.Config is { } config)
            {
                _toolharnessConfigs[identity] = config.Clone();
                _harnessConfigurationSources[identity] = reference;
            }
            if (suppliedContext is { } context)
            {
                _toolharnessContexts[identity] = context;
            }
            else if (reference.Metadata is { } json)
            {
                if (factory.DeserializeMetadata is null)
                    throw new AgentRunConfigurationException("HarnessMetadataNotSupported", $"toolHarnesses[{index}].metadata",
                        $"Harness '{identity}' does not declare a metadata codec.");
                _toolharnessContexts[identity] = factory.DeserializeMetadata(json)
                    ?? throw new AgentRunConfigurationException("HarnessMetadataInvalid", $"toolHarnesses[{index}].metadata",
                        $"Harness '{identity}' metadata cannot be null.");
            }

        }

        // Harnesses that a referenced harness's skills use are implied by the definition and selected after every
        // explicit reference, so an explicit reference keeps its own function selection.
        for (var index = 0; index < (_config.ToolHarnesses?.Count ?? 0); index++)
        {
            if (_availableToolHarnesses.TryGetValue(_config.ToolHarnesses![index].Name, out var factory))
                SelectSkillDependencies(factory);
        }
    }

    /// <summary>
    /// Selects the harnesses referenced by <paramref name="factory"/>'s skills, transitively, recording the functions
    /// each skill uses as that harness's function filter. Dependencies are not explicitly registered harnesses.
    /// </summary>
    private void SelectSkillDependencies(ToolHarnessFactory factory)
    {
        var referencedFunctions = factory.GetReferencedFunctions();
        foreach (var dependencyName in factory.GetReferencedToolHarnesses())
        {
            if (!_availableToolHarnesses.TryGetValue(dependencyName, out var dependency))
                continue;
            if (_selectedToolHarnessFactories.Any(selected => selected.ActivationIdentity == dependency.ActivationIdentity) ||
                _instanceRegistrations.Any(instance => instance.ToolTypeName == dependency.ActivationIdentity))
                continue;

            _selectedToolHarnessFactories.Add(dependency);
            if (referencedFunctions.TryGetValue(dependencyName, out var functionNames) && functionNames.Length > 0)
                _toolFunctionFilters[dependencyName] = functionNames;
            SelectSkillDependencies(dependency);
        }
    }

    /// <summary>
    /// The generated harnesses the definition selects (its references and their skill dependencies), read without
    /// activating anything. A reference that does not resolve is reported later, at its configuration path.
    /// </summary>
    private IReadOnlyList<ToolHarnessFactory> GetDefinitionHarnessFactories()
    {
        LoadGeneratedRegistries();
        var factories = new List<ToolHarnessFactory>();
        void Add(ToolHarnessFactory factory)
        {
            if (factories.Any(existing => existing.ActivationIdentity == factory.ActivationIdentity))
                return;
            factories.Add(factory);
            foreach (var dependencyName in factory.GetReferencedToolHarnesses())
                if (TryGetAvailableHarness(dependencyName, out var dependency))
                    Add(dependency);
        }
        foreach (var reference in _config.ToolHarnesses ?? [])
        {
            if (reference.Instance is null && TryGetAvailableHarness(reference.Name, out var factory))
                Add(factory);
        }
        return factories;
    }

    private bool TryGetAvailableHarness(string name, out ToolHarnessFactory factory)
    {
        try
        {
            return _availableToolHarnesses.TryGetValue(name, out factory);
        }
        catch (InvalidOperationException)
        {
            factory = null!;
            return false;
        }
    }

    private void ResolveConfiguredMcpSources()
    {
        if (_configuredMcpSourcesResolved || _config.Mcp is null)
            return;
        _configuredMcpSourcesResolved = true;
        if (ResolveMcpDeclarations(_config, _runtimeOptions.AgentId ?? _config.Name, _runtimeOptions.SourceDirectory)
            is not { } resolved)
            return;

        var activator = McpConfigurationActivation.Current!;
        var registrations = activator.Create(
            resolved,
            new McpConfigurationActivationContext
            {
                Builder = this,
                Services = _serviceProvider,
                LoggerFactory = _logger,
                SecretResolver = _secretResolver
            });
        foreach (var registration in registrations)
        {
            if (_capabilitySourceRegistrations.Any(existing => existing.Factory.Id == registration.Factory.Id))
            {
                var isManifest = registration.Factory.Id.Value.StartsWith("mcp.file:", StringComparison.Ordinal);
                throw new AgentRunConfigurationException(
                    isManifest ? "McpManifestDuplicateSource" : "McpInlineServerDuplicate",
                    isManifest ? "mcp.manifests" : "mcp.servers",
                    $"MCP capability source '{registration.Factory.Id}' is already registered.");
            }
            AddBuildCapabilitySource(registration);
        }
    }

    /// <summary>
    /// Checks a definition's MCP declarations (<see cref="AgentConfig.Mcp"/>) and resolves its manifest paths, reporting
    /// each mistake at its configuration path and source location. The runtime builder runs it for every code agent
    /// before validating the definition; every agent build runs it again before activating the MCP sources.
    /// </summary>
    /// <returns>The resolved declarations, or null when the definition declares no MCP servers.</returns>
    internal static ResolvedAgentMcpConfig? ResolveMcpDeclarations(AgentConfig config, string agentId, string? sourceDirectory)
    {
        if (config.Mcp is not { } configured || (configured.Servers.Count == 0 && configured.Manifests.Count == 0))
            return null;

        var activator = McpConfigurationActivation.Current
            ?? throw new AgentRunConfigurationException(
                "McpPackageNotReferenced",
                "mcp",
                "MCP configuration requires a reference to HPD-Agent.MCP.");

        var inlineNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < configured.Servers.Count; index++)
        {
            var server = configured.Servers[index];
            var path = server.SourcePath ?? $"mcp.servers[{index}]";
            try
            {
                server.Validate();
            }
            catch (McpPermissionConfigurationException exception)
            {
                var permissionPath = $"{path}.{exception.Path}";
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException(
                        exception.Code,
                        permissionPath,
                        exception.Message,
                        innerException: exception),
                    permissionPath,
                    server.SourceLocations);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException("McpInlineServerInvalid", path, exception.Message),
                    path,
                    server.SourceLocations);
            }
            if (!inlineNames.Add(server.Name))
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException(
                        "McpInlineServerDuplicate",
                        path + ".name",
                        $"Inline MCP server '{server.Name}' is declared more than once."),
                    path + ".name",
                    server.SourceLocations);
        }

        var manifests = new List<ResolvedMcpManifestReference>(configured.Manifests.Count);
        var resolvedPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var index = 0; index < configured.Manifests.Count; index++)
        {
            var reference = configured.Manifests[index];
            var path = reference.SourcePath ?? $"mcp.manifests[{index}]";
            if (string.IsNullOrWhiteSpace(reference.Path))
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException("McpManifestPathRequired", path + ".path",
                        "An MCP manifest path is required."),
                    path + ".path",
                    reference.SourceLocations);

            string resolvedPath;
            try
            {
                if (Path.IsPathFullyQualified(reference.Path))
                {
                    resolvedPath = Path.GetFullPath(reference.Path);
                }
                else
                {
                    var baseDirectory = sourceDirectory;
                    if (string.IsNullOrWhiteSpace(baseDirectory))
                        throw new AgentRunConfigurationException(
                            "McpManifestPathUnresolved",
                            path + ".path",
                            "A relative MCP manifest path requires an agent configuration base directory.");
                    resolvedPath = Path.GetFullPath(Path.Combine(baseDirectory, reference.Path));
                }
            }
            catch (AgentRunConfigurationException error)
            {
                throw McpConfigurationDiagnostics.At(error, path + ".path", reference.SourceLocations);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException("McpManifestPathUnresolved", path + ".path", exception.Message),
                    path + ".path",
                    reference.SourceLocations);
            }

            if (!resolvedPaths.Add(resolvedPath))
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException(
                        "McpManifestDuplicateSource",
                        path + ".path",
                        $"MCP manifest '{resolvedPath}' is referenced more than once."),
                    path + ".path",
                    reference.SourceLocations);
            if (!File.Exists(resolvedPath))
                throw McpConfigurationDiagnostics.At(
                    new AgentRunConfigurationException(
                        "McpManifestNotFound",
                        path + ".path",
                        $"MCP manifest '{resolvedPath}' was not found."),
                    path + ".path",
                    reference.SourceLocations);

            manifests.Add(new ResolvedMcpManifestReference
            {
                Path = resolvedPath,
                SourceName = string.IsNullOrWhiteSpace(reference.SourceName)
                    ? $"mcp-manifest-{index + 1}"
                    : reference.SourceName,
                SourcePath = path,
                SourceLocations = reference.SourceLocations
            });
        }

        return new ResolvedAgentMcpConfig
        {
            Servers = configured.Servers.ToArray(),
            Manifests = manifests,
            AgentId = agentId
        };
    }

    /// <summary>Binds a configurable middleware's agent-level configuration and constructs it with its handle.</summary>
    private IAgentMiddleware CreateConfiguredMiddleware(Middleware.MiddlewareFactory factory, ConfigDefinition definition,
        System.Text.Json.JsonElement? document, object? configured, string path)
    {
        // A DI registration would be bypassed, because only the framework can supply the configuration handle.
        if (_serviceProvider?.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceProviderIsService))
                is Microsoft.Extensions.DependencyInjection.IServiceProviderIsService registrations &&
            registrations.IsService(factory.MiddlewareType))
            throw new AgentRunConfigurationException("middleware_config_conflict", path,
                $"Middleware '{definition.Identity}' takes IConfig<T> and is constructed by the framework; remove its DI registration.");
        var handle = (_harnessConfigurationCatalog ??= new(_builtAgentToken)).BindMiddleware(definition, document, configured, path);
        return factory.CreateWithConfig?.Invoke(handle)
            ?? throw new AgentRunConfigurationException("middleware_unresolved", path,
                $"Middleware '{definition.Identity}' has no generated configuration constructor.");
    }

    /// <summary>
    /// Resolves middlewares from config Middlewares list and adds them to _middlewares.
    /// Implements Config = Base, Builder = Override/Extend pattern:
    /// - Config middlewares are registered first (in order)
    /// - Builder calls can override (replace same type) or extend (add new type)
    /// Uses source-generated MiddlewareRegistry for AOT-compatible resolution.
    /// </summary>
    private void ResolveConfigMiddlewares()
    {
        if (_config.Middlewares == null || _config.Middlewares.Count == 0)
            return;

        var logger = _logger?.CreateLogger<AgentInstanceBuilder>();
        logger?.LogDebug("Resolving {Count} middlewares from config", _config.Middlewares.Count);
        var failures = new List<AgentRunConfigurationException>();

        for (var index = 0; index < _config.Middlewares.Count; index++)
        {
            var middlewareRef = _config.Middlewares[index];
            var path = $"middlewares[{index}]";

            // Try to resolve middleware from source-generated registry (AOT-safe)
            if (!_availableMiddlewares.TryGetValue(middlewareRef.Name, out var factory))
            {
                var error = new AgentRunConfigurationException(
                    "middleware_not_found",
                    path,
                    $"Middleware '{middlewareRef.Name}' is not registered. " +
                    "Ensure the package is loaded and the middleware declares its identity.");
                logger?.LogError(error, "Configured middleware {Name} was not found in the generated registry.", middlewareRef.Name);
                failures.Add(error);
                continue;
            }

            var middlewareType = factory.MiddlewareType;

            // Check if builder has an override for this type
            var overrideInstance = _middlewares.FirstOrDefault(middleware => middleware.GetType() == middlewareType);
            if (overrideInstance is not null)
            {
                if (middlewareRef.Config.HasValue)
                {
                    failures.Add(new AgentRunConfigurationException("middleware_config_conflict", path + ".config",
                        $"Middleware '{middlewareRef.Name}' has both configuration and a builder override."));
                    continue;
                }
                // Builder override takes precedence
                if (!_middlewares.Any(m => m.GetType() == middlewareType))
                {
                    _middlewares.Add(overrideInstance);
                }
                _configMiddlewareTypes.Add(middlewareType);
                logger?.LogDebug("Middleware '{Name}' overridden by builder", middlewareRef.Name);
                continue;
            }

            // Create middleware instance using AOT-safe resolution
            try
            {
                IAgentMiddleware? instance = null;

                if (factory.Config is { } definition)
                {
                    // Configurable middleware is always framework-constructed with its configuration handle.
                    instance = CreateConfiguredMiddleware(factory, definition, middlewareRef.Config, null, path);
                    logger?.LogDebug("Middleware '{Name}' constructed with its configuration", middlewareRef.Name);
                }
                else
                {
                    if (middlewareRef.Config.HasValue)
                        throw new AgentRunConfigurationException("middleware_config_not_supported", path + ".config",
                            $"Middleware '{middlewareRef.Name}' does not take configuration.");
                    if (_serviceProvider != null)
                        instance = _serviceProvider.GetService(middlewareType) as IAgentMiddleware;
                    instance ??= factory.CreateInstance?.Invoke();
                }

                if (instance != null)
                {
                    _middlewares.Add(instance);
                    _configMiddlewareTypes.Add(middlewareType);
                    logger?.LogDebug("Resolved middleware '{Name}' from config", middlewareRef.Name);
                }
                else if (factory.RequiresDI)
                {
                    var error = new AgentRunConfigurationException(
                        "middleware_unresolved",
                        path,
                        $"Middleware '{middlewareRef.Name}' could not be resolved. " +
                        $"Register '{middlewareType.FullName}' with services.AddTransient<{middlewareType.Name}>() or supply a supported constructor.",
                        expectedType: middlewareType);
                    logger?.LogError(error, "Configured middleware {Name} requires an unavailable dependency.", middlewareRef.Name);
                    failures.Add(error);
                }
                else
                {
                    var error = new AgentRunConfigurationException(
                        "middleware_unresolved",
                        path,
                        $"Middleware '{middlewareRef.Name}' could not be constructed from the generated registry.",
                        expectedType: middlewareType);
                    logger?.LogError(error, "Configured middleware {Name} could not be constructed.", middlewareRef.Name);
                    failures.Add(error);
                }
            }
            catch (AgentRunConfigurationException ex)
            {
                failures.Add(ex);
            }
            catch (Exception ex)
            {
                var error = new AgentRunConfigurationException(
                    "middleware_instantiation_failed",
                    path,
                    $"Middleware '{middlewareRef.Name}' failed while being constructed. See the inner exception for details.",
                    expectedType: middlewareType,
                    innerException: ex);
                logger?.LogError(ex, "Configured middleware {Name} failed while being constructed.", middlewareRef.Name);
                failures.Add(error);
            }
        }

        if (failures.Count > 0)
        {
            throw new AgentRunConfigurationException(
                "middleware_configuration_invalid",
                "middlewares",
                $"One or more configured middleware entries could not be resolved: " +
                string.Join(" ", failures.Select(static failure => $"{failure.Path}={failure.Code}: {failure.Message}")),
                innerException: new AggregateException(failures));
        }
    }

    /// <summary>The definition's logging, or the runtime's when the definition sets none.</summary>
    private LoggingMiddlewareOptions? EffectiveLogging => _config.Observability?.Logging ?? _runtime.Logging;

    private bool EffectiveSensitiveLogging => _config.Observability?.Logging is not null
        ? _config.Observability.EnableSensitiveLogging
        : _runtime.SensitiveLogging;

    private void RegisterLoggingLayers(bool enableSensitiveData)
    {
        if (_loggingLayersRegistered)
            return;
        _loggingLayersRegistered = true;

        // Derived from the definition's logging section for this build only; the definition is not changed.
        _derivedChatClientMiddleware.Add((client, services) =>
        {
            var loggerFactory = services?.GetService<ILoggerFactory>();
            if (loggerFactory == null || loggerFactory == NullLoggerFactory.Instance)
            {
                _logger?.CreateLogger<AgentInstanceBuilder>().LogWarning(
                    "Logging is enabled but ILoggerFactory is not registered in service provider. LLM-level logging will be skipped.");
                return client;
            }

            var loggingClient = new LoggingChatClient(
                client,
                loggerFactory.CreateLogger(typeof(LoggingChatClient)))
            {
                JsonSerializerOptions = AIJsonUtilities.DefaultOptions
            };
            return loggingClient;
        });

        var loggerFactory = _logger ?? _serviceProvider?.GetService<ILoggerFactory>();
        if (loggerFactory != null)
        {
            var loggingObserver = new LoggingEventObserver(
                loggerFactory.CreateLogger<LoggingEventObserver>(),
                enableSensitiveData);
            _eventSubscriptionFactories.Add(coordinator =>
                coordinator.Subscribe<AgentEvent>(
                    loggingObserver.HandleAsync,
                    new HPD.Events.EventSubscriptionOptions
                    {
                        OwnerScope = HPD.Events.EventOwnerScope.SameOwner
                    }));
        }
    }

    /// <summary>
    /// Builds the agent from its definition and the runtime's shared parts, and starts it. A failed build leaves
    /// nothing running: what the build created is disposed and the runtime's shared parts are untouched.
    /// </summary>
    /// <param name="cancellationToken">Cancels construction.</param>
    internal async Task<Agent> BuildAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _buildState, 1) != 0)
            throw new InvalidOperationException("An agent build runs once.");

        Agent? agent = null;
        try
        {
            ValidateHarnessEventModules();
            RegisterLiteralCredentials();

            // Communication tools are capabilities, not ambient framework tools. Parent is materialized into child
            // definitions automatically; standalone agents only get it when explicitly requested. AskUser is always
            // an explicit opt-in of the definition.
            if (_config.EnableParentCommunication == true)
                _config.WithToolHarness<ParentToolHarness>();
            if (_config.AllowUserQuestions)
                _config.WithToolHarness<QuestionToolHarness>();

            // The runtime's shared middleware reaches every agent it builds. A middleware the definition declares
            // supersedes the shared instance of the same type.
            var declared = DeclaredMiddlewareTypes(_config);
            var shared = _runtime.SharedMiddlewares
                .Where(middleware => !declared.Contains(middleware.GetType()))
                .ToList();
            _middlewares.AddRange(shared);
            // The runtime runs the shared middleware's start and stop hooks, once; the agent runs their turn hooks.
            _runtimeOptions.RuntimeOwnedMiddlewares =
                new HashSet<IAgentMiddleware>(_runtime.SharedMiddlewares, ReferenceEqualityComparer.Instance);

            if (_config.Goals is { Enabled: true } goals)
            {
                _goalMiddleware = new Goals.GoalMiddleware(goals, _runtime.HostServices);
                _config.WithToolHarness<Goals.AgentGoalToolHarness>();
            }
            if (_config.PlanMode is { Enabled: true } planMode)
            {
                _config.WithToolHarness<Planning.AgentPlanToolHarness>();
                _middlewares.Add(new Planning.AgentPlanAgentMiddleware(
                    planMode,
                    _logger?.CreateLogger<Planning.AgentPlanAgentMiddleware>()));
            }
            if (_config.ToolOutputs.ContentRetrievalEnabled)
                _config.WithToolHarness<ContentToolHarness>();
            ResolveDefinitionSkillSources();

            var buildData = await BuildDependenciesAsync(cancellationToken).ConfigureAwait(false);
            await RegisterCodeSubAgentsAsync(buildData, cancellationToken).ConfigureAwait(false);

            // Resolve config middlewares before auto-middleware registration.
            ResolveConfigMiddlewares();
            ActivateRegisteredFeatures();
            RegisterAutoMiddleware(buildData);
            agent = CreateAgent(buildData);

            // An agent's lifetime is its runtime's: building starts it and the runtime's disposal stops it.
            await agent.StartAsync(_runtime.RuntimeRunConfig, cancellationToken).ConfigureAwait(false);
            return agent;
        }
        catch (Exception buildFailure)
        {
            var cleanupFailures = new List<Exception>();
            async ValueTask Cleanup(object? value)
            {
                try { await DisposeBuilderOwnedAsync(value).ConfigureAwait(false); }
                catch (Exception ex) { cleanupFailures.Add(ex); }
            }
            if (agent is not null)
                await Cleanup(agent).ConfigureAwait(false);
            else
                await Cleanup(_harnessOwnerLifetime).ConfigureAwait(false);
            if (cleanupFailures.Count > 0)
                throw new AggregateException("Agent construction and rollback failed.", new[] { buildFailure }.Concat(cleanupFailures));
            throw;
        }
    }

    /// <summary>
    /// Registers the definition's literal credentials (<see cref="ExplicitApiKeyProviderAuthentication"/> created from a
    /// literal) in the runtime's process-local secret registry under their registration names.
    /// </summary>
    private void RegisterLiteralCredentials()
    {
        foreach (var authentication in AgentConfigCopies.LiteralCredentials(_config))
            _runtime.SecretRegistry.RegisterLiteral(authentication);
    }


    private static async ValueTask DisposeBuilderOwnedAsync(object? value)
    {
        if (value is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else
            (value as IDisposable)?.Dispose();
    }

    /// <summary>Checks that the runtime's event composition contains every event module the definition's harnesses require.</summary>
    private void ValidateHarnessEventModules()
    {
        var composition = _runtimeOptions.EventComposition!;
        foreach (var factory in GetDefinitionHarnessFactories())
        {
            var requiredModules = (factory.RequiredEventModules ?? [])
                .Concat(factory.EventModule is null ? [] : [factory.EventModule])
                .DistinctBy(module => module.ModuleId, StringComparer.Ordinal)
                .ToArray();
            foreach (var requiredModule in requiredModules)
            {
                var selectedModule = composition.Fragments.FirstOrDefault(fragment =>
                    StringComparer.Ordinal.Equals(fragment.ModuleId, requiredModule.ModuleId));
                if (selectedModule is null || !EventModulesAreEquivalent(selectedModule, requiredModule))
                {
                    throw new InvalidOperationException(
                        $"ToolHarness '{factory.Name}' requires event module '{requiredModule.ModuleId}', " +
                        "but the selected application event composition does not contain that exact fragment.");
                }
            }
        }
    }

    private static bool EventModulesAreEquivalent(
        AgentEventModuleFragment selected,
        AgentEventModuleFragment required)
    {
        if (!StringComparer.Ordinal.Equals(selected.ModuleId, required.ModuleId))
            return false;
        var selectedEvents = selected.Events
            .OrderBy(static descriptor => descriptor.Discriminator, StringComparer.Ordinal)
            .ToArray();
        var requiredEvents = required.Events
            .OrderBy(static descriptor => descriptor.Discriminator, StringComparer.Ordinal)
            .ToArray();
        return selectedEvents.Length == requiredEvents.Length &&
            selectedEvents.Zip(requiredEvents).All(static pair =>
                pair.First.EventType == pair.Second.EventType &&
                StringComparer.Ordinal.Equals(pair.First.Discriminator, pair.Second.Discriminator) &&
                pair.First.RequiresDurable == pair.Second.RequiresDurable &&
                StringComparer.Ordinal.Equals(pair.First.ModuleId, pair.Second.ModuleId));
    }

    private void ValidateRetryExclusions(IReadOnlyList<AIFunction> functions)
    {
        var exclusions = _config.Resilience?.Retry?.FunctionRetries.Exclude;
        if (exclusions is null)
            return;

        var functionNames = functions
            .Select(static function => function.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var selector in exclusions.Functions)
        {
            if (!functionNames.Contains(selector))
            {
                throw new InvalidOperationException(
                    $"resilience.retry.functionRetries.exclude.functions contains unknown function '{selector}'.");
            }
        }

        var harnessNames = functions
            .Select(static function =>
                function.AdditionalProperties?.TryGetValue("ToolHarnessName", out var value) == true
                    ? value as string
                    : null)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var selector in exclusions.Harnesses)
        {
            if (!harnessNames.Contains(selector))
            {
                throw new InvalidOperationException(
                    $"resilience.retry.functionRetries.exclude.harnesses contains unknown harness '{selector}'.");
            }
        }

        for (var index = 0; index < exclusions.Actions.Count; index++)
        {
            var selector = exclusions.Actions[index];
            var candidates = functions
                .Where(function => string.Equals(
                    function.Name,
                    selector.Function,
                    StringComparison.Ordinal))
                .ToArray();
            if (candidates.Length == 0)
            {
                throw new InvalidOperationException(
                    $"resilience.retry.functionRetries.exclude.actions[{index}] references unknown function '{selector.Function}'.");
            }
            if (candidates.Length > 1)
            {
                throw new InvalidOperationException(
                    $"resilience.retry.functionRetries.exclude.actions[{index}] references ambiguous function '{selector.Function}'.");
            }
            if (candidates[0] is not HPDAIFunctionFactory.HPDAIFunction function ||
                function.OperationContract?.Actions.ContainsKey(selector.Action) != true)
            {
                throw new InvalidOperationException(
                    $"resilience.retry.functionRetries.exclude.actions[{index}] references unknown action '{selector.Function}.{selector.Action}'.");
            }
        }
    }

    private void ValidatePermissionEventAuthority(IEnumerable<AIFunction> functions)
    {
        var codec = _runtimeOptions.EventComposition?.Codec
            ?? throw new InvalidOperationException("Permission descriptor validation requires an event composition.");
        var validated = new HashSet<string>(StringComparer.Ordinal);
        var authorities = new Dictionary<string, PermissionAuthorityOwner>(StringComparer.Ordinal);
        foreach (var function in functions.OfType<HPDAIFunctionFactory.HPDAIFunction>())
        {
            var declarations = new List<(string Label, AIFunctionPermissionDeclaration Declaration)>();
            if (function.HPDOptions.FunctionPermission is { } functionPermission)
                declarations.Add((function.Name, functionPermission));
            if (function.HPDOptions.OperationContract is { } contract)
                declarations.AddRange(contract.Actions.Select(action =>
                    ($"{function.Name}/{action.Key}", action.Value.Permission)));

            foreach (var (label, declaration) in declarations)
            {
                ValidatePermissionAuthorityText(declaration.Authority, declaration.Source);
                if (!declaration.RequiresPermission)
                {
                    if (declaration.PolicyDescriptorId is not null)
                        throw new AgentRunConfigurationException(
                            "PermissionDescriptorInvalid",
                            declaration.Authority,
                            $"Permission authority '{declaration.Authority}' disables permission but declares a policy or interaction.");
                    continue;
                }
                PermissionAuthorityOwner owner = new(function.Name, IsMcpSource(declaration.Source));
                if (authorities.TryGetValue(declaration.Authority, out var existing))
                {
                    if (!StringComparer.Ordinal.Equals(existing.FunctionName, owner.FunctionName) ||
                        existing.IsMcp != owner.IsMcp)
                    {
                        throw new AgentRunConfigurationException(
                            owner.IsMcp || existing.IsMcp
                                ? "McpPermissionAuthorityInvalid"
                                : "PermissionDescriptorInvalid",
                            declaration.Authority,
                            $"Permission authority '{declaration.Authority}' is shared by functions '{existing.FunctionName}' and '{owner.FunctionName}'.");
                    }
                }
                else
                {
                    authorities.Add(declaration.Authority, owner);
                }

                if (declaration.PolicyDescriptorId is { } policyId)
                {
                    if (!_permissionDescriptorCatalog.TryGet(policyId, out var policy) ||
                        policy.PolicyFactory is null)
                        throw new AgentRunConfigurationException(
                            IsMcpSource(declaration.Source)
                                ? "McpPermissionPolicyUnknown"
                                : "PermissionCatalogUnavailable",
                            declaration.Authority,
                            $"Permission policy descriptor '{policyId}' is not installed.");
                }


            }
        }
    }

    private static bool IsMcpSource(PermissionDeclarationSource source) =>
        source is PermissionDeclarationSource.AgentConfig or PermissionDeclarationSource.ToolOverride;

    private static void ValidatePermissionAuthorityText(
        string authority,
        PermissionDeclarationSource source)
    {
        if (string.IsNullOrWhiteSpace(authority) ||
            !string.Equals(authority, authority.Trim(), StringComparison.Ordinal) ||
            authority.Any(char.IsControl) ||
            System.Text.Encoding.UTF8.GetByteCount(authority) > 512)
            throw new AgentRunConfigurationException(
                IsMcpSource(source)
                    ? "McpPermissionAuthorityInvalid"
                    : "PermissionDescriptorInvalid",
                authority,
                "Permission authority must be canonical, non-empty, control-free, and at most 512 UTF-8 bytes.");
    }

    private sealed record PermissionAuthorityOwner(string FunctionName, bool IsMcp);

    private void ValidatePermissionMiddlewareAvailability(IEnumerable<AITool> tools)
    {
        var functions = tools.OfType<AIFunction>().ToArray();
        foreach (var function in functions)
        {
            if (function is DelegatingAIFunction or ApprovalRequiredAIFunction)
                throw new InvalidOperationException("UnsupportedFunctionWrapper: normalize the underlying function.");
            if (function is not HPDAIFunctionFactory.HPDAIFunction)
                throw new InvalidOperationException("UnsupportedFunctionPermissionStatus: import the function with explicit host permission status.");
        }
        // A function activation intentionally shares its name with the hidden function it reveals.
        // Visibility filtering ensures only one form reaches the model in a given turn.
        var duplicateNames = functions
            .Where(function =>
                !TryGetCapabilityMetadata(function, out var metadata) ||
                metadata.Kind != HPDCapabilityKind.FunctionActivation)
            .GroupBy(function => function.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        if (duplicateNames.Length > 0)
            throw new InvalidOperationException(
                $"Function names must uniquely identify registered capabilities: {string.Join(", ", duplicateNames)}.");
        if (_middlewares.OfType<PermissionMiddleware>().Count() > 1)
            throw new InvalidOperationException("Duplicate permission enforcement middleware.");
        HPD.Agent.Permissions.PermissionOverrideRegistry.ValidateFunctions(_config.Permissions?.Overrides, functions);
        var governed = tools
            .OfType<HPDAIFunctionFactory.HPDAIFunction>()
            .Any(static function =>
                function.HPDOptions.FunctionPermission?.RequiresPermission == true ||
                function.HPDOptions.OperationContract?.Actions.Values.Any(
                    static action => action.Permission.RequiresPermission) == true);
        if (governed && !_middlewares.OfType<PermissionMiddleware>().Any())
            throw new AgentRunConfigurationException(
                "PermissionMiddlewareMissing",
                "permissions",
                "The agent contains permission-governed capabilities but no framework PermissionMiddleware.");
    }

    private async Task RegisterCodeSubAgentsAsync(
        AgentBuildDependencies buildData,
        CancellationToken cancellationToken)
    {
        var declarations = SubAgentAvailabilityMiddleware.ReadActions(buildData.MergedOptions?.Tools ?? []);
        foreach (var declaration in declarations)
        {
            var definition = declaration.Definition;
            if (definition.Configuration is StoredAgentConfiguration)
            {
                // A stored subagent runs a definition already in the agent store; a missing id fails the build.
                _ = await _runtimeOptions.AgentStore!.LoadAsync(definition.AgentId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Stored subagent definition '{definition.AgentId}' was not found.");
                continue;
            }

            // Harness subagents are code-owned: the runtime builds them from this definition when
            // they are needed, and nothing is written to the agent store.
            var config = definition.Configuration switch
            {
                SuppliedAgentConfiguration supplied => supplied.Config.Clone(),
                ParentAgentConfiguration => _config.Clone(),
                _ => throw new ArgumentOutOfRangeException(nameof(definition.Configuration))
            };
            config.EnableParentCommunication ??= true;
            _runtime.Catalog.RegisterCode(definition.AgentId, config, declaration.CapabilityId.Value);
        }
    }

    /// <summary>Maps a definition's middleware references to the types the middleware registry builds for them.</summary>
    private HashSet<Type> DeclaredMiddlewareTypes(AgentConfig config)
    {
        var types = new HashSet<Type>();
        foreach (var reference in config.Middlewares ?? [])
            if (_availableMiddlewares.TryGetValue(reference.Name, out var factory))
                types.Add(factory.MiddlewareType);
        return types;
    }

    /// <summary>
    /// Reads the skill sources of the definition's harness references: code-supplied sources, selectors against
    /// the runtime's content-backed skill store, and explicit stores. Every agent built from the definition reads
    /// the same sources.
    /// </summary>
    private void ResolveDefinitionSkillSources()
    {
        LoadGeneratedRegistries();
        var stored = new List<(string Owner, IContentBackedSkillStore? Store, SkillQuery Query)>();
        foreach (var reference in _config.ToolHarnesses)
        {
            // An unregistered harness fails later, at its configuration path, when harnesses are resolved.
            if (!_availableToolHarnesses.TryGetValue(reference.Name, out var factory))
                continue;
            var owner = factory.ActivationIdentity;
            if (reference.SkillSources is { Count: > 0 } sources)
            {
                if (!_skillSources.TryGetValue(owner, out var ownerSources))
                    _skillSources[owner] = ownerSources = [];
                ownerSources.AddRange(sources);
            }
            foreach (var query in reference.StoredSkills ?? [])
                stored.Add((owner, null, query ?? new SkillQuery()));
            foreach (var source in reference.SkillStores ?? [])
                stored.Add((owner, source.Store, source.Query));
        }
        if (stored.Count == 0)
            return;

        _skillStore ??= _serviceProvider?.GetService<ISkillStore>();
        var resolved = new List<(string Owner, IContentBackedSkillStore Store, SkillQuery Query)>();
        foreach (var (owner, explicitStore, query) in stored)
        {
            var store = explicitStore ?? _skillStore as IContentBackedSkillStore
                ?? throw new InvalidOperationException(
                    $"Toolharness '{owner}' requested stored skills, but no content-backed ISkillStore is configured. " +
                    "Call WithSkillStore(...), register IContentBackedSkillStore/ISkillStore in DI, or use AddSkillSource(...).");
            resolved.Add((owner, store, query));
        }

        foreach (var attachment in resolved.Where(item => item.Query.IsUnfiltered))
        {
            var conflictingOwner = resolved.FirstOrDefault(item =>
                !string.Equals(item.Owner, attachment.Owner, StringComparison.Ordinal) &&
                ReferenceEquals(item.Store, attachment.Store) &&
                item.Query.IsUnfiltered).Owner;
            if (conflictingOwner is not null)
                throw new InvalidOperationException(
                    $"Stored skill store is attached without a selector to both '{attachment.Owner}' and " +
                    $"'{conflictingOwner}'. Use SkillQuery.ByIds(...), SkillQuery.WithTag(...), or another " +
                    "filtered query so each harness selects its intended skills.");
        }

        foreach (var (owner, store, query) in resolved)
        {
            if (!_skillSources.TryGetValue(owner, out var sources))
                _skillSources[owner] = sources = [];
            sources.Add(new ContentStoreSkillSource(store, store.ContentStore, query));
        }
    }

    /// <summary>
    /// Registers all auto-middleware (error handling, compaction, tool Collapsing, etc).
    /// Called by both sync and async build paths to eliminate code duplication.
    /// </summary>
    private Goals.GoalMiddleware? _goalMiddleware;

    /// <summary>
    /// Builds the middleware the agent's definition implies: PII protection, the iteration safety limits,
    /// retry, and the function timeout. Every agent the runtime builds goes through here, so a definition from
    /// code, a file, the store, or Studio gets the same parts, and the parts of one agent never run for another.
    /// The agent's own instance supersedes a shared runtime instance of the same type.
    /// </summary>
    private void RegisterDefinitionMiddleware()
    {
        var derived = new List<IAgentMiddleware>();
        var resilience = _config.Resilience;

        // PII protection runs first so no other middleware observes unprotected content.
        if (_config.Privacy?.PII is { } pii)
        {
            var middleware = new PIIMiddleware
            {
                EmailStrategy = pii.EmailStrategy,
                CreditCardStrategy = pii.CreditCardStrategy,
                SSNStrategy = pii.SSNStrategy,
                PhoneStrategy = pii.PhoneStrategy,
                IPAddressStrategy = pii.IPAddressStrategy,
                ApplyToInput = pii.ApplyToInput,
                ApplyToOutput = pii.ApplyToOutput,
                ApplyToToolResults = pii.ApplyToToolResults,
                ExternalDetector = _config.Privacy.ExternalPIIDetector
            };
            foreach (var detector in pii.CustomDetectors)
            {
                middleware.AddCustomDetector(
                    detector.Name,
                    detector.Pattern,
                    detector.Strategy,
                    detector.Replacement);
            }
            derived.Add(middleware);
        }
        if (resilience?.CircuitBreaker is { } circuitBreaker)
        {
            derived.Add(new CircuitBreakerMiddleware
            {
                MaxConsecutiveCalls = circuitBreaker.MaxConsecutiveCalls,
                TerminationMessageTemplate = circuitBreaker.TerminationMessageTemplate
            });
        }
        if (resilience?.ConsecutiveErrors is { } consecutive)
        {
            derived.Add(new ErrorTrackingMiddleware
            {
                MaxConsecutiveErrors = consecutive.MaxConsecutiveErrors,
                TerminationMessageTemplate = consecutive.TerminationMessageTemplate
            });
        }
        if (resilience?.TotalErrors is { } total)
        {
            derived.Add(new TotalErrorThresholdMiddleware
            {
                MaxTotalErrors = total.MaxTotalErrors,
                TerminationMessageTemplate = total.TerminationMessageTemplate,
                CustomErrorDetector = resilience.ErrorDetector
            });
        }
        // Retry wraps the timeout so each attempt is timed independently.
        if (resilience?.Retry is { } retry)
        {
            derived.Add(new RetryMiddleware(retry)
            {
                FunctionCustomRetryStrategy = resilience.FunctionRetryStrategy,
                ModelCustomRetryStrategy = resilience.ModelRetryStrategy
            });
        }
        if (resilience?.FunctionTimeout is { } timeout)
            derived.Add(new Middleware.Function.FunctionTimeoutMiddleware(timeout));

        if (derived.Count > 0)
        {
            var derivedTypes = derived.Select(static middleware => middleware.GetType()).ToHashSet();
            _middlewares.RemoveAll(middleware => derivedTypes.Contains(middleware.GetType()));
            _middlewares.InsertRange(0, derived);
        }

        if (EffectiveLogging is not null)
            RegisterLoggingLayers(EffectiveSensitiveLogging);
    }

    private void RegisterAutoMiddleware(AgentBuildDependencies buildData)
    {
        // Capture builder registrations in host-owned runtime state for the Collapsing manager.
        _runtimeOptions.ExplicitlyRegisteredToolHarnesses = _explicitlyRegisteredToolHarnesses
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

        // NOTE: ContinuationPermissionMiddleware is NO LONGER auto-registered.
        // To enable iteration limits with user permission requests, explicitly call:
        //   agentBuilder.WithMiddleware(new ContinuationPermissionMiddleware(maxIterations: 15))
        // This gives users full control over whether to ask for permission at iteration limits.

        // One content lifecycle owns attachment publication and provider-boundary materialization.
        _middlewares.Add(new Middleware.ContentLifecycleMiddleware(_contentStore));

        // Register ImageMiddleware ALWAYS with default PassThrough strategy
        // Allows images to flow to vision models without processing
        // Users can override with .WithImageHandling() for custom strategies (OCR, Description, etc.)
        _middlewares.Add(_config.ImageHandling is { } imageHandling
            ? new Middleware.Image.ImageMiddleware(imageHandling.CreateStrategy(), imageHandling.Options)
            : new Middleware.Image.ImageMiddleware(new Middleware.Image.PassThroughImageStrategy()));

        RegisterDefinitionMiddleware();

        //
        // AUTO-REGISTER FUNCTION-LEVEL MIDDLEWARE
        //
        // These are registered in execution order (first = outermost):
        // - RetryMiddleware wraps timeout (retry the entire timeout operation)
        // - FunctionTimeoutMiddleware wraps execution (timeout individual attempts)

        // Retry behavior is explicit. Configuration supplies policy, but a positive budget
        // does not install middleware or grant replay eligibility.
        foreach (var retryMiddleware in _middlewares.OfType<RetryMiddleware>())
            retryMiddleware.UseProviderErrorHandler(buildData.ErrorHandler);

        // Register ErrorFormattingMiddleware ALWAYS (security boundary)
        // This sanitizes error messages to prevent exposing sensitive information to LLM
        // Even if ErrorHandling config is null, use default (secure) settings
        if (!_middlewares.OfType<Middleware.Function.ErrorFormattingMiddleware>().Any())
        {
            _middlewares.Add(new Middleware.Function.ErrorFormattingMiddleware(
                _config.ErrorHandling ?? new ErrorHandlingConfig(),
                buildData.ErrorHandler));
        }

        ToolHarnessExecutionMiddleware? toolHarnessExecution = null;
        ToolHarnessCatalog? selectedHarnessCatalog = null;
        if (buildData.MergedOptions?.Tools != null)
        {
            selectedHarnessCatalog = CreateSelectedHarnessCatalog();
            if (selectedHarnessCatalog.Count > 0)
            {
                toolHarnessExecution = new ToolHarnessExecutionMiddleware(
                    buildData.MergedOptions.Tools,
                    selectedHarnessCatalog,
                    _toolHarnessMiddlewareOverrides,
                    _logger?.CreateLogger<ToolHarnessExecutionMiddleware>());
            }
        }

        // Register ContainerMiddleware if enabled.
        // This unified middleware handles all container operations:
        // - Tool visibility filtering (collapsing)
        // -SystemPrompt injection
        // - Expansion detection
        // - Ephemeral result filtering
        if (_config.Collapsing?.Enabled == true && buildData.MergedOptions?.Tools != null)
        {
            var containerLogger = _logger?.CreateLogger<ContainerMiddleware>();
            var containerMiddleware = new ContainerMiddleware(
                buildData.MergedOptions.Tools,
                _explicitlyRegisteredToolHarnesses.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
                selectedHarnessCatalog,
                toolHarnessExecution,
                _config.Collapsing,
                _config.Skills,
                containerLogger);
            _middlewares.Add(containerMiddleware);

            // NOTE: ContainerErrorRecoveryMiddleware has been consolidated into ContainerMiddleware.
            // The Smart Recovery functionality (hidden items, qualified names) is now integrated
            // directly into ContainerMiddleware's BeforeToolExecutionAsync method.
        }

        if (toolHarnessExecution is not null)
            _middlewares.Add(toolHarnessExecution);

        // Register ClientToolMiddleware automatically
        // This enables Client-defined tools without explicit configuration.
        // It's a no-op if no Client ToolHarnesses are registered via AgentClientInput.
        // Users can override with WithClientTools() to customize config.
        if (!_middlewares.Any(m => m is ClientTools.ClientToolMiddleware))
        {
            _middlewares.Add(new ClientTools.ClientToolMiddleware());
        }

        // Compaction observes the model-visible result produced by framework input mutators.
        // It remains ordinary iteration middleware; registration order supplies the boundary.
        if (_config.Compaction is not null)
        {
            _middlewares.Add(new CompactionMiddleware
            {
                Config = _config.Compaction
            });
        }

        // Run after every framework tool-list mutator so unavailable thread-native
        // subagents cannot be reintroduced by collapsing or client-tool projection.
        if (buildData.MergedOptions?.Tools is not null)
            _middlewares.Add(new SubAgentAvailabilityMiddleware(
                buildData.MergedOptions.Tools,
                _config.Collapsing?.Enabled == true,
                _config.Collapsing?.NeverCollapse));

        _middlewares.Add(new ParentCommunicationMiddleware());
        if (_goalMiddleware is not null)
            _middlewares.Add(_goalMiddleware);

        // Register LoggingMiddleware LAST (if enabled via WithLogging())
        // This ensures it logs the FINAL state after all other middleware have run
        if (EffectiveLogging is { } loggingOptions)
        {
            var loggingMiddleware = new LoggingMiddleware(
                _logger ?? _serviceProvider?.GetService<ILoggerFactory>(),
                loggingOptions);
            _middlewares.Add(loggingMiddleware);
        }
    }

    /// <summary>
    /// Creates the final Agent instance with all registered middleware and configuration.
    /// Shared by both sync and async build paths to eliminate code duplication.
    /// </summary>
    private Agent CreateAgent(AgentBuildDependencies buildData)
    {
        ValidatePermissionMiddlewareAvailability(buildData.MergedOptions?.Tools ?? []);
        var identityCollision = _selectedToolHarnessFactories
            .GroupBy(static factory => factory.ActivationIdentity, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Select(factory => factory.ToolHarnessType).Distinct().Skip(1).Any());
        if (identityCollision is not null)
            throw new InvalidOperationException(
                $"ToolHarness stable identity collision '{identityCollision.Key}' was produced by: " +
                string.Join(", ", identityCollision.Select(static factory => factory.ToolHarnessType.FullName)));

        var agentResources = new AgentResourceRegistry(
            _selectedToolHarnessFactories.SelectMany(static factory => factory.AgentResources ?? []));
        var agent = new Agent(
            _runtime,
            _config!,
            buildData.MergedOptions,
            _functionToToolHarnessMap,
            _functionToSkillMap,
            _middlewares.Concat(agentResources.Resources.Values.OfType<IAgentMiddleware>()).ToList(),
            _serviceProvider,
            _eventSubscriptionFactories,
            _providerRegistry,
            _stateFactories,
            buildData.OwnedHttpClients,
            buildData.ClientSet,
            agentResources,
            _runtimeOptions,
            _derivedChatClientMiddleware);
        if (_capabilityCatalog is not null)
            agent.SetCapabilityCatalog(
                _capabilityCatalog,
                _skillSources.SelectMany(pair => pair.Value.Select(source => (
                    Source: source,
                    Context: new SkillSourceContext(_config.Name, pair.Key, null, _serviceProvider)))),
                _ownedCapabilitySources);
        agent.SetToolHarnessInspections(InspectSelectedHarnesses());
        agent.SetHarnessConfigurationCatalog(_harnessConfigurationCatalog ?? new(_builtAgentToken));
        agent.SetHarnessOwnerLifetime(_harnessOwnerLifetime);
        agent.SetSubAgentDeclarationCatalog(_subAgentDeclarationCatalog);
        return agent;
    }

    private void ActivateRegisteredFeatures()
    {
        foreach (var activate in AgentFeatureActivatorRegistry.Snapshot())
        {
            activate(this);
        }
    }

    private async Task<AgentToolBuildResult> BuildToolOptionsAsync(CancellationToken cancellationToken)
    {
        //
        // RESOLVE CONFIG HARNESS (Phase: Config Serialization)
        //
        // Resolve toolharnesses from config before creating functions.
        // This enables the Config = Base, Builder = Override/Extend pattern.
        ResolveConfigToolHarnesses();
        ResolveConfiguredMcpSources();
        var collapseValidationFactories = _selectedToolHarnessFactories.ToList();
        foreach (var registration in _instanceRegistrations)
        {
            if (_availableToolHarnesses.TryGetValue(registration.ToolTypeName, out var factory))
                collapseValidationFactories.Add(factory);
        }
        FunctionCollapseSelectorResolver.Validate(
            _config.Collapsing.NeverCollapseFunctions,
            collapseValidationFactories);

        //
        // CREATE ToolHarness FUNCTIONS (AOT-Compatible - Zero Reflection in Hot Path)
        //
        // All ToolHarnesses are registered via the catalog (ToolRegistry.All) using direct delegate calls.
        // Instance-based ToolHarnesses (requiring DI) use their own direct delegate calls.
        // No reflection fallback - the catalog is required.
        var toolFunctions = CreateFunctionsFromCatalog();
        ValidatePermissionEventAuthority(toolFunctions.Concat(
            (_config.Functions ?? [])));
        var staticFunctions = toolFunctions.ToArray();
        var staticMetadata = staticFunctions
            .Where(function => TryGetCapabilityMetadata(function, out _))
            .ToDictionary(function => function, function => GetCapabilityMetadata(function));
        var initialRevision = await BuildMaterializedCapabilityRevisionAsync(
            0,
            staticFunctions,
            staticMetadata,
            cancellationToken).ConfigureAwait(false);
        toolFunctions = initialRevision.Snapshot.Functions.Concat(staticFunctions.Where(function =>
            !TryGetCapabilityMetadata(function, out _))).ToList();
        var refreshBaseFunctions = staticFunctions.ToList();

        var typedSkillFunctions = toolFunctions.Where(function =>
            function.AdditionalProperties?.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey,
                out var value) == true && value is HPDCapabilityMetadata).ToArray();
        if (typedSkillFunctions.Length > 0)
            _ = CapabilityGraph.CreateFromFunctions(typedSkillFunctions);

        // Middleware out container functions if Collapsing is disabled.
        // Container functions are only needed when Collapsing is enabled for the two-turn expansion flow.
        if (_config.Collapsing?.Enabled != true)
        {
            var containerIds = toolFunctions
                .Where(function => TryGetCapabilityMetadata(function, out var metadata) &&
                    metadata.Kind is
                        HPDCapabilityKind.SkillActivation or
                        HPDCapabilityKind.ToolHarnessActivation or
                        HPDCapabilityKind.FunctionActivation)
                .Select(function => GetCapabilityMetadata(function).Id)
                .ToHashSet();
            if (containerIds.Count > 0)
            {
                foreach (var function in toolFunctions)
                {
                    if (!TryGetCapabilityMetadata(function, out var metadata) ||
                        metadata.ParentContainerIds.IsDefaultOrEmpty)
                        continue;
                    var parents = metadata.ParentContainerIds
                        .Where(parent => !containerIds.Contains(parent))
                        .ToImmutableArray();
                    if (parents.Length != metadata.ParentContainerIds.Length)
                        SetCapabilityMetadata(function, metadata with { ParentContainerIds = parents });
                }
            }
            toolFunctions = toolFunctions.Where(function =>
            {
                var legacyContainer = function.AdditionalProperties?.TryGetValue("IsContainer", out var value) == true &&
                    value is bool isContainer && isContainer;
                var typedContainer = function.AdditionalProperties?.TryGetValue(
                        HPDCapabilityMetadata.AdditionalPropertiesKey,
                        out var metadataValue) == true &&
                    metadataValue is HPDCapabilityMetadata metadata &&
                    metadata.Kind is
                        HPDCapabilityKind.SkillActivation or
                        HPDCapabilityKind.ToolHarnessActivation or
                        HPDCapabilityKind.FunctionActivation;
                return !legacyContainer && !typedContainer;
            }).ToList();
        }

        // Note: Old SkillDefinition-based skills have been removed in favor of type-safe Skill class.
        // Skills are now registered via ToolHarnesses and auto-discovered by the source generator.

        // Convert OpenAPI declarations into refreshable, revision-owned capability sources.
        if (_openApiSources.Count > 0)
        {
            if (s_openApiLoader == null)
                throw new InvalidOperationException(
                    "OpenAPI sources were registered but HPD-Agent.OpenApi is not loaded. " +
                    "Add a reference to HPD-Agent.OpenApi.");

            foreach (var source in _openApiSources)
            {
                var sourceId = CapabilitySourceId.Create(
                    $"openapi:{source.ParentContainer ?? "standalone"}:{source.Name}");
                AddBuildCapabilitySource(new AgentCapabilitySourceRegistration(
                    new OpenApiCapabilitySourceFactory(sourceId, source, s_openApiLoader, _logger),
                    CapabilitySourceInitialLoadPolicy.Required,
                    CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood));
            }
        }

        var loadedCapabilitySources = new List<(
            AgentCapabilitySourceRegistration Registration,
            IAgentCapabilitySource Source)>();
        var sourceRevisionOwners = new List<ICapabilitySourceRevisionOwner>();
        var sourceOwnedFunctions = new HashSet<AIFunction>(ReferenceEqualityComparer.Instance);
        foreach (var registration in _capabilitySourceRegistrations
            .OrderBy(static registration => registration.Factory.Id.Value, StringComparer.Ordinal))
        {
            ValidateCapabilitySourceRegistration(registration);
            IAgentCapabilitySource? source = null;
            ICapabilitySourceRevisionOwner? loadedOwner = null;
            try
            {
                source = await RunCapabilitySourceStageAsync(
                    token => registration.Factory.CreateAsync(_serviceProvider, token),
                    registration.LoadTimeout,
                    cancellationToken).ConfigureAwait(false);
                if (source.Id != registration.Factory.Id)
                    throw new InvalidOperationException(
                        $"Capability source factory '{registration.Factory.Id}' created source '{source.Id}'.");
                if (registration.InitialLoadPolicy == CapabilitySourceInitialLoadPolicy.Deferred)
                {
                    loadedOwner = new MaterializedCapabilityRevisionOwner(
                        source.Id,
                        CapabilitySourceRevision.Create(0),
                        []);
                }
                else
                {
                    var loaded = await RunCapabilitySourceStageAsync(
                        token => source.LoadAsync(new CapabilityLoadContext(0, _serviceProvider), token),
                        registration.LoadTimeout,
                        cancellationToken).ConfigureAwait(false);
                    loadedOwner = loaded.Owner;
                }
                if (loadedOwner.SourceId != source.Id)
                    throw new InvalidOperationException(
                        $"Capability source '{source.Id}' returned owner '{loadedOwner.SourceId}'.");
                loadedCapabilitySources.Add((registration, source));
                _ownedCapabilitySources.Add(source);
                sourceRevisionOwners.Add(loadedOwner);
                toolFunctions.AddRange(loadedOwner.Snapshot.Functions);
                foreach (var function in loadedOwner.Snapshot.Functions)
                    sourceOwnedFunctions.Add(function);
                loadedOwner = null;
            }
            catch when (registration.InitialLoadPolicy == CapabilitySourceInitialLoadPolicy.Optional &&
                !cancellationToken.IsCancellationRequested)
            {
                if (loadedOwner is not null)
                    await loadedOwner.DisposeAsync().ConfigureAwait(false);
                if (source is not null)
                    await source.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                if (loadedOwner is not null)
                    await loadedOwner.DisposeAsync().ConfigureAwait(false);
                if (source is not null)
                    await source.DisposeAsync().ConfigureAwait(false);
                foreach (var owner in sourceRevisionOwners)
                    await owner.DisposeAsync().ConfigureAwait(false);
                foreach (var (_, createdSource) in loadedCapabilitySources)
                {
                    _ownedCapabilitySources.Remove(createdSource);
                    await createdSource.DisposeAsync().ConfigureAwait(false);
                }
                sourceRevisionOwners.Clear();
                loadedCapabilitySources.Clear();
                throw;
            }
        }

        try
        {
            ValidatePermissionEventAuthority(toolFunctions);
            ValidateRetryExclusions(toolFunctions);
            NormalizeCapabilityMetadata(toolFunctions);
            _ = CapabilityGraph.CreateFromFunctions(toolFunctions);
        }
        catch (CapabilityGraphValidationException error)
        {
            await DisposeCapabilitySourcesAfterFailedBuildAsync(
                sourceRevisionOwners,
                loadedCapabilitySources).ConfigureAwait(false);
            if (HasMcpCapability(toolFunctions) &&
                error.Message.StartsWith("Duplicate capability ID", StringComparison.Ordinal))
                throw new AgentRunConfigurationException(
                    "McpServerNameConflict", "mcp", error.Message, innerException: error);
            if (HasMcpCapability(toolFunctions) &&
                error.Message.StartsWith("Duplicate model-facing capability name", StringComparison.Ordinal))
                throw new AgentRunConfigurationException(
                    "McpToolNameConflict", "mcp", error.Message, innerException: error);
            throw;
        }
        catch
        {
            await DisposeCapabilitySourcesAfterFailedBuildAsync(
                sourceRevisionOwners,
                loadedCapabilitySources).ConfigureAwait(false);
            throw;
        }

        NormalizeCapabilityMetadata(refreshBaseFunctions);
        var refreshBaseMetadata = refreshBaseFunctions
            .Where(function => TryGetCapabilityMetadata(function, out _))
            .ToDictionary(function => function, function => GetCapabilityMetadata(function));
        var publishedRevision = new MaterializedCapabilityRevisionOwner(
            CapabilitySourceId.Create("agent.materialized"),
            CapabilitySourceRevision.Create(0),
            toolFunctions.Where(function =>
                !sourceOwnedFunctions.Contains(function) && TryGetCapabilityMetadata(function, out _)));
        var initialOwners = new List<ICapabilitySourceRevisionOwner> { publishedRevision };
        initialOwners.AddRange(sourceRevisionOwners);
        _capabilityCatalog = new AgentCapabilityCatalog(
            0,
            initialOwners,
            async (epoch, token) =>
            {
                var candidateOwners = new List<ICapabilitySourceRevisionOwner>();
                var revision = await BuildMaterializedCapabilityRevisionAsync(
                    epoch,
                    refreshBaseFunctions,
                    refreshBaseMetadata,
                    token).ConfigureAwait(false);
                candidateOwners.Add(revision);
                try
                {
                    foreach (var (registration, source) in loadedCapabilitySources)
                    {
                        try
                        {
                            var loaded = await RunCapabilitySourceStageAsync(
                                loadToken => source.LoadAsync(
                                    new CapabilityLoadContext(epoch, _serviceProvider), loadToken),
                                registration.LoadTimeout,
                                token).ConfigureAwait(false);
                            if (loaded.Owner.SourceId != source.Id)
                            {
                                await loaded.Owner.DisposeAsync().ConfigureAwait(false);
                                throw new InvalidOperationException(
                                    $"Capability source '{source.Id}' returned owner '{loaded.Owner.SourceId}'.");
                            }
                            candidateOwners.Add(loaded.Owner);
                        }
                        catch when (registration.RefreshFailurePolicy ==
                            CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood &&
                            !token.IsCancellationRequested &&
                            _capabilityCatalog is not null &&
                            _capabilityCatalog.TryGetCurrentRevision(source.Id, out var retained))
                        {
                            candidateOwners.Add(retained!);
                        }
                        catch when (registration.RefreshFailurePolicy ==
                            CapabilitySourceRefreshFailurePolicy.RemoveSource &&
                            !token.IsCancellationRequested)
                        {
                        }
                    }
                    ValidatePermissionEventAuthority(
                        candidateOwners.SelectMany(static owner => owner.Snapshot.Functions));
                    ValidateRetryExclusions(
                        candidateOwners.SelectMany(static owner => owner.Snapshot.Functions).ToArray());
                    return candidateOwners;
                }
                catch
                {
                    foreach (var candidate in candidateOwners)
                    {
                        if (_capabilityCatalog is null ||
                            !_capabilityCatalog.TryGetCurrentRevision(candidate.SourceId, out var current) ||
                            !ReferenceEquals(candidate, current))
                            await candidate.DisposeAsync().ConfigureAwait(false);
                    }
                    throw;
                }
            },
            hasDeferredSources: loadedCapabilitySources.Any(static pair =>
                pair.Registration.InitialLoadPolicy == CapabilitySourceInitialLoadPolicy.Deferred));

        return new AgentToolBuildResult(
            MergeToolFunctions(
                (_config.ResolveClientConfig(ProviderClientFamily.Chat) as ChatClientConfig)?.ToMicrosoftChatOptions(),
                toolFunctions),
            null);
    }

    private static void ValidateCapabilitySourceRegistration(AgentCapabilitySourceRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.LoadTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(registration.LoadTimeout));
    }

    private async ValueTask DisposeCapabilitySourcesAfterFailedBuildAsync(
        List<ICapabilitySourceRevisionOwner> owners,
        List<(AgentCapabilitySourceRegistration Registration, IAgentCapabilitySource Source)> sources)
    {
        foreach (var owner in owners)
            await owner.DisposeAsync().ConfigureAwait(false);
        foreach (var (_, source) in sources)
        {
            _ownedCapabilitySources.Remove(source);
            await source.DisposeAsync().ConfigureAwait(false);
        }
        owners.Clear();
        sources.Clear();
    }

    private static bool HasMcpCapability(IEnumerable<AIFunction> functions) =>
        functions.Any(function =>
            function.AdditionalProperties?.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey,
                out var value) == true &&
            value is HPDCapabilityMetadata { Kind: HPDCapabilityKind.Mcp });

    private static async ValueTask<T> RunCapabilitySourceStageAsync<T>(
        Func<CancellationToken, ValueTask<T>> stage,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await stage(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Capability source stage exceeded its {timeout} load deadline.");
        }
    }

    private async ValueTask<MaterializedCapabilityRevisionOwner> BuildMaterializedCapabilityRevisionAsync(
        long epoch,
        IReadOnlyList<AIFunction> staticFunctions,
        IReadOnlyDictionary<AIFunction, HPDCapabilityMetadata> staticMetadata,
        CancellationToken cancellationToken)
    {
        var functions = staticFunctions.ToList();
        foreach (var (function, metadata) in staticMetadata)
        {
            if (function.AdditionalProperties is not IDictionary<string, object?> properties)
                throw new InvalidOperationException($"Function '{function.Name}' metadata cannot be normalized.");
            properties[HPDCapabilityMetadata.AdditionalPropertiesKey] = metadata;
        }

        var serialization = CreateToolSerializationOptions();
        foreach (var (owner, sources) in _skillSources)
        {
            foreach (var source in sources)
            {
                var skills = await source.GetSkillsAsync(
                    new SkillSourceContext(_config.Name, owner, null, _serviceProvider),
                    cancellationToken).ConfigureAwait(false);
                MaterializeRuntimeSkillReferences(skills, functions, serialization, owner);
                functions.AddRange(RuntimeSkillFunctionProjector.Project(
                    owner, skills, functions, serialization,
                    reference => ResolveMaterializedSkillReference(reference, owner, functions)));
            }
        }

        var projectedNativeOwners = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var pending = _nativeSkills.Where(pair => !projectedNativeOwners.Contains(pair.Key)).ToArray();
            if (pending.Length == 0) break;
            foreach (var (owner, snapshot) in pending)
            {
                projectedNativeOwners.Add(owner);
                var definitions = snapshot.Definitions;
                if (TryGetHarnessFilter(snapshot.Factory, out var selected))
                    definitions = definitions.Where(definition => selected.Contains(definition.DeclarationMemberName,
                        StringComparer.Ordinal) || selected.Contains(definition.Definition.Name, StringComparer.Ordinal)).ToArray();
                var skills = definitions.Select(definition => definition.Definition).ToArray();
                MaterializeRuntimeSkillReferences(skills, functions, serialization, owner);
                var parent = snapshot.Factory.HasDescription
                    ? CapabilityId.Create($"generated:{snapshot.Factory.ToolHarnessType.FullName}:harness")
                    : (CapabilityId?)null;
                functions.AddRange(RuntimeSkillFunctionProjector.Project(owner, skills, functions, serialization,
                    reference => ResolveMaterializedSkillReference(reference, owner, functions), definitions, parent));
            }
        }

        functions = FunctionCollapseProjection.Apply(
            functions,
            _config?.Collapsing?.Enabled == true);

        // Native factory names are known only after evaluation. Build the container's actual
        // membership and activation text from the final graph rather than method-name guesses.
        for (var index = 0; index < functions.Count; index++)
        {
            if (!TryGetCapabilityMetadata(functions[index], out var container) ||
                container.Kind != HPDCapabilityKind.ToolHarnessActivation) continue;
            var children = functions.Where(function => TryGetCapabilityMetadata(function, out var metadata) &&
                metadata.ParentContainerIds.Contains(container.Id)).ToArray();
            if (children.Any(child => GetCapabilityMetadata(child).Kind is
                    HPDCapabilityKind.SkillActivation or
                    HPDCapabilityKind.FunctionActivation))
                functions[index] = ContainerFunctionProjection.WithMaterializedChildren(functions[index], children);
        }

        var availableRunners = _serviceProvider?.GetServices<ISkillScriptRunner>().ToArray()
            ?? Array.Empty<ISkillScriptRunner>();
        foreach (var activation in functions.Where(function =>
            function.AdditionalProperties?.TryGetValue(
                SkillRuntimeMetadata.SkillDefinitionKey,
                out var value) == true && value is Skill))
        {
            var definition = (Skill)activation.AdditionalProperties![SkillRuntimeMetadata.SkillDefinitionKey]!;
            foreach (var script in definition.Capabilities.OfType<SkillScript>())
            {
                var matches = availableRunners.Count(runner => runner.CanRun(script));
                if (matches != 1)
                    throw new InvalidOperationException(
                        $"Skill script '{definition.Id}:{script.Name}' requires exactly one compatible runner; found {matches}.");
            }
        }

        var typed = functions.Where(function => TryGetCapabilityMetadata(function, out _)).ToImmutableArray();
        // A tool profile may intentionally materialize only part of a generated harness. Build the
        // epoch from the capabilities that actually exist in this agent, rather than retaining
        // generator edges to functions excluded by that profile.
        var materializedIds = typed
            .Select(function => GetCapabilityMetadata(function).Id)
            .ToImmutableHashSet();
        foreach (var function in typed)
        {
            var metadata = GetCapabilityMetadata(function);
            var projected = metadata with
            {
                ParentContainerIds = metadata.ParentContainerIds
                    .Where(materializedIds.Contains)
                    .ToImmutableArray(),
                Reveals = metadata.Reveals
                    .Where(materializedIds.Contains)
                    .ToImmutableArray()
            };
            if (projected != metadata)
                SetCapabilityMetadata(function, projected);
        }
        _ = CapabilityGraph.CreateFromFunctions(typed);
        return new MaterializedCapabilityRevisionOwner(
            CapabilitySourceId.Create("agent.materialized"),
            CapabilitySourceRevision.Create(epoch),
            typed);
    }

    private ToolHarnessFactory ResolveSkillReferenceFactory(ISkillFunctionReference reference, string owner)
    {
        if (reference.ToolHarnessType is null)
            return _availableToolHarnesses[owner];
        RuntimeHelpers.RunModuleConstructor(reference.ToolHarnessType.Assembly.ManifestModule.ModuleHandle);
        LoadGeneratedRegistries();
        return _availableToolHarnesses.TryGetByType(reference.ToolHarnessType, out var factory)
            ? factory : throw new InvalidOperationException($"Skill references unavailable harness type '{reference.ToolHarnessType}'.");
    }

    private AIFunction ResolveMaterializedSkillReference(ISkillFunctionReference reference, string owner,
        List<AIFunction> functions)
    {
        var factory = ResolveSkillReferenceFactory(reference, owner);
        return functions.SingleOrDefault(function => TryGetCapabilityMetadata(function, out var metadata) &&
            metadata.OwnerHarnessIdentity == factory.ActivationIdentity && metadata.DeclarationMemberName == reference.MemberName)
            ?? throw new InvalidOperationException($"Skill on '{owner}' references missing or filtered function '{factory.ActivationIdentity}:{reference.MemberName}'.");
    }

    private void MaterializeRuntimeSkillReferences(IReadOnlyList<Skill> skills, List<AIFunction> functions,
        HPDToolSerializationOptions? serialization, string owner)
    {
        foreach (var reference in skills.SelectMany(skill => skill.Capabilities).OfType<ISkillFunctionReference>())
        {
            var factory = ResolveSkillReferenceFactory(reference, owner);
            if (functions.Any(function => TryGetCapabilityMetadata(function, out var metadata) &&
                metadata.OwnerHarnessIdentity == factory.ActivationIdentity && metadata.DeclarationMemberName == reference.MemberName))
                continue;
            if (!_dependencyFunctions.TryGetValue(factory.ActivationIdentity, out var generated))
            {
                // A host-selected owner has already been projected; never re-enable filtered tools.
                if (_harnessInstances.ContainsKey(factory.ActivationIdentity))
                    throw new InvalidOperationException($"Skill references filtered or missing function '{factory.ActivationIdentity}:{reference.MemberName}'.");
                var instance = GetOrActivateOwner(factory);
                CaptureNativeSkills(factory, instance, GetToolHarnessContext(factory));
                generated = factory.CreateFunctions(instance, GetToolHarnessContext(factory), serialization);
                _dependencyFunctions.Add(factory.ActivationIdentity, generated);
            }
            foreach (var function in ContainerFunctionProjection.Project(generated, candidate =>
                TryGetCapabilityMetadata(candidate, out var metadata) && metadata.DeclarationMemberName == reference.MemberName))
                if (!functions.Any(existing => TryGetCapabilityMetadata(existing, out var metadata) &&
                    metadata.Id == GetCapabilityMetadata(function).Id))
                    functions.Add(function);
            _ = ResolveMaterializedSkillReference(reference, owner, functions);
        }
    }

    private static bool TryGetCapabilityMetadata(AIFunction function, out HPDCapabilityMetadata metadata)
    {
        if (function.AdditionalProperties?.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey,
                out var value) == true &&
            value is HPDCapabilityMetadata found)
        {
            metadata = found;
            return true;
        }

        metadata = null!;
        return false;
    }

    private static HPDCapabilityMetadata GetCapabilityMetadata(AIFunction function)
        => TryGetCapabilityMetadata(function, out var metadata)
            ? metadata
            : throw new InvalidOperationException($"Function '{function.Name}' lacks typed capability metadata.");

    private static void NormalizeCapabilityMetadata(List<AIFunction> functions)
    {
        var identifiers = new Dictionary<AIFunction, CapabilityId>();
        foreach (var function in functions)
        {
            if (TryGetCapabilityMetadata(function, out var existing))
            {
                identifiers[function] = existing.Id;
                continue;
            }
            var owner = function.AdditionalProperties?.TryGetValue("ParentToolHarness", out var ownerValue) == true
                ? ownerValue?.ToString()
                : null;
            identifiers[function] = CapabilityId.Create(
                $"runtime:{owner ?? "agent"}:{function.Name}");
        }

        var containersByName = functions
            .Where(IsLegacyContainer)
            .SelectMany(function => ContainerAliases(function).Select(alias => (alias, function)))
            .GroupBy(entry => entry.alias, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().function, StringComparer.OrdinalIgnoreCase);
        var functionsByName = functions
            .GroupBy(function => function.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var function in functions)
        {
            if (TryGetCapabilityMetadata(function, out _))
                continue;
            var parents = ImmutableArray<CapabilityId>.Empty;
            var parentName = function.AdditionalProperties?.TryGetValue("ParentContainer", out var parentValue) == true
                ? parentValue?.ToString()
                : function.AdditionalProperties?.TryGetValue("ParentToolHarness", out var harnessValue) == true
                    ? harnessValue?.ToString()
                    : null;
            if (parentName is not null && containersByName.TryGetValue(parentName, out var parent))
                parents = [identifiers[parent]];

            var children = LegacyChildren(function)
                .Select(ContainerFunctionProjection.Unqualify)
                .Where(functionsByName.ContainsKey)
                .Select(name => identifiers[functionsByName[name]])
                .Distinct()
                .ToImmutableArray();
            SetCapabilityMetadata(function, new HPDCapabilityMetadata
            {
                Id = identifiers[function],
                Kind = InferCapabilityKind(function),
                ParentContainerIds = parents,
                Reveals = children
            });
        }
    }

    private static void SetCapabilityMetadata(AIFunction function, HPDCapabilityMetadata metadata)
    {
        if (function.AdditionalProperties is not IDictionary<string, object?> properties)
            throw new InvalidOperationException($"Function '{function.Name}' metadata cannot be normalized.");
        properties[HPDCapabilityMetadata.AdditionalPropertiesKey] = metadata;
    }

    private static bool IsLegacyContainer(AIFunction function)
        => function.AdditionalProperties?.TryGetValue("IsContainer", out var value) == true && value is true;

    private static IEnumerable<string> ContainerAliases(AIFunction function)
    {
        yield return function.Name;
        if (function.AdditionalProperties?.TryGetValue("ToolHarnessName", out var value) == true && value is string name)
            yield return name;
    }

    private static IEnumerable<string> LegacyChildren(AIFunction function)
    {
        foreach (var key in new[] { "ReferencedFunctions", "ChildFunctions" })
        {
            if (function.AdditionalProperties?.TryGetValue(key, out var value) == true && value is string[] children)
            {
                foreach (var child in children)
                    yield return child;
            }
        }
    }

    private static HPDCapabilityKind InferCapabilityKind(AIFunction function)
    {
        if (IsLegacyContainer(function))
            return HPDCapabilityKind.ToolHarnessActivation;
        if (function.AdditionalProperties?.TryGetValue("IsSubAgent", out var subAgent) == true && subAgent is true)
            return HPDCapabilityKind.SubAgent;
        if (function.AdditionalProperties?.TryGetValue("IsMultiAgent", out var multiAgent) == true && multiAgent is true)
            return HPDCapabilityKind.MultiAgent;
        if (function.AdditionalProperties?.TryGetValue("CapabilityType", out var type) == true && type?.ToString() == "OpenApi")
            return HPDCapabilityKind.OpenApi;
        if (function.AdditionalProperties?.ContainsKey("MCPServerName") == true)
            return HPDCapabilityKind.Mcp;
        return HPDCapabilityKind.Function;
    }

    private static AgentClientsConfig? CreateRunClientOverrides(AgentRunConfig? options) => options?.Clients;

    private AgentClientSet CreateAuxiliaryClientSet()
    {
        var resolvedConfigs = new Dictionary<ProviderClientFamily, ProviderClientConfig>();
        var identities = new Dictionary<ProviderClientFamily, ProviderClientExecutionIdentity>();
        var clients = _config?.Clients ?? new AgentClientsConfig();
        var textToSpeech = CaptureOverride(ProviderClientFamily.TextToSpeech, clients.TextToSpeech, clients.TextToSpeech?.Override, resolvedConfigs, identities);
        var speechToText = CaptureOverride(ProviderClientFamily.SpeechToText, clients.SpeechToText, clients.SpeechToText?.Override, resolvedConfigs, identities);
        var realtime = CaptureOverride(ProviderClientFamily.Realtime, clients.Realtime, clients.Realtime?.Override, resolvedConfigs, identities);
        var imageGenerator = CaptureOverride(ProviderClientFamily.ImageGeneration, clients.ImageGeneration, clients.ImageGeneration?.Override, resolvedConfigs, identities);
        var embeddingGenerator = CaptureOverride(ProviderClientFamily.Embeddings, clients.Embeddings, clients.Embeddings?.Override, resolvedConfigs, identities);
        var hostedFiles = CaptureOverride(ProviderClientFamily.HostedFiles, clients.HostedFiles, clients.HostedFiles?.Override, resolvedConfigs, identities);

        var clientSet = new AgentClientSet
        {
            TextToSpeech = textToSpeech,
            SpeechToText = speechToText,
            Realtime = realtime,
            ImageGenerator = imageGenerator,
            EmbeddingGenerator = embeddingGenerator,
            HostedFiles = hostedFiles,
            ResolvedConfigs = resolvedConfigs,
            ExecutionIdentities = identities
        };
        // Override clients follow their ClientOverride ownership; a definition copied to other agents
        // shares them, so no agent's client set disposes them.
        clientSet.SetOwnedClients(new HashSet<object>(ReferenceEqualityComparer.Instance));
        return clientSet;
    }

    private static TClient? CaptureOverride<TClient>(
        ProviderClientFamily family,
        ProviderClientConfig? config,
        ClientOverride<TClient>? clientOverride,
        Dictionary<ProviderClientFamily, ProviderClientConfig> resolvedConfigs,
        Dictionary<ProviderClientFamily, ProviderClientExecutionIdentity> identities)
        where TClient : class
    {
        if (clientOverride is null)
            return null;

        if (config is not null)
            resolvedConfigs[family] = ProviderClientConfigSnapshot.Clone(config);
        if (!string.IsNullOrWhiteSpace(clientOverride.ProviderKey) &&
            !string.IsNullOrWhiteSpace(clientOverride.BackendKey) &&
            !string.IsNullOrWhiteSpace(clientOverride.OperationAdapterKey))
            identities[family] = ProviderClientExecutionIdentity.CreateSafe(
                clientOverride.ProviderKey,
                clientOverride.BackendKey,
                family,
                config?.ModelName,
                clientOverride.OperationAdapterKey,
                clientOverride.ProviderKey);
        return clientOverride.Client;
    }

    /// <summary>
    /// Builds all dependencies needed for agent construction.
    /// </summary>
    private async Task<AgentBuildDependencies> BuildDependenciesAsync(CancellationToken cancellationToken)
    {
        // Provider-backed clients are invocation resources. The builder retains only
        // their defaults and runtime services; the run resolver acquires clients lazily.
        // The definition's capability sources come first; MCP configuration is resolved next so its errors
        // carry their codes and source locations.
        foreach (var registration in _config.CapabilitySources ?? [])
            AddBuildCapabilitySource(registration);
        ResolveConfiguredMcpSources();
        AgentConfigValidator.ValidateAndThrow(_config, _runtimeOptions.DefinitionValidationLimits);
        var runtimeToolBuild = await BuildToolOptionsAsync(cancellationToken).ConfigureAwait(false);
        return new AgentBuildDependencies(
            CreateAuxiliaryClientSet(),
            runtimeToolBuild.MergedOptions,
            ResolveSelectedProviderErrorHandler(),
            OwnedHttpClients: runtimeToolBuild.OwnedHttpClients);
    }

    private ErrorHandling.IProviderErrorHandler ResolveSelectedProviderErrorHandler()
    {
        var providerKey = _config.ResolveClientConfig(ProviderClientFamily.Chat)?.Provider?.Key;
        if (!string.IsNullOrWhiteSpace(providerKey) &&
            _providerRegistry.GetProvider(providerKey) is { } provider)
        {
            return provider.CreateErrorHandler();
        }

        return new ErrorHandling.GenericErrorHandler();
    }

    private ChatClientConfig EnsureChatClientConfig()
    {
        return _config.EnsureChatClientConfig();
    }

    /// <summary>
    /// Merges ToolHarness functions into chat options.
    /// </summary>
    private ChatOptions? MergeToolFunctions(ChatOptions? defaultOptions, List<AIFunction> toolFunctions)
    {
        var serverFunctions = (_config.Functions ?? []).ToArray();
        if (toolFunctions.Count == 0 && serverFunctions.Length == 0)
            return defaultOptions;

        var options = defaultOptions?.Clone() ?? new ChatOptions();

        // Add ToolHarness functions to existing tools
        var allTools = new List<AITool>(options.Tools ?? []);
        foreach (var function in serverFunctions)
        {
            if (!allTools.Contains(function))
                allTools.Add(function);
        }
        allTools.AddRange(toolFunctions);

        // Translate ToolSelectionConfig to ChatToolMode (FFI-friendly → M.E.AI)
        var toolMode = TranslateToolMode(_config.ToolSelection);

        options.Tools = allTools;
        options.ToolMode = toolMode;
        return options;
    }

    /// <summary>
    /// Translates FFI-friendly ToolSelectionConfig to Microsoft.Extensions.AI ChatToolMode.
    /// This keeps foreign language bindings (Python, JS, etc.) free from M.E.AI dependencies.
    /// </summary>
    private static ChatToolMode TranslateToolMode(ToolSelectionConfig? toolSelection)
    {
        if (toolSelection == null)
            return ChatToolMode.Auto;

        return toolSelection.ToolMode switch
        {
            "None" => ChatToolMode.None,
            "RequireAny" => ChatToolMode.RequireAny,
            "RequireSpecific" when !string.IsNullOrEmpty(toolSelection.RequiredFunctionName)
                => ChatToolMode.RequireSpecific(toolSelection.RequiredFunctionName),
            "RequireSpecific"
                => throw new InvalidOperationException("ToolMode 'RequireSpecific' requires RequiredFunctionName to be set."),
            "Auto" => ChatToolMode.Auto,
            _ => throw new InvalidOperationException($"Unknown ToolMode: '{toolSelection.ToolMode}'. Valid values: 'Auto', 'None', 'RequireAny', 'RequireSpecific'.")
        };
    }

    /// <summary>The definition being built (a copy the build owns).</summary>
    internal AgentConfig Config => _config;

    /// <summary>The runtime the agent is built for.</summary>
    internal AgentRuntime Runtime => _runtime;

    /// <summary>The runtime parts the agent is built with.</summary>
    internal AgentRuntimeOptions RuntimeOptions => _runtimeOptions;

    /// <summary>The runtime's provider registry, through which package activators resolve provider-backed clients.</summary>
    internal IProviderRegistry ProviderRegistry => _providerRegistry;

    /// <summary>The runtime's services, overlaid with its narrow contracts.</summary>
    internal IServiceProvider? ServiceProvider => _serviceProvider;

    /// <summary>The runtime's logger factory.</summary>
    internal ILoggerFactory? Logger => _logger;

    /// <summary>The agent's middleware so far, in execution order.</summary>
    internal IReadOnlyList<Middleware.IAgentMiddleware> Middlewares => _middlewares;

    /// <summary>
    /// Inserts <paramref name="middleware"/> before the first middleware assignable to <typeparamref name="TAnchor"/>,
    /// or appends it when none is registered yet. Package activators use it to place definition-derived middleware.
    /// </summary>
    internal void InsertMiddlewareBefore<TAnchor>(Middleware.IAgentMiddleware middleware)
        where TAnchor : Middleware.IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(middleware);
        var anchorIndex = _middlewares.FindIndex(existing => existing is TAnchor);
        if (anchorIndex < 0)
            _middlewares.Add(middleware);
        else
            _middlewares.Insert(anchorIndex, middleware);
    }
}
