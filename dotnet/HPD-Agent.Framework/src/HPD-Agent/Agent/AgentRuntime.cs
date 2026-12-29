#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using System.Collections.Immutable;
using HPD.Agent.Serialization;
using System.Reflection;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using HPD.Agent.Validation;
using HPD.Events.Struct;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

/// <summary>
/// Runs agents. One runtime holds what every agent shares (the session, agent, and content stores, the
/// providers and secrets, the event composition, and the shared middleware) and answers every runtime-wide
/// question: which agents it runs, their executions and content, and the events of every agent.
/// </summary>
/// <remarks>
/// <para>
/// Build a runtime with <see cref="AgentRuntimeBuilder"/>. Agents are <see cref="AgentConfig"/> definitions:
/// code agents registered with <see cref="AgentRuntimeBuilder.AddAgent(string, AgentConfig, bool)"/> and stored
/// agents in the agent store (<see cref="Agents"/>). An input names its agent with
/// <see cref="AgentInputEvent.AgentId"/>; an input that names none runs the default agent.
/// </para>
/// <para>
/// No agent is built when the runtime is built. Each agent is built from its definition and the runtime's
/// shared parts the first time it runs or is inspected, and cached; updating or deleting a stored agent retires
/// its cached instance. Disposing the runtime drains and disposes every agent it built, then what it owns.
/// </para>
/// </remarks>
public sealed partial class AgentRuntime : IAsyncDisposable
{
    private readonly HPD.Events.Core.EventCoordinator _eventCoordinator = new();
    private readonly StructEventHub _structEvents = new();
    private readonly IReadOnlyList<IDisposable> _eventSubscriptions;
    private readonly IAgentEventContentArchiver _eventContentArchiver;
    private readonly bool _ownsSessionStore;
    private readonly bool _ownsContentStore;
    private readonly IReadOnlyList<IDisposable> _ownedResources;
    private readonly ILogger? _logger;
    private int _disposeState;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Features added by the builder come first; those added while running follow, under _featureGate.
    private IReadOnlyList<IAgentRuntimeFeature> _features;
    private readonly object _featureGate = new();
    private readonly Dictionary<Type, Task<IAgentRuntimeFeature>> _addedFeatures = new();
    private bool _featuresStopping;

    /// <summary>The feature of this type that the builder added.</summary>
    /// <exception cref="InvalidOperationException">The runtime was built without it.</exception>
    public TFeature GetFeature<TFeature>() where TFeature : class, IAgentRuntimeFeature =>
        _features.OfType<TFeature>().FirstOrDefault()
        ?? throw new InvalidOperationException(
            $"This runtime was built without the '{typeof(TFeature).Name}' feature.");

    /// <summary>
    /// Returns the runtime's feature of this type, adding and building one the first time. For a package whose
    /// feature a runtime only needs once something uses it, such as a tool; others add theirs on the builder.
    /// </summary>
    public async Task<TFeature> GetOrAddFeatureAsync<TFeature>(
        Func<TFeature> create,
        CancellationToken cancellationToken = default)
        where TFeature : class, IAgentRuntimeFeature
    {
        ArgumentNullException.ThrowIfNull(create);
        TaskCompletionSource<IAgentRuntimeFeature>? adding = null;
        Task<IAgentRuntimeFeature>? pending;
        lock (_featureGate)
        {
            if (_features.OfType<TFeature>().FirstOrDefault() is { } existing)
                return existing;
            ObjectDisposedException.ThrowIf(_featuresStopping, this);
            if (!_addedFeatures.TryGetValue(typeof(TFeature), out pending))
            {
                adding = new TaskCompletionSource<IAgentRuntimeFeature>(TaskCreationOptions.RunContinuationsAsynchronously);
                _addedFeatures[typeof(TFeature)] = pending = adding.Task;
            }
        }

        if (adding is not null)
        {
            try
            {
                var feature = create() ?? throw new InvalidOperationException("The feature factory returned null.");
                await feature.OnBuildingAsync(new AgentRuntimeFeatureContext(this, feature), CancellationToken.None)
                    .ConfigureAwait(false);
                bool stopping;
                lock (_featureGate)
                {
                    stopping = _featuresStopping;
                    if (!stopping)
                        _features = [.. _features, feature];
                }

                if (stopping)
                {
                    await feature.DisposeAsync().ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(AgentRuntime));
                }

                await feature.OnStartedAsync(CancellationToken.None).ConfigureAwait(false);
                adding.SetResult(feature);
            }
            catch (Exception exception)
            {
                lock (_featureGate)
                    _addedFeatures.Remove(typeof(TFeature));
                adding.SetException(exception);
            }
        }

