#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using HPD.Agent.Serialization;
using HPD.Agent.Validation;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

/// <summary>
/// Builds an <see cref="AgentRuntime"/>: what every agent of the runtime shares (stores, services, providers and
/// secrets, logging and tracing, the event composition, shared middleware) and the code agents it runs.
/// </summary>
/// <remarks>
/// <para>
/// An agent is an <see cref="AgentConfig"/>; configure one with its own methods and register it with
/// <see cref="AddAgent(string, AgentConfig, bool)"/>. Code agents live in memory and are read-only; stored agents live
/// in the agent store (<see cref="WithAgentStore(IAgentStore)"/>) and are managed through
/// <see cref="AgentRuntime.Agents"/>.
/// </para>
/// <para>
/// The default agent runs inputs that name no agent. When exactly one code agent is registered, it is the default
/// unless another is marked; when several are registered, exactly one must be registered with
/// <c>isDefault: true</c>. A runtime with no code agents has no default agent, and every input names its agent.
/// </para>
/// <para>
/// <see cref="BuildAsync"/> fixes the composition, registers the code agents, and validates each definition without
/// building an agent. Each agent is built the first time it runs or is inspected.
/// </para>
/// </remarks>
public sealed partial class AgentRuntimeBuilder
{
    private IProviderRegistry _providerRegistry;
    private readonly List<HPD.Graph.Abstractions.Expressions.IGraphFunction> _toolGraphFunctions = [];
    private IServiceProvider? _serviceProvider;
    private ILoggerFactory? _loggerFactory;
    private ISecretResolver? _secretResolver;
    private readonly List<ISecretResolver> _additionalResolvers = [];
    private readonly List<IProviderExternalIdentityRegistration> _externalIdentityRegistrations = [];
    private readonly List<IProviderAuthenticationStrategy> _authenticationStrategies = [];
    private readonly List<ProviderAuthorizationStoreRegistration> _authorizationStores = [];
    private AgentEventComposition? _eventComposition;
    private string? _eventApplicationIdentity;
    private AgentEventDurabilityPolicy _eventDurabilityPolicy = AgentEventDurabilityPolicy.Empty;
    private AgentInputComposition? _inputComposition;
    private IProviderModelCatalog? _modelCatalog;
    private readonly List<ModelDescriptor> _declaredModels = [];
    private ISessionStore? _sessionStore;
    private SessionStoreOptions? _sessionStoreOptions;
    internal Func<AgentEventComposition, ISessionStore>? _sessionStoreFactory;
    internal Func<IContentStore>? _implicitContentStoreFactory;
    private IContentStore? _contentStore;
    private IAgentStore? _agentStore;
    private HPD.Agent.Channels.IChannelStore? _channelStore;
    private TimeSpan _channelOpenedTimeout = TimeSpan.FromSeconds(5);
    private HPD.Environment.Contracts.IAgentEnvironment? _environment;
    private string? _runtimeId;
    private AgentModelTransportMode? _defaultTransport;
    private AgentConfigValidationLimits? _validationLimits;
    private ISkillStore? _skillStore;
    private JsonSerializerOptions? _toolSerializerOptions;
    private AgentRunConfig? _runtimeRunConfig;
    private readonly List<IAgentMiddleware> _middlewares = [];
    private readonly Dictionary<string, MiddlewareStateFactory> _stateFactories = new(StringComparer.Ordinal);
    private readonly List<Assembly> _catalogAssemblies = [];
    private readonly List<Func<IChatClient, IServiceProvider?, IChatClient>> _chatClientMiddleware = [];
    private readonly List<Func<HPD.Events.IEventCoordinator, IDisposable>> _eventSubscriptionFactories = [];
    private LoggingMiddlewareOptions? _logging;
    private bool _sensitiveLogging;
    private readonly List<AgentRegistration> _agents = [];
    private readonly List<IAgentRuntimeFeature> _features = [];
    private int _buildState;

    /// <summary>Creates a runtime builder over the application's generated provider composition.</summary>
    public AgentRuntimeBuilder()
    {
        _providerRegistry = CreateRegistryFromHost();
    }

    /// <summary>Creates a runtime builder backed by an explicit generated provider composition.</summary>
    /// <param name="providerComposition">The closed provider composition generated for the host.</param>
    public AgentRuntimeBuilder(ProviderComposition providerComposition)
    {
        ArgumentNullException.ThrowIfNull(providerComposition);
        var registry = new ProviderRegistry(providerComposition);
        foreach (var registration in providerComposition.Runtime.Registrations)
            registry.Register(registration.Factory());
        _providerRegistry = registry;
    }

    /// <summary>
    /// The provider registry every agent of the runtime resolves providers through. Provider packages register
    /// runtime-wide provider variants (for example an experimental backend) here.
    /// </summary>
    public IProviderRegistry ProviderRegistry => _providerRegistry;

    // ── Agents ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Registers a code agent: a read-only definition kept in memory under <paramref name="id"/>. Its id is reserved,
    /// so creating or updating a stored agent with the same id throws <see cref="AgentDefinitionReadOnlyException"/>.
    /// Nothing is written to the agent store.
    /// </summary>
    /// <param name="id">The agent id inputs name it by (<see cref="AgentInputEvent.AgentId"/>).</param>
    /// <param name="config">The definition. The runtime keeps a copy (<see cref="AgentConfig.Clone"/>), process-local parts included.</param>
    /// <param name="isDefault">Whether the agent runs inputs that name no agent.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The id is already registered.</exception>
    public AgentRuntimeBuilder AddAgent(string id, AgentConfig config, bool isDefault = false) =>
        AddAgent(id, config, sourceDirectory: null, isDefault);

    /// <summary>
    /// Registers a code agent read from a configuration file (<see cref="HpdAgentConfigSerializer.ReadFileWithSource(string)"/>).
    /// Relative paths in the definition, such as MCP manifests, resolve against the file's directory.
    /// </summary>
    /// <param name="id">The agent id inputs name it by.</param>
    /// <param name="loaded">The definition and the directory it was read from.</param>
    /// <param name="isDefault">Whether the agent runs inputs that name no agent.</param>
    /// <returns>This builder.</returns>
    public AgentRuntimeBuilder AddAgent(string id, LoadedAgentConfig loaded, bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        return AddAgent(id, loaded.Config, loaded.SourceDirectory, isDefault);
    }

