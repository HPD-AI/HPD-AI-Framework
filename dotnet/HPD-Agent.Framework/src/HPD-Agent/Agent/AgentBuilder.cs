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
    /// HttpClients created by AgentBuilder for OpenAPI sources that did not provide their own.
    /// Transferred to Agent and disposed when Agent.Dispose() is called.
    /// </summary>
    IReadOnlyList<HttpClient>? OwnedHttpClients = null)
{
    public IChatClient? ClientToUse => ClientSet.Chat;
}

internal record AgentToolBuildResult(
    ChatOptions? MergedOptions,
    IReadOnlyList<HttpClient>? OwnedHttpClients = null);

/// <summary>
/// Builder for creating dual interface agents with sophisticated capabilities
/// This is your equivalent of the AgentBuilder from Semantic Kernel, but for the new architecture
/// </summary>
public partial class AgentBuilder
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

    // The new central configuration object
    private readonly AgentConfig _config;
    private readonly AgentRuntimeOptions _runtimeOptions;
    private readonly IProviderRegistry _providerRegistry;

    // Fields that are NOT part of the serializable config remain
    internal IChatClient? _baseClient;
    internal IConfiguration? _configuration;
    internal IToolMetadata? _defaulTMetadata;

    /// <summary>
    /// Instance-based registrations for DI-required ToolHarnesses (e.g., AgentPlanToolHarness, DynamicMemoryToolHarness).
    /// These ToolHarnesses cannot be instantiated via the catalog because they require constructor parameters.
    /// </summary>
    internal readonly List<ToolInstanceRegistration> _instanceRegistrations = new();
    // store individual ToolHarness contexts
    internal readonly Dictionary<string, IToolMetadata?> _toolharnessContexts = new();
    //  Unified content store for all agent content (skills, knowledge, memory, uploads, artifacts)
    internal IContentStore? _contentStore;
    internal bool _hasExplicitContentStore;
    internal Func<AgentEventComposition, ISessionStore>? _sessionStoreFactory;
    internal Func<IContentStore>? _implicitContentStoreFactory;
    internal bool _ownsSessionStore;
    internal bool _ownsContentStore;
    private int _buildState;
    internal ISkillStore? _skillStore;
    // Track explicitly registered ToolHarnesses (for Collapsing manager)
    internal readonly HashSet<string> _explicitlyRegisteredToolHarnesses = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<Middleware.IAgentMiddleware> _middlewares = new(); // Unified middleware list
    internal readonly HPD.Agent.Permissions.PermissionOverrideRegistry _permissionOverrides = new(); // Permission overrides

    // Logging configuration - stored here and applied LAST in RegisterAutoMiddleware
    // Function Collapse tracking for middleware Collapsing
    internal readonly Dictionary<string, string> _functionToToolHarnessMap = new(); // functionName -> toolTypeName
    internal readonly Dictionary<string, string> _functionToSkillMap = new(); // functionName -> skillName

    // Internal subscriptions for agent-level observability (developer-only, hidden from users)
    private readonly List<Func<HPD.Events.IEventCoordinator, IDisposable>> _eventSubscriptionFactories = new();
    private bool _loggingLayersRegistered;

    internal readonly Dictionary<Type, object> _providerConfigs = new();
    internal IServiceProvider? _serviceProvider;
    private JsonSerializerOptions? _toolSerializerOptions;
    internal ILoggerFactory? _logger;
    private string? _eventApplicationIdentity;
    private AgentEventDurabilityPolicy _eventDurabilityPolicy = AgentEventDurabilityPolicy.Empty;

    // AIContextProvider factory (protocol-specific, stored as object for extensibility)
    internal object? _contextProviderFactory;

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
    private readonly List<ISecretResolver> _additionalResolvers = new();
    private ProviderRuntimeSecretRegistry _runtimeSecretRegistry = new();
    // Agents the runtime builds share the default agent's literal-key registrations and never dispose them.
    private bool _ownsRuntimeSecretRegistry = true;
    private bool _secretResolverChainBuilt;
    private readonly List<IProviderExternalIdentityRegistration> _externalIdentityRegistrations = [];
    private readonly List<IProviderAuthenticationStrategy> _authenticationStrategies = [];
    private readonly List<ProviderAuthorizationStoreRegistration> _authorizationStores = [];

    /// <summary>
    /// Selected ToolHarnesses for this agent (from WithToolHarness calls).
    /// Only ToolHarnesses in this list will have their functions created during Build().
    /// </summary>
    internal readonly List<ToolHarnessFactory> _selectedToolHarnessFactories = new();

    /// <summary>
    /// Tracks which toolharnesses were added via builder (not config).
    /// Used to determine what's an override vs extension.
    /// </summary>
    internal readonly HashSet<string> _builderAddedToolHarnesses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Exact-type activation overrides for ToolHarness-scoped middleware.
    /// Maps toolharness name to factories supplied via
    /// <c>WithToolHarness&lt;T&gt;(opts =&gt; opts.OverrideMiddleware&lt;TMiddleware&gt;(...))</c>.
    /// Substituted into the immutable generated descriptor position at execution activation time.
    /// </summary>
    internal readonly Dictionary<string, Dictionary<Type, ToolHarnessMiddlewareFactory>> _toolHarnessMiddlewareOverrides
        = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<(string HarnessName, Type MiddlewareType)> _duplicateToolHarnessMiddlewareOverrides = [];

    /// <summary>Runtime skill sources grouped by their owning registered tool harness.</summary>
    internal readonly Dictionary<string, List<ISkillSource>> _skillSources
        = new(StringComparer.OrdinalIgnoreCase);
    internal readonly Dictionary<string, List<StoredSkillSourceRegistration>> _storedSkillSources
        = new(StringComparer.OrdinalIgnoreCase);
    private AgentCapabilityCatalog? _capabilityCatalog;

    /// <summary>
    /// Middleware overrides from builder calls (takes precedence over config).
    /// Maps middleware type -> middleware instance.
    /// Used for Config = Base, Builder = Override/Extend pattern.
    /// </summary>
    internal readonly Dictionary<Type, IAgentMiddleware> _middlewareOverrides = new();

    /// <summary>Configurable middleware registered in code with <c>WithMiddleware&lt;T&gt;(config)</c>.</summary>
    internal readonly List<(Type Type, object Config)> _configuredMiddlewares = [];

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


    /// <summary>
    /// Adds a pending OpenAPI source registration. Called by WithOpenApi() and
    /// CreateFunctionsFromCatalog() when a toolharness has [OpenApi] methods.
    /// </summary>
    internal void AddOpenApiSource(OpenApiSourceRegistration registration)
    {
        _openApiSources.Add(registration);
    }

    /// <summary>Registers one protocol-neutral, asynchronously owned capability source.</summary>
    /// <param name="registration">The factory and explicit failure policies.</param>
    /// <returns>The same builder.</returns>
    public AgentBuilder AddCapabilitySource(AgentCapabilitySourceRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (_capabilitySourceRegistrations.Any(existing => existing.Factory.Id == registration.Factory.Id))
            throw new InvalidOperationException($"Capability source '{registration.Factory.Id}' is already registered.");
        _capabilitySourceRegistrations.Add(registration);
        return this;
    }

    /// <summary>
    /// Creates a new builder with default configuration.
    /// Providers may be added explicitly by provider builder extensions.
    /// </summary>
    public AgentBuilder()
    {
        _config = new AgentConfig();
        _runtimeOptions = new AgentRuntimeOptions();
        _providerRegistry = CreateRegistryFromHost();

        LoadGeneratedRegistries();
    }

    /// <summary>
    /// Creates a builder from existing configuration.
    /// Providers may be added explicitly by provider builder extensions.
    /// </summary>
    public AgentBuilder(AgentConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtimeOptions = new AgentRuntimeOptions();
        _providerRegistry = CreateRegistryFromHost();

        LoadGeneratedRegistries();
    }

    /// <summary>Creates a builder backed by an immutable generated provider composition.</summary>
    /// <param name="config">The agent defaults.</param>
    /// <param name="providerComposition">The closed provider composition generated for the host.</param>
    public AgentBuilder(AgentConfig config, ProviderComposition providerComposition)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtimeOptions = new AgentRuntimeOptions();
        ArgumentNullException.ThrowIfNull(providerComposition);
        _providerRegistry = new ProviderRegistry(providerComposition);
        LoadGeneratedRegistries();
        RegisterGeneratedProviders(providerComposition.Runtime);
    }

    /// <summary>Creates a default-configured builder backed by a generated provider composition.</summary>
    public AgentBuilder(ProviderComposition providerComposition)
        : this(new AgentConfig(), providerComposition)
    {
    }

    /// <summary>
    /// Creates a builder from a JSON or YAML agent configuration file.
    /// </summary>
    public AgentBuilder(string configFilePath)
        : this(LoadConfigFile(configFilePath))
    {
    }

    internal AgentBuilder(Serialization.LoadedAgentConfig loadedConfig)
        : this(loadedConfig?.Config ?? throw new ArgumentNullException(nameof(loadedConfig)))
    {
        _runtimeOptions.SourceDirectory = loadedConfig.SourceDirectory;
    }

    /// <summary>
    /// Creates a builder with a custom provider registry for framework and test composition.
    /// Applications configure a registry through <see cref="WithProviderRegistry"/>.
    /// </summary>
    internal AgentBuilder(AgentConfig config, IProviderRegistry providerRegistry)
    {
        _config = config;
        _runtimeOptions = new AgentRuntimeOptions();
        _providerRegistry = providerRegistry;

        LoadGeneratedRegistries();
    }

    /// <summary>
    /// Creates a builder from a JSON or YAML agent configuration file.
    /// </summary>
    public static AgentBuilder FromFile(string configFilePath)
        => new(configFilePath);

    private static Serialization.LoadedAgentConfig LoadConfigFile(string configFilePath)
    {
        if (string.IsNullOrWhiteSpace(configFilePath))
            throw new ArgumentException("Configuration file path cannot be null or empty.", nameof(configFilePath));

        if (!File.Exists(configFilePath))
            throw new FileNotFoundException($"Configuration file not found: {configFilePath}");

        return HpdAgentConfigSerializer.ReadFileWithSource(configFilePath)
            ?? throw new JsonException($"Failed to deserialize AgentConfig from '{configFilePath}' - result was null.");
    }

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

    private static ProviderRegistry CreateRegistryFromHost()
    {
        var composition = HPDApplicationCompositionHost.TryGetApplication(out var application)
            ? application.Providers
            : ProviderCompositionHost.Current;
        if (composition is null)
            return new ProviderRegistry();

        var registry = new ProviderRegistry(composition);
        foreach (var registration in composition.Runtime.Registrations)
            registry.Register(registration.Factory());
        return registry;
    }

    private IProviderSecretAliasRegistry? BuildSecretAliasRegistry()
    {
        var generated = _serviceProvider?.GetService<IProviderSecretAliasRegistry>()
            ?? (_providerRegistry as ProviderRegistry)?.Composition?.SecretAliases;

        var runtimeAliases = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (_providerRegistry is not null)
        {
            foreach (var key in _providerRegistry.GetRegisteredProviders())
            {
                if (_providerRegistry.GetProvider(key) is IProviderSecretAliasProvider provider)
                {
                    foreach (var registration in provider.SecretAliases)
                        runtimeAliases.TryAdd(registration.SecretKey, registration.EnvironmentVariables);
                }
            }
        }

        if (generated is null && runtimeAliases.Count == 0)
            return null;
        if (generated is null)
            return new RuntimeSecretAliasRegistry(runtimeAliases);
        if (runtimeAliases.Count == 0)
            return generated;
        return new CompositeProviderSecretAliasRegistry(generated, new RuntimeSecretAliasRegistry(runtimeAliases));
    }

    private sealed class RuntimeSecretAliasRegistry : IProviderSecretAliasRegistry
    {
        private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _aliases;

        public RuntimeSecretAliasRegistry(IReadOnlyDictionary<string, IReadOnlyList<string>> aliases) => _aliases = aliases;

        public IReadOnlyList<string>? GetEnvironmentVariables(string secretKey) =>
            _aliases.TryGetValue(secretKey, out var aliases) ? aliases : null;
    }

    private void RegisterGeneratedProviders(IProviderRuntimeRegistry runtime)
    {
        foreach (var registration in runtime.Registrations)
            _providerRegistry.Register(registration.Factory());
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
            _logger?.CreateLogger<AgentBuilder>()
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
            _logger?.CreateLogger<AgentBuilder>()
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
            _logger?.CreateLogger<AgentBuilder>()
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
                CaptureNativeSkills(factory, instance, ctx ?? _defaulTMetadata);
                if (factory.CreateSubAgentActions is not null)
                    subAgentActions.AddRange(CaptureSubAgentActions(factory, instance, ctx ?? _defaulTMetadata));

                if (factory.CollectMcpServers != null)
                {
                    factory.CollectMcpServers(instance, ctx ?? _defaulTMetadata,
                        name => ShouldAdmitSource(factory, name), source =>
                    {
                        var sourceFactory = source.FactoryProvider(instance);
                        if (sourceFactory is not null)
                        {
                            if (!_collectedToolHarnessCapabilitySources.Add(sourceFactory.Id))
                                return;
                            AddCapabilitySource(new AgentCapabilitySourceRegistration(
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
                    factory.CollectOpenApiSources(instance, ctx ?? _defaulTMetadata,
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
                var functions = factory.CreateFunctions(instance, ctx ?? _defaulTMetadata, CreateToolSerializationOptions());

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
        var metadata = GetToolHarnessContext(factory) ?? _defaulTMetadata;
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
    private void ResolveConfigToolHarnesses()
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
            // Document and builder inputs normalize to one exact owner registration.
            if (!_selectedToolHarnessFactories.Any(selected => selected.ActivationIdentity == identity) &&
                !_instanceRegistrations.Any(instance => instance.ToolTypeName == identity))
                _selectedToolHarnessFactories.Add(factory);
            _explicitlyRegisteredToolHarnesses.Add(factory.Name);
            if (reference.Functions is not null) _toolFunctionFilters[identity] = reference.Functions.ToArray();
            if (reference.Config is { } config)
            {
                _toolharnessConfigs[identity] = config.Clone();
                _harnessConfigurationSources[identity] = reference;
            }
            if (reference.Metadata is { } json)
            {
                if (factory.DeserializeMetadata is null)
                    throw new AgentRunConfigurationException("HarnessMetadataNotSupported", $"toolHarnesses[{index}].metadata",
                        $"Harness '{identity}' does not declare a metadata codec.");
                _toolharnessContexts[identity] = factory.DeserializeMetadata(json)
                    ?? throw new AgentRunConfigurationException("HarnessMetadataInvalid", $"toolHarnesses[{index}].metadata",
                        $"Harness '{identity}' metadata cannot be null.");
            }

        }
    }

    private void ResolveConfiguredMcpSources()
    {
        if (_configuredMcpSourcesResolved || _config.Mcp is null)
            return;
        _configuredMcpSourcesResolved = true;
        var configured = _config.Mcp;
        if (configured.Servers.Count == 0 && configured.Manifests.Count == 0)
            return;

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
                    var baseDirectory = _runtimeOptions.SourceDirectory;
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

        var resolved = new ResolvedAgentMcpConfig
        {
            Servers = configured.Servers.ToArray(),
            Manifests = manifests,
            AgentId = _runtimeOptions.AgentId ?? _config.Name
        };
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
            AddCapabilitySource(registration);
        }
    }

    /// <summary>
    /// Registers a toolharness override from builder.
    /// Called by WithToolHarness extension methods when using config + builder pattern.
    /// </summary>
    public AgentBuilder WithToolHarnessOverride(ToolHarnessReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Name);
        ToolHarnessFactory? replacementFactory = null;
        _ = _availableToolHarnesses.TryGetValue(reference.Name, out replacementFactory);
        var existingIndex = _config.ToolHarnesses.FindIndex(candidate =>
            string.Equals(candidate.Name, reference.Name, StringComparison.OrdinalIgnoreCase) ||
            replacementFactory is not null &&
            _availableToolHarnesses.TryGetValue(candidate.Name, out var existingFactory) &&
            existingFactory.ActivationIdentity == replacementFactory.ActivationIdentity);
        if (existingIndex >= 0)
            _config.ToolHarnesses[existingIndex] = reference;
        else
            _config.ToolHarnesses.Add(reference);
        return this;
    }

    /// <summary>Constructs middleware registered with <c>WithMiddleware&lt;T&gt;(config)</c>, after AgentConfig middleware.</summary>
    private void ResolveConfiguredMiddlewares()
    {
        foreach (var (type, config) in _configuredMiddlewares)
        {
            LoadMiddlewareRegistryFromAssembly(type.Assembly);
            var factory = _availableMiddlewares.Values.FirstOrDefault(candidate => candidate.MiddlewareType == type);
            var path = $"builder.middlewares[{type.Name}]";
            if (factory?.Config is not { } definition)
                throw new AgentRunConfigurationException("middleware_config_not_supported", path,
                    $"Middleware '{type}' does not take IConfig<T>, or has no generated registration.");
            if (_middlewares.Any(existing => existing.GetType() == type))
                throw new AgentRunConfigurationException("DuplicateMiddleware", path,
                    $"Middleware '{definition.Identity}' is registered more than once.");
            _middlewares.Add(CreateConfiguredMiddleware(factory, definition, null, config, path));
        }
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

        var logger = _logger?.CreateLogger<AgentBuilder>();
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
            var overrideInstance = _middlewareOverrides.GetValueOrDefault(middlewareType)
                ?? _middlewares.FirstOrDefault(middleware => middleware.GetType() == middlewareType);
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

    /// <summary>
    /// Sets the system instructions/persona for the agent
    /// </summary>
    public AgentBuilder WithInstructions(string instructions)
    {
        _config.SystemInstructions = instructions ?? throw new ArgumentNullException(nameof(instructions));
        return this;
    }

    // ═══════════════════════════════════════════════════════════════════
    //  Unified Content Store & Provider Registry
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Configure a custom content store for this agent.
    /// The store provides framework-managed runtime content storage for uploads,
    /// internal references, and artifacts.
    /// </summary>
    public AgentBuilder WithContentStore(IContentStore store)
    {
        _contentStore = store ?? throw new ArgumentNullException(nameof(store));
        _hasExplicitContentStore = true;
        return this;
    }

    /// <summary>Configures the host-owned store used by deferred <c>AddSkillsFromStore</c> registrations.</summary>
    public AgentBuilder WithSkillStore(ISkillStore store)
    {
        _skillStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// Configure the provider registry for intelligent content upload routing.
    /// When set, ContentLifecycleMiddleware can automatically detect provider capabilities
    /// and route DataContent uploads to HostedFileClient (provider-native) or IContentStore.
    /// </summary>
    public AgentBuilder WithProviderRegistry(IProviderRegistry registry)
    {
        // _providerRegistry is readonly, so this is a noop setter for now
        // In future, we may make it settable or use dependency injection
        return this;
    }

    /// <summary>
    /// Provides the service provider for resolving dependencies.
    /// Required for:
    /// - Observability: ILoggerFactory (for structured logging), IDistributedCache (for response caching)
    /// - Contextual functions: Embedding generators via UseRegisteredEmbeddingGenerator()
    /// </summary>
    public AgentBuilder WithServiceProvider(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _serviceProvider = serviceProvider;
        _logger = serviceProvider.GetService<ILoggerFactory>();
        if (serviceProvider.GetService<ProviderComposition>() is { } composition)
        {
            foreach (var registration in composition.Runtime.Registrations)
                _providerRegistry.Register(registration.Factory());
        }
        return this;
    }

    /// <summary>Selects an explicit immutable application event composition.</summary>
    public AgentBuilder WithEventComposition(AgentEventComposition composition)
    {
        _runtimeOptions.EventComposition = composition ?? throw new ArgumentNullException(nameof(composition));
        _eventApplicationIdentity = null;
        return this;
    }

    /// <summary>Selects a generated application event composition by its assembly identity.</summary>
    public AgentBuilder WithEventApplicationIdentity(string applicationAssemblyIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationAssemblyIdentity);
        _eventApplicationIdentity = applicationAssemblyIdentity;
        _runtimeOptions.EventComposition = null;
        return this;
    }

    /// <summary>Selects the effective durability for one generated event type.</summary>
    public AgentBuilder WithEventDurability<TEvent>(AgentEventDurability durability)
        where TEvent : AgentEvent
    {
        _eventDurabilityPolicy = _eventDurabilityPolicy.Set<TEvent>(durability);
        return this;
    }

    /// <summary>Selects the effective durability for one generated event type.</summary>
    public AgentBuilder WithEventDurability(Type eventType, AgentEventDurability durability)
    {
        _eventDurabilityPolicy = _eventDurabilityPolicy.Set(eventType, durability);
        return this;
    }

    /// <summary>Selects the effective durability for one stable event discriminator.</summary>
    public AgentBuilder WithEventDurability(string discriminator, AgentEventDurability durability)
    {
        _eventDurabilityPolicy = _eventDurabilityPolicy.Set(discriminator, durability);
        return this;
    }

    /// <summary>Replaces the generated durability defaults with one immutable host policy.</summary>
    public AgentBuilder WithEventDurabilityPolicy(AgentEventDurabilityPolicy policy)
    {
        _eventDurabilityPolicy = policy ?? throw new ArgumentNullException(nameof(policy));
        return this;
    }

    /// <summary>Registers a named SDK-native external identity for provider authentication.</summary>
    /// <param name="registration">The lease-producing identity registration.</param>
    /// <returns>This builder.</returns>
    public AgentBuilder AddProviderExternalIdentity(IProviderExternalIdentityRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        _externalIdentityRegistrations.Add(registration);
        return this;
    }

    /// <summary>Registers provider-owned OAuth authorization and refresh mechanics.</summary>
    /// <param name="strategy">The provider/backend authentication strategy.</param>
    /// <returns>This builder.</returns>
    public AgentBuilder AddProviderAuthenticationStrategy(IProviderAuthenticationStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        _authenticationStrategies.Add(strategy);
        return this;
    }

    /// <summary>Registers a protected authorization store.</summary>
    /// <param name="registration">The named store and its session protector.</param>
    /// <returns>This builder.</returns>
    public AgentBuilder AddProviderAuthorizationStore(ProviderAuthorizationStoreRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        _authorizationStores.Add(registration);
        return this;
    }

    /// <summary>
    /// Replaces the entire secret resolver chain with a custom resolver.
    /// </summary>
    public AgentBuilder WithSecretResolver(ISecretResolver resolver)
    {
        _secretResolver = resolver;
        return this;
    }

    /// <summary>
    /// Adds a resolver to the default chain.
    /// Inserted after env vars, before IConfiguration.
    /// Use for vault resolvers, custom secret sources, or CLI auth storage.
    /// </summary>
    public AgentBuilder AddSecretResolver(ISecretResolver resolver)
    {
        _additionalResolvers.Add(resolver);
        return this;
    }

    /// <summary>
    /// Registers an explicit API key in process-local, clearable storage.
    /// </summary>
    /// <param name="value">The secret characters, which are copied immediately and never cleared by HPD.</param>
    /// <returns>A runtime-only authentication selection containing only the opaque registration name.</returns>
    public ExplicitApiKeyProviderAuthentication RegisterExplicitApiKey(ReadOnlySpan<char> value)
    {
        if (_secretResolverChainBuilt)
            throw new InvalidOperationException("Explicit provider secrets cannot be registered after the agent has been built.");

        return new ExplicitApiKeyProviderAuthentication
        {
            RuntimeRegistrationName = _runtimeSecretRegistry.Register(value)
        };
    }

    /// <summary>
    /// Gets the configured secret resolver (available after Build).
    /// Exposed so toolharnesses and connectors can resolve secrets.
    /// </summary>
    public ISecretResolver? SecretResolver => _secretResolver;

    /// <summary>
    /// Configures the maximum number of turns the agent can take to call functions before requiring continuation permission
    /// </summary>
    /// <param name="maxTurns">Maximum number of function-calling turns (default: 10)</param>
    public AgentBuilder WithMaxFunctionCallTurns(int maxTurns)
    {
        if (maxTurns <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTurns), "Maximum function call turns must be greater than 0");

        _config.MaxAgenticIterations = maxTurns;
        return this;
    }

    /// <summary>
    /// Configures how many additional turns to allow when user chooses to continue beyond the limit
    /// </summary>
    /// <param name="extensionAmount">Additional turns to allow (default: 3)</param>
    public AgentBuilder WithContinuationExtensionAmount(int extensionAmount)
    {
        if (extensionAmount <= 0)
            throw new ArgumentOutOfRangeException(nameof(extensionAmount), "Continuation extension amount must be greater than 0");

        _config.ContinuationExtensionAmount = extensionAmount;
        return this;
    }

    //
    // PROTOCOL-SPECIFIC CONFIGURATION
    //
    // Protocol-specific configuration methods (WithContextProviderFactory, etc.) are now
    // provided via extension methods in protocol adapter projects (HPD-Agent.Microsoft, etc.)

    /// <summary>
    /// Internal method to set protocol-specific context provider factory.
    /// Used by protocol adapter extension methods (e.g., HPD.Agent.Microsoft.AgentBuilderExtensions).
    /// </summary>
    internal void SeTMetadataProviderFactory(object factory)
    {
        _contextProviderFactory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <summary>
    /// Internal method to get protocol-specific context provider factory.
    /// Used by protocol adapter extension methods to retrieve the stored factory.
    /// </summary>
    internal object? GeTMetadataProviderFactory() => _contextProviderFactory;

    //
    // DUAL-LAYER OBSERVABILITY ARCHITECTURE
    //
    // HPD-Agent implements a dual-layer observability model that combines:
    // 1. LLM-level instrumentation (Microsoft.Extensions.AI middleware)
    // 2. Agent-level instrumentation (HPD's specialized services)
    //
    // ┌────────────────────────────────────────────────────────────────────────┐
    // │ LAYER 1: LLM-LEVEL OBSERVABILITY (Microsoft Middleware)               │
    // ├────────────────────────────────────────────────────────────────────────┤
    // │ • OpenTelemetryChatClient:                                             │
    // │   - Token usage histograms (prompt/completion/total tokens)            │
    // │   - Operation duration histograms (request latency)                    │
    // │   - Distributed traces (LLM call spans)                                │
    // │   - Gen AI Semantic Conventions v1.38 compliance                       │
    // │                                                                         │
    // │ • LoggingChatClient:                                                   │
    // │   - LLM invocation logging (GetResponseAsync/GetStreamingResponseAsync)│
    // │   - Request/response logging at Trace level (sensitive data)           │
    // │   - Error and cancellation logging                                     │
    // │                                                                         │
    // │ • DistributedCachingChatClient:                                        │
    // │   - Response caching with IDistributedCache (Redis, Memory, etc.)      │
    // │   - Cache key generation from messages + options                       │
    // │   - Streaming response coalescing                                      │
    // │                                                                         │
    // │ Applied: Automatically in AgentTurn.RunAsyncCore() on each LLM call    │
    // │ Wrapping: Base → Caching → Logging → Telemetry (Russian doll pattern) │
    // └────────────────────────────────────────────────────────────────────────┘
    //
    // ┌────────────────────────────────────────────────────────────────────────┐
    // │ LAYER 2: AGENT-LEVEL OBSERVABILITY (HPD Services)                     │
    // ├────────────────────────────────────────────────────────────────────────┤
    // │ • AgentTelemetryService:                                               │
    // │   - Agent decision tracking (CallLLM, Complete, Terminate)             │
    // │   - Circuit breaker trigger counting                                   │
    // │   - Iteration histograms per orchestration run                         │
    // │   - State-aware distributed tracing (AgentLoopState context)           │
    // │                                                                         │
    // │ • AgentLoggingService:                                                 │
    // │   - Agent decision logging with structured data                        │
    // │   - Circuit breaker warnings                                           │
    // │   - State snapshots at key orchestration points                        │
    // │   - Completion logging with iteration counts                           │
    // │                                                                         │
    // │ Applied: Created in Agent constructor, invoked throughout orchestration│
    // │ Collapse: Agent orchestration loop, not individual LLM calls              │
    // └────────────────────────────────────────────────────────────────────────┘
    //
    // WHY DUAL-LAYER?
    // ────────────────────────────────────────────────────────────────────────────
    // Microsoft middleware cannot access agent-specific context:
    //   ✗ Agent decisions (CallLLM vs Complete vs Terminate)
    //   ✗ Circuit breaker state
    //   ✗ Iteration tracking across multiple LLM calls
    //   ✗ AgentLoopState for rich contextual tracing
    //
    // HPD services cannot instrument LLM client internals:
    //   ✗ Token usage (requires IChatClient instrumentation)
    //   ✗ Provider-specific metadata (model, server address)
    //   ✗ Cache hit/miss tracking
    //
    // Together, they provide complete observability:
    //   ✓ "Why did the agent call the LLM?" (HPD)
    //   ✓ "What did the LLM say and how much did it cost?" (Microsoft)
    //   ✓ "Was the response cached?" (Microsoft)
    //   ✓ "How many iterations did the agent take?" (HPD)
    //
    // DEVELOPER EXPERIENCE:
    // ────────────────────────────────────────────────────────────────────────────
    // .WithTelemetry()  → Automatic: Microsoft middleware + HPD service
    // .WithLogging()    → Automatic: Microsoft middleware + HPD service
    // .WithDistributedCaching() → Automatic: Microsoft middleware only
    //
    // Result: Zero boilerplate, production-grade observability at both layers.
    //

    /// <summary>
    /// Enables dual-layer telemetry tracking for complete observability:
    /// <list type="bullet">
    /// <item><description><b>LLM-level (Microsoft):</b> Token usage, duration, distributed traces for LLM calls</description></item>
    /// <item><description><b>Agent-level (HPD):</b> Decision tracking, circuit breaker, iteration histograms</description></item>
    /// </list>
    /// </summary>
    /// <param name="sourceName">ActivitySource/Meter name (default: "HPD.Agent")</param>
    /// <param name="enableSensitiveData">Include prompts/responses in traces (default: false)</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// This method automatically registers both layers of telemetry:
    /// <list type="number">
    /// <item><description>Microsoft's <c>OpenTelemetryChatClient</c> middleware for LLM instrumentation</description></item>
    /// <item><description>HPD's <c>AgentTelemetryService</c> for agent orchestration instrumentation</description></item>
    /// </list>
    /// </para>
    /// <para><b>Requirements:</b> Call <c>WithServiceProvider()</c> with an <c>ILoggerFactory</c> registered.</para>
    /// <para><b>Metrics Emitted:</b></para>
    /// <list type="bullet">
    /// <item><description><c>gen_ai.client.token.usage</c> - Token consumption per LLM call (Microsoft)</description></item>
    /// <item><description><c>gen_ai.client.operation.duration</c> - LLM call latency (Microsoft)</description></item>
    /// <item><description><c>hpd.agent.decision.count</c> - Agent decisions (CallLLM/Complete/Terminate) (HPD)</description></item>
    /// <item><description><c>hpd.agent.circuit_breaker.triggered</c> - Circuit breaker activations (HPD)</description></item>
    /// <item><description><c>hpd.agent.iteration.count</c> - Iterations per orchestration run (HPD)</description></item>
    /// </list>
    /// </remarks>
    /// <example>
    /// <code>
    /// var agent = await new AgentBuilder()
    ///     .WithServiceProvider(services)  // ILoggerFactory required
    ///     .WithTelemetry(sourceName: "MyApp.Agent", enableSensitiveData: false)
    ///     .WithOpenAI(model: "gpt-4", apiKey: apiKey)
    ///     .BuildAsync();
    ///
    /// // Automatically instruments:
    /// // - LLM token usage, duration, traces (Microsoft)
    /// // - Agent decisions, iterations, circuit breaker (HPD)
    /// </code>
    /// </example>
    public AgentBuilder WithTelemetry(string? sourceName = null, bool enableSensitiveData = false)
    {
        var effectiveSourceName = sourceName ?? "HPD.Agent";

        // 1. Register Microsoft's OpenTelemetryChatClient middleware (user-facing LLM observability)
        // This provides LLM-level tracing (token usage, duration, model calls)
        this.UseChatClientMiddleware((client, services) =>
        {
            var loggerFactory = services?.GetService<ILoggerFactory>();
            var telemetryClient = new OpenTelemetryChatClient(
                client,
                loggerFactory?.CreateLogger(typeof(OpenTelemetryChatClient)),
                effectiveSourceName);

            telemetryClient.EnableSensitiveData = enableSensitiveData;

            return telemetryClient;
        });

        // 2. Internally create TelemetryEventObserver for agent-level observability (developer-only)
        // This tracks agent decisions, iterations, circuit breakers, etc.
        _eventSubscriptionFactories.Add(coordinator =>
        {
            var telemetryObserver = new TelemetryEventObserver(effectiveSourceName);
            return new CompositeDisposable(
                coordinator.Subscribe<AgentEvent>(telemetryObserver.HandleAsync, new HPD.Events.EventSubscriptionOptions
                {
                    OwnerScope = HPD.Events.EventOwnerScope.SameOwner
                }),
                telemetryObserver);
        });

        return this;
    }

    /// <summary>
    /// Registers a <see cref="TracingObserver"/> that converts the agent event stream
    /// into OpenTelemetry <see cref="System.Diagnostics.Activity"/> spans.
    ///
    /// Produces three span types:
    /// <list type="bullet">
    /// <item><description><b>agent.turn</b> — one per user message (root span)</description></item>
    /// <item><description><b>agent.iteration</b> — one per LLM call (child of turn)</description></item>
    /// <item><description><b>agent.tool_call</b> — one per tool execution (child of iteration)</description></item>
    /// </list>
    ///
    /// The host application must configure an OTLP exporter to ship spans to a backend:
    /// <code>
    /// builder.Services.AddOpenTelemetry()
    ///     .WithTracing(t => t
    ///         .AddSource("HPD.Agent")
    ///         .AddOtlpExporter());
    /// </code>
    /// </summary>
    /// <param name="sourceName">ActivitySource name (default: "HPD.Agent").</param>
    /// <param name="sanitizerOptions">
    /// Controls redaction and length caps on span payloads (tool results, error messages).
    /// Defaults to 4KB cap and sensitive-field redaction enabled.
    /// </param>
    public AgentBuilder WithTracing(string? sourceName = null, SpanSanitizerOptions? sanitizerOptions = null)
    {
        _eventSubscriptionFactories.Add(coordinator =>
        {
            var tracing = new TracingObserver(sourceName ?? "HPD.Agent", sanitizerOptions);
            return new CompositeDisposable(
                coordinator.Subscribe<AgentEvent>(tracing.HandleAsync, new HPD.Events.EventSubscriptionOptions
                {
                    OwnerScope = HPD.Events.EventOwnerScope.AllOwners
                }),
                tracing);
        });
        return this;
    }

    /// <summary>
    /// Enables comprehensive structured logging for observability:
    /// <list type="bullet">
    /// <item><description><b>LLM-level (Microsoft):</b> LLM invocation logging (requests/responses/errors)</description></item>
    /// <item><description><b>Agent-level (HPD):</b> Decision logging, state snapshots, circuit breaker warnings</description></item>
    /// <item><description><b>Unified Middleware:</b> Configurable logging at message turn, iteration, and function levels</description></item>
    /// </list>
    /// </summary>
    /// <param name="enableSensitiveData">Include prompts/responses at Trace level (default: false)</param>
    /// <param name="options">Optional logging middleware options. If null, uses default options (message turn + function logging).</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// This method automatically registers multiple layers of logging:
    /// <list type="number">
    /// <item><description>Microsoft's <c>LoggingChatClient</c> middleware for LLM invocation logging</description></item>
    /// <item><description>HPD's <c>LoggingEventObserver</c> for agent orchestration logging</description></item>
    /// <item><description>Unified <c>LoggingMiddleware</c> for configurable agent lifecycle logging</description></item>
    /// </list>
    /// </para>
    /// <para><b>Requirements:</b> Call <c>WithServiceProvider()</c> with an <c>ILoggerFactory</c> registered.</para>
    /// <para><b>Log Levels:</b></para>
    /// <list type="bullet">
    /// <item><description><c>Debug</c> - LLM invocations, agent decisions, completions</description></item>
    /// <item><description><c>Information</c> - Agent completion summaries, middleware logging</description></item>
    /// <item><description><c>Warning</c> - Circuit breaker triggers, missing dependencies</description></item>
    /// <item><description><c>Trace</c> - Full message/response content (sensitive data)</description></item>
    /// <item><description><c>Error</c> - LLM errors, agent errors</description></item>
    /// </list>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Default logging (message turns + functions)
    /// var agent = await new AgentBuilder()
    ///     .WithServiceProvider(services)
    ///     .WithLogging()
    ///     .WithOpenAI(model: "gpt-4", apiKey: apiKey)
    ///     .BuildAsync();
    ///
    /// // Minimal logging (just function names with timing)
    /// var agent = await new AgentBuilder()
    ///     .WithLogging(options: LoggingMiddlewareOptions.Minimal)
    ///     .BuildAsync();
    ///
    /// // Verbose logging (everything)
    /// var agent = await new AgentBuilder()
    ///     .WithLogging(options: LoggingMiddlewareOptions.Verbose)
    ///     .BuildAsync();
    ///
    /// // Custom configuration
    /// var agent = await new AgentBuilder()
    ///     .WithLogging(options: new LoggingMiddlewareOptions
    ///     {
    ///         LogFunction = true,
    ///         LogIteration = true,
    ///         IncludeArguments = false,
    ///         MaxStringLength = 500
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public AgentBuilder WithLogging(
        bool enableSensitiveData = false,
        LoggingMiddlewareOptions? options = null)
    {
        Config.Observability ??= new ObservabilityConfig();
        Config.Observability.Logging = options ?? LoggingMiddlewareOptions.Default;
        Config.Observability.EnableSensitiveLogging = enableSensitiveData;

        return this;
    }

    private void RegisterLoggingLayers(bool enableSensitiveData)
    {
        if (_loggingLayersRegistered)
            return;
        _loggingLayersRegistered = true;

        UseChatClientMiddleware((client, services) =>
        {
            var loggerFactory = services?.GetService<ILoggerFactory>();
            if (loggerFactory == null || loggerFactory == NullLoggerFactory.Instance)
            {
                _logger?.CreateLogger<AgentBuilder>().LogWarning(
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
    /// Enables logging with an explicit logger factory.
    /// Use this when you want to configure logging without using dependency injection.
    /// </summary>
    /// <param name="loggerFactory">The logger factory to use for all logging.</param>
    /// <param name="options">Optional logging middleware options. If null, uses default options.</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// var loggerFactory = LoggerFactory.Create(b => b.AddConsole());
    /// var agent = await new AgentBuilder()
    ///     .WithLogging(loggerFactory)
    ///     .WithProvider("openai", "gpt-4", apiKey)
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public AgentBuilder WithLogging(
        ILoggerFactory loggerFactory,
        LoggingMiddlewareOptions? options = null)
    {
        _logger = loggerFactory;
        return WithLogging(enableSensitiveData: false, options: options);
    }

    /// <summary>
    /// Registers a subscription factory against the agent event coordinator during build.
    /// </summary>
    public AgentBuilder WithEventSubscription(
        Func<HPD.Events.IEventCoordinator, IDisposable> subscriptionFactory)
    {
        ArgumentNullException.ThrowIfNull(subscriptionFactory);
        _eventSubscriptionFactories.Add(subscriptionFactory);
        return this;
    }

    /// <summary>
    /// Adds Microsoft's <see cref="DistributedCachingChatClient"/> to the chat-client pipeline.
    /// </summary>
    /// <param name="storage">
    /// Optional distributed cache. When omitted, an <see cref="IDistributedCache"/> is resolved from
    /// the configured service provider.
    /// </param>
    /// <param name="configure">Optional callback for cache-client behavior such as response coalescing.</param>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Cache expiration and storage policy belong to the registered <see cref="IDistributedCache"/>.
    /// This wrapper caches model responses only. Agent execution, tool execution, events, and thread
    /// journal writes continue to run normally on cache hits.
    /// </para>
    /// <para>
    /// Stateful requests with <see cref="ChatOptions.ConversationId"/>, background responses, and
    /// continuation tokens bypass response caching because their provider-side state is external
    /// to the serialized request.
    /// </para>
    /// </remarks>
    public AgentBuilder WithDistributedCaching(
        IDistributedCache? storage = null,
        Action<DistributedCachingChatClient>? configure = null)
    {
        this.UseChatClientMiddleware((client, services) =>
        {
            var cache = storage ?? services?.GetService<IDistributedCache>();
            if (cache is null)
            {
                throw new InvalidOperationException(
                    "Distributed caching requires an IDistributedCache registered in the agent service provider " +
                    "or supplied to WithDistributedCaching.");
            }

            var cachingClient = new HpdDistributedCachingChatClient(client, cache);
            var metadata = client.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
            var cacheKeyValues = new List<object>();
            if (!string.IsNullOrWhiteSpace(metadata?.ProviderName))
                cacheKeyValues.Add(metadata.ProviderName);
            if (!string.IsNullOrWhiteSpace(metadata?.DefaultModelId))
                cacheKeyValues.Add(metadata.DefaultModelId);
            if (cacheKeyValues.Count > 0)
                cachingClient.CacheKeyAdditionalValues = cacheKeyValues;

            configure?.Invoke(cachingClient);
            return cachingClient;
        });

        return this;
    }

    /// <summary>
    /// Enable background responses by default for all runs.
    /// When enabled, providers that support background mode can return immediately
    /// with a continuation token instead of blocking until completion.
    /// </summary>
    /// <param name="enabled">Whether to enable background responses by default.</param>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Background responses help avoid HTTP gateway timeouts (e.g., AWS API Gateway 30s limit)
    /// by allowing the provider to start the operation and return a token for polling.
    /// </para>
    /// <para>
    /// This setting can be overridden per-request via <see cref="AgentRunConfig.AllowBackgroundResponses"/>.
    /// </para>
    /// </remarks>
    public AgentBuilder WithBackgroundResponses(bool enabled = true)
    {
        _config.BackgroundResponses ??= new BackgroundResponsesConfig();
        _config.BackgroundResponses.DefaultAllow = enabled;
        return this;
    }

    /// <summary>
    /// Configure background responses behavior with detailed options.
    /// </summary>
    /// <param name="configure">Action to configure background responses settings.</param>
    /// <returns>The builder for chaining.</returns>
    /// <example>
    /// <code>
    /// var agent = await new AgentBuilder()
    ///     .WithBackgroundResponses(config =>
    ///     {
    ///         config.DefaultAllow = true;
    ///         config.AutoPollToCompletion = true;
    ///         config.DefaultPollingInterval = TimeSpan.FromSeconds(3);
    ///         config.DefaultTimeout = TimeSpan.FromMinutes(10);
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public AgentBuilder WithBackgroundResponses(Action<BackgroundResponsesConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _config.BackgroundResponses ??= new BackgroundResponsesConfig();
        configure(_config.BackgroundResponses);
        return this;
    }

    /// <summary>
    /// Configures a callback to transform ChatOptions before each LLM call.
    /// This allows dynamic runtime configuration without middleware complexity.
    /// </summary>
    /// <param name="configureOptions">Callback to modify ChatOptions before each request</param>
    /// <example>
    /// <code>
    /// builder.WithOptionsConfiguration(opts =>
    /// {
    ///     opts.Temperature = Math.Min(opts.Temperature ?? 1.0f, 0.8f);
    ///     opts.AdditionalProperties ??= new();
    ///     opts.AdditionalProperties["request_id"] = Guid.NewGuid().ToString();
    /// });
    /// </code>
    /// </example>
    public AgentBuilder WithOptionsConfiguration(Action<ChatOptions> configureOptions)
    {
        _runtimeOptions.ConfigureOptions = configureOptions ?? throw new ArgumentNullException(nameof(configureOptions));
        return this;
    }

    /// <summary>
    /// Sets the default reasoning options applied to every LLM call made by this agent.
    /// Can be overridden per-run via <see cref="AgentRunConfig.Chat"/>'s Reasoning property.
    /// </summary>
    /// <param name="effort">How much reasoning effort the model should apply.</param>
    /// <param name="output">Whether reasoning content is returned in the response.</param>
    /// <returns>The builder instance for chaining</returns>
    public AgentBuilder WithReasoning(ReasoningEffort effort = ReasoningEffort.Medium, ReasoningOutput output = ReasoningOutput.Full)
    {
        var chatConfig = _config.EnsureChatClientConfig();
        chatConfig.Reasoning = new ReasoningOptions
        {
            Effort = effort,
            Output = output
        };
        return this;
    }

    /// <summary>
    /// Includes reasoning/thinking content when projecting conversation history back to the model.
    /// Reasoning is always recorded in thread events when observed; this controls only whether
    /// reasoning blocks are included when sending history back to the provider,
    /// which is required for Anthropic extended thinking to work correctly across turns
    /// (ProtectedData must be round-tripped verbatim).
    /// Default: false (reasoning shown during streaming but excluded from history to save tokens).
    /// </summary>
    public AgentBuilder WithReasoningInModelHistory(bool include = true)
    {
        _config.IncludeReasoningInModelHistory = include;
        return this;
    }

    /// <summary>
    /// Adds middleware to wrap the IChatClient for custom processing.
    /// Middleware is applied dynamically on each request, so runtime provider switching still works.
    /// </summary>
    /// <param name="middleware">Function that wraps an IChatClient with custom behavior</param>
    /// <returns>The builder instance for chaining</returns>
    /// <remarks>
    /// <para>
    /// Unlike traditional middleware that wraps at build time, this middleware is applied
    /// on every request. This means runtime provider switching automatically applies your
    /// middleware to the new provider.
    /// </para>
    /// <para>
    /// Middleware is applied in the order added (first added = outermost wrapper).
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder
    ///     .UseChatClientMiddleware((client, services) =>
    ///         new RateLimitingChatClient(client, maxRequestsPerMinute: 60))
    ///     .UseChatClientMiddleware((client, services) =>
    ///         new CostTrackingChatClient(client, services?.GetService&lt;ICostTracker&gt;()));
    /// </code>
    /// </example>
    public AgentBuilder UseChatClientMiddleware(Func<IChatClient, IServiceProvider?, IChatClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.Chat ??= new();
        _runtimeOptions.ClientMiddleware.Chat.Add(middleware);
        return this;
    }

    public AgentBuilder UseTextToSpeechClientMiddleware(Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.TextToSpeech ??= new();
        _runtimeOptions.ClientMiddleware.TextToSpeech.Add(middleware);
        return this;
    }

    public AgentBuilder UseSpeechToTextClientMiddleware(Func<ISpeechToTextClient, IServiceProvider?, ISpeechToTextClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.SpeechToText ??= new();
        _runtimeOptions.ClientMiddleware.SpeechToText.Add(middleware);
        return this;
    }

    public AgentBuilder UseRealtimeClientMiddleware(Func<IRealtimeClient, IServiceProvider?, IRealtimeClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.Realtime ??= new();
        _runtimeOptions.ClientMiddleware.Realtime.Add(middleware);
        return this;
    }

    public AgentBuilder UseImageGeneratorMiddleware(Func<IImageGenerator, IServiceProvider?, IImageGenerator> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.ImageGeneration ??= new();
        _runtimeOptions.ClientMiddleware.ImageGeneration.Add(middleware);
        return this;
    }

    public AgentBuilder UseEmbeddingGeneratorMiddleware(Func<IEmbeddingGenerator, IServiceProvider?, IEmbeddingGenerator> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.Embeddings ??= new();
        _runtimeOptions.ClientMiddleware.Embeddings.Add(middleware);
        return this;
    }

    public AgentBuilder UseHostedFileClientMiddleware(Func<IHostedFileClient, IServiceProvider?, IHostedFileClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _runtimeOptions.ClientMiddleware ??= new();
        _runtimeOptions.ClientMiddleware.HostedFiles ??= new();
        _runtimeOptions.ClientMiddleware.HostedFiles.Add(middleware);
        return this;
    }

    /// <summary>
    /// Sets an existing chat client to use instead of creating one from a provider.
    /// This is useful for SubAgents that want to inherit the parent's chat client.
    /// </summary>
    /// <param name="client">The chat client to use</param>
    /// <returns>The builder for method chaining</returns>
    /// <remarks>
    /// When this is set, the agent will use this client instead of creating a new one
    /// from the Provider configuration. The Provider configuration will still be validated
    /// but won't be used to create a client.
    /// </remarks>
    public AgentBuilder WithChatClient(IChatClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _baseClient = client;
        return this;
    }

    /// <summary>
    /// Sets the agent name
    /// </summary>
    /// <summary>
    /// Sets the run configuration the runtime uses for work it starts itself, such as goal
    /// continuations and background operation notifications.
    /// </summary>
    /// <param name="runConfig">The runtime run configuration.</param>
    /// <returns>The same builder.</returns>
    public AgentBuilder WithRuntimeRunConfig(AgentRunConfig runConfig)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        _runtimeRunConfig = runConfig;
        return this;
    }

    private AgentRunConfig? _runtimeRunConfig;

    // The runtime catalog this builder's agent belongs to. A builder the runtime creates for another
    // definition shares its parent's catalog; a user's builder creates and owns a new one.
    internal AgentRuntimeCatalog? _runtimeCatalog;
    private List<IAgentMiddleware>? _runtimeMiddlewares;
    private IServiceProvider? _hostServices;

    public AgentBuilder WithName(string name)
    {
        _config.Name = name ?? throw new ArgumentNullException(nameof(name));
        return this;
    }

    /// <summary>
    /// Configures validation behavior for provider configuration during agent building.
    /// </summary>
    /// <param name="enableAsync">Whether to perform async validation (network calls)</param>
    public AgentBuilder WithValidation(bool enableAsync)
    {
        _config.Validation = new ValidationConfig
        {
            EnableAsyncValidation = enableAsync
        };
        return this;
    }





    /// <summary>
    /// Builds the protocol-agnostic core agent asynchronously.
    /// Required for provider validation (LLM connectivity checks) during initialization.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for async operations</param>
    public async Task<Agent> BuildAsync(CancellationToken cancellationToken = default)
    {
        var agent = await BuildStoppedAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The runtime's lifetime is the object's lifetime: building starts it and disposal stops it.
            await agent.StartAsync(_runtimeRunConfig, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await agent.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return agent;
    }

    private async Task<Agent> BuildStoppedAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _buildState, 1) != 0)
            throw new InvalidOperationException("An AgentBuilder instance can build only one Agent.");
        ResolveEventComposition();
        _runtimeOptions.EventComposition = _runtimeOptions.EventComposition!
            .WithDurabilityPolicy(_eventDurabilityPolicy);
        try
        {
        if (_sessionStoreFactory is not null)
        {
            if (_runtimeOptions.SessionStore is not null)
                throw new InvalidOperationException("An explicit session store cannot be combined with a session-store factory.");
            _runtimeOptions.SessionStore = _sessionStoreFactory(_runtimeOptions.EventComposition!);
            _ownsSessionStore = true;
        }
        if (_runtimeOptions.SessionStore == null)
        {
            _runtimeOptions.SessionStore = new InMemorySessionStore(_runtimeOptions.EventComposition!.Codec);
            _ownsSessionStore = true;
            _logger?.CreateLogger<AgentBuilder>().LogInformation(
                "Using default InMemorySessionStore (in-memory, ephemeral). " +
                "Use .WithSessionStore() for persistence.");
        }
        _runtimeOptions.SessionStoreOptions ??= new SessionStoreOptions();

        if (!_hasExplicitContentStore && _contentStore is null && _implicitContentStoreFactory is not null)
        {
            _contentStore = _implicitContentStoreFactory();
            _ownsContentStore = true;
        }
        await ResolveStoredAgentDefinitionAsync(cancellationToken).ConfigureAwait(false);
        EnsureAutoConfiguration();
        ValidateEventAuthority();

        // Build the secret resolver chain FIRST (before BuildDependenciesAsync)
        // Providers need ISecretResolver available in the service provider during CreateChatClient
        if (!_secretResolverChainBuilt)
        {
            var resolvers = new List<ISecretResolver>();
            if (_secretResolver is not null)
            {
                resolvers.Add(_secretResolver);
            }
            else
            {
                resolvers.Add(new EnvironmentSecretResolver(BuildSecretAliasRegistry()));
                resolvers.AddRange(_additionalResolvers);
                if (_configuration != null)
                    resolvers.Add(new ConfigurationSecretResolver(_configuration));
            }
            _secretResolver = new ChainedSecretResolver(resolvers);
            _secretResolverChainBuilt = true;
        }
        var secretResolver = _secretResolver
            ?? throw new InvalidOperationException("The provider secret resolver chain was not initialized.");

        // Communication tools are capabilities, not ambient framework tools. Parent is
        // materialized into child definitions automatically; standalone agents only get it
        // when explicitly requested. AskUser is always an explicit agent/builder opt-in.
        if (_config.EnableParentCommunication == true &&
            !_builderAddedToolHarnesses.Contains(nameof(ParentToolHarness)))
            this.WithToolHarness<ParentToolHarness>();
        if (_config.AllowUserQuestions &&
            !_builderAddedToolHarnesses.Contains(nameof(QuestionToolHarness)))
            this.WithToolHarness<QuestionToolHarness>();
        var hostServices = _serviceProvider;
        _hostServices = hostServices;
        var ownsRuntimeCatalog = _runtimeCatalog is null;
        _runtimeCatalog ??= new AgentRuntimeCatalog(
            _runtimeOptions.AgentStore ??= new InMemoryAgentStore(),
            BuildRuntimeInstanceAsync,
            _runtimeOptions.DefinitionValidationLimits);
        // Middleware registered on the builder belongs to the runtime and reaches every agent it runs.
        // Captured before the build adds the middleware this agent's own definition implies.
        if (ownsRuntimeCatalog)
            _runtimeMiddlewares = _middlewares.ToList();
        if (hostServices?.GetService(typeof(AgentPolicyExtensionRegistry)) is AgentPolicyExtensionRegistry parentExtensions)
            _runtimeOptions.PolicyExtensions.SetParent(parentExtensions);
        if (_config.Goals is { Enabled: true } goals)
        {
            _goalMiddleware = new Goals.GoalMiddleware(goals, hostServices);
            if (!_builderAddedToolHarnesses.Contains(nameof(Goals.AgentGoalToolHarness)))
                this.WithToolHarness<Goals.AgentGoalToolHarness>();
        }
        if (_config.PlanMode is { Enabled: true } planMode)
        {
            if (!_builderAddedToolHarnesses.Contains(nameof(Planning.AgentPlanToolHarness)))
                this.WithToolHarness<Planning.AgentPlanToolHarness>();
            this.WithMiddleware(new Planning.AgentPlanAgentMiddleware(
                planMode,
                Logger?.CreateLogger<Planning.AgentPlanAgentMiddleware>()));
        }
        var externalRegistry = ResolveExternalIdentityRegistry(hostServices);
        var strategyRegistry = ResolveAuthenticationStrategyRegistry(hostServices);
        var storeRegistry = ResolveAuthorizationStoreRegistry(hostServices);
        var credentialSource = GetOptionalService<IProviderCredentialSource>(hostServices) ??
            new ProviderAuthenticationCoordinator(
                secretResolver,
                GetOptionalService<IProviderRuntimeSecretRegistry>(hostServices) ?? _runtimeSecretRegistry,
                externalRegistry,
                strategyRegistry,
                storeRegistry,
                GetOptionalService<IProviderAuthorizationTransactionStore>(hostServices),
                GetOptionalService<IProviderAuthorizationTransactionProtector>(hostServices),
                GetOptionalService<IProviderAuthorizationInteraction>(hostServices),
                GetOptionalService<Func<NormalizedProviderAuthorizationRequest, Uri>>(hostServices),
                GetOptionalService<TimeProvider>(hostServices),
                hostServices?.GetService(typeof(ProviderAuthorizationActivation)) is ProviderAuthorizationActivation activation
                    ? activation
                    : ProviderAuthorizationActivation.ExplicitOnly);

        // Publish only narrow runtime contracts. Provider packages never receive the root container.
        _serviceProvider = new CompositeServiceProvider(
            hostServices,
            secretResolver,
            credentialSource,
            externalRegistry,
            strategyRegistry,
            storeRegistry,
            _runtimeOptions.PolicyExtensions,
            _runtimeCatalog.Resolver);

        // Skill sources participate in epoch-zero tool construction, so their infrastructure
        // must be final before BuildDependenciesAsync invokes BuildToolOptionsAsync.
        if (_contentStore is null)
        {
            _contentStore = _serviceProvider.GetService<IContentStore>();
            if (_contentStore is null)
            {
                _contentStore = new InMemoryContentStore();
                _ownsContentStore = true;
                _logger?.CreateLogger<AgentBuilder>().LogInformation(
                    "Using default InMemoryContentStore (in-memory, ephemeral). " +
                    "Use .WithContentStore() for persistence (e.g., LocalFileContentStore).");
            }
        }
        if (_config.ToolOutputs.ContentRetrievalEnabled &&
            !_builderAddedToolHarnesses.Contains(nameof(ContentToolHarness)))
            this.WithToolHarness<ContentToolHarness>();
        if (_storedSkillSources.Count > 0)
        {
            _skillStore ??= _serviceProvider.GetService<ISkillStore>();
            MaterializeStoredSkillSources();
        }

        var buildData = await BuildDependenciesAsync(cancellationToken).ConfigureAwait(false);
        await RegisterCodeSubAgentsAsync(buildData, cancellationToken).ConfigureAwait(false);

        // Default content store: InMemoryContentStore for zero-config out-of-the-box experience (V3)
        // Users can override with WithContentStore() for persistent storage (LocalFileContentStore, etc.)
        // Content storage was resolved before dependency/tool construction.

        // Resolve config middlewares before auto-middleware registration
        // This enables Config = Base, Builder = Override/Extend pattern
        ResolveConfigMiddlewares();
        ResolveConfiguredMiddlewares();

        ActivateRegisteredFeatures();
        RegisterAutoMiddleware(buildData);
        var agent = CreateAgent(buildData);
        agent.RuntimeCatalog = _runtimeCatalog;
        agent.OwnsRuntimeCatalog = ownsRuntimeCatalog;
        if (ownsRuntimeCatalog)
            _runtimeCatalog.SetDefaultAgent(agent, agent.AgentId);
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
            await Cleanup(_harnessOwnerLifetime).ConfigureAwait(false);
            if (_ownsContentStore) await Cleanup(_contentStore).ConfigureAwait(false);
            if (_ownsSessionStore) await Cleanup(_runtimeOptions.SessionStore).ConfigureAwait(false);
            _contentStore = null;
            _runtimeOptions.SessionStore = null;
            _ownsContentStore = false;
            _ownsSessionStore = false;
            if (cleanupFailures.Count > 0)
                throw new AggregateException("Agent construction and rollback failed.", new[] { buildFailure }.Concat(cleanupFailures));
            throw;
        }
    }

    private static async ValueTask DisposeBuilderOwnedAsync(object? value)
    {
        if (value is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else
            (value as IDisposable)?.Dispose();
    }

    private void ResolveEventComposition()
    {
        if (_runtimeOptions.EventComposition is not null)
            return;

        if (_eventApplicationIdentity is not null)
        {
            if (AgentEventCompositionHost.TryGetApplication(_eventApplicationIdentity, out var selected))
            {
                _runtimeOptions.EventComposition = selected;
                return;
            }
            throw new InvalidOperationException($"No generated agent event composition is registered for application '{_eventApplicationIdentity}'.");
        }

        if (_runtimeOptions.SessionStore is not null)
        {
            foreach (var identity in AgentEventCompositionHost.GetApplicationIdentities())
            {
                if (AgentEventCompositionHost.TryGetApplication(identity, out var stored) &&
                    ReferenceEquals(stored.Codec, _runtimeOptions.SessionStore.EventCodec))
                {
                    _runtimeOptions.EventComposition = stored;
                    return;
                }
            }
        }

        if (AgentEventCompositionHost.TryGetDefaultApplication(out var defaultApplication))
        {
            _runtimeOptions.EventComposition = defaultApplication;
            return;
        }

        var identities = AgentEventCompositionHost.GetApplicationIdentities();
        if (identities.Count == 1 && AgentEventCompositionHost.TryGetApplication(identities[0], out var sole))
        {
            _runtimeOptions.EventComposition = sole;
            return;
        }

        if (identities.Count == 0 &&
            AgentEventCompositionHost.TryComposeRegisteredModules(out var moduleComposition))
        {
            _runtimeOptions.EventComposition = moduleComposition;
            return;
        }

        throw new InvalidOperationException(identities.Count == 0
            ? "No agent event composition is available. Supply WithEventComposition(...), reference a generated event module, or publish a generated application composition."
            : $"Multiple agent event compositions are registered ({string.Join(", ", identities)}). Select one with WithEventApplicationIdentity(...)." );
    }

    private void ValidateEventAuthority()
    {
        var composition = _runtimeOptions.EventComposition!;
        if (_runtimeOptions.SessionStore is not null &&
            !ReferenceEquals(_runtimeOptions.SessionStore.EventCodec, composition.Codec))
        {
            throw new InvalidOperationException(
                "The configured session store does not own the selected application event codec.");
        }

        foreach (var factory in _selectedToolHarnessFactories)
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
        _permissionOverrides.ValidateFunctions(functions);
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

    private IProviderExternalIdentityRegistry ResolveExternalIdentityRegistry(IServiceProvider? services)
    {
        if (_externalIdentityRegistrations.Count == 0 &&
            services?.GetService<IProviderExternalIdentityRegistry>() is { } existing)
            return existing;
        return new ProviderExternalIdentityRegistry(
            _externalIdentityRegistrations.Concat(
                services?.GetServices<IProviderExternalIdentityRegistration>() ?? []));
    }

    private static TService? GetOptionalService<TService>(IServiceProvider? services) =>
        services is null ? default : services.GetService<TService>();

    private IProviderAuthenticationStrategyRegistry ResolveAuthenticationStrategyRegistry(IServiceProvider? services)
    {
        if (_authenticationStrategies.Count == 0 &&
            services?.GetService<IProviderAuthenticationStrategyRegistry>() is { } existing)
            return existing;
        return new ProviderAuthenticationStrategyRegistry(
            _authenticationStrategies.Concat(
                services?.GetServices<IProviderAuthenticationStrategy>() ?? []));
    }

    private IProviderAuthorizationStoreRegistry ResolveAuthorizationStoreRegistry(IServiceProvider? services)
    {
        if (_authorizationStores.Count == 0 &&
            services?.GetService<IProviderAuthorizationStoreRegistry>() is { } existing)
            return existing;
        return new ProviderAuthorizationStoreRegistry(
            _authorizationStores.Concat(
                services?.GetServices<ProviderAuthorizationStoreRegistration>() ?? []));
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
                SuppliedAgentConfiguration supplied => AgentConfigSnapshot.Create(supplied.Config),
                ParentAgentConfiguration => AgentConfigSnapshot.Create(_config),
                _ => throw new ArgumentOutOfRangeException(nameof(definition.Configuration))
            };
            config.EnableParentCommunication ??= true;
            _runtimeCatalog!.RegisterCode(definition.AgentId, config, declaration.CapabilityId.Value);
        }
    }

    /// <summary>
    /// Builds another agent this runtime runs: its own definition plus the runtime composition
    /// (stores, services, providers and secrets, events) and the builder's middleware, shared as one
    /// instance each. Harnesses and definition middleware come from the agent's own definition.
    /// </summary>
    private Task<Agent> BuildRuntimeInstanceAsync(AgentConfig config, string agentId, CancellationToken cancellationToken)
    {
        var child = new AgentBuilder(config, _providerRegistry)
        {
            _runtimeCatalog = _runtimeCatalog,
            _serviceProvider = _hostServices,
            _secretResolver = _secretResolver,
            _secretResolverChainBuilt = _secretResolverChainBuilt,
            _logger = _logger,
            _eventApplicationIdentity = _eventApplicationIdentity,
            _eventDurabilityPolicy = _eventDurabilityPolicy,
            _contentStore = _contentStore,
            _hasExplicitContentStore = _contentStore is not null,
            _runtimeRunConfig = _runtimeRunConfig,
            _runtimeSecretRegistry = _runtimeSecretRegistry,
            _ownsRuntimeSecretRegistry = false
        };
        child._runtimeOptions.AgentId = agentId;
        child._runtimeOptions.AgentStore = _runtimeOptions.AgentStore;
        child._runtimeOptions.DefinitionValidationLimits = _runtimeOptions.DefinitionValidationLimits;
        child._runtimeOptions.AgentStoreOptions = new AgentStoreOptions { PersistOnBuild = false };
        child._runtimeOptions.SessionStore = _runtimeOptions.SessionStore;
        child._runtimeOptions.SessionStoreOptions = _runtimeOptions.SessionStoreOptions;
        child._runtimeOptions.EventComposition = _runtimeOptions.EventComposition;
        child._runtimeOptions.RuntimeEventOwner = _runtimeCatalog!.DefaultAgent?.EventCoordinator;
        child._externalIdentityRegistrations.AddRange(_externalIdentityRegistrations);
        child._authenticationStrategies.AddRange(_authenticationStrategies);
        child._authorizationStores.AddRange(_authorizationStores);
        // A middleware the definition declares supersedes the runtime's shared instance of the same type.
        var declared = DeclaredMiddlewareTypes(config);
        var runtimeMiddlewares = (_runtimeMiddlewares ?? [])
            .Where(middleware => !declared.Contains(middleware.GetType()))
            .ToList();
        child._middlewares.AddRange(runtimeMiddlewares);
        child._runtimeOptions.RuntimeOwnedMiddlewares =
            new HashSet<IAgentMiddleware>(runtimeMiddlewares, ReferenceEqualityComparer.Instance);
        return child.BuildAsync(cancellationToken);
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

    private void MaterializeStoredSkillSources()
    {
        var resolved = new List<(string Owner, IContentBackedSkillStore Store, SkillQuery Query)>();
        foreach (var (owner, registrations) in _storedSkillSources)
        {
            foreach (var registration in registrations)
            {
                var store = registration.Store ?? _skillStore as IContentBackedSkillStore
                    ?? throw new InvalidOperationException(
                        $"Toolharness '{owner}' requested stored skills, but no content-backed ISkillStore is configured. " +
                        "Call WithSkillStore(...), register IContentBackedSkillStore/ISkillStore in DI, or use AddSkillSource(...).");
                resolved.Add((owner, store, registration.Query));
            }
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
        _storedSkillSources.Clear();
    }

    private async Task ResolveStoredAgentDefinitionAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_runtimeOptions.AgentId))
            return;

        var agentId = _runtimeOptions.AgentId;
        var storeWasProvided = _runtimeOptions.AgentStore != null;
        var store = _runtimeOptions.AgentStore ??= new InMemoryAgentStore();

        var stored = await store.LoadAsync(agentId, cancellationToken).ConfigureAwait(false);
        if (stored?.Config != null)
        {
            MergeStoredConfigIntoCurrent(stored.Config);
        }

        _runtimeOptions.AgentId = agentId;
        _runtimeOptions.AgentStore = store;
        if (_config.Name == new AgentConfig().Name)
            _config.Name = agentId;

        var shouldPersist =
            _runtimeOptions.AgentStoreOptions?.PersistOnBuild == true ||
            !storeWasProvided;

        if (!shouldPersist)
            return;

        var storedConfig = AgentConfigSnapshot.Create(_config);
        await store.SaveAsync(new StoredAgent
        {
            Id = agentId,
            Config = storedConfig,
            CreatedAt = stored?.CreatedAt ?? DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Metadata = stored?.Metadata
        }, cancellationToken).ConfigureAwait(false);
    }

    private void MergeStoredConfigIntoCurrent(AgentConfig storedConfig)
    {
        var defaultConfig = new AgentConfig();
        var currentJson = SerializeConfigToObject(_config);
        var defaultJson = SerializeConfigToObject(defaultConfig);

        foreach (var property in typeof(AgentConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || !property.CanWrite)
                continue;

            if (property.GetCustomAttribute<JsonIgnoreAttribute>() != null)
                continue;

            var jsonName = GetJsonPropertyName(property);
            var currentIsDefault = IsJsonPropertyDefault(currentJson, defaultJson, jsonName);
            if (!currentIsDefault)
                continue;

            var storedValue = property.GetValue(storedConfig);
            if (storedValue != null)
                property.SetValue(_config, storedValue);
        }
    }

    private static JsonObject SerializeConfigToObject(AgentConfig config)
    {
        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        return JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidOperationException("Failed to serialize AgentConfig for store merge.");
    }

    private static bool IsJsonPropertyDefault(JsonObject current, JsonObject defaultConfig, string jsonName)
    {
        var hasCurrent = current.TryGetPropertyValue(jsonName, out var currentValue);
        var hasDefault = defaultConfig.TryGetPropertyValue(jsonName, out var defaultValue);

        if (!hasCurrent && !hasDefault)
            return true;

        if (hasCurrent != hasDefault)
            return false;

        return JsonNode.DeepEquals(currentValue, defaultValue);
    }

    private static string GetJsonPropertyName(PropertyInfo property)
    {
        var attr = property.GetCustomAttribute<JsonPropertyNameAttribute>();
        if (attr != null)
            return attr.Name;

        var name = property.Name;
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Registers all auto-middleware (error handling, compaction, tool Collapsing, etc).
    /// Called by both sync and async build paths to eliminate code duplication.
    /// </summary>
    private Goals.GoalMiddleware? _goalMiddleware;

    private void RegisterConfiguredResilienceMiddleware()
    {
        var resilience = _config.Resilience;
        if (resilience?.Retry is { } retry)
        {
            var retryMiddleware = _middlewares.OfType<RetryMiddleware>().FirstOrDefault();
            if (retryMiddleware is null)
            {
                retryMiddleware = new RetryMiddleware(retry);
                _middlewares.Add(retryMiddleware);
            }

            if (retry.FunctionCustomRetryStrategy is { } functionStrategy)
            {
                var configured = ResolveFunctionRetryStrategy(
                    functionStrategy,
                    "resilience.retry.functionCustomRetryStrategy");
                retryMiddleware.FunctionCustomRetryStrategy ??= configured;
            }
            if (retry.ModelCustomRetryStrategy is { } modelStrategy)
            {
                var configured = ResolveModelRetryStrategy(
                    modelStrategy,
                    "resilience.retry.modelCustomRetryStrategy");
                retryMiddleware.ModelCustomRetryStrategy ??= configured;
            }
        }
        if (resilience?.CircuitBreaker is { } circuitBreaker &&
            !_middlewares.OfType<CircuitBreakerMiddleware>().Any())
        {
            _middlewares.Add(new CircuitBreakerMiddleware
            {
                MaxConsecutiveCalls = circuitBreaker.MaxConsecutiveCalls,
                TerminationMessageTemplate = circuitBreaker.TerminationMessageTemplate
            });
        }
        if (resilience?.ConsecutiveErrors is { } consecutive &&
            !_middlewares.OfType<ErrorTrackingMiddleware>().Any())
        {
            _middlewares.Add(new ErrorTrackingMiddleware
            {
                MaxConsecutiveErrors = consecutive.MaxConsecutiveErrors,
                TerminationMessageTemplate = consecutive.TerminationMessageTemplate
            });
        }
        if (resilience?.TotalErrors is { } total)
        {
            var middleware = _middlewares.OfType<TotalErrorThresholdMiddleware>().FirstOrDefault();
            if (middleware is null)
            {
                middleware = new TotalErrorThresholdMiddleware
                {
                    MaxTotalErrors = total.MaxTotalErrors,
                    TerminationMessageTemplate = total.TerminationMessageTemplate
                };
                _middlewares.Add(middleware);
            }

            if (total.CustomErrorDetector is { } detectorName)
            {
                var configured = ResolveErrorDetector(
                    detectorName,
                    "resilience.totalErrors.customErrorDetector");
                middleware.CustomErrorDetector ??= configured;
            }
        }
        if (resilience?.FunctionTimeout is { } timeout &&
            !_middlewares.OfType<Middleware.Function.FunctionTimeoutMiddleware>().Any())
        {
            _middlewares.Add(new Middleware.Function.FunctionTimeoutMiddleware(timeout));
        }

        if (_config.Privacy?.PII is { } pii)
        {
            var middleware = _middlewares.OfType<PIIMiddleware>().FirstOrDefault();
            if (middleware is null)
            {
                middleware = new PIIMiddleware
                {
                    EmailStrategy = pii.EmailStrategy,
                    CreditCardStrategy = pii.CreditCardStrategy,
                    SSNStrategy = pii.SSNStrategy,
                    PhoneStrategy = pii.PhoneStrategy,
                    IPAddressStrategy = pii.IPAddressStrategy,
                    ApplyToInput = pii.ApplyToInput,
                    ApplyToOutput = pii.ApplyToOutput,
                    ApplyToToolResults = pii.ApplyToToolResults
                };
                foreach (var detector in pii.CustomDetectors)
                {
                    middleware.AddCustomDetector(
                        detector.Name,
                        detector.Pattern,
                        detector.Strategy,
                        detector.Replacement);
                }
                _middlewares.Insert(0, middleware);
            }

            if (pii.ExternalDetector is { } detectorName)
            {
                var configured = ResolveExternalPIIDetector(
                    detectorName,
                    "privacy.pii.externalDetector");
                middleware.ExternalDetector ??= configured;
            }
        }

        if (_config.Observability?.Logging is not null)
        {
            RegisterLoggingLayers(_config.Observability.EnableSensitiveLogging);
        }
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
        _middlewares.Add(new Middleware.Image.ImageMiddleware(
            new Middleware.Image.PassThroughImageStrategy()));

        RegisterConfiguredResilienceMiddleware();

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
        if (_config.Observability?.Logging is { } loggingOptions)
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

        if (_duplicateToolHarnessMiddlewareOverrides.Count > 0)
            throw new InvalidOperationException(
                "Duplicate ToolHarness middleware overrides were registered: " +
                string.Join(", ", _duplicateToolHarnessMiddlewareOverrides.Select(static conflict =>
                    $"{conflict.HarnessName}:{conflict.MiddlewareType.FullName}")));

        var agentResources = new AgentResourceRegistry(
            _selectedToolHarnessFactories.SelectMany(static factory => factory.AgentResources ?? []));
        var agent = new Agent(
            _config!,
            buildData.ClientToUse,
            buildData.MergedOptions,
            _functionToToolHarnessMap,
            _functionToSkillMap,
            _middlewares.Concat(agentResources.Resources.Values.OfType<IAgentMiddleware>()).ToList(),
            _serviceProvider,
            _eventSubscriptionFactories,
            _providerRegistry,
            _contentStore,
            _stateFactories,
            buildData.OwnedHttpClients,
            buildData.ClientSet,
            _ownsRuntimeSecretRegistry ? _runtimeSecretRegistry : null,
            _ownsSessionStore,
            _ownsContentStore,
            agentResources,
            _runtimeOptions);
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
            _runtimeOptions.ServerConfiguredTools?.OfType<AIFunction>() ?? []));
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
                AddCapabilitySource(new AgentCapabilitySourceRegistration(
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
                CaptureNativeSkills(factory, instance, GetToolHarnessContext(factory) ?? _defaulTMetadata);
                generated = factory.CreateFunctions(instance, GetToolHarnessContext(factory) ?? _defaulTMetadata, serialization);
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

        return new AgentClientSet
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

    private TClient ApplyMiddleware<TClient>(TClient client, IReadOnlyList<Func<TClient, IServiceProvider?, TClient>>? middleware, string description)
    {
        if (middleware == null) return client;
        var effective = client;
        for (var index = middleware.Count - 1; index >= 0; index--)
            effective = middleware[index](effective, _serviceProvider) ?? throw new InvalidOperationException($"{description} middleware returned null.");
        return effective;
    }

    private TComponent ApplyMiddleware<TComponent>(TComponent component, IReadOnlyList<Func<TComponent, ProviderComponentLifetimeContext, IServiceProvider?, TComponent>>? middleware, ProviderComponentLifetimeContext context, string description)
    {
        if (middleware == null) return component;
        var effective = component;
        for (var index = middleware.Count - 1; index >= 0; index--)
            effective = middleware[index](effective, context, _serviceProvider) ?? throw new InvalidOperationException($"{description} middleware returned null.");
        return effective;
    }
    /// <summary>
    /// Builds all dependencies needed for agent construction.
    /// </summary>
    private async Task<AgentBuildDependencies> BuildDependenciesAsync(CancellationToken cancellationToken)
    {
        // === TESTING BYPASS: If BaseClient is already set, skip provider resolution ===
        // This allows tests to inject fake clients without configuring a real provider
        if (_baseClient != null)
        {
            var testErrorHandler = ResolveSelectedProviderErrorHandler();
            var toolBuild = await BuildToolOptionsAsync(cancellationToken).ConfigureAwait(false);
            var chatConfig = _config.ResolveClientConfig(ProviderClientFamily.Chat);
            var executionIdentity = CreateHostOwnedChatClientIdentity(_baseClient, chatConfig);
            return new AgentBuildDependencies(
                AgentClientSet.ForChat(_baseClient, chatConfig, executionIdentity),
                toolBuild.MergedOptions,
                testErrorHandler,
                OwnedHttpClients: toolBuild.OwnedHttpClients);
        }

        // Provider-backed clients are invocation resources. The builder retains only
        // their defaults and runtime services; the run resolver acquires clients lazily.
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

    private static ProviderClientExecutionIdentity CreateHostOwnedChatClientIdentity(
        IChatClient client,
        ProviderClientConfig? config)
    {
        if (client.GetService(typeof(ProviderClientExecutionIdentity))
            is ProviderClientExecutionIdentity declared)
        {
            return ProviderClientExecutionIdentity.CreateSafe(
                declared.ProviderKey,
                declared.BackendKey,
                ProviderClientFamily.Chat,
                declared.ModelName,
                declared.OperationAdapterKey,
                declared.UsageSemanticsKey);
        }

        var providerKey =
            !string.IsNullOrWhiteSpace(config?.Provider?.Key) &&
            !string.IsNullOrWhiteSpace(config.Provider.Backend)
                ? config.Provider.Key
                : "host";
        var backendKey =
            providerKey == "host"
                ? "custom"
                : config!.Provider!.Backend!;
        return ProviderClientExecutionIdentity.CreateSafe(
            providerKey,
            backendKey,
            ProviderClientFamily.Chat,
            config?.ModelName,
            "host/custom/chat",
            "host/custom");
    }

    private void EnsureAutoConfiguration()
    {
        if (_configuration != null)
            return;

        try
        {
            // Load from the output directory for normal app execution and from the
            // current directory for `dotnet run` from a project folder.
            var basePath = AppContext.BaseDirectory ?? Directory.GetCurrentDirectory();
            var currentPath = Directory.GetCurrentDirectory();

            var configuration = new ConfigurationBuilder()
                .SetBasePath(basePath)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);

            if (!string.Equals(basePath, currentPath, StringComparison.Ordinal))
            {
                configuration.AddJsonFile(
                    Path.Combine(currentPath, "appsettings.json"),
                    optional: true,
                    reloadOnChange: true);
            }

            if (Assembly.GetEntryAssembly() is { } entryAssembly)
            {
                configuration.AddUserSecrets(entryAssembly, optional: true, reloadOnChange: true);
            }

            _configuration = configuration
                .AddEnvironmentVariables()
                .Build();
        }
        catch (Exception ex)
        {
            // If auto-configuration fails, we'll continue without it
            // and provide helpful error message later if API key is missing.
            Console.WriteLine($"[AgentBuilder] Auto-configuration warning: {ex.Message}");
        }
    }

    public bool IsProviderRegistered(string providerKey) => _providerRegistry.IsRegistered(providerKey);

    public IReadOnlyCollection<string> GetAvailableProviders() => _providerRegistry.GetRegisteredProviders();

    private static bool TryGetExactConfigurationValue(IConfiguration configuration, string key, out string value)
    {
        foreach (var pair in configuration.AsEnumerable())
        {
            if (string.Equals(pair.Key, key, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(pair.Value))
            {
                value = pair.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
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
        var serverFunctions = _runtimeOptions.ServerConfiguredTools?.OfType<AIFunction>().ToArray() ?? [];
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


    /// <summary>
    /// Creates a new builder instance
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Provider assembly loading uses reflection in non-AOT scenarios")]
    public static AgentBuilder Create() => new();


    // Public properties for extension methods
    /// <summary>
    /// Gets the agent name for use in extension methods
    /// </summary>
    public string AgentName => _config.Name;

    /// <summary>
    /// Gets the configuration instance for this builder (if provided).
    /// Used by extension methods and ToolHarnesses to access configuration values.
    /// </summary>
    public IConfiguration? Configuration => _configuration;

    /// <summary>
    /// Gets the configuration object for this builder.
    /// Used by provider extension methods to configure provider-specific settings.
    /// </summary>
    public AgentConfig Config => _config;

    /// <summary>
    /// Gets host-owned runtime state used during construction.
    /// </summary>
    internal AgentRuntimeOptions RuntimeOptions => _runtimeOptions;

    internal AgentBuilder WithSourceDirectory(string sourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        _runtimeOptions.SourceDirectory = Path.GetFullPath(sourceDirectory);
        return this;
    }

    /// <summary>
    /// Gets the provider registry used by this builder.
    /// Extension packages use this to resolve provider-backed clients through the
    /// same registry as the core agent.
    /// </summary>
    public IProviderRegistry ProviderRegistry => _providerRegistry;

    /// <summary>
    /// Internal access to base client for extension methods
    /// </summary>
    internal IChatClient? BaseClient
    {
        get => _baseClient;
        set => _baseClient = value;
    }


    /// <summary>
    /// Internal access to provider configs for extension methods
    /// </summary>
    internal Dictionary<Type, object> ProviderConfigs => _providerConfigs;

    /// <summary>
    /// Internal access to service provider for extension methods
    /// </summary>
    public IServiceProvider? ServiceProvider => _serviceProvider;

    /// <summary>
    /// Gets the logger factory for use in extension methods.
    /// Used by MCP and other extension methods to create loggers.
    /// </summary>
    public ILoggerFactory? Logger => _logger;

    /// <summary>
    /// Internal access to Collapsed Middleware manager for extension methods
    /// </summary>

    /// <summary>
    /// Internal access to default ToolHarness context for extension methods
    /// </summary>
    internal IToolMetadata? DefaulTMetadata
    {
        get => _defaulTMetadata;
        set => _defaulTMetadata = value;
    }

    /// <summary>
    /// Public access to ToolHarness contexts for extension methods and external configuration
    /// </summary>
    internal Dictionary<string, IToolMetadata?> ToolHarnessContexts => _toolharnessContexts;

    /// <summary>
    /// Configures serializer options used to marshal tool return values into event-safe JSON payloads.
    /// </summary>
    public AgentBuilder WithToolSerializerOptions(JsonSerializerOptions serializerOptions)
    {
        ArgumentNullException.ThrowIfNull(serializerOptions);

        var options = new JsonSerializerOptions(serializerOptions);
        options.IncludeFields = true;
        if (AIJsonUtilities.DefaultOptions.TypeInfoResolver is { } aiResolver)
            options.TypeInfoResolverChain.Add(aiResolver);
        options.TypeInfoResolverChain.Add(HPDJsonContext.Default);
        options.TypeInfoResolverChain.Add(Serialization.HpdAgentJsonUtilities.RegisteredResolver);
        Serialization.HpdAgentJsonUtilities.RegisterContentTypes(options);
        options.MakeReadOnly();
        _toolSerializerOptions = options;
        return this;
    }

    /// <summary>
    /// Gets the configured middleware pipeline in execution order.
    /// </summary>
    public IReadOnlyList<Middleware.IAgentMiddleware> Middlewares => _middlewares;

    /// <summary>
    /// Internal access to permission Middlewares for extension methods
    /// </summary>

    /// <summary>
    /// Adds a native function to the agent (used by FFI layer for Rust, C++, etc.)
    /// This method is intended primarily for FFI integration with native ToolHarnesses.
    /// </summary>
    public AgentBuilder WithNativeFunction(HPDAIFunctionFactory.HPDAIFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        _runtimeOptions.ServerConfiguredTools ??= new List<AITool>();
        _runtimeOptions.ServerConfiguredTools.Add(function);

        return this;
    }

}


#region Middleware Extensions
/// <summary>
/// Extension methods for configuring middleware for the AgentBuilder.
/// </summary>
public static class AgentBuilderMiddlewareExtensions
{
    /// <summary>
    /// Adds a unified agent middleware instance.
    /// Supports Collapsing via extension methods (.AsGlobal(), .ForToolHarness(), .ForSkill(), .ForFunction()).
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="middleware">The unified middleware to add</param>
    /// <returns>The builder for chaining</returns>
    public static AgentBuilder WithMiddleware(this AgentBuilder builder, Middleware.IAgentMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(middleware);
        var type = middleware.GetType();
        builder.LoadMiddlewareRegistryFromAssembly(type.Assembly);
        if (builder._availableMiddlewares.Values.Any(factory => factory.MiddlewareType == type && factory.Config is not null))
            throw new InvalidOperationException(
                $"Middleware '{type}' takes IConfig<T>, so the framework must construct it. " +
                $"Register it with WithMiddleware<{type.Name}>(config) or AgentConfig.Middlewares.");
        builder._middlewares.Add(middleware);
        return builder;
    }

    /// <summary>Adds a configurable middleware, constructed by the framework with <paramref name="config"/>.</summary>
    public static AgentBuilder WithMiddleware<T>(this AgentBuilder builder, object config) where T : Middleware.IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);
        if (builder._configuredMiddlewares.Any(entry => entry.Type == typeof(T)))
            throw new InvalidOperationException($"Middleware '{typeof(T)}' configuration has already been supplied.");
        builder._configuredMiddlewares.Add((typeof(T), config));
        return builder;
    }

    /// <summary>
    /// Adds a unified agent middleware by type (will be instantiated).
    /// </summary>
    /// <typeparam name="T">The middleware type</typeparam>
    /// <param name="builder">The agent builder</param>
    /// <returns>The builder for chaining</returns>
    public static AgentBuilder WithMiddleware<T>(this AgentBuilder builder)
        where T : Middleware.IAgentMiddleware, new()
        => builder.WithMiddleware(new T());

    /// <summary>
    /// Adds multiple unified agent middlewares.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="middlewares">The middlewares to add</param>
    /// <returns>The builder for chaining</returns>
    public static AgentBuilder WithMiddlewares(this AgentBuilder builder, params Middleware.IAgentMiddleware[] middlewares)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(middlewares);
        foreach (var middleware in middlewares)
            builder.WithMiddleware(middleware);
        return builder;
    }

    /// <summary>
    /// Replaces the first middleware assignable to <typeparamref name="TExisting"/> while
    /// preserving its pipeline position. Additional matching middleware is removed.
    /// When no match exists, <paramref name="replacement"/> is appended.
    /// </summary>
    /// <typeparam name="TExisting">The concrete middleware type being replaced.</typeparam>
    /// <param name="builder">The agent builder.</param>
    /// <param name="replacement">The replacement middleware.</param>
    /// <returns>The same builder for chaining.</returns>
    public static AgentBuilder ReplaceMiddleware<TExisting>(
        this AgentBuilder builder,
        Middleware.IAgentMiddleware replacement)
        where TExisting : Middleware.IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(replacement);
        if (replacement is not TExisting)
        {
            throw new ArgumentException(
                $"Replacement middleware must be assignable to '{typeof(TExisting).FullName}'.",
                nameof(replacement));
        }

        var firstIndex = builder._middlewares.FindIndex(
            middleware => middleware is TExisting);
        if (firstIndex < 0)
        {
            builder._middlewares.Add(replacement);
            return builder;
        }

        builder._middlewares[firstIndex] = replacement;
        for (var index = builder._middlewares.Count - 1; index > firstIndex; index--)
        {
            if (builder._middlewares[index] is TExisting)
                builder._middlewares.RemoveAt(index);
        }

        return builder;
    }

    /// <summary>
    /// Inserts middleware before the first middleware assignable to
    /// <typeparamref name="TAnchor"/>. When no anchor exists, the middleware is appended
    /// so it remains before an anchor registered later during automatic composition.
    /// </summary>
    /// <typeparam name="TAnchor">The middleware type used as the ordering anchor.</typeparam>
    /// <param name="builder">The agent builder.</param>
    /// <param name="middleware">The middleware to insert.</param>
    /// <returns>The same builder for chaining.</returns>
    public static AgentBuilder InsertMiddlewareBefore<TAnchor>(
        this AgentBuilder builder,
        Middleware.IAgentMiddleware middleware)
        where TAnchor : Middleware.IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(middleware);
        var anchorIndex = builder._middlewares.FindIndex(
            existing => existing is TAnchor);
        if (anchorIndex < 0)
            builder._middlewares.Add(middleware);
        else
            builder._middlewares.Insert(anchorIndex, middleware);
        return builder;
    }

    /// <summary>
    /// Moves the first middleware assignable to <typeparamref name="TMiddleware"/>
    /// to the start of the pipeline. The operation is a no-op when no match exists.
    /// </summary>
    /// <typeparam name="TMiddleware">The concrete middleware type to move.</typeparam>
    /// <param name="builder">The agent builder.</param>
    /// <returns>The same builder for chaining.</returns>
    public static AgentBuilder MoveMiddlewareToStart<TMiddleware>(this AgentBuilder builder)
        where TMiddleware : Middleware.IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(builder);
        var index = builder._middlewares.FindIndex(
            middleware => middleware is TMiddleware);
        if (index <= 0)
            return builder;

        var middleware = builder._middlewares[index];
        builder._middlewares.RemoveAt(index);
        builder._middlewares.Insert(0, middleware);
        return builder;
    }

    /// <summary>
    /// Removes every middleware assignable to <typeparamref name="TMiddleware"/>.
    /// The operation is a no-op when no match exists.
    /// </summary>
    /// <typeparam name="TMiddleware">The concrete middleware type to remove.</typeparam>
    /// <param name="builder">The agent builder.</param>
    /// <returns>The same builder for chaining.</returns>
    public static AgentBuilder RemoveMiddleware<TMiddleware>(this AgentBuilder builder)
        where TMiddleware : Middleware.IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder._middlewares.RemoveAll(
            middleware => middleware is TMiddleware);
        return builder;
    }

    private static CircuitBreakerPolicy CircuitBreakerPolicyFrom(CircuitBreakerMiddleware middleware) => new()
    {
        MaxConsecutiveCalls = middleware.MaxConsecutiveCalls,
        TerminationMessageTemplate = middleware.TerminationMessageTemplate
    };

    private static ConsecutiveErrorPolicy ConsecutiveErrorPolicyFrom(ErrorTrackingMiddleware middleware) => new()
    {
        MaxConsecutiveErrors = middleware.MaxConsecutiveErrors,
        TerminationMessageTemplate = middleware.TerminationMessageTemplate
    };

    private static TotalErrorPolicy TotalErrorPolicyFrom(TotalErrorThresholdMiddleware middleware) => new()
    {
        MaxTotalErrors = middleware.MaxTotalErrors,
        TerminationMessageTemplate = middleware.TerminationMessageTemplate
    };

    private static PIIProtectionPolicy PIIProtectionPolicyFrom(PIIMiddleware middleware) => new()
    {
        EmailStrategy = middleware.EmailStrategy,
        CreditCardStrategy = middleware.CreditCardStrategy,
        SSNStrategy = middleware.SSNStrategy,
        PhoneStrategy = middleware.PhoneStrategy,
        IPAddressStrategy = middleware.IPAddressStrategy,
        ApplyToInput = middleware.ApplyToInput,
        ApplyToOutput = middleware.ApplyToOutput,
        ApplyToToolResults = middleware.ApplyToToolResults,
        CustomDetectors = middleware.CustomDetectors.Select(static detector => new DeclarativePIIDetector
        {
            Name = detector.Name,
            Pattern = detector.Pattern.ToString(),
            Strategy = detector.Strategy,
            Replacement = detector.Replacement
        }).ToList()
    };

    /// <summary>
    /// Adds circuit breaker middleware to prevent infinite loops from repeated identical tool calls.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="maxConsecutiveCalls">Maximum consecutive identical calls before triggering (default: 3)</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// The circuit breaker detects when the same tool is called with identical arguments
    /// multiple times consecutively, which typically indicates the agent is stuck in a loop.
    /// When triggered, execution terminates with a descriptive message.
    /// </remarks>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithCircuitBreaker(maxConsecutiveCalls: 3)
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithCircuitBreaker(this AgentBuilder builder, int maxConsecutiveCalls = 3)
    {
        var middleware = new CircuitBreakerMiddleware
        {
            MaxConsecutiveCalls = maxConsecutiveCalls
        };
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.CircuitBreaker = CircuitBreakerPolicyFrom(middleware);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds circuit breaker middleware with custom configuration.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Action to configure the circuit breaker middleware</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithCircuitBreaker(config =>
    ///     {
    ///         config.MaxConsecutiveCalls = 5;
    ///         config.TerminationMessageTemplate = "Loop detected for {toolName}. Stopping.";
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithCircuitBreaker(this AgentBuilder builder, Action<CircuitBreakerMiddleware> configure)
    {
        var middleware = new CircuitBreakerMiddleware();
        configure(middleware);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.CircuitBreaker = CircuitBreakerPolicyFrom(middleware);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds error tracking middleware to detect and handle consecutive tool execution errors.
    /// Terminates execution when errors exceed the specified threshold.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="maxConsecutiveErrors">Maximum consecutive errors before termination (default: 3)</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithErrorTracking(maxConsecutiveErrors: 5)
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithErrorTracking(this AgentBuilder builder, int maxConsecutiveErrors = 3)
    {
        var middleware = new ErrorTrackingMiddleware
        {
            MaxConsecutiveErrors = maxConsecutiveErrors
        };
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.ConsecutiveErrors = ConsecutiveErrorPolicyFrom(middleware);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds error tracking middleware with custom configuration.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Action to configure the error tracking middleware</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithErrorTracking(config =>
    ///     {
    ///         config.MaxConsecutiveErrors = 5;
    ///         config.CustomErrorDetector = result =>
    ///             result.Exception != null ||
    ///             result.Result?.ToString()?.Contains("FATAL") == true;
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithErrorTracking(this AgentBuilder builder, Action<ErrorTrackingMiddleware> configure)
    {
        var middleware = new ErrorTrackingMiddleware();
        configure(middleware);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.ConsecutiveErrors = ConsecutiveErrorPolicyFrom(middleware);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds total error threshold middleware to protect against gradual degradation.
    /// Tracks total errors across all iterations (regardless of type) and stops when threshold is exceeded.
    /// This complements ErrorTracking (consecutive same errors) and CircuitBreaker (identical calls).
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="maxTotalErrors">Maximum total errors before termination (default: 10)</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// Use this middleware when you want to protect against:
    /// - Different types of errors occurring progressively
    /// - Total degradation from mixed failure scenarios
    /// - Agents that keep trying despite multiple different problems
    /// </remarks>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithErrorTracking(maxConsecutiveErrors: 3)           // 3 consecutive same errors
    ///     .WithCircuitBreaker(maxConsecutiveCalls: 3)           // 3 identical tool calls
    ///     .WithTotalErrorThreshold(maxTotalErrors: 10)          // 10 total errors (any type)
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithTotalErrorThreshold(this AgentBuilder builder, int maxTotalErrors = 10)
    {
        var middleware = new TotalErrorThresholdMiddleware
        {
            MaxTotalErrors = maxTotalErrors
        };
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.TotalErrors = TotalErrorPolicyFrom(middleware);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds total error threshold middleware with custom configuration.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Action to configure the total error threshold middleware</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithTotalErrorThreshold(config =>
    ///     {
    ///         config.MaxTotalErrors = 15;
    ///         config.CustomErrorDetector = result =>
    ///             result.Exception != null ||
    ///             result.Result?.ToString()?.Contains("CRITICAL") == true;
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithTotalErrorThreshold(this AgentBuilder builder, Action<TotalErrorThresholdMiddleware> configure)
    {
        var middleware = new TotalErrorThresholdMiddleware();
        configure(middleware);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.TotalErrors = TotalErrorPolicyFrom(middleware);
        return builder.WithMiddleware(middleware);
    }

    //
    // FUNCTION-LEVEL ERROR HANDLING MIDDLEWARE
    //

    /// <summary>
    /// Adds provider-aware retry middleware for model and function calls.
    /// Uses settings from <see cref="AgentConfig.Resilience"/> for retry behavior.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// This middleware provides intelligent retry logic with a 3-tier priority system:
    /// </para>
    /// <list type="number">
    /// <item><b>Priority 1:</b> Custom strategy on the selected model or function retry policy</item>
    /// <item><b>Priority 2:</b> Provider-aware handling (respects Retry-After headers, error categorization)</item>
    /// <item><b>Priority 3:</b> Exponential backoff fallback (with jitter)</item>
    /// </list>
    /// <para>
    /// <b>Recommended Middleware Order:</b>
    /// </para>
    /// <code>
    /// .WithRetry()    // Outermost - retry the entire timeout operation
    /// .WithFunctionTimeout()  // Middle - timeout individual attempts
    /// .WithPermissions()      // Innermost - check permissions before execution
    /// </code>
    /// <para>
    /// The middleware uses settings from <c>AgentConfig.Resilience.Retry</c>:
    /// - ModelRetries and FunctionRetries budgets and backoff
    /// - FunctionRetries exclusions by harness, function, or action
    /// - Per-scope provider delay, category, and custom-strategy settings
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var config = new AgentConfig
    /// {
    ///     Resilience = new ResilienceConfig
    ///     {
    ///         Retry = new RetryPolicySection
    ///         {
    ///             FunctionRetries = new()
    ///             {
    ///                 MaxRetries = 5,
    ///                 RetryDelay = TimeSpan.FromSeconds(2)
    ///             }
    ///         }
    ///     }
    /// };
    ///
    /// await using var agent = await new AgentBuilder(config)
    ///     .WithRetry()  // Uses config.Resilience.Retry settings
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithRetry(this AgentBuilder builder)
    {
        EnsureRetryMiddlewareNotRegistered(builder);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.Retry ??= new RetryPolicySection();
        var retry = builder.Config.Resilience.Retry;
        // This convenience overload uses GenericErrorHandler. Hosts that need provider-specific
        // classification construct RetryMiddleware with their provider error handler.
        var middleware = new RetryMiddleware(retry);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds provider-aware retry middleware for model and function calls with custom configuration.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Action to configure model and function retry policy</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithRetry(config =>
    ///     {
    ///         config.FunctionRetries.MaxRetries = 5;
    ///         config.FunctionRetries.RetryDelay = TimeSpan.FromSeconds(2);
    ///         config.FunctionRetries.MaxRetriesByCategory =
    ///             new Dictionary&lt;ErrorCategory, int&gt;
    ///             {
    ///                 [ErrorCategory.RateLimitRetryable] = 10,
    ///                 [ErrorCategory.ServerError] = 3
    ///             };
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithRetry(this AgentBuilder builder, Action<RetryPolicySection> configure)
    {
        EnsureRetryMiddlewareNotRegistered(builder);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.Retry ??= new RetryPolicySection();
        configure(builder.Config.Resilience.Retry);
        // This convenience overload uses GenericErrorHandler. Hosts that need provider-specific
        // classification construct RetryMiddleware with their provider error handler.
        var middleware = new RetryMiddleware(builder.Config.Resilience.Retry);
        return builder.WithMiddleware(middleware);
    }

    private static void EnsureRetryMiddlewareNotRegistered(AgentBuilder builder)
    {
        if (builder.Middlewares.Any(middleware => middleware is RetryMiddleware))
        {
            throw new InvalidOperationException(
                "RetryMiddleware is already registered. Register retry handling exactly once.");
        }
    }

    /// <summary>
    /// Adds function timeout middleware to enforce execution time limits.
    /// Uses <see cref="ResilienceConfig.FunctionTimeout"/> when configured; otherwise this
    /// explicit convenience method applies a 30-second timeout. Building an agent without calling
    /// this method does not enable function timeouts unless the configuration contains a value.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// If a function takes longer than the configured timeout, it will be cancelled
    /// and a TimeoutException will be thrown.
    /// </para>
    /// <para>
    /// <b>Recommended Middleware Order:</b>
    /// </para>
    /// <code>
    /// .WithRetry()    // Outermost - retry the entire timeout operation
    /// .WithFunctionTimeout()  // Middle - timeout individual attempts
    /// .WithPermissions()      // Innermost - check permissions before execution
    /// </code>
    /// <para>
    /// When combined with RetryMiddleware , the timeout applies to EACH retry attempt
    /// independently, not to the total time across all attempts.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var config = new AgentConfig
    /// {
    ///     Resilience = new ResilienceConfig
    ///     {
    ///         FunctionTimeout = TimeSpan.FromMinutes(2)
    ///     }
    /// };
    ///
    /// await using var agent = await new AgentBuilder(config)
    ///     .WithFunctionTimeout()  // Uses config.Resilience.FunctionTimeout
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithFunctionTimeout(this AgentBuilder builder)
    {
        var timeout = builder.Config.Resilience?.FunctionTimeout ?? TimeSpan.FromSeconds(30);
        var middleware = new FunctionTimeoutMiddleware(timeout);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.FunctionTimeout = timeout;
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds function timeout middleware with a custom timeout value.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="timeout">Maximum time allowed for function execution</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithFunctionTimeout(TimeSpan.FromMinutes(5))
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithFunctionTimeout(this AgentBuilder builder, TimeSpan timeout)
    {
        var middleware = new FunctionTimeoutMiddleware(timeout);
        builder.Config.Resilience ??= new ResilienceConfig();
        builder.Config.Resilience.FunctionTimeout = timeout;
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds error formatting middleware for function errors and model-call failures.
    /// Uses AgentConfig.ErrorHandling.IncludeDetailedErrorsInChat, which defaults to <c>true</c>.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// This middleware controls how much exception detail is exposed to the LLM. With
    /// <c>IncludeDetailedErrorsInChat = true</c> (the default), the exception message is included
    /// in the model-facing error. With <c>false</c>, function errors are replaced with a generic
    /// message and model errors are sanitized.
    /// </para>
    /// <para>
    /// <b>Security Note:</b> The default (<c>IncludeDetailedErrorsInChat = true</c>) prioritizes
    /// model recovery and diagnostics. Set it to <c>false</c> for production-facing agents when
    /// errors may expose:
    /// - Stack traces
    /// - Database connection strings
    /// - File system paths
    /// - API keys or tokens
    /// </para>
    /// <para>
    /// <b>Recommended Middleware Order:</b>
    /// </para>
    /// <code>
    /// .WithRetry()      // Outermost - retry the entire operation
    /// .WithFunctionTimeout()    // Middle - timeout individual attempts
    /// .WithErrorFormatting()    // Innermost - format errors after all retries exhausted
    /// </code>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Default - detailed exception messages
    /// var config = new AgentConfig();
    /// await using var diagnosticAgent = await new AgentBuilder(config)
    ///     .WithErrorFormatting()
    ///     .BuildAsync();
    ///
    /// // Production-facing tools - hide exception details from the model
    /// var sanitizedConfig = new AgentConfig
    /// {
    ///     ErrorHandling = new ErrorHandlingConfig
    ///     {
    ///         IncludeDetailedErrorsInChat = false
    ///     }
    /// };
    /// await using var sanitizedAgent = await new AgentBuilder(sanitizedConfig)
    ///     .WithErrorFormatting()
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithErrorFormatting(this AgentBuilder builder)
    {
        var config = builder.Config.ErrorHandling ??= new ErrorHandlingConfig();
        var middleware = new ErrorFormattingMiddleware(config);
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Adds error formatting middleware with explicit configuration.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="includeDetailedErrors">Whether to include detailed exception messages in function results sent to the LLM</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// <b>Security Warning:</b> Setting <paramref name="includeDetailedErrors"/> to <c>true</c>
    /// may expose sensitive information to the LLM. Use only in trusted environments or for debugging.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Debugging/development - include detailed errors
    /// await using var debugAgent = await new AgentBuilder()
    ///     .WithErrorFormatting(includeDetailedErrors: true)
    ///     .BuildAsync();
    ///
    /// // Production - sanitized errors (recommended)
    /// await using var productionAgent = await new AgentBuilder()
    ///     .WithErrorFormatting(includeDetailedErrors: false)
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithErrorFormatting(this AgentBuilder builder, bool includeDetailedErrors)
    {
        var config = builder.Config.ErrorHandling ??= new ErrorHandlingConfig();
        config.IncludeDetailedErrorsInChat = includeDetailedErrors;
        var middleware = new ErrorFormattingMiddleware
        {
            IncludeDetailedErrorsInChat = includeDetailedErrors
        };
        return builder.WithMiddleware(middleware);
    }

    /// <summary>
    /// Convenience method that registers all error handling middleware in the correct order.
    /// This includes circuit breaker, error tracking, total error threshold, function retry, function timeout, and error formatting.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="maxConsecutiveCalls">Maximum consecutive identical function calls before circuit breaker triggers (default: 5)</param>
    /// <param name="maxConsecutiveErrors">Maximum consecutive errors before termination (default: 3)</param>
    /// <param name="maxTotalErrors">Maximum total errors across all iterations before termination (default: 10)</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// This convenience method registers middleware in the optimal order:
    /// </para>
    /// <para><b>Iteration-level middleware (outer to inner):</b></para>
    /// <list type="number">
    /// <item><b>CircuitBreakerMiddleware</b> - Detects stuck loops (same function called N times)</item>
    /// <item><b>ErrorTrackingMiddleware</b> - Tracks consecutive errors (resets on success)</item>
    /// <item><b>TotalErrorThresholdMiddleware</b> - Tracks cumulative errors (never resets)</item>
    /// </list>
    /// <para><b>Function-level middleware (onion pattern):</b></para>
    /// <list type="number">
    /// <item><b>RetryMiddleware</b> - Outermost, retries entire operation</item>
    /// <item><b>FunctionTimeoutMiddleware</b> - Middle, applies timeout to each retry attempt</item>
    /// <item><b>ErrorFormattingMiddleware</b> - Innermost, sanitizes errors for LLM (security boundary)</item>
    /// </list>
    /// <para>
    /// Function-level middleware uses <c>AgentConfig.Resilience</c> for retry and timeout
    /// configuration and <c>AgentConfig.ErrorHandling</c> for formatting.
    /// </para>
    /// <para>
    /// <b>Security Note:</b> Detailed exception messages are included by default. Set
    /// <c>ErrorHandlingConfig.IncludeDetailedErrorsInChat = false</c> when model-facing errors
    /// could expose sensitive implementation details.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Simple usage with defaults
    /// var config = new AgentConfig();
    /// await using var defaultAgent = await new AgentBuilder(config)
    ///     .WithErrorHandling()
    ///     .BuildAsync();
    ///
    /// // Custom thresholds
    /// await using var customAgent = await new AgentBuilder(config)
    ///     .WithErrorHandling(
    ///         maxConsecutiveCalls: 3,
    ///         maxConsecutiveErrors: 5,
    ///         maxTotalErrors: 15)
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithErrorHandling(
        this AgentBuilder builder,
        int maxConsecutiveCalls = 5,
        int maxConsecutiveErrors = 3,
        int maxTotalErrors = 10)
    {
        // Iteration-level middleware (order matters: circuit breaker → error tracking → total threshold)
        builder.WithCircuitBreaker(maxConsecutiveCalls);
        builder.WithErrorTracking(maxConsecutiveErrors);
        builder.WithTotalErrorThreshold(maxTotalErrors);

        // Function-level middleware (onion pattern: retry → timeout → formatting)
        // These materialize retry/timeout in Resilience and formatting in ErrorHandling.
        builder.WithRetry();
        builder.WithFunctionTimeout();
        builder.WithErrorFormatting();  // Innermost - sanitizes errors for LLM

        return builder;
    }

    /// <summary>
    /// Convenience method that registers all error handling middleware with advanced configuration options.
    /// Allows fine-grained control over each middleware component.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configureCircuitBreaker">Action to configure circuit breaker middleware</param>
    /// <param name="configureErrorTracking">Optional action to configure error tracking middleware</param>
    /// <param name="configureTotalThreshold">Optional action to configure total error threshold middleware</param>
    /// <param name="configureRetry">Optional action to configure the retry policy section.</param>
    /// <param name="configureFunctionTimeout">Optional timeout for function execution</param>
    /// <param name="includeDetailedErrorsInChat">Optional flag controlling detailed error messages in LLM chat. When omitted, the configured value is used; a new <see cref="ErrorHandlingConfig"/> defaults to <c>true</c>.</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// This overload provides maximum flexibility for configuring error handling middleware.
    /// Middleware that are not configured (null actions) will use sensible defaults.
    /// </para>
    /// <para>
    /// <b>NOTE:</b> This overload requires at least the first parameter (configureCircuitBreaker)
    /// to disambiguate from the simple overload. To use all defaults, use the parameterless
    /// <see cref="WithErrorHandling(AgentBuilder, int, int, int)"/> overload instead.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var config = new AgentConfig();
    /// await using var agent = await new AgentBuilder(config)
    ///     .WithErrorHandling(
    ///         configureCircuitBreaker: cb =>
    ///         {
    ///             cb.MaxConsecutiveCalls = 3;
    ///             cb.TerminationMessageTemplate = "Loop detected for {toolName}!";
    ///         },
    ///         configureRetry: retry =>
    ///         {
    ///             retry.FunctionRetries.MaxRetries = 5;
    ///             retry.FunctionRetries.RetryDelay = TimeSpan.FromSeconds(2);
    ///             retry.FunctionRetries.MaxRetriesByCategory =
    ///                 new Dictionary&lt;ErrorCategory, int&gt;
    ///             {
    ///                 [ErrorCategory.RateLimitRetryable] = 10
    ///             };
    ///         },
    ///         configureFunctionTimeout: TimeSpan.FromMinutes(2),
    ///         includeDetailedErrorsInChat: false)  // Sanitize untrusted error details
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithErrorHandling(
        this AgentBuilder builder,
        Action<CircuitBreakerMiddleware> configureCircuitBreaker,
        Action<ErrorTrackingMiddleware>? configureErrorTracking = null,
        Action<TotalErrorThresholdMiddleware>? configureTotalThreshold = null,
        Action<RetryPolicySection>? configureRetry = null,
        TimeSpan? configureFunctionTimeout = null,
        bool? includeDetailedErrorsInChat = null)
    {
        // Iteration-level middleware
        if (configureCircuitBreaker != null)
            builder.WithCircuitBreaker(configureCircuitBreaker);
        else
            builder.WithCircuitBreaker(maxConsecutiveCalls: 5);

        if (configureErrorTracking != null)
            builder.WithErrorTracking(configureErrorTracking);
        else
            builder.WithErrorTracking(maxConsecutiveErrors: 3);

        if (configureTotalThreshold != null)
            builder.WithTotalErrorThreshold(configureTotalThreshold);
        else
            builder.WithTotalErrorThreshold(maxTotalErrors: 10);

        // Function-level middleware
        if (configureRetry != null)
            builder.WithRetry(configureRetry);
        else
            builder.WithRetry();

        if (configureFunctionTimeout.HasValue)
            builder.WithFunctionTimeout(configureFunctionTimeout.Value);
        else
            builder.WithFunctionTimeout();

        // Error formatting (innermost - security boundary)
        if (includeDetailedErrorsInChat.HasValue)
            builder.WithErrorFormatting(includeDetailedErrorsInChat.Value);
        else
            builder.WithErrorFormatting();

        return builder;
    }

    //
    // PII PROTECTION
    //

    /// <summary>
    /// Adds PII (Personally Identifiable Information) protection middleware
    /// with default settings. Detects and handles email, credit cards, SSN,
    /// phone numbers, and IP addresses.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// Default strategies:
    /// - Email: Redact → [EMAIL_REDACTED]
    /// - Credit Card: Block (throws PIIBlockedException)
    /// - SSN: Block (throws PIIBlockedException)
    /// - Phone: Mask → ***-***-1234
    /// - IP Address: Hash → &lt;ip_hash:a1b2c3d4&gt;
    /// </remarks>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithPIIProtection()
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithPIIProtection(this AgentBuilder builder)
    {
        var middleware = new PIIMiddleware();
        builder.Config.Privacy ??= new PrivacyConfig();
        builder.Config.Privacy.PII = PIIProtectionPolicyFrom(middleware);
        // PII must run before other middleware observes the message.
        return builder
            .WithMiddleware(middleware)
            .MoveMiddlewareToStart<PIIMiddleware>();
    }

    /// <summary>
    /// Adds PII protection middleware with custom configuration.
    /// Allows per-type strategy configuration and custom detectors.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Action to configure the PII middleware</param>
    /// <returns>The builder for chaining</returns>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithPIIProtection(config =>
    ///     {
    ///         // Configure strategies per PII type
    ///         config.EmailStrategy = PIIStrategy.Redact;
    ///         config.CreditCardStrategy = PIIStrategy.Block;
    ///         config.SSNStrategy = PIIStrategy.Block;
    ///         config.PhoneStrategy = PIIStrategy.Mask;
    ///         config.IPAddressStrategy = PIIStrategy.Hash;
    ///
    ///         // Also scan LLM output (in case it echoes PII)
    ///         config.ApplyToOutput = true;
    ///
    ///         // Add custom detector for employee IDs
    ///         config.AddCustomDetector(
    ///             name: "EmployeeId",
    ///             pattern: @"EMP-\d{6}",
    ///             strategy: PIIStrategy.Redact);
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithPIIProtection(this AgentBuilder builder, Action<PIIMiddleware> configure)
    {
        var middleware = new PIIMiddleware();
        configure(middleware);
        builder.Config.Privacy ??= new PrivacyConfig();
        builder.Config.Privacy.PII = PIIProtectionPolicyFrom(middleware);
        // PII must run before other middleware observes the message.
        return builder
            .WithMiddleware(middleware)
            .MoveMiddlewareToStart<PIIMiddleware>();
    }

    //
    // TOOL Collapsing
    //

    /// <summary>
    /// Configures harness collapsing, which is enabled by default.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <param name="configure">Action that customizes collapsing behavior without changing its enabled state.</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// <para>
    /// Harness collapsing organizes functions hierarchically:
    /// - ToolHarness containers: Hide member functions until ToolHarness is expanded
    /// - Skill containers: Hide skill-specific functions until skill is activated
    /// </para>
    /// <para>
    /// This can reduce initial tool list size by up to 87.5%, improving LLM performance
    /// and reducing token usage.
    /// </para>
    /// This method preserves an explicit <see cref="CollapsingConfig.Enabled"/> value, including
    /// <see langword="false"/> from serialized configuration. Use
    /// <see cref="WithoutHarnessCollapsing(AgentBuilder)"/> to opt out explicitly.
    /// </remarks>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithToolHarness&lt;FinancialToolHarness&gt;()
    ///     .ConfigureHarnessCollapsing(config =>
    ///     {
    ///         config.CollapseClientTools = true;
    ///         config.MaxFunctionNamesInDescription = 5;
    ///     })
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder ConfigureHarnessCollapsing(this AgentBuilder builder, Action<CollapsingConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        configure(builder.Config.Collapsing);
        return builder;
    }

    /// <summary>
    /// Disables tool Collapsing, making all tools visible to the LLM at all times.
    /// </summary>
    /// <param name="builder">The agent builder</param>
    /// <returns>The builder for chaining</returns>
    /// <remarks>
    /// Use this when you want all functions to be immediately available without
    /// requiring container expansion. This may increase token usage but simplifies
    /// tool discovery.
    /// </remarks>
    /// <example>
    /// <code>
    /// await using var agent = await new AgentBuilder()
    ///     .WithToolHarness&lt;FinancialToolHarness&gt;()
    ///     .WithoutHarnessCollapsing()  // All tools always visible
    ///     .BuildAsync();
    /// </code>
    /// </example>
    public static AgentBuilder WithoutHarnessCollapsing(this AgentBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Config.Collapsing.Enabled = false;
        return builder;
    }
}

#endregion

#region Memory Extensions
/// <summary>
/// Extension methods for configuring agent-specific memory capabilities.
/// </summary>
public static class AgentBuilderMemoryExtensions
{
    /// <summary>
    /// Configures the agent's deep, static, read-only knowledge base.
    /// This utilizes an Indexed Retrieval (RAG) system for the agent's core expertise.
    /// </summary>
    ///


    /// <summary>
    /// Configures canonical thread compaction.
    /// </summary>
    /// <param name="builder">The agent builder instance</param>
    /// <param name="configure">Configuration action for compaction settings</param>
    /// <returns>The builder for method chaining</returns>
    /// <example>
    /// <code>
    /// builder.WithCompaction(config =>
    ///     config.Automatic = new AutomaticCompactionPolicy
    ///     {
    ///         Trigger = new TurnCountCompactionTrigger(10),
    ///         Compaction = new CompactionSpecification
    ///         {
    ///             Point = new CompactAtCurrentHead(),
    ///             Preservation = new PreservePreviousTurns(5),
    ///             Strategy = new SummarizingCompaction()
    ///         }
    ///     });
    /// </code>
    /// </example>
    public static AgentBuilder WithCompaction(this AgentBuilder builder, Action<CompactionConfig>? configure = null)
    {
        var config = builder.Config.Compaction ?? new CompactionConfig();
        configure?.Invoke(config);

        builder.Config.Compaction = config;
        return builder;
    }
}
#endregion

#region ToolHarness Extensions


/// <summary>
/// Extension methods for configuring ToolHarnesses for the AgentBuilder.
/// </summary>
public static class AgentBuilderToolHarnessExtensions
{
    /// <summary>
    /// Loads generated toolharness, middleware, and middleware-state catalogs from the assembly containing <typeparamref name="T"/>.
    /// Use this when config names toolharnesses that should be resolved from a referenced assembly without registering
    /// every toolharness eagerly in code.
    /// </summary>
    [RequiresUnreferencedCode("Loading generated catalogs from an arbitrary assembly requires the generated registry types to be preserved.")]
    public static AgentBuilder WithToolHarnessCatalogFrom<T>(this AgentBuilder builder)
    {
        RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        builder.LoadToolRegistryFromAssembly(typeof(T).Assembly);
        builder.LoadGeneratedRegistries();
        return builder;
    }

    /// <summary>
    /// Registers one generated function from the specified toolharness.
    /// AOT-Compatible: Uses generated ToolHarnessRegistry.All catalog and filters by generated function name.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when the function name is empty or the qualified toolharness name does not match <typeparamref name="T"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the toolharness or generated function is not found.</exception>
    [RequiresUnreferencedCode("Loading generated catalogs from an arbitrary assembly requires the generated registry types to be preserved.")]
    public static AgentBuilder WithTool<T>(this AgentBuilder builder, string functionName, IToolMetadata? context = null) where T : class
    {
        RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        builder.LoadToolRegistryFromAssembly(typeof(T).Assembly);
        builder.LoadGeneratedRegistries();

        var toolharnessName = typeof(T).Name;
        var (qualifiedToolHarnessName, toolName) = ParseToolReference(functionName, toolharnessName);

        if (!string.Equals(qualifiedToolHarnessName, toolharnessName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Tool reference '{functionName}' targets toolharness '{qualifiedToolHarnessName}', but the generic type is '{toolharnessName}'.",
                nameof(functionName));
        }

        return builder.WithTool(typeof(T), toolName, context);
    }

    /// <summary>
    /// Registers one generated function from the specified toolharness type.
    /// AOT-Compatible: Uses generated ToolHarnessRegistry.All catalog and filters by generated function name.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when the function name is empty or the qualified toolharness name does not match <paramref name="toolharnessType"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the toolharness or generated function is not found.</exception>
    [RequiresUnreferencedCode("Loading generated catalogs from an arbitrary assembly requires the generated registry types to be preserved.")]
    public static AgentBuilder WithTool(this AgentBuilder builder, Type toolharnessType, string functionName, IToolMetadata? context = null)
    {
        RuntimeHelpers.RunModuleConstructor(toolharnessType.Assembly.ManifestModule.ModuleHandle);
        builder.LoadToolRegistryFromAssembly(toolharnessType.Assembly);
        builder.LoadGeneratedRegistries();

        var toolharnessName = toolharnessType.Name;
        var (qualifiedToolHarnessName, toolName) = ParseToolReference(functionName, toolharnessName);

        if (!string.Equals(qualifiedToolHarnessName, toolharnessName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Tool reference '{functionName}' targets toolharness '{qualifiedToolHarnessName}', but the toolharness type is '{toolharnessName}'.",
                nameof(functionName));
        }

        var factory = GetToolHarnessFactory(builder, toolharnessType, toolharnessName);
        RegisterGeneratedTool(builder, factory, toolName, context);
        return builder;
    }

    /// <summary>
    /// Registers one generated function using a qualified "ToolHarnessName.FunctionName" reference.
    /// AOT-Compatible: Uses generated ToolHarnessRegistry.All catalog and filters by generated function name.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when the tool reference is not in "ToolHarnessName.FunctionName" format.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the toolharness or generated function is not found.</exception>
    public static AgentBuilder WithTool(this AgentBuilder builder, string toolReference, IToolMetadata? context = null)
    {
        builder.LoadGeneratedRegistries();

        var (toolharnessName, toolName) = ParseQualifiedToolReference(toolReference);
        var factory = GetToolHarnessFactory(builder, toolharnessName);
        RegisterGeneratedTool(builder, factory, toolName, context);
        return builder;
    }

    /// <summary>
    /// Registers a toolharness by type with optional execution context.
    /// AOT-Compatible: Uses generated ToolHarnessRegistry.All catalog (zero reflection in hot path).
    /// Automatically loads toolharness registry from the assembly where T is defined if not already loaded.
    /// Auto-registers referenced toolharnesses from skills via GetReferencedToolHarnesses().
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if toolharness is not found in any loaded registry.</exception>
    public static AgentBuilder WithToolHarness<T>(this AgentBuilder builder, IToolMetadata? context = null) where T : class
    {
        RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        builder.LoadGeneratedRegistries();
        var toolharnessName = typeof(T).Name;

        var factory = GetToolHarnessFactory(builder, typeof(T), toolharnessName);

        RegisterBuilderToolHarness(builder, factory, context);

        // Auto-discover skill dependencies using catalog (zero reflection)
        AutoRegisterDependenciesFromFactory(builder, factory);

        return builder;
    }

    private static ToolHarnessFactory GetToolHarnessFactory(AgentBuilder builder, string toolharnessName)
    {
        if (!builder._availableToolHarnesses.TryGetValue(toolharnessName, out var factory))
        {
            throw new InvalidOperationException(
                $"ToolHarness '{toolharnessName}' not found in ToolHarnessRegistry.All. " +
                $"Ensure the toolharness class has [AIFunction], [Skill], or [SubAgent] attributes and the source generator ran successfully.");
        }

        return factory;
    }

    private static ToolHarnessFactory GetToolHarnessFactory(AgentBuilder builder, Type toolharnessType, string toolharnessName)
    {
        if (builder._availableToolHarnesses.TryGetByType(toolharnessType, out var factory))
        {
            return factory;
        }

        throw new InvalidOperationException(
            $"ToolHarness '{toolharnessName}' not found in ToolHarnessRegistry.All. Ensure the toolharness class has [AIFunction], [Skill], or [SubAgent] attributes and the source generator ran successfully.");
    }

    private static void RegisterGeneratedTool(AgentBuilder builder, ToolHarnessFactory factory, string functionName, IToolMetadata? context)
    {
        var availableFunctions = factory.FunctionNames ?? Array.Empty<string>();
        if (!availableFunctions.Contains(functionName, StringComparer.Ordinal))
        {
            var availableList = availableFunctions.Length == 0
                ? "(none)"
                : string.Join(", ", availableFunctions);

            throw new InvalidOperationException(
                $"Function '{functionName}' was not found on toolharness '{factory.Name}'. " +
                $"Available generated functions: {availableList}.");
        }

        var reference = RegisterBuilderToolHarness(builder, factory, context);

        if (builder.TryGetHarnessFilter(factory, out var existingFilter))
        {
            var merged = existingFilter
                .Concat(new[] { functionName })
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            builder._toolFunctionFilters[factory.Name] = merged;
            reference.Functions = merged.ToList();
        }
        else
        {
            builder._toolFunctionFilters[factory.Name] = new[] { functionName };
            reference.Functions = [functionName];
        }

        AutoRegisterDependenciesFromFactory(builder, factory);
    }

    /// <summary>Merges builder-supplied middleware configuration into the harness's composed configuration.</summary>
    private static void ApplyBuilderMiddlewareConfigs(AgentBuilder builder, ToolHarnessFactory factory, IToolMetadata? context,
        IReadOnlyDictionary<Type, object> configs)
    {
        if (factory.Configuration is not ComposedHarnessConfigurationContract composed)
            throw new InvalidOperationException($"Harness '{factory.ActivationIdentity}' declares no configurable middleware.");
        var entries = new System.Text.Json.Nodes.JsonArray();
        foreach (var (middlewareType, config) in configs)
        {
            var definitions = (factory.Middleware ?? []).Concat(factory.EagerMiddleware ?? [])
                .Where(descriptor => descriptor.MiddlewareType == middlewareType && descriptor.Config is not null)
                .Select(descriptor => descriptor.Config!).ToArray();
            if (definitions.Length != 1)
                throw new InvalidOperationException(
                    $"Harness '{factory.ActivationIdentity}' does not declare configurable middleware '{middlewareType}'.");
            var definition = definitions[0];
            definition.Contract.Validate(config);
            entries.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = definition.Identity,
                ["config"] = System.Text.Json.Nodes.JsonNode.Parse(definition.Contract.Encode(config).GetRawText())
            });
        }
        var reference = RegisterBuilderToolHarness(builder, factory, context);
        var baseline = composed.Encode(composed.CreateDefaults());
        if (reference.Config is { } existing)
            baseline = composed.Merge(baseline, existing, false, "config");
        var patch = System.Text.Json.JsonSerializer.SerializeToElement(
            new System.Text.Json.Nodes.JsonObject { ["middlewares"] = entries }, HPDJsonContext.Default.JsonObject);
        var merged = composed.Merge(baseline, patch, false, "config");
        composed.Validate(composed.Decode(merged));
        reference.Config = merged.Clone();
    }

    private static ToolHarnessReference RegisterBuilderToolHarness(
        AgentBuilder builder,
        ToolHarnessFactory factory,
        IToolMetadata? context,
        bool selectGeneratedOwner = true)
    {
        if (selectGeneratedOwner &&
            !builder._selectedToolHarnessFactories.Any(selected =>
                selected.ActivationIdentity == factory.ActivationIdentity))
        {
            builder._selectedToolHarnessFactories.Add(factory);
        }

        builder._builderAddedToolHarnesses.Add(factory.Name);
        builder._builderAddedToolHarnesses.Add(factory.ActivationIdentity);
        builder._explicitlyRegisteredToolHarnesses.Add(factory.Name);
        builder.ToolHarnessContexts[factory.ActivationIdentity] = context;

        var reference = builder.Config.ToolHarnesses.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, factory.Name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.Name, factory.ActivationIdentity, StringComparison.Ordinal));
        if (reference is null)
        {
            reference = new ToolHarnessReference { Name = factory.ActivationIdentity };
            builder.Config.ToolHarnesses.Add(reference);
        }

        if (context is not null && factory.SerializeMetadata is not null)
        {
            try
            {
                reference.Metadata = factory.SerializeMetadata(context).Clone();
            }
            catch (NotSupportedException)
            {
                // Metadata without registered JSON contracts remains host-owned for this build.
            }
            catch (Exception exception) when (exception is JsonException or InvalidCastException)
            {
                throw new AgentRunConfigurationException(
                    "HarnessMetadataSerializationFailed",
                    $"toolHarnesses[{reference.Name}].metadata",
                    $"Metadata for harness '{factory.Name}' does not match its generated metadata contract.",
                    innerException: exception);
            }
        }

        return reference;
    }

    private static (string ToolHarnessName, string FunctionName) ParseToolReference(string functionName, string defaultToolHarnessName)
    {
        if (string.IsNullOrWhiteSpace(functionName))
            throw new ArgumentException("Function name cannot be empty.", nameof(functionName));

        return functionName.Contains('.')
            ? ParseQualifiedToolReference(functionName)
            : (defaultToolHarnessName, functionName);
    }

    private static (string ToolHarnessName, string FunctionName) ParseQualifiedToolReference(string toolReference)
    {
        if (string.IsNullOrWhiteSpace(toolReference))
            throw new ArgumentException("Tool reference cannot be empty.", nameof(toolReference));

        var parts = toolReference.Split('.');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            throw new ArgumentException(
                $"Tool reference '{toolReference}' must use 'ToolHarnessName.FunctionName' format.",
                nameof(toolReference));
        }

        return (parts[0], parts[1]);
    }

    /// <summary>
    /// Registers a ToolHarness and configures exact-type execution activation overrides.
    /// Overrides retain the generated declaration position and must explicitly return disposal ownership.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.WithToolHarness&lt;DatabaseToolHarness&gt;(opts =>
    ///     opts.OverrideMiddleware&lt;DbAuditMiddleware&gt;(context =&gt;
    ///         ToolHarnessMiddlewareActivation.ExecutionOwned(new DbAuditMiddleware(context.GetRequiredService&lt;IAuditLog&gt;()))));
    /// </code>
    /// </example>
    public static AgentBuilder WithToolHarness<T>(this AgentBuilder builder, Action<ToolHarnessOptions> configure, IToolMetadata? context = null) where T : class
    {
        // Register the toolharness normally first
        builder.WithToolHarness<T>(context);

        // Apply per-toolharness options
        var registeredFactory = GetToolHarnessFactory(builder, typeof(T), typeof(T).Name);
        var options = new ToolHarnessOptions();
        configure(options);
        if (options.Configuration is not null)
        {
            var contract = registeredFactory.Configuration ?? throw new InvalidOperationException(
                $"Harness '{registeredFactory.ActivationIdentity}' has no generated settings contract.");
            var reference = RegisterBuilderToolHarness(builder, registeredFactory, context);
            if (contract is ComposedHarnessConfigurationContract composed)
            {
                var baseline = composed.Encode(composed.CreateDefaults());
                if (reference.Config is { } existing)
                    baseline = composed.Merge(baseline, existing, false, "config");
                var merged = composed.Merge(baseline, composed.EncodeOwnerConfig(options.Configuration), false, "config");
                composed.Validate(composed.Decode(merged));
                reference.Config = merged.Clone();
            }
            else
            {
                var captured = contract.Decode(contract.Encode(options.Configuration));
                contract.Validate(captured);
                reference.Config = contract.Encode(captured).Clone();
            }
        }
        if (options.MiddlewareConfigs.Count > 0)
            ApplyBuilderMiddlewareConfigs(builder, registeredFactory, context, options.MiddlewareConfigs);
        if (options.Dependencies.Count > 0)
            builder._harnessDependencies.Add(registeredFactory.ActivationIdentity,
                new Dictionary<Type, object>(options.Dependencies));

        if (options.MiddlewareOverrides.Count > 0)
        {
            var toolharnessName = registeredFactory.ActivationIdentity;
            var factory = GetToolHarnessFactory(builder, typeof(T), toolharnessName);
            var declared = (factory.Middleware ?? [])
                .Concat(factory.EagerMiddleware ?? [])
                .Select(static descriptor => descriptor.MiddlewareType)
                .ToHashSet();
            foreach (var middlewareType in options.MiddlewareOverrides.Keys)
            {
                if (!declared.Contains(middlewareType))
                    throw new InvalidOperationException($"ToolHarness '{toolharnessName}' cannot override undeclared middleware '{middlewareType}'.");
            }
            if (!builder._toolHarnessMiddlewareOverrides.TryGetValue(toolharnessName, out var registeredOverrides))
            {
                registeredOverrides = [];
                builder._toolHarnessMiddlewareOverrides.Add(toolharnessName, registeredOverrides);
            }
            foreach (var pair in options.MiddlewareOverrides)
            {
                if (!registeredOverrides.TryAdd(pair.Key, pair.Value))
                    builder._duplicateToolHarnessMiddlewareOverrides.Add((toolharnessName, pair.Key));
            }
        }

        if (options.SkillSources.Count > 0)
        {
            var toolharnessName = registeredFactory.ActivationIdentity;
            if (!builder._skillSources.TryGetValue(toolharnessName, out var sources))
            {
                sources = [];
                builder._skillSources[toolharnessName] = sources;
            }
            sources.AddRange(options.SkillSources);
        }

        if (options.StoredSkillSources.Count > 0)
        {
            var toolharnessName = registeredFactory.ActivationIdentity;
            if (!builder._storedSkillSources.TryGetValue(toolharnessName, out var registrations))
                builder._storedSkillSources[toolharnessName] = registrations = [];
            registrations.AddRange(options.StoredSkillSources);
        }

        return builder;
    }

    /// <summary>
    /// Registers a toolharness using a pre-created instance with optional execution context.
    /// Used for DI-required toolharnesses (e.g., AgentPlanToolHarness, DynamicMemoryToolHarness).
    /// The generated ToolHarnessFactory delegate is used for function creation (AOT-compatible).
    /// </summary>
    public static AgentBuilder WithToolHarness<T>(this AgentBuilder builder, T instance, IToolMetadata? context = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(instance);
        RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        builder.LoadGeneratedRegistries();
        var toolharnessName = typeof(T).Name;

        if (!builder._availableToolHarnesses.TryGetByType(typeof(T), out var factory))
        {
            throw new InvalidOperationException(
                $"ToolHarness '{toolharnessName}' not found in ToolHarnessRegistry.All. " +
                $"Ensure the toolharness class has [AIFunction], [Skill], or [SubAgent] attributes and the source generator ran successfully.");
        }

        if (builder._instanceRegistrations.Any(registration =>
                registration.ToolTypeName == factory.ActivationIdentity ||
                registration.ToolTypeName == factory.Name))
        {
            throw new InvalidOperationException(
                $"Harness '{factory.ActivationIdentity}' is already registered by instance.");
        }

        // Register as instance registration (will use the generated ToolHarnessFactory delegate for function creation)
        builder._instanceRegistrations.Add(new ToolInstanceRegistration(instance, factory.ActivationIdentity));
        RegisterBuilderToolHarness(builder, factory, context, selectGeneratedOwner: false);

        AutoRegisterDependenciesFromFactory(builder, factory);

        return builder;
    }

    /// <summary>
    /// Registers a toolharness by Type with optional execution context.
    /// AOT-Compatible: Uses generated ToolHarnessRegistry.All catalog (zero reflection in hot path).
    /// Automatically loads toolharness registry from the assembly where toolharnessType is defined if not already loaded.
    /// Auto-registers referenced toolharnesses from skills via GetReferencedToolHarnesses().
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if toolharness is not found in any loaded registry.</exception>
    [RequiresUnreferencedCode("Loading generated catalogs from an arbitrary assembly requires the generated registry types to be preserved.")]
    public static AgentBuilder WithToolHarness(this AgentBuilder builder, Type toolharnessType, IToolMetadata? context = null)
    {
        RuntimeHelpers.RunModuleConstructor(toolharnessType.Assembly.ManifestModule.ModuleHandle);
        builder.LoadToolRegistryFromAssembly(toolharnessType.Assembly);
        builder.LoadGeneratedRegistries();
        var toolharnessName = toolharnessType.Name;

        var factory = GetToolHarnessFactory(builder, toolharnessType, toolharnessName);

        RegisterBuilderToolHarness(builder, factory, context);

        // Auto-discover skill dependencies using catalog (zero reflection)
        AutoRegisterDependenciesFromFactory(builder, factory);

        return builder;
    }

    // ============================================
    // MIDDLEWARE STATE ASSEMBLY REGISTRATION
    // ============================================

    /// <summary>
    /// Explicitly loads middleware state factories from the assembly containing the specified marker type.
    /// Use this for assemblies that have [MiddlewareState] types but no toolharnesses.
    /// For assemblies with toolharnesses, state registries are loaded automatically via WithToolHarness&lt;T&gt;().
    /// </summary>
    /// <typeparam name="TMarker">Any type from the assembly to load states from.</typeparam>
    /// <returns>The builder for chaining.</returns>
    [RequiresUnreferencedCode("State registry loading requires MiddlewareStateRegistry from assembly where TMarker is defined to be preserved.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "RequiresUnreferencedCode declared on method")]
    public static AgentBuilder WithStateAssembly<TMarker>(this AgentBuilder builder)
    {
        builder.LoadStateRegistryFromAssembly(typeof(TMarker).Assembly);
        return builder;
    }

    /// <summary>
    /// Explicitly loads middleware state factories from the specified assembly.
    /// Use this for assemblies that have [MiddlewareState] types but no toolharnesses.
    /// For assemblies with toolharnesses, state registries are loaded automatically via WithToolHarness&lt;T&gt;().
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="assembly">The assembly to load states from.</param>
    /// <returns>The builder for chaining.</returns>
    [RequiresUnreferencedCode("State registry loading requires MiddlewareStateRegistry from the specified assembly to be preserved.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "RequiresUnreferencedCode declared on method")]
    public static AgentBuilder WithStateAssembly(this AgentBuilder builder, Assembly assembly)
    {
        builder.LoadStateRegistryFromAssembly(assembly);
        return builder;
    }

    /// <summary>
    /// Auto-registers ToolHarnesses referenced by skills using the ToolHarness catalog (zero reflection).
    /// Phase 4.5: Also stores function filters for selective registration.
    /// </summary>
    private static void AutoRegisterDependenciesFromFactory(AgentBuilder builder, ToolHarnessFactory factory)
    {
        var dependencies = factory.GetReferencedToolHarnesses();

        // Phase 4.5: Get function-specific references for selective registration
        var referencedFunctions = factory.GetReferencedFunctions();

        foreach (var depName in dependencies)
        {
            // Check if already selected
            if (builder._selectedToolHarnessFactories.Any(f => f.Name.Equals(depName, StringComparison.OrdinalIgnoreCase)))
                continue;

            // Look up in catalog
            if (builder._availableToolHarnesses!.TryGetValue(depName, out var depFactory))
            {
                builder._selectedToolHarnessFactories.Add(depFactory);
                // Note: Dependencies are NOT added to _explicitlyRegisteredToolHarnesses
                // This distinction matters for ToolVisibilityManager

                // Phase 4.5: Store function filter if specific functions are referenced
                if (referencedFunctions.TryGetValue(depName, out var functionNames) && functionNames.Length > 0)
                {
                    builder._toolFunctionFilters[depName] = functionNames;
                }

                // Recurse for transitive dependencies
                AutoRegisterDependenciesFromFactory(builder, depFactory);
            }
        }
    }

}


#endregion

#region Configuration Extensions

public static class AgentBuilderConfigExtensions
{
    /// <summary>
    /// Sets a custom configuration source for reading API keys and other settings.
    ///
    ///   OPTIONAL: AgentBuilder automatically loads configuration from:
    ///    - appsettings.json (in current directory)
    ///    - Environment variables
    ///    - User secrets (development only)
    ///
    ///  Only use this method if you need to:
    ///    - Load from a non-standard location
    ///    - Use custom configuration sources
    ///    - Override the default configuration behavior
    ///
    /// Example (custom configuration):
    /// <code>
    /// var config = new AgentConfig();
    /// var customConfig = new ConfigurationBuilder()
    ///     .AddJsonFile("custom.json")
    ///     .AddEnvironmentVariables("MY_APP_")
    ///     .Build();
    ///
    /// await using var agent = await new AgentBuilder(config)
    ///     .WithAPIConfiguration(customConfig)  // Override default
    ///     .BuildAsync();
    /// </code>
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="configuration">Configuration instance (e.g., from appsettings.json)</param>
    public static AgentBuilder WithAPIConfiguration(this AgentBuilder builder, IConfiguration configuration)
    {
        builder._configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        return builder;
    }

    /// <summary>
    /// Sets a custom configuration source from a specific JSON file.
    ///
    ///   OPTIONAL: AgentBuilder automatically loads appsettings.json from the current directory.
    ///
    ///  Only use this method if you need to load from a different file or location.
    ///
    /// Example:
    /// <code>
    /// var config = new AgentConfig();
    /// await using var agent = await new AgentBuilder(config)
    ///     .WithAPIConfiguration("config/production.json")
    ///     .BuildAsync();
    /// </code>
    /// </summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="jsonFilePath">Path to the JSON configuration file (e.g., appsettings.json)</param>
    /// <param name="optional">Whether the file is optional (default: false)</param>
    /// <param name="reloadOnChange">Whether to reload configuration when file changes (default: true)</param>
    public static AgentBuilder WithAPIConfiguration(this AgentBuilder builder, string jsonFilePath, bool optional = false, bool reloadOnChange = true)
    {
        if (string.IsNullOrWhiteSpace(jsonFilePath))
            throw new ArgumentException("JSON file path cannot be null or empty.", nameof(jsonFilePath));

        if (!optional && !File.Exists(jsonFilePath))
            throw new FileNotFoundException($"Configuration file not found: {jsonFilePath}");

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddJsonFile(jsonFilePath, optional: optional, reloadOnChange: reloadOnChange)
                .Build();

            builder._configuration = configuration;
            return builder;
        }
        catch (Exception ex) when (!(ex is ArgumentException || ex is FileNotFoundException))
        {
            throw new InvalidOperationException($"Failed to load configuration from '{jsonFilePath}': {ex.Message}", ex);
        }
    }
}

#endregion

#region Provider Extensions

public static class AgentBuilderProviderExtensions
{
    /// <summary>Configures a per-run chat provider and model using its conventional API-key secret reference.</summary>
    /// <param name="runConfig">The per-run configuration.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The model name for the run.</param>
    /// <returns>The run configuration for chaining.</returns>
    public static AgentRunConfig WithProvider(
        this AgentRunConfig runConfig,
        string providerKey,
        string modelName)
        => runConfig.WithProvider(
            providerKey,
            modelName,
            new ApiKeyProviderAuthentication { SecretKey = $"{providerKey}:ApiKey" });

    /// <summary>Configures a per-run chat provider and model with a portable authentication reference.</summary>
    /// <param name="runConfig">The per-run configuration.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The model name for the run.</param>
    /// <param name="authentication">The portable authentication selection to authorize for the run.</param>
    /// <returns>The run configuration for chaining.</returns>
    /// <remarks>
    /// Per-run selections cannot contain literal credentials. Register literal credentials on
    /// <see cref="AgentBuilder"/> and select only portable secret, OAuth, external-identity, or anonymous references here.
    /// </remarks>
    public static AgentRunConfig WithProvider(
        this AgentRunConfig runConfig,
        string providerKey,
        string modelName,
        ProviderAuthentication authentication)
    {
        ArgumentNullException.ThrowIfNull(runConfig);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(authentication);

        if (authentication is ExplicitApiKeyProviderAuthentication)
        {
            throw new ArgumentException(
                "Per-run provider selection requires portable authentication and cannot use a runtime literal registration.",
                nameof(authentication));
        }

        runConfig.Clients ??= new AgentClientsConfig();
        runConfig.Clients.Chat = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = providerKey,
                Authentication = authentication
            },
            ModelName = modelName
        };
        return runConfig;
    }

    /// <summary>Configures the default chat provider and model using its conventional API-key secret reference.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The default model name.</param>
    /// <returns>The builder.</returns>
    public static AgentBuilder WithProvider(this AgentBuilder builder, string providerKey, string modelName)
        => builder.WithProvider(
            providerKey,
            modelName,
            new ApiKeyProviderAuthentication { SecretKey = $"{providerKey}:ApiKey" });

    /// <summary>Configures the default chat provider and model with explicit authentication.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The default model name.</param>
    /// <param name="authentication">The authentication selection to use for the provider.</param>
    /// <returns>The builder.</returns>
    public static AgentBuilder WithProvider(
        this AgentBuilder builder,
        string providerKey,
        string modelName,
        ProviderAuthentication authentication)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(authentication);

        builder.Config.SetChatClientConfig(new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = providerKey,
                Authentication = authentication
            },
            ModelName = modelName
        });
        return builder;
    }

    /// <summary>Configures the default chat provider and model with a runtime-only literal API key.</summary>
    /// <param name="builder">The agent builder.</param>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="modelName">The default model name.</param>
    /// <param name="apiKey">The API key to register in the builder's runtime-only secret registry.</param>
    /// <returns>The builder.</returns>
    /// <remarks>The API-key value is not stored in serializable agent configuration.</remarks>
    public static AgentBuilder WithProvider(
        this AgentBuilder builder,
        string providerKey,
        string modelName,
        ReadOnlySpan<char> apiKey)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithProvider(providerKey, modelName, builder.RegisterExplicitApiKey(apiKey));
    }
}

#endregion