        return (TFeature)await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Replies prepared ahead of their turns (<see cref="Channels.AgentChannel.PrepareReplyAsync"/>), one per thread.</summary>
    internal ReplySpeculations ReplySpeculations { get; }

    internal AgentRuntime(AgentRuntimeBuilder.Composition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ProviderRegistry = composition.ProviderRegistry;
        HostServices = composition.HostServices;
        LoggerFactory = composition.LoggerFactory;
        SecretResolver = composition.SecretResolver;
        SecretRegistry = composition.SecretRegistry;
        EventComposition = composition.EventComposition;
        SessionStore = composition.SessionStore;
        SessionStoreOptions = composition.SessionStoreOptions;
        ChannelStore = composition.ChannelStore;
        ChannelOpenedTimeout = composition.ChannelOpenedTimeout;
        DefaultTransport = composition.DefaultTransport;
        Id = composition.RuntimeId;
        Environments = new RuntimeEnvironments(composition.Environments, Id, composition.HostServices?.GetService(typeof(TimeProvider)) as TimeProvider);
        ContentStore = composition.ContentStore;
        Models = new RuntimeModels(composition.DeclaredModels, composition.HostServices?.GetService(typeof(TimeProvider)) as TimeProvider);
        _ownsSessionStore = composition.OwnsSessionStore;
        _ownsContentStore = composition.OwnsContentStore;
        _ownedResources = composition.OwnedResources;
        ValidationLimits = composition.ValidationLimits;
        SkillStore = composition.SkillStore;
        ToolSerializerOptions = composition.ToolSerializerOptions;
        RuntimeRunConfig = composition.RuntimeRunConfig;
        SharedMiddlewares = composition.SharedMiddlewares;
        ToolGraphFunctions = composition.ToolGraphFunctions;
        Composition = composition.AgentComposition;
        Composition.Follow(Environments);
        ChatClientMiddleware = composition.ChatClientMiddleware;
        Logging = composition.Logging;
        SensitiveLogging = composition.SensitiveLogging;
        _logger = LoggerFactory?.CreateLogger<AgentRuntime>();
        ReplySpeculations = new ReplySpeculations(_logger);

        Catalog = new AgentRuntimeCatalog(composition.AgentStore, BuildAgentAsync, ValidationLimits, Composition)
        {
            Runtime = this
        };
        foreach (var registration in composition.Agents)
            Catalog.RegisterCode(registration.Id, registration.Config, AgentRuntimeCatalog.RuntimeOwner, registration.SourceDirectory);
        Catalog.DefaultAgentId = composition.DefaultAgentId;

        Services = composition.CreateServices(Catalog.Resolver);
        AgentEventRoutes.Initialize(_eventCoordinator);
        _eventContentArchiver = new AgentEventContentArchiver(
            ContentStore,
            diagnostic =>
            {
                _structEvents.Route<AgentEventArchiveDiagnostic>().CreateEmitter().Emit(in diagnostic);
                _logger?.LogDebug(
                    diagnostic.Exception,
                    "Agent event content archival skipped or failed for {EventType}: {Reason}",
                    diagnostic.EventType.Name,
                    diagnostic.Reason);
            });
        _eventSubscriptions = composition.EventSubscriptionFactories
            .Select(factory => factory(_eventCoordinator))
            .ToList();

        _features = composition.Features;
        Agents = new AgentDefinitions(Catalog);
        Executions = new AgentExecutions(this);
        Content = new AgentContent(this);
        ChannelRegistry = new HPD.Agent.Channels.AgentChannels(this);
    }

    /// <summary>The runtime's id: the one given to <see cref="AgentRuntimeBuilder.WithRuntimeId"/>, or a new one.</summary>
    public string Id { get; }

    /// <summary>The environment of agents that name none, or null when the runtime was built without one.</summary>
    public RuntimeEnvironment? Environment => Environments.Default;

    /// <summary>Every environment the runtime was built with, the default one included.</summary>
    public RuntimeEnvironments Environments { get; }

    /// <summary>
    /// The agents this runtime runs: code agents (registered on the runtime builder and by harness subagents,
    /// read-only) and the agent store (editable).
    /// </summary>
    public AgentDefinitions Agents { get; }

    /// <summary>
    /// What the runtime can run agents with: its providers, tool harnesses, middleware, events, and inputs, captured
    /// when it was built. Reading it builds no agent and reads no storage.
    /// </summary>
    public AgentRuntimeComposition Composition { get; }