    private AgentRuntimeBuilder AddAgent(string id, AgentConfig config, string? sourceDirectory, bool isDefault)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        if (_agents.Any(agent => string.Equals(agent.Id, id, StringComparison.Ordinal)))
            throw new InvalidOperationException($"An agent with id '{id}' is already registered.");
        _agents.Add(new AgentRegistration(id, config.Clone(), sourceDirectory, isDefault));
        return this;
    }

    // ── Stores ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Configures the session store every agent runs against. Auto-save after each turn is enabled.
    /// Crash recovery via uncommitted turns is automatic.
    /// </summary>
    public AgentRuntimeBuilder WithSessionStore(ISessionStore store) =>
        WithSessionStore(store, new SessionStoreOptions { PersistAfterTurn = true });

    /// <summary>Configures the session store with optional auto-persistence after each turn.</summary>
    public AgentRuntimeBuilder WithSessionStore(ISessionStore store, bool persistAfterTurn) =>
        WithSessionStore(store, new SessionStoreOptions { PersistAfterTurn = persistAfterTurn });

    /// <summary>Configures the session store with full options control.</summary>
    public AgentRuntimeBuilder WithSessionStore(ISessionStore store, Action<SessionStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new SessionStoreOptions();
        configure(options);
        return WithSessionStore(store, options);
    }

    private AgentRuntimeBuilder WithSessionStore(ISessionStore store, SessionStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_sessionStoreFactory is not null)
            throw new InvalidOperationException("An explicit session store cannot be combined with a session-store factory.");
        _sessionStore = store;
        _sessionStoreOptions = options;
        return this;
    }

    /// <summary>
    /// Explicitly selects an in-memory session store from the resolved application event codec.
    /// This is also the default when no session store is configured.
    /// </summary>
    public AgentRuntimeBuilder WithInMemorySessionStore()
    {
        EnsureSessionStoreFactoryCanBeSelected();
        _sessionStoreFactory = composition => new InMemorySessionStore(composition.Codec);
        _sessionStoreOptions = new SessionStoreOptions { PersistAfterTurn = true };
        return this;
    }

    /// <summary>
    /// Creates a file session store from the resolved application event codec and selects a restart-durable sibling
    /// content store unless an explicit content store is supplied.
    /// </summary>
    public AgentRuntimeBuilder WithFileSessionStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        EnsureSessionStoreFactoryCanBeSelected();
        _sessionStoreFactory = composition => new FileSessionStore(
            path, composition.Codec, logger: _loggerFactory?.CreateLogger<FileSessionStore>());
        _implicitContentStoreFactory = () => new LocalFileContentStore(Path.Combine(path, "content"));
        _sessionStoreOptions = new SessionStoreOptions { PersistAfterTurn = true };
        return this;
    }

    private void EnsureSessionStoreFactoryCanBeSelected()
    {
        if (_sessionStore is not null)
            throw new InvalidOperationException("A session-store factory cannot be combined with an explicit session store.");
        if (_sessionStoreFactory is not null)
            throw new InvalidOperationException("Only one session-store factory may be configured.");
    }

    /// <summary>
    /// Configures the store of stored agents, which <see cref="AgentRuntime.Agents"/> creates, updates, and deletes
    /// while the runtime runs. Without one the runtime uses an <see cref="IAgentStore"/> registered in the services
    /// (<see cref="WithServiceProvider"/>), or keeps stored agents in memory.
    /// </summary>
    public AgentRuntimeBuilder WithAgentStore(IAgentStore store)
    {
        _agentStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// Configures where channels keep which session each platform key's conversation lives in, and their
    /// checkpoints. Without one the runtime uses an <see cref="HPD.Agent.Channels.IChannelStore"/> registered in the
    /// services (<see cref="WithServiceProvider"/>), or keeps them in memory, so conversations start new sessions
    /// after a restart.
    /// </summary>
    public AgentRuntimeBuilder WithChannelStore(HPD.Agent.Channels.IChannelStore store)
    {
        _channelStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// Configures a file-based channel store in <paramref name="storagePath"/>, so conversations continue in their
    /// sessions after a restart.
    /// </summary>
    public AgentRuntimeBuilder WithChannelStore(string storagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        return WithChannelStore(new HPD.Agent.Channels.FileChannelStore(storagePath));
    }

    /// <summary>
    /// Sets how long input sent to a new channel waits for the shared middleware's
    /// <see cref="IAgentMiddleware.OnChannelOpenedAsync"/> (default 5 seconds). After it, input proceeds, the hook
    /// keeps running, and a warning is logged. <see cref="TimeSpan.Zero"/> never holds input.
    /// </summary>
    public AgentRuntimeBuilder WithChannelOpenedTimeout(TimeSpan timeout)
    {
        if ((timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                "Set the channel opened timeout to zero or more and at most 24 days, or to Timeout.InfiniteTimeSpan " +
                "to always wait for the hook.");
        _channelOpenedTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Sets the model transport of every agent's runs that choose none. A run uses the first transport set: its
    /// run configuration's (<see cref="ClientsSettings.Transport"/>), its agent definition's
    /// (<see cref="AgentConfigExtensions.WithTransport"/>), this default, then
    /// <see cref="AgentModelTransportMode.Chat"/>. Subagents resolve their own transport the same way and do not
    /// inherit their parent's.
    /// </summary>
    public AgentRuntimeBuilder WithDefaultTransport(AgentModelTransportMode transport)
    {
        if (!Enum.IsDefined(transport))
            throw new ArgumentOutOfRangeException(nameof(transport), transport, "Choose Chat or Realtime.");
        _defaultTransport = transport;
        return this;
    }

    /// <summary>Configures a file-based store of stored agents.</summary>
    public AgentRuntimeBuilder WithAgentStore(string storagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        return WithAgentStore(new JsonAgentStore(storagePath));
    }

    /// <summary>
    /// Configures the content store for uploads, internal references, and artifacts. Without one the runtime uses the
    /// content store of its services, or an in-memory store it owns.
    /// </summary>
    public AgentRuntimeBuilder WithContentStore(IContentStore store)
    {
        _contentStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>
    /// Sets the environment the runtime's agents work in: their folders, commands and desktops. A runtime has one. It is opened when an agent
    /// first needs it (<see cref="AgentRuntime.Environment"/>), and the runtime closes what it opened; the object given here stays the
    /// application's. Each agent says what it uses with <see cref="AgentConfigEnvironmentExtensions.UseEnvironment"/>.
    /// </summary>
    public AgentRuntimeBuilder WithEnvironment(HPD.Environment.Contracts.IAgentEnvironment environment)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        return this;
    }

    /// <summary>
    /// Names the runtime (<see cref="AgentRuntime.Id"/>). Without one it gets a new id every time, so set it when something the runtime
    /// opened, such as its environment, must be found again after a restart.
    /// </summary>
    public AgentRuntimeBuilder WithRuntimeId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        _runtimeId = id;
        return this;
    }

    /// <summary>Configures the host-owned skill store that definitions select stored skills from.</summary>
    public AgentRuntimeBuilder WithSkillStore(ISkillStore store)
    {
        _skillStore = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    // ── Services, providers, and secrets ─────────────────────────────────────

    /// <summary>
    /// Provides the application services the runtime resolves optional dependencies from: the logger factory, a
    /// distributed cache, credential stores, the session, agent, content, and skill stores the builder does not name,
    /// and services harnesses take in their constructors.
    /// </summary>
    public AgentRuntimeBuilder WithServiceProvider(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        _serviceProvider = serviceProvider;
        _loggerFactory ??= serviceProvider.GetService<ILoggerFactory>();
        if (serviceProvider.GetService<ProviderComposition>() is { } composition)
        {
            foreach (var registration in composition.Runtime.Registrations)
                _providerRegistry.Register(registration.Factory());
        }
        return this;
    }

    /// <summary>Replaces the provider registry every agent resolves providers through.</summary>
    public AgentRuntimeBuilder WithProviderRegistry(IProviderRegistry registry)
    {
        _providerRegistry = registry ?? throw new ArgumentNullException(nameof(registry));
        return this;
    }

    /// <summary>Replaces the entire secret resolver chain with a custom resolver.</summary>
    public AgentRuntimeBuilder WithSecretResolver(ISecretResolver resolver)
    {
        _secretResolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        return this;
    }

    /// <summary>
    /// Adds a resolver to the default chain, after environment variables and before the application configuration.
    /// Use for vault resolvers, custom secret sources, or CLI auth storage.
    /// </summary>
    public AgentRuntimeBuilder AddSecretResolver(ISecretResolver resolver)
    {
        _additionalResolvers.Add(resolver ?? throw new ArgumentNullException(nameof(resolver)));
        return this;
    }

    /// <summary>Registers a named SDK-native external identity for provider authentication.</summary>
    public AgentRuntimeBuilder AddProviderExternalIdentity(IProviderExternalIdentityRegistration registration)
    {
        _externalIdentityRegistrations.Add(registration ?? throw new ArgumentNullException(nameof(registration)));
        return this;
    }

    /// <summary>Registers provider-owned OAuth authorization and refresh mechanics.</summary>
    public AgentRuntimeBuilder AddProviderAuthenticationStrategy(IProviderAuthenticationStrategy strategy)
    {
        _authenticationStrategies.Add(strategy ?? throw new ArgumentNullException(nameof(strategy)));
        return this;
    }

    /// <summary>Registers a protected authorization store.</summary>
    public AgentRuntimeBuilder AddProviderAuthorizationStore(ProviderAuthorizationStoreRegistration registration)
    {
        _authorizationStores.Add(registration ?? throw new ArgumentNullException(nameof(registration)));
        return this;
    }

    // ── Observability ────────────────────────────────────────────────────────

    /// <summary>
    /// Enables structured logging for every agent whose definition does not configure its own
    /// (<see cref="AgentConfig.Observability"/>): LLM invocation logging, agent orchestration logging, and the
    /// logging middleware.
    /// </summary>
    /// <param name="enableSensitiveData">Include prompts and responses at Trace level.</param>
    /// <param name="options">The logging middleware options; null uses <see cref="LoggingMiddlewareOptions.Default"/>.</param>
    public AgentRuntimeBuilder WithLogging(bool enableSensitiveData = false, LoggingMiddlewareOptions? options = null)
    {
        _logging = options ?? LoggingMiddlewareOptions.Default;
        _sensitiveLogging = enableSensitiveData;
        return this;
    }

    /// <summary>Enables logging with an explicit logger factory, used by the runtime and every agent.</summary>
    public AgentRuntimeBuilder WithLogging(ILoggerFactory loggerFactory, LoggingMiddlewareOptions? options = null)
    {
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        return WithLogging(enableSensitiveData: false, options: options);
    }

    /// <summary>
    /// Enables telemetry for every agent: Microsoft's <see cref="OpenTelemetryChatClient"/> on each chat client
    /// (token usage, duration, traces of LLM calls) and HPD's agent-level telemetry (decisions, iterations, circuit
    /// breaker) on the runtime's events.
    /// </summary>
    /// <param name="sourceName">ActivitySource and Meter name (default: "HPD.Agent").</param>
    /// <param name="enableSensitiveData">Include prompts and responses in traces.</param>
    public AgentRuntimeBuilder WithTelemetry(string? sourceName = null, bool enableSensitiveData = false)
    {
        var effectiveSourceName = sourceName ?? "HPD.Agent";
        _chatClientMiddleware.Add((client, services) =>
        {
            var loggerFactory = services?.GetService<ILoggerFactory>();
            return new OpenTelemetryChatClient(
                client,
                loggerFactory?.CreateLogger(typeof(OpenTelemetryChatClient)),
                effectiveSourceName)
            {
                EnableSensitiveData = enableSensitiveData
            };
        });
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
    /// Converts the runtime's event stream into OpenTelemetry spans: <c>agent.turn</c>, <c>agent.iteration</c>, and
    /// <c>agent.tool_call</c>. The host configures an exporter for the source.
    /// </summary>
    /// <param name="sourceName">ActivitySource name (default: "HPD.Agent").</param>
    /// <param name="sanitizerOptions">Redaction and length caps on span payloads.</param>
    public AgentRuntimeBuilder WithTracing(string? sourceName = null, SpanSanitizerOptions? sanitizerOptions = null)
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

    // ── Events ───────────────────────────────────────────────────────────────

    /// <summary>Registers a subscription factory against the runtime's root event coordinator, applied at build.</summary>
    public AgentRuntimeBuilder WithEventSubscription(Func<HPD.Events.IEventCoordinator, IDisposable> subscriptionFactory)
    {
        _eventSubscriptionFactories.Add(subscriptionFactory ?? throw new ArgumentNullException(nameof(subscriptionFactory)));
        return this;
    }

    /// <summary>Selects an explicit immutable application event composition.</summary>
    public AgentRuntimeBuilder WithEventComposition(AgentEventComposition composition)
    {
        _eventComposition = composition ?? throw new ArgumentNullException(nameof(composition));
        _eventApplicationIdentity = null;
        return this;
    }

    /// <summary>Selects a generated application event composition by its assembly identity.</summary>
    public AgentRuntimeBuilder WithEventApplicationIdentity(string applicationAssemblyIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationAssemblyIdentity);
        _eventApplicationIdentity = applicationAssemblyIdentity;
        _eventComposition = null;
        return this;
    }

    /// <summary>
    /// Returns the builder's feature of this type, adding the one <paramref name="create"/> makes the first time.
    /// Packages call it from their builder extensions, so that repeated calls configure one instance.
    /// </summary>
    public TFeature GetOrAddFeature<TFeature>(Func<TFeature> create)
        where TFeature : class, IAgentRuntimeFeature
    {
        ArgumentNullException.ThrowIfNull(create);
        if (_features.OfType<TFeature>().FirstOrDefault() is { } existing)
            return existing;
        var feature = create() ?? throw new InvalidOperationException("The feature factory returned null.");
        _features.Add(feature);
        return feature;
    }

    /// <summary>Selects the effective durability for one generated event type.</summary>
    public AgentRuntimeBuilder WithEventDurability<TEvent>(AgentEventDurability durability)
        where TEvent : AgentEvent
    {
        _eventDurabilityPolicy = _eventDurabilityPolicy.Set<TEvent>(durability);
        return this;
    }

    /// <summary>Selects the effective durability for one generated event type.</summary>
    public AgentRuntimeBuilder WithEventDurability(Type eventType, AgentEventDurability durability)
    {
        _eventDurabilityPolicy = _eventDurabilityPolicy.Set(eventType, durability);
        return this;
    }

    /// <summary>Selects the effective durability for one stable event discriminator.</summary>
    public AgentRuntimeBuilder WithEventDurability(string discriminator, AgentEventDurability durability)
    {
        _eventDurabilityPolicy = _eventDurabilityPolicy.Set(discriminator, durability);
        return this;
    }

    /// <summary>Replaces the generated durability defaults with one immutable host policy.</summary>
    public AgentRuntimeBuilder WithEventDurabilityPolicy(AgentEventDurabilityPolicy policy)
    {
        _eventDurabilityPolicy = policy ?? throw new ArgumentNullException(nameof(policy));
        return this;
    }

    // ── Inputs and models ────────────────────────────────────────────────────

    /// <summary>
    /// Selects the input composition the runtime's agents accept (<see cref="AgentRuntimeComposition.Inputs"/>).
    /// Without one the runtime uses the application's generated input composition.
    /// </summary>
    public AgentRuntimeBuilder WithInputComposition(AgentInputComposition composition)
    {
        _inputComposition = composition ?? throw new ArgumentNullException(nameof(composition));
        return this;
    }

    /// <summary>
    /// Supplies the models of the runtime's providers. <see cref="BuildAsync"/> reads the catalog once and the
    /// runtime's composition keeps what it returned (<see cref="ProviderDescriptor.Models"/>). Without a catalog
    /// every provider lists no models. When the catalog fails, the providers list no models and the failure is logged.
    /// </summary>
    public AgentRuntimeBuilder WithProviderModelCatalog(IProviderModelCatalog catalog)
    {
        _modelCatalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        return this;
    }

    /// <summary>
    /// Declares models the runtime's agents use, such as private or fine-tuned models no catalog lists. A declared
    /// value outranks every other source of model details, field by field, for every agent (see
    /// <see cref="AgentClientSet.GetModelAsync"/>). A declaration that names no sources is labelled
    /// <see cref="ModelFieldConfidence.Declared"/> for every field it sets. A later declaration of the same model
    /// replaces an earlier one.
    /// </summary>
    /// <param name="declare">Adds the declarations.</param>
    public AgentRuntimeBuilder WithDeclaredModels(Action<ICollection<ModelDescriptor>> declare)
    {
        ArgumentNullException.ThrowIfNull(declare);
        declare(_declaredModels);
        return this;
    }

    // ── Shared middleware ────────────────────────────────────────────────────

    /// <summary>
    /// Adds a middleware instance shared by every agent the runtime runs. A middleware an agent's definition declares
    /// (<see cref="AgentConfig.Middlewares"/>) supersedes the shared instance of the same type for that agent. The
    /// runtime runs its start hooks once in <see cref="BuildAsync"/> and its stop hooks once when it is disposed;
    /// agents run only its turn hooks.
    /// </summary>
    /// <exception cref="InvalidOperationException">The middleware takes <c>IConfig&lt;T&gt;</c>; register it on a definition with <c>WithMiddleware&lt;T&gt;(config)</c>.</exception>
    public AgentRuntimeBuilder WithMiddleware(IAgentMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        var type = middleware.GetType();
        if (MiddlewareFactoriesFor(type).Any(factory => factory.MiddlewareType == type && factory.Config is not null))
            throw new InvalidOperationException(
                $"Middleware '{type}' takes IConfig<T>, so the framework must construct it. " +
                $"Register it on the definition with AgentConfig.WithMiddleware<{type.Name}>(config) or AgentConfig.Middlewares.");
        _middlewares.Add(middleware);
        return this;
    }

    /// <summary>Adds a shared middleware constructed with its parameterless constructor.</summary>
    public AgentRuntimeBuilder WithMiddleware<T>() where T : IAgentMiddleware, new() => WithMiddleware(new T());

    /// <summary>Adds several shared middleware instances, in order.</summary>
    public AgentRuntimeBuilder WithMiddlewares(params IAgentMiddleware[] middlewares)
    {
        ArgumentNullException.ThrowIfNull(middlewares);
        foreach (var middleware in middlewares)
            WithMiddleware(middleware);
        return this;
    }

    /// <summary>
    /// Replaces the first shared middleware assignable to <typeparamref name="TExisting"/> while preserving its
    /// position; further matches are removed. When none exists, <paramref name="replacement"/> is appended.
    /// </summary>
    public AgentRuntimeBuilder ReplaceMiddleware<TExisting>(IAgentMiddleware replacement)
        where TExisting : IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (replacement is not TExisting)
            throw new ArgumentException(
                $"Replacement middleware must be assignable to '{typeof(TExisting).FullName}'.",
                nameof(replacement));
        var firstIndex = _middlewares.FindIndex(middleware => middleware is TExisting);
        if (firstIndex < 0)
        {
            _middlewares.Add(replacement);
            return this;
        }
        _middlewares[firstIndex] = replacement;
        for (var index = _middlewares.Count - 1; index > firstIndex; index--)
            if (_middlewares[index] is TExisting)
                _middlewares.RemoveAt(index);
        return this;
    }

    /// <summary>
    /// Inserts a shared middleware before the first shared middleware assignable to <typeparamref name="TAnchor"/>,
    /// or appends it when none exists.
    /// </summary>
    public AgentRuntimeBuilder InsertMiddlewareBefore<TAnchor>(IAgentMiddleware middleware)
        where TAnchor : IAgentMiddleware
    {
        ArgumentNullException.ThrowIfNull(middleware);
        var anchorIndex = _middlewares.FindIndex(existing => existing is TAnchor);
        if (anchorIndex < 0)
            _middlewares.Add(middleware);
        else
            _middlewares.Insert(anchorIndex, middleware);
        return this;
    }

    /// <summary>Moves the first shared middleware assignable to <typeparamref name="TMiddleware"/> to the start.</summary>
    public AgentRuntimeBuilder MoveMiddlewareToStart<TMiddleware>() where TMiddleware : IAgentMiddleware
    {
        var index = _middlewares.FindIndex(middleware => middleware is TMiddleware);
        if (index <= 0)
            return this;
        var middleware = _middlewares[index];
        _middlewares.RemoveAt(index);
        _middlewares.Insert(0, middleware);
        return this;
    }

    /// <summary>Removes every shared middleware assignable to <typeparamref name="TMiddleware"/>.</summary>
    public AgentRuntimeBuilder RemoveMiddleware<TMiddleware>() where TMiddleware : IAgentMiddleware
    {
        _middlewares.RemoveAll(middleware => middleware is TMiddleware);
        return this;
    }

    /// <summary>The shared middleware registered so far, in order.</summary>
    internal IReadOnlyList<IAgentMiddleware> Middlewares => _middlewares;

    // ── Composition ──────────────────────────────────────────────────────────

    /// <summary>Configures serializer options used to marshal tool return values into event-safe JSON payloads.</summary>
    public AgentRuntimeBuilder WithToolSerializerOptions(JsonSerializerOptions serializerOptions)
    {
        ArgumentNullException.ThrowIfNull(serializerOptions);
        var options = new JsonSerializerOptions(serializerOptions) { IncludeFields = true };
        if (AIJsonUtilities.DefaultOptions.TypeInfoResolver is { } aiResolver)
            options.TypeInfoResolverChain.Add(aiResolver);
        options.TypeInfoResolverChain.Add(HPDJsonContext.Default);
        options.TypeInfoResolverChain.Add(HpdAgentJsonUtilities.RegisteredResolver);
        HpdAgentJsonUtilities.RegisterContentTypes(options);
        options.MakeReadOnly();
        _toolSerializerOptions = options;
        return this;
    }

    /// <summary>
    /// Registers an expression function that ToolGraph plans of every agent of the runtime that uses ToolGraph
    /// (<see cref="AgentConfig.ToolGraph"/>) may call, next to the built-in operators. The plan schema and instructions list
    /// it, the plan check accepts it and a plan run evaluates it.
    /// </summary>
    /// <exception cref="ArgumentException">The function has no descriptor, or its name is a built-in operator's, an operator option's or a
    /// registered function's.</exception>
    public AgentRuntimeBuilder WithToolGraphFunction(HPD.Graph.Abstractions.Expressions.IGraphFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        // The registry checks the whole set (names, reserved keys, arity), so a mistake fails here, not in the first plan.
        HPD.Graph.Core.Expressions.ExpressionRegistry.Create([.. _toolGraphFunctions, function]);
        _toolGraphFunctions.Add(function);
        return this;
    }

    /// <summary>The run configuration each agent's runtime loop starts with (operation notifications, for example).</summary>
    public AgentRuntimeBuilder WithRuntimeRunConfig(AgentRunConfig runConfig)
    {
        _runtimeRunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
        return this;
    }

    /// <summary>
    /// Sets the limits every definition the runtime builds or writes is validated against, together with the runtime's
    /// composition: code agents at <see cref="BuildAsync"/>, harness subagents and stored agents when built, and
    /// <see cref="AgentDefinitions.CreateAsync"/> and <see cref="AgentDefinitions.UpdateAsync"/>.
    /// </summary>
    public AgentRuntimeBuilder WithDefinitionValidationLimits(AgentConfigValidationLimits limits)
    {
        _validationLimits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>
    /// Loads generated harness, middleware, and middleware-state catalogs from the assembly containing
    /// <typeparamref name="T"/> into the runtime's composition, so definitions can name its harnesses without
    /// referencing them in code.
    /// </summary>
    [RequiresUnreferencedCode("Loading generated catalogs from an arbitrary assembly requires the generated registry types to be preserved.")]
    public AgentRuntimeBuilder WithToolHarnessCatalogFrom<T>()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(T).Assembly.ManifestModule.ModuleHandle);
        if (!_catalogAssemblies.Contains(typeof(T).Assembly))
            _catalogAssemblies.Add(typeof(T).Assembly);
        return this;
    }

    /// <summary>
    /// Loads middleware state factories from the assembly containing <typeparamref name="TMarker"/>, so every agent
    /// persists its <c>[MiddlewareState]</c> types. Assemblies with harnesses are loaded automatically.
    /// </summary>
    [RequiresUnreferencedCode("State registry loading requires MiddlewareStateRegistry from the assembly where TMarker is defined to be preserved.")]
    public AgentRuntimeBuilder WithStateAssembly<TMarker>() => WithStateAssembly(typeof(TMarker).Assembly);

    /// <summary>
    /// Loads middleware state factories from <paramref name="assembly"/>, so every agent persists its
    /// <c>[MiddlewareState]</c> types.
    /// </summary>
    [RequiresUnreferencedCode("State registry loading requires MiddlewareStateRegistry from the specified assembly to be preserved.")]
    public AgentRuntimeBuilder WithStateAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var registryType = assembly.GetType("HPD.Agent.Generated.MiddlewareStateRegistry");
        if (registryType?.GetField("All", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
            is MiddlewareStateFactory[] factories)
        {
            foreach (var factory in factories)
                _stateFactories.TryAdd(factory.FullyQualifiedName, factory);
        }
        return this;
    }

    // ── Build ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds and starts the runtime: captures its composition (<see cref="AgentRuntime.Composition"/>), registers
    /// every code agent, validates each definition against its limits and the composition, and runs the shared
    /// middleware's start hooks once. No agent is built; each is built the first time it runs or is inspected. When
    /// building fails, everything the runtime created is disposed.
    /// </summary>
    /// <param name="cancellationToken">Cancels the build and the runtime start.</param>
    /// <exception cref="ValidationException">
    /// A code agent's definition is invalid; a mistake against the composition starts with an
    /// <see cref="AgentCompositionErrorCodes"/> code.
    /// </exception>
    /// <exception cref="InvalidOperationException">The composition is inconsistent, or the default agent is ambiguous.</exception>
    public async Task<AgentRuntime> BuildAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _buildState, 1) != 0)
            throw new InvalidOperationException("An AgentRuntimeBuilder instance can build only one runtime.");
        var models = await LoadProviderModelsAsync(cancellationToken).ConfigureAwait(false);
        var runtime = Compose(models);
        try
        {
            await runtime.StartAsync(cancellationToken).ConfigureAwait(false);
            await runtime.StartFeaturesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return runtime;
    }

    private AgentRuntime Compose(IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>> models)
    {
        if (_environment is not null && _middlewares.OfType<Sandbox.EnvironmentSandboxMiddleware>().Any())
            throw new InvalidOperationException("The runtime has both WithEnvironment and WithSandbox. Use WithEnvironment only.");
        var defaultAgentId = ResolveDefaultAgent();
        var eventComposition = ResolveEventComposition().WithDurabilityPolicy(_eventDurabilityPolicy);
        var agentComposition = new AgentRuntimeComposition(
            ProviderDescriptors(models),
            AgentComponentCatalog.Capture(_catalogAssemblies, _stateFactories, _loggerFactory?.CreateLogger<AgentRuntimeBuilder>()),
            eventComposition.Catalog,
            (_inputComposition ?? AgentInputCompositionHost.ResolveDefault()).Catalog,
            _environment?.Features);
        foreach (var agent in _agents)
        {
            // MCP declarations are checked first so their mistakes carry their codes and source locations.
            AgentInstanceBuilder.ResolveMcpDeclarations(agent.Config, agent.Id, agent.SourceDirectory);
            AgentConfigValidator.ValidateAndThrow(agent.Config, _validationLimits, agentComposition, agent.Id);
        }

        var ownsSessionStore = false;
        var ownsContentStore = false;
        IDisposable? applicationConfiguration = null;
        ISessionStore? sessionStore = null;
        IContentStore? contentStore = null;
        try
        {
            if (_sessionStoreFactory is not null)
            {
                sessionStore = _sessionStoreFactory(eventComposition);
                ownsSessionStore = true;
            }
            else if (_sessionStore is not null)
            {
                sessionStore = _sessionStore;
            }
            else if (_serviceProvider?.GetService<ISessionStore>() is { } registeredSessionStore)
            {
                // A session store registered in the host's services (for example AddHpdBaseSessionStore) is the
                // runtime's store unless the builder names one; the host's container owns its lifetime.
                sessionStore = registeredSessionStore;
            }
            else
            {
                sessionStore = new InMemorySessionStore(eventComposition.Codec);
                ownsSessionStore = true;
                _loggerFactory?.CreateLogger<AgentRuntimeBuilder>().LogInformation(
                    "Using default InMemorySessionStore (in-memory, ephemeral). Use WithSessionStore() for persistence.");
            }
            if (!ReferenceEquals(sessionStore.EventCodec, eventComposition.Codec))
                throw new InvalidOperationException(
                    "The configured session store does not own the selected application event codec.");

            contentStore = _contentStore;
            if (contentStore is null && _implicitContentStoreFactory is not null)
            {
                contentStore = _implicitContentStoreFactory();
                ownsContentStore = true;
            }
            contentStore ??= _serviceProvider?.GetService<IContentStore>();
            if (contentStore is null)
            {
                contentStore = new InMemoryContentStore();
                ownsContentStore = true;
                _loggerFactory?.CreateLogger<AgentRuntimeBuilder>().LogInformation(
                    "Using default InMemoryContentStore (in-memory, ephemeral). " +
                    "Use WithContentStore() for persistent storage (e.g., LocalFileContentStore).");
            }

            var secretRegistry = new ProviderRuntimeSecretRegistry();
            var secretResolver = BuildSecretResolver(out applicationConfiguration);
            return new AgentRuntime(new Composition
            {
                ProviderRegistry = _providerRegistry,
                HostServices = _serviceProvider,
                LoggerFactory = _loggerFactory,
                SecretResolver = secretResolver,
                OwnedResources = applicationConfiguration is null ? [] : [applicationConfiguration],
                SecretRegistry = secretRegistry,
                ExternalIdentityRegistrations = _externalIdentityRegistrations.ToArray(),
                AuthenticationStrategies = _authenticationStrategies.ToArray(),
                AuthorizationStores = _authorizationStores.ToArray(),
                EventComposition = eventComposition,
                SessionStore = sessionStore,
                SessionStoreOptions = _sessionStoreOptions ?? new SessionStoreOptions(),
                OwnsSessionStore = ownsSessionStore,
                ContentStore = contentStore,
                OwnsContentStore = ownsContentStore,
                AgentStore = _agentStore ?? _serviceProvider?.GetService<IAgentStore>() ?? new InMemoryAgentStore(),
                ChannelStore = _channelStore
                    ?? _serviceProvider?.GetService<HPD.Agent.Channels.IChannelStore>()
                    ?? new HPD.Agent.Channels.InMemoryChannelStore(),
                ChannelOpenedTimeout = _channelOpenedTimeout,
                Environment = _environment,
                RuntimeId = _runtimeId ?? Guid.NewGuid().ToString("N"),
                DefaultTransport = _defaultTransport,
                ValidationLimits = _validationLimits,
                SkillStore = _skillStore ?? _serviceProvider?.GetService<ISkillStore>(),
                ToolSerializerOptions = _toolSerializerOptions,
                RuntimeRunConfig = _runtimeRunConfig,
                SharedMiddlewares = _middlewares.ToArray(),
                ToolGraphFunctions = _toolGraphFunctions.ToArray(),
                Features = _features.ToArray(),
                AgentComposition = agentComposition,
                ChatClientMiddleware = _chatClientMiddleware.ToArray(),
                EventSubscriptionFactories = _eventSubscriptionFactories.ToArray(),
                Logging = _logging,
                SensitiveLogging = _sensitiveLogging,
                Agents = _agents.ToArray(),
                DefaultAgentId = defaultAgentId,
                DeclaredModels = _declaredModels.ToArray()
            });
        }
        catch
        {
            if (ownsContentStore)
                (contentStore as IDisposable)?.Dispose();
            if (ownsSessionStore)
                (sessionStore as IDisposable)?.Dispose();
            applicationConfiguration?.Dispose();
            throw;
        }
    }

    /// <summary>The providers of the runtime's generated provider composition, with the models the catalog supplied.</summary>
    private IReadOnlyList<ProviderDescriptor> ProviderDescriptors(
        IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>> models) =>
        ((_providerRegistry as ProviderRegistry)?.Composition?.Descriptors.Providers ?? [])
            .OrderBy(static provider => provider.ProviderKey, StringComparer.Ordinal)
            .Select(provider => ProviderDescriptor.From(
                provider, models.TryGetValue(provider.ProviderKey, out var providerModels) ? providerModels : []))
            .ToArray();

    /// <summary>Reads the model catalog once for every provider of the composition.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>> LoadProviderModelsAsync(
        CancellationToken cancellationToken)
    {
        var empty = new Dictionary<string, IReadOnlyList<ProviderModelDescriptor>>(StringComparer.OrdinalIgnoreCase);
        var keys = ((_providerRegistry as ProviderRegistry)?.Composition?.Descriptors.Providers ?? [])
            .Select(static provider => provider.ProviderKey)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (_modelCatalog is null || keys.Length == 0)
            return empty;
        try
        {
            foreach (var (key, models) in await _modelCatalog.GetModelsAsync(keys, cancellationToken).ConfigureAwait(false))
                empty.TryAdd(key, models?.ToArray() ?? []);
            return empty;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _loggerFactory?.CreateLogger<AgentRuntimeBuilder>().LogWarning(
                exception, "The provider model catalog failed; the runtime's providers list no models.");
            return empty;
        }
    }

    private string? ResolveDefaultAgent()
    {
        var marked = _agents.Where(static agent => agent.IsDefault).ToList();
        if (marked.Count > 1)
            throw new InvalidOperationException(
                $"Only one agent can be the default; {string.Join(", ", marked.Select(static agent => $"'{agent.Id}'"))} are marked isDefault.");
        if (marked.Count == 1)
            return marked[0].Id;
        return _agents.Count switch
        {
            0 => null,
            1 => _agents[0].Id,
            _ => throw new InvalidOperationException(
                $"Several agents are registered ({string.Join(", ", _agents.Select(static agent => $"'{agent.Id}'"))}); " +
                "mark the one that runs inputs naming no agent with AddAgent(id, config, isDefault: true).")
        };
    }

    private AgentEventComposition ResolveEventComposition()
    {
        if (_eventComposition is not null)
            return _eventComposition;

        if (_eventApplicationIdentity is not null)
        {
            if (AgentEventCompositionHost.TryGetApplication(_eventApplicationIdentity, out var selected))
                return selected;
            throw new InvalidOperationException($"No generated agent event composition is registered for application '{_eventApplicationIdentity}'.");
        }

        if (_sessionStore is not null)
        {
            foreach (var identity in AgentEventCompositionHost.GetApplicationIdentities())
            {
                if (AgentEventCompositionHost.TryGetApplication(identity, out var stored) &&
                    ReferenceEquals(stored.Codec, _sessionStore.EventCodec))
                    return stored;
            }
        }

        if (AgentEventCompositionHost.TryGetDefaultApplication(out var defaultApplication))
            return defaultApplication;

        var identities = AgentEventCompositionHost.GetApplicationIdentities();
        if (identities.Count == 1 && AgentEventCompositionHost.TryGetApplication(identities[0], out var sole))
            return sole;

        if (identities.Count == 0 &&
            AgentEventCompositionHost.TryComposeRegisteredModules(out var moduleComposition))
            return moduleComposition;

        throw new InvalidOperationException(identities.Count == 0
            ? "No agent event composition is available. Supply WithEventComposition(...), reference a generated event module, or publish a generated application composition."
            : $"Multiple agent event compositions are registered ({string.Join(", ", identities)}). Select one with WithEventApplicationIdentity(...).");
    }

    /// <param name="ownedConfiguration">
    /// The application configuration the resolver reads, when the builder created it. It watches its files, and each
    /// watch holds an operating-system file-notification handle (an inotify instance on Linux, of which a user has
    /// 128 by default), so the runtime must dispose it when it shuts down.
    /// </param>
    private ISecretResolver BuildSecretResolver(out IDisposable? ownedConfiguration)
    {
        ownedConfiguration = null;
        if (_secretResolver is not null)
            return new ChainedSecretResolver([_secretResolver]);
        var resolvers = new List<ISecretResolver> { new EnvironmentSecretResolver(BuildSecretAliasRegistry()) };
        resolvers.AddRange(_additionalResolvers);
        if (LoadApplicationConfiguration() is { } configuration)
        {
            ownedConfiguration = configuration;
            resolvers.Add(new ConfigurationSecretResolver(configuration.Root));
        }
        return new ChainedSecretResolver(resolvers);
    }

    /// <summary>
    /// Loads the application configuration secrets fall back to: <c>appsettings.json</c> from the output and current
    /// directories, the entry assembly's user secrets, and environment variables.
    /// </summary>
    /// <remarks>
    /// The appsettings files are watched through file providers this method creates and the result disposes: the
    /// configuration root does not dispose the providers it builds for itself, so each runtime would otherwise keep
    /// an inotify instance per file until the garbage collector finalized it. User secrets are read once; their
    /// provider cannot be supplied or disposed from here.
    /// </remarks>
    private static ApplicationConfiguration? LoadApplicationConfiguration()
    {
        var owned = new List<IDisposable>();
        try
        {
            var basePath = AppContext.BaseDirectory ?? Directory.GetCurrentDirectory();
            var currentPath = Directory.GetCurrentDirectory();
            var configuration = new ConfigurationBuilder()
                .AddJsonFile(WatchedDirectory(basePath), "appsettings.json", optional: true, reloadOnChange: true);
            if (!string.Equals(basePath, currentPath, StringComparison.Ordinal))
                configuration.AddJsonFile(WatchedDirectory(currentPath), "appsettings.json", optional: true, reloadOnChange: true);
            if (Assembly.GetEntryAssembly() is { } entryAssembly)
                configuration.AddUserSecrets(entryAssembly, optional: true, reloadOnChange: false);
            var root = configuration.AddEnvironmentVariables().Build();
            return new ApplicationConfiguration(root, owned);

            Microsoft.Extensions.FileProviders.IFileProvider WatchedDirectory(string directory)
            {
                var provider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(directory);
                owned.Add(provider);
                return provider;
            }
        }
        catch (Exception)
        {
            foreach (var resource in owned)
                resource.Dispose();
            // Without application configuration, secrets resolve from the environment and added resolvers; a
            // missing secret is reported with setup guidance when a provider asks for it.
            return null;
        }
    }

    /// <summary>The application configuration and the file providers that watch its files, released together.</summary>
    private sealed class ApplicationConfiguration(IConfigurationRoot root, IReadOnlyList<IDisposable> providers) : IDisposable
    {
        public IConfigurationRoot Root { get; } = root;

        public void Dispose()
        {
            (Root as IDisposable)?.Dispose();
            foreach (var provider in providers)
                provider.Dispose();
        }
    }

    private IProviderSecretAliasRegistry? BuildSecretAliasRegistry()
    {
        var generated = _serviceProvider?.GetService<IProviderSecretAliasRegistry>()
            ?? (_providerRegistry as ProviderRegistry)?.Composition?.SecretAliases;

        var runtimeAliases = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var key in _providerRegistry.GetRegisteredProviders())
        {
            if (_providerRegistry.GetProvider(key) is IProviderSecretAliasProvider provider)
            {
                foreach (var registration in provider.SecretAliases)
                    runtimeAliases.TryAdd(registration.SecretKey, registration.EnvironmentVariables);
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

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The generated MiddlewareRegistry is rooted by its assembly's module initializer.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "The generated MiddlewareRegistry.All field is rooted by its assembly's module initializer.")]
    private static IEnumerable<MiddlewareFactory> MiddlewareFactoriesFor(Type middlewareType)
    {
        foreach (var factory in AgentGeneratedRegistry.Snapshot().Middlewares)
            yield return factory;
        var registryType = middlewareType.Assembly.GetType("HPD.Agent.Generated.MiddlewareRegistry");
        if (registryType?.GetField("All", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is MiddlewareFactory[] factories)
            foreach (var factory in factories)
                yield return factory;
    }

    private sealed class RuntimeSecretAliasRegistry(IReadOnlyDictionary<string, IReadOnlyList<string>> aliases)
        : IProviderSecretAliasRegistry
    {
        public IReadOnlyList<string>? GetEnvironmentVariables(string secretKey) =>
            aliases.TryGetValue(secretKey, out var values) ? values : null;
    }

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

    internal sealed record AgentRegistration(string Id, AgentConfig Config, string? SourceDirectory, bool IsDefault);

    /// <summary>The composition <see cref="BuildAsync"/> fixed: what every agent of the runtime shares.</summary>
    internal sealed class Composition
    {
        public required IReadOnlyList<IAgentRuntimeFeature> Features { get; init; }
        public required IProviderRegistry ProviderRegistry { get; init; }
        public IServiceProvider? HostServices { get; init; }
        public ILoggerFactory? LoggerFactory { get; init; }
        public required ISecretResolver SecretResolver { get; init; }
        public required ProviderRuntimeSecretRegistry SecretRegistry { get; init; }
        public required IReadOnlyList<IProviderExternalIdentityRegistration> ExternalIdentityRegistrations { get; init; }
        public required IReadOnlyList<IProviderAuthenticationStrategy> AuthenticationStrategies { get; init; }
        public required IReadOnlyList<ProviderAuthorizationStoreRegistration> AuthorizationStores { get; init; }
        public required AgentEventComposition EventComposition { get; init; }
        public required ISessionStore SessionStore { get; init; }
        public required SessionStoreOptions SessionStoreOptions { get; init; }
        public bool OwnsSessionStore { get; init; }
        public required IContentStore ContentStore { get; init; }
        public bool OwnsContentStore { get; init; }
        /// <summary>Resources the builder created for the runtime, disposed when the runtime is.</summary>
        public IReadOnlyList<IDisposable> OwnedResources { get; init; } = [];
        public required IAgentStore AgentStore { get; init; }
        public required HPD.Agent.Channels.IChannelStore ChannelStore { get; init; }
        public TimeSpan ChannelOpenedTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public HPD.Environment.Contracts.IAgentEnvironment? Environment { get; init; }
        public required string RuntimeId { get; init; }
        public AgentModelTransportMode? DefaultTransport { get; init; }
        public AgentConfigValidationLimits? ValidationLimits { get; init; }
        public ISkillStore? SkillStore { get; init; }
        public JsonSerializerOptions? ToolSerializerOptions { get; init; }
        public AgentRunConfig? RuntimeRunConfig { get; init; }
        public required IReadOnlyList<IAgentMiddleware> SharedMiddlewares { get; init; }
        public required IReadOnlyList<HPD.Graph.Abstractions.Expressions.IGraphFunction> ToolGraphFunctions { get; init; }
        public required AgentRuntimeComposition AgentComposition { get; init; }
        public required IReadOnlyList<Func<IChatClient, IServiceProvider?, IChatClient>> ChatClientMiddleware { get; init; }
        public required IReadOnlyList<Func<HPD.Events.IEventCoordinator, IDisposable>> EventSubscriptionFactories { get; init; }
        public LoggingMiddlewareOptions? Logging { get; init; }
        public bool SensitiveLogging { get; init; }
        public required IReadOnlyList<AgentRegistration> Agents { get; init; }
        public string? DefaultAgentId { get; init; }
        public IReadOnlyList<ModelDescriptor> DeclaredModels { get; init; } = [];

        /// <summary>
        /// Publishes only narrow runtime contracts over the application services: the secret resolver, the provider
        /// credential source and its registries, and the resolver agents acquire subagents through. Provider packages
        /// never receive the root container.
        /// </summary>
        internal IServiceProvider CreateServices(IAgentRuntimeResolver resolver)
        {
            var hostServices = HostServices;
            var externalRegistry = ExternalIdentityRegistrations.Count == 0 &&
                hostServices?.GetService<IProviderExternalIdentityRegistry>() is { } existingIdentities
                    ? existingIdentities
                    : new ProviderExternalIdentityRegistry(
                        ExternalIdentityRegistrations.Concat(hostServices?.GetServices<IProviderExternalIdentityRegistration>() ?? []));
            var strategyRegistry = AuthenticationStrategies.Count == 0 &&
                hostServices?.GetService<IProviderAuthenticationStrategyRegistry>() is { } existingStrategies
                    ? existingStrategies
                    : new ProviderAuthenticationStrategyRegistry(
                        AuthenticationStrategies.Concat(hostServices?.GetServices<IProviderAuthenticationStrategy>() ?? []));
            var storeRegistry = AuthorizationStores.Count == 0 &&
                hostServices?.GetService<IProviderAuthorizationStoreRegistry>() is { } existingStores
                    ? existingStores
                    : new ProviderAuthorizationStoreRegistry(
                        AuthorizationStores.Concat(hostServices?.GetServices<ProviderAuthorizationStoreRegistration>() ?? []));
            var credentialSource = hostServices?.GetService<IProviderCredentialSource>() ??
                new ProviderAuthenticationCoordinator(
                    SecretResolver,
                    hostServices?.GetService<IProviderRuntimeSecretRegistry>() ?? SecretRegistry,
                    externalRegistry,
                    strategyRegistry,
                    storeRegistry,
                    hostServices?.GetService<IProviderAuthorizationTransactionStore>(),
                    hostServices?.GetService<IProviderAuthorizationTransactionProtector>(),
                    hostServices?.GetService<IProviderAuthorizationInteraction>(),
                    hostServices?.GetService<Func<NormalizedProviderAuthorizationRequest, Uri>>(),
                    hostServices?.GetService<TimeProvider>(),
                    hostServices?.GetService(typeof(ProviderAuthorizationActivation)) is ProviderAuthorizationActivation activation
                        ? activation
                        : ProviderAuthorizationActivation.ExplicitOnly);

            var services = new CompositeServiceProvider(
                hostServices,
                SecretResolver,
                credentialSource,
                externalRegistry,
                strategyRegistry,
                storeRegistry,
                resolver);
            // The runtime's logger factory is the one its parts resolve, such as the capability sources a definition carries.
            return LoggerFactory is null ? services : services.With(typeof(ILoggerFactory), LoggerFactory);
        }
    }
}