    /// <summary>
    /// The executions of the runtime's threads: the live execution, its activity, and recovery of
    /// executions that lost their owner. Start, steer, answer, and cancel through <c>RunAsync</c>.
    /// </summary>
    public AgentExecutions Executions { get; }

    /// <summary>The files users upload to the runtime's threads, kept in its content store.</summary>
    public AgentContent Content { get; }

    /// <summary>
    /// The session store the runtime runs against: the configured store, or the in-memory store the
    /// runtime owns when none was configured. Read, search, and update session and thread data through
    /// its extensions (<see cref="SessionStoreQueryExtensions"/>).
    /// </summary>
    public ISessionStore SessionStore { get; }

    internal IProviderRegistry ProviderRegistry { get; }

    /// <summary>The generated provider composition the runtime's providers come from, when it has one.</summary>
    internal ProviderComposition? ProviderComposition => (ProviderRegistry as ProviderRegistry)?.Composition;

    /// <summary>The services the application supplied, before the runtime added its own contracts.</summary>
    internal IServiceProvider? HostServices { get; }

    /// <summary>The application services overlaid with the runtime's narrow contracts (secrets, credentials, the agent resolver).</summary>
    internal IServiceProvider Services { get; }

    internal ILoggerFactory? LoggerFactory { get; }

    internal ISecretResolver SecretResolver { get; }

    /// <summary>The process-local literal credentials of the runtime's definitions; the runtime clears them when disposed.</summary>
    internal ProviderRuntimeSecretRegistry SecretRegistry { get; }

    internal AgentEventComposition EventComposition { get; }

    internal SessionStoreOptions SessionStoreOptions { get; }

    internal IContentStore ContentStore { get; }

    /// <summary>
    /// Gets the model facts shared by every agent the runtime runs: the models the host declared and the input limits
    /// learned from model calls (<see cref="AgentClientSet.GetModelAsync"/>).
    /// </summary>
    public RuntimeModels Models { get; }

    internal IAgentStore AgentStore => Catalog.Store;

    /// <summary>Where channels keep each platform key's scope and checkpoint.</summary>
    public HPD.Agent.Channels.IChannelStore ChannelStore { get; }

    /// <summary>
    /// The runtime's channels: conversations from outside the application, such as a platform thread or a call, each
    /// opened from its platform key. Disposing the runtime closes every open channel first.
    /// </summary>
    public HPD.Agent.Channels.IAgentChannels Channels => ChannelRegistry;

    /// <summary>The runtime's open channels and channel binding handlers.</summary>
    internal HPD.Agent.Channels.AgentChannels ChannelRegistry { get; }

    /// <summary>How long a new channel's input waits for the shared middleware's <c>OnChannelOpenedAsync</c>.</summary>
    internal TimeSpan ChannelOpenedTimeout { get; }

    /// <summary>The transport of runs whose run configuration and agent set none; null means Chat.</summary>
    internal AgentModelTransportMode? DefaultTransport { get; }

    internal AgentConfigValidationLimits? ValidationLimits { get; }

    internal ISkillStore? SkillStore { get; }

    internal JsonSerializerOptions? ToolSerializerOptions { get; }

    internal AgentRunConfig? RuntimeRunConfig { get; }

    /// <summary>Middleware instances shared by every agent the runtime builds, in order.</summary>
    internal IReadOnlyList<IAgentMiddleware> SharedMiddlewares { get; }

    /// <summary>The expression functions ToolGraph plans may call (<see cref="AgentRuntimeBuilder.WithToolGraphFunction"/>).</summary>
    internal IReadOnlyList<HPD.Graph.Abstractions.Expressions.IGraphFunction> ToolGraphFunctions { get; }

    /// <summary>Chat client wrappers the runtime applies to every agent's chat client (for example telemetry).</summary>
    internal IReadOnlyList<Func<IChatClient, IServiceProvider?, IChatClient>> ChatClientMiddleware { get; }

    /// <summary>The logging every agent uses when its definition sets none.</summary>
    internal LoggingMiddlewareOptions? Logging { get; }

    internal bool SensitiveLogging { get; }

    /// <summary>
    /// The transferred chat clients of the runtime's definitions. Shared by every agent the runtime builds, so a
    /// code definition copied to several agents installs its client once; the runtime disposes them.
    /// </summary>
    internal AgentChatOverrideRoots ClientOverrides { get; } = new();

    /// <summary>The input types this runtime handles: the built-in ones and those its features add.</summary>
    internal AgentInputRegistry Inputs { get; } = AgentInputRegistry.CreateBuiltIn();

    /// <summary>
    /// Returns how this runtime routes inputs of <paramref name="inputType"/>, or null when it does not handle them.
    /// Features add input types with <see cref="AgentRuntimeFeatureContext.AddInput{TInput}"/>.
    /// </summary>
    public AgentInputRoutingClass? GetInputRoutingClass(Type inputType)
    {
        ArgumentNullException.ThrowIfNull(inputType);
        return Inputs.TryGet(inputType, out var registration) ? registration.RoutingClass : null;
    }

    internal AgentRuntimeCatalog Catalog { get; }

    /// <summary>The runtime's root event coordinator. Every agent's coordinator is its child.</summary>
    internal HPD.Events.IEventCoordinator EventCoordinator => _eventCoordinator;

    /// <summary>The process-local struct event hub every agent of the runtime publishes to.</summary>
    internal StructEventHub StructEvents => _structEvents;

    internal IAgentEventContentArchiver EventContentArchiver => _eventContentArchiver;

    /// <summary>The agent that runs inputs naming no agent, or null when the runtime has no default agent.</summary>
    internal string? DefaultAgentId => Catalog.DefaultAgentId;

    // ── Running ──────────────────────────────────────────────────────────────

    /// <summary>Runs a semantic input event. Await the returned run for its result.</summary>
    public AgentRun RunAsync(AgentInputEvent input, CancellationToken cancellationToken = default) =>
        RunAsync(input, null, cancellationToken);

    /// <summary>
    /// Runs a semantic input event on the agent it names (<see cref="AgentInputEvent.AgentId"/>), or on the default
    /// agent when it names none. Await the returned run for its result; its <see cref="AgentRun.Started"/> reports
    /// the execution as soon as the run owns its thread.
    /// </summary>
    public AgentRun RunAsync(
        AgentInputEvent input,
        AgentRunOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ThrowIfDisposed();
        var signal = new AgentRunAdmissionSignal();
        var completion = RouteAsync(
            input with
            {
                Admission = signal,
                WhenBusy = options?.WhenBusy,
                Scope = AgentRunScope.From(options) ?? input.Scope,
                Limits = input.Limits ?? RunLimits.Current,
                ResponseFormat = options?.ResponseFormat ?? input.ResponseFormat
            },
            cancellationToken);
        _ = completion.ContinueWith(
            static (task, state) => ((AgentRunAdmissionSignal)state!).Settle(task),
            signal,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new AgentRun(signal.Task, completion);
    }

    /// <summary>Sends user text input to an agent and returns the completed turn.</summary>
    /// <param name="userMessage">The user message to process.</param>
    /// <param name="sessionId">Optional durable session identifier.</param>
    /// <param name="threadId">
    /// Optional durable thread identifier. When omitted, the session's first thread; once that thread is deleted,
    /// required. Without a session, a new session and its first thread are created.
    /// </param>
    /// <param name="agentId">
    /// The agent that answers: a code or stored agent this runtime knows. Omitted, the default agent answers.
    /// A thread keeps one history whichever agent answers each turn.
    /// </param>
    /// <param name="runConfig">Per-invocation configuration for the agent.</param>
    /// <param name="subAgentRunConfigs">Shared and exact-target configurations for direct children invoked by this input.</param>
    /// <param name="cancellationToken">Cancels input admission or execution.</param>
    /// <returns>
    /// The completed turn result, including final text, emitted events, and completion metadata. Its
    /// <see cref="AgentTurnResult.Thread"/> is always set: continue there with <see cref="Thread(ThreadKey)"/>.
    /// </returns>
    /// <exception cref="OperationCanceledException">The agent shut down before the input ran.</exception>
    public async Task<AgentTurnResult> RunAsync(
        string userMessage,
        string? sessionId = null,
        string? threadId = null,
        string? agentId = null,
        AgentRunConfig? runConfig = null,
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);
        var result = await RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, userMessage)],
            SessionId = sessionId,
            ThreadId = threadId,
            AgentId = agentId,
            RunConfig = runConfig,
            SubAgentRunConfigs = subAgentRunConfigs
        }, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            AgentInputResult.Completed { TurnResult.Thread: not null } completed => completed.TurnResult,
            AgentInputResult.Completed => throw new OperationCanceledException("The agent shut down before the input ran."),
            _ => throw new InvalidOperationException("Queued user input did not complete as a turn.")
        };
    }

    /// <summary>Sends a process-local struct event to the default agent's struct event path.</summary>
    public async ValueTask RunAsync<TEvent>(
        TEvent input,
        CancellationToken cancellationToken = default)
        where TEvent : struct, AgentStructEvent
    {
        ThrowIfDisposed();
        var agent = await GetAgentAsync(null, cancellationToken).ConfigureAwait(false);
        await agent.RunAsync(input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs structured output from a text input and returns the completed typed value.</summary>
    /// <param name="userMessage">The user message to process.</param>
    /// <param name="sessionId">Optional durable session identifier.</param>
    /// <param name="threadId">Optional durable thread identifier.</param>
    /// <param name="agentId">The agent that answers; omitted, the default agent answers.</param>
    /// <param name="runConfig">Per-invocation configuration for the agent.</param>
    /// <param name="cancellationToken">Cancels execution.</param>
    /// <returns>The final deserialized value.</returns>
    public Task<T> RunStructuredAsync<T>(
        string userMessage,
        string? sessionId = null,
        string? threadId = null,
        string? agentId = null,
        AgentRunConfig? runConfig = null,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);
        return RunStructuredAsync<T>(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, userMessage)],
            SessionId = sessionId,
            ThreadId = threadId,
            AgentId = agentId,
            RunConfig = runConfig
        }, cancellationToken);
    }

    /// <summary>Runs structured output from an input event and returns the completed typed value.</summary>
    /// <returns>The final deserialized value.</returns>
    public async Task<T> RunStructuredAsync<T>(
        AgentInputEvent input,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(input);
        ThrowIfDisposed();
        // Read before the first wait: the function that starts this run may not wait for it.
        input = input with { Limits = input.Limits ?? RunLimits.Current };
        var agent = await GetAgentAsync(input.AgentId, cancellationToken).ConfigureAwait(false);
        return await agent.RunStructuredAsync<T>(input with { AgentId = null }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs structured output with run options and returns the completed typed value.</summary>
    /// <returns>The final deserialized value.</returns>
    public Task<T> RunStructuredAsync<T>(
        AgentInputEvent input,
        AgentRunOptions? options,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(input);
        return RunStructuredAsync<T>(
            input with
            {
                WhenBusy = options?.WhenBusy,
                Scope = AgentRunScope.From(options) ?? input.Scope
            },
            cancellationToken);
    }

    private async Task<AgentInputResult> RouteAsync(AgentInputEvent input, CancellationToken cancellationToken)
    {
        if (IsRuntimeResponse(input))
            return await RespondToRuntimeRequestAsync((RespondInputEvent)input, cancellationToken).ConfigureAwait(false);
        var target = await ResolveTargetAsync(input, caller: null, cancellationToken).ConfigureAwait(false);
        // An input that names its agent keeps the name (a coordinator-assigned reservation proof covers it); an input
        // routed to the thread's running execution or to the default agent runs without one.
        if (!string.Equals(input.AgentId, target.AgentId, StringComparison.Ordinal))
            input = input with { AgentId = null };
        return await target.RunInputAsync(input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Chooses the agent that runs <paramref name="input"/>. Control input targets the thread's running execution,
    /// so the agent that runs it handles it, whichever agent the input names. Otherwise the input runs on the agent
    /// it names; an input that names none runs on <paramref name="caller"/>, or on the default agent.
    /// </summary>
    internal async ValueTask<Agent> ResolveTargetAsync(
        AgentInputEvent input,
        Agent? caller,
        CancellationToken cancellationToken)
    {
        // A thread stored beneath a parent, perhaps by an earlier process, routes its events beneath it live too.
        // Every run resolves its agent here, whether it came through the runtime or straight to an agent.
        if (input.SessionId is { Length: > 0 } sessionId && input.ThreadId is { Length: > 0 } threadId)
            await LoadThreadLineageAsync(new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false);
        if (GetInputRoutingClass(input.GetType()) == AgentInputRoutingClass.ActiveControl &&
            input.SessionId is { Length: > 0 } controlSession && input.ThreadId is { Length: > 0 } controlThread)
        {
            var running = await ThreadExecutionControllerRegistry.For(SessionStore)
                .FindActiveAsync(new ThreadKey(controlSession, controlThread), cancellationToken).ConfigureAwait(false);
            if (running is { IsActive: true, Owner: { } owner })
                return owner;
        }
        if (input.AgentId is { Length: > 0 } targetId)
        {
            if (caller is not null && string.Equals(targetId, caller.AgentId, StringComparison.Ordinal))
                return caller;
            return await Catalog.GetOrBuildAsync(targetId, cancellationToken).ConfigureAwait(false);
        }
        return caller ?? await GetAgentAsync(null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the provider clients of <paramref name="agentId"/> for work outside a run, such as a call or a session
    /// that needs the agent's speech clients. Builds the agent on first use. Each client resolves the first time it
    /// is asked for, exactly as the agent's runs resolve it: <paramref name="run"/>'s selection, then the agent's
    /// client objects, then its provider configuration and defaults, with the family's middleware, the agent's client
    /// cache and its credentials.
    /// </summary>
    /// <param name="agentId">A code, stored or feature agent this runtime knows.</param>
    /// <param name="run">Clients chosen for this use, as a run would choose them. Null uses the agent's own.</param>
    /// <param name="cancellationToken">Cancels building the agent.</param>
    /// <returns>The clients, which the caller disposes to release them.</returns>
    /// <exception cref="KeyNotFoundException">The runtime does not know the agent.</exception>
    public async ValueTask<AgentClientSet> AcquireClientsAsync(
        string agentId,
        AgentRunConfig? run = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ThrowIfDisposed();
        var agent = await Catalog.GetOrBuildAsync(agentId, cancellationToken).ConfigureAwait(false);
        return agent.AcquireClients(run);
    }

    /// <summary>
    /// Describes the chat model <paramref name="agentId"/> runs with under <paramref name="run"/>: limits,
    /// capabilities, pricing and lifecycle, each with its source (<see cref="AgentClientSet.GetModelAsync"/>).
    /// </summary>
    /// <param name="agentId">The agent, or null for the runtime's default agent.</param>
    /// <param name="run">The run configuration that may override the agent's chat client or model; null for none.</param>
    /// <param name="cancellationToken">Cancels building the agent and the lookup.</param>
    /// <returns>The descriptor, or null when the agent has no chat client or no model is known.</returns>
    /// <remarks>
    /// The agent is built once and cached by the runtime; this call resolves its chat client through the agent's
    /// client cache in a short-lived client set that is released before returning. A catalog source that fails is
    /// recorded in the descriptor's diagnostics rather than thrown; a client that cannot be built (for example a
    /// missing credential) throws.
    /// </remarks>
    /// <exception cref="NoDefaultAgentException">No id was given and the runtime has no default agent.</exception>
    /// <exception cref="KeyNotFoundException">The runtime does not know the agent.</exception>
    public async ValueTask<HPD.Agent.Providers.ModelDescriptor?> GetChatModelAsync(
        string? agentId = null,
        AgentRunConfig? run = null,
        CancellationToken cancellationToken = default)
    {
        var agent = await GetAgentAsync(agentId, cancellationToken).ConfigureAwait(false);
        var clients = agent.AcquireClients(run);
        try
        {
            return await clients.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, null, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await clients.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Describes the chat model <paramref name="agentId"/> runs with under <paramref name="run"/> and measures with
    /// the chat client's exact <see cref="IChatRequestTokenCounter"/> inside the same short-lived client lease, so a
    /// context-usage number can agree with the one compaction uses for the same request.
    /// </summary>
    /// <param name="agentId">The agent, or null for the runtime's default agent.</param>
    /// <param name="run">The run configuration that may override the agent's chat client or model; null for none.</param>
    /// <param name="measure">Called with the descriptor (null when none is known) and the client's counter (null when
    /// the client exposes none); its result is returned. The counter is valid only during the call.</param>
    /// <param name="cancellationToken">Cancels building the agent, the lookup and the measurement.</param>
    /// <remarks>
    /// Resolving the chat client has the same effect as <see cref="GetChatModelAsync"/>, which resolves it too; a
    /// client that cannot be built throws as there, and no run, lease on the thread, or event is created.
    /// </remarks>
    public async ValueTask<T> MeasureWithChatModelAsync<T>(
        string? agentId,
        AgentRunConfig? run,
        Func<HPD.Agent.Providers.ModelDescriptor?, IChatRequestTokenCounter?, ValueTask<T>> measure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(measure);
        var agent = await GetAgentAsync(agentId, cancellationToken).ConfigureAwait(false);
        var clients = agent.AcquireClients(run);
        try
        {
            var model = await clients.GetModelAsync(HPD.Agent.Providers.ProviderClientFamily.Chat, null, cancellationToken)
                .ConfigureAwait(false);
            IChatRequestTokenCounter? counter = null;
            if (model is not null)
            {
                try
                {
                    counter = (await clients.GetChatAsync(cancellationToken).ConfigureAwait(false)).GetRequestTokenCounter();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    counter = null;
                }
            }
            return await measure(model, counter).ConfigureAwait(false);
        }
        finally
        {
            await clients.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns the built agent for <paramref name="agentId"/>, building it on first use; null resolves the default agent.
    /// </summary>
    /// <exception cref="NoDefaultAgentException">No id was given and the runtime has no default agent.</exception>
    internal Task<Agent> GetAgentAsync(string? agentId = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var id = agentId is { Length: > 0 }
            ? agentId
            : DefaultAgentId ?? throw new NoDefaultAgentException();
        return Catalog.GetOrBuildAsync(id, cancellationToken);
    }

    // ── Capabilities ─────────────────────────────────────────────────────────

    /// <summary>Inspects the capabilities of <paramref name="agentId"/>, any agent this runtime can run.</summary>
    /// <param name="agentId">A code or stored agent this runtime knows.</param>
    /// <param name="cancellationToken">Cancels building the agent and projecting its capabilities.</param>
    /// <exception cref="KeyNotFoundException">The runtime does not know the agent.</exception>
    /// <exception cref="AgentBuildFailedException">The agent's definition could not be built.</exception>
    public async ValueTask<AgentCapabilityInspectionSnapshot> InspectCapabilitiesAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var agent = await GetAgentForInspectionAsync(agentId, cancellationToken).ConfigureAwait(false);
        return await agent.InspectCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rereads every dynamic capability source of <paramref name="agentId"/> and atomically publishes a complete
    /// validated catalog for that agent.
    /// </summary>
    /// <param name="agentId">A code or stored agent this runtime knows.</param>
    /// <param name="cancellationToken">Cancels building the agent and the refresh.</param>
    /// <exception cref="KeyNotFoundException">The runtime does not know the agent.</exception>
    /// <exception cref="AgentBuildFailedException">The agent's definition could not be built.</exception>
    public async ValueTask<AgentCapabilityRefreshResult> RefreshCapabilitiesAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var agent = await GetAgentForInspectionAsync(agentId, cancellationToken).ConfigureAwait(false);
        return await agent.RefreshCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<Agent> GetAgentForInspectionAsync(string agentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ThrowIfDisposed();
        try
        {
            return await Catalog.GetOrBuildAsync(agentId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or KeyNotFoundException or ObjectDisposedException))
        {
            throw new AgentBuildFailedException(agentId, exception);
        }
    }

    // ── Operations ───────────────────────────────────────────────────────────

    /// <summary>Returns immutable snapshots of every operation the runtime's agents currently know.</summary>
    public IReadOnlyList<AgentOperationSnapshot> ListOperations() =>
        Catalog.LiveAgents.SelectMany(static agent => agent.ListOperations()).ToArray();

    /// <summary>Supplies protocol-neutral input to an operation currently awaiting provider input.</summary>
    /// <exception cref="KeyNotFoundException">No agent of the runtime knows the operation.</exception>
    public ValueTask SupplyOperationInputAsync(
        string operationId,
        AgentOperationInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(input);
        var owner = Catalog.LiveAgents.FirstOrDefault(agent => agent.HasOperation(operationId))
            ?? throw new KeyNotFoundException($"Operation '{operationId}' was not found.");
        return owner.SupplyOperationInputAsync(operationId, input, cancellationToken);
    }

    /// <summary>Requests provider cancellation for one operation, on the agent that knows it.</summary>
    /// <exception cref="KeyNotFoundException">No agent of the runtime knows the operation.</exception>
    internal ValueTask CancelOperationAsync(string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var owner = Catalog.LiveAgents.FirstOrDefault(agent => agent.HasOperation(operationId))
            ?? throw new KeyNotFoundException($"Operation '{operationId}' was not found.");
        return owner.CancelOperationAsync(operationId, cancellationToken);
    }

    // ── Agents ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds one agent from its definition and the runtime's shared parts. The catalog calls this the first time
    /// an agent id is used and caches the result.
    /// </summary>
    private async Task<Agent> BuildAgentAsync(
        AgentConfig config,
        string agentId,
        string? sourceDirectory,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var agent = await new AgentInstanceBuilder(config, this, agentId, sourceDirectory)
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
        AgentEventRoutes.AttachCoordinator(agent.EventCoordinator, _eventCoordinator);
        return agent;
    }

    /// <summary>
    /// Conditionally commits execution lifecycle events to the runtime's session store and publishes the committed
    /// values to the runtime's live subscribers.
    /// </summary>
    internal ValueTask<ThreadEventAppendResult> CommitAndPublishExecutionEventsAsync(
        ThreadKey thread,
        IReadOnlyList<AgentEvent> events,
        ThreadAppendCondition condition,
        CancellationToken cancellationToken) =>
        new AgentEventPublisher(SessionStore, _eventCoordinator, _eventContentArchiver)
            .CommitAndPublishAsync(thread, events, condition, cancellationToken);

    // ── Disposal ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Closes every open channel, drains and disposes every agent the runtime built, then releases what the runtime
    /// owns: the shared middleware, the transferred clients, the literal credentials, the event infrastructure, and
    /// the stores it created.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            await _disposeCompletion.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
    }

    private async ValueTask DisposeCoreAsync()
    {
        var failures = new List<Exception>();
        async ValueTask AttemptAsync(Func<ValueTask> cleanup)
        {
            try { await cleanup().ConfigureAwait(false); }
            catch (Exception ex) { failures.Add(ex); }
        }

        // Channels close first, so no channel sends while the runtime stops. Their turns run for the agents' graceful
        // drain time (the longest one of the agents built), then those still running are cancelled.
        var channelDrain = Catalog.LiveAgents
            .Select(static agent => agent.Config?.Shutdown.GracefulDrainTimeout)
            .OfType<TimeSpan>()
            .DefaultIfEmpty(new AgentShutdownOptions().GracefulDrainTimeout)
            .Max();
        await AttemptAsync(() => ChannelRegistry.CloseAllAsync("the runtime is shutting down", channelDrain)).ConfigureAwait(false);

        // No waiting input starts from here on. Features stop first, while their agents still exist, and their
        // pending requests are withdrawn.
        _stopping.Cancel();
        _requestCancellation.Cancel();
        IReadOnlyList<IAgentRuntimeFeature> stopping;
        lock (_featureGate)
        {
            _featuresStopping = true;
            stopping = _features;
        }

        foreach (var feature in stopping.Reverse())
            await AttemptAsync(feature.DisposeAsync).ConfigureAwait(false);
        Volatile.Write(ref _featuresStopped, true);

        // Agents stop after the work that used them; then the shared middleware stops, once, and is disposed.
        await AttemptAsync(() => Catalog.DisposeAsync()).ConfigureAwait(false);
        await StopSharedMiddlewareAsync(failures).ConfigureAwait(false);
        foreach (var middleware in SharedMiddlewares.OfType<IAgentOwnedMiddleware>().Reverse())
            await AttemptAsync(middleware.DisposeAsync).ConfigureAwait(false);
        // Nothing can use the environments any more.
        foreach (var environment in Environments.Close())
            await AttemptAsync(environment.CloseAsync).ConfigureAwait(false);
        _runtimeCancellation.Dispose();
        _stopping.Dispose();

        RuntimeStructHandlerSubscription[] structSubscriptions;
        lock (_structHandlerLock)
        {
            structSubscriptions = _structHandlerSubscriptions.ToArray();
            _structHandlerSubscriptions.Clear();
        }
        foreach (var subscription in structSubscriptions)
            try { subscription.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        foreach (var subscription in _eventSubscriptions)
            try { subscription.Dispose(); } catch (Exception ex) { failures.Add(ex); }

        await AttemptAsync(ClientOverrides.DisposeAsync).ConfigureAwait(false);
        // A code definition's transferred chat client belongs to the runtime even when no agent ever installed it.
        foreach (var (_, config, _) in Catalog.CodeDefinitions)
        {
            if (config.Clients.Chat?.Override is ClientOverride<IChatClient>.Transferred transfer && transfer.TryConsume())
                await AttemptAsync(transfer.Owner.DisposeAsync).ConfigureAwait(false);
        }
        await AttemptAsync(SecretRegistry.DisposeAsync).ConfigureAwait(false);
        try { _eventCoordinator.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        try { _structEvents.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        if (_ownsContentStore)
            await AttemptAsync(() => DisposeOwnedAsync(ContentStore)).ConfigureAwait(false);
        if (_ownsSessionStore)
            await AttemptAsync(() => DisposeOwnedAsync(SessionStore)).ConfigureAwait(false);
        foreach (var owned in _ownedResources)
        {
            try { owned.Dispose(); } catch (Exception ex) { failures.Add(ex); }
        }

        if (failures.Count > 0)
            throw new AggregateException("Agent runtime shutdown encountered one or more cleanup failures.", failures);
    }

    private static async ValueTask DisposeOwnedAsync(object? owned)
    {
        if (owned is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else
            (owned as IDisposable)?.Dispose();
    }

    // Features stop while the runtime is already refusing new work. What they need to finish their own work (publishing
    // an ending, deleting a temporary thread) stays available until they have stopped.
    private bool _featuresStopped;

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _featuresStopped), this);

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
}
