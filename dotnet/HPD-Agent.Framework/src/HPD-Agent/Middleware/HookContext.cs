using System.ComponentModel;
using HPD.Agent.Serialization;
using HPD.Events;

namespace HPD.Agent.Middleware;

/// <summary>
/// Abstract base class for all typed hook contexts.
/// Provides shared functionality: state access, event emission, identity properties.
/// </summary>
/// <remarks>
/// <para><b>Design Philosophy:</b></para>
/// <para>
/// Hook contexts are lightweight wrappers around <see cref="AgentContext"/> that expose
/// only the properties relevant to each specific hook. This provides compile-time safety
/// by preventing access to properties that aren't available in a given hook.
/// </para>
/// <para><b>Key Benefits:</b></para>
/// <list type="bullet">
/// <item>  Compile-time safety - only valid properties exposed</item>
/// <item>  Better IDE autocomplete - no NULL-able properties to check</item>
/// <item>  Clear documentation - hook signature shows exactly what's available</item>
/// <item>  Easier testing - mock only the properties that matter for each hook</item>
/// </list>
/// </remarks>
public abstract class HookContext : IConfigContext
{
    /// <summary>Gets the configuration captured for this hook's run; components read it through <see cref="IConfig{T}"/>.</summary>
    public ConfigBinding? ComponentConfig => CapturedRunConfig?.HarnessConfiguration?.ForOwner(null);

    /// <summary>The run configuration this hook belongs to, when the hook is run-scoped.</summary>
    private protected virtual AgentRunConfig? CapturedRunConfig => null;

    /// <summary>
    /// The underlying agent context (shared across all hooks).
    /// </summary>
    internal AgentContext Base { get; }

    //
    // ALWAYS AVAILABLE (forwarded for convenience)
    //

    /// <summary>
    /// Name of the agent executing this operation.
    /// </summary>
    public string AgentName => Base.AgentName;

    /// <summary>Stable agent routing identity, when one was supplied by the host.</summary>
    public string? AgentId => Base.AgentId;

    /// <summary>
    /// OTel-compatible trace ID shared by all events emitted during this turn.
    /// Useful for correlating observer events with middleware hook execution.
    /// </summary>
    public string? TraceId => Base.TraceId;

    /// <summary>The accepted thread execution that owns this hook invocation.</summary>
    public string? ThreadExecutionId => Base.ThreadExecutionId;

    /// <summary>
    /// The channel the run answers: its key, scope, sender and capabilities. Null when no channel started the run.
    /// A child agent run during a channel turn sees its parent's channel.
    /// </summary>
    public Channels.IChannelContext? Channel => Base.Channel;

    /// <summary>
    /// Agent configuration for middleware that needs agent-level client-family defaults.
    /// </summary>
    public AgentConfig? AgentConfig => Base.AgentConfig;

    internal AgentRuntimeOptions? RuntimeOptions => Base.RuntimeOptions;

    /// <summary>Read-only access to the configured session store.</summary>
    public ISessionStore? SessionStore => Base.SessionStore;

    /// <summary>Read-only access to the configured agent-definition store.</summary>
    public IAgentStore? AgentStore => Base.AgentStore;

    /// <summary>Application event authority selected for this runtime.</summary>
    public AgentEventComposition? EventComposition => Base.EventComposition;

    /// <summary>
    /// Provider-created client-family instances resolved for this agent build.
    /// </summary>
    public AgentClientSet? ClientSet => Base.ClientSet;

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

    /// <summary>Gets the input-scoped run configuration for direct subagent invocations.</summary>
    public IReadOnlyList<SubAgentRunConfig>? SubAgentRunConfigs => Base.SubAgentRunConfigs;

    /// <summary>
    /// Explicit content store configured for this agent.
    /// </summary>
    public IContentStore? ContentStore => Base.ContentStore;

    /// <summary>
    /// The session metadata container.
    /// Does NOT contain messages - messages are in <see cref="Thread"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>Example - Content Upload:</b></para>
    /// <code>
    /// public async Task BeforeIterationAsync(BeforeIterationContext context, ...)
    /// {
    ///     var contentStore = context.ContentStore;
    ///     if (contentStore != null)
    ///     {
    ///         var info = await contentStore.WriteBytesAsync(
    ///             ContentStoreScopes.ForThread(context.SessionId!, context.ThreadId!), bytes,
    ///             new ContentMetadata { ContentType = "image/jpeg" });
    ///     }
    /// }
    /// </code>
    /// </remarks>
    public Session? Session => Base.Session;

    /// <summary>
    /// The current thread being executed.
    /// Contains conversation messages and thread-scoped middleware state.
    /// </summary>
    /// <remarks>
    /// <para><b>Example - Access Messages:</b></para>
    /// <code>
    /// public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, ...)
    /// {
    ///     var messages = context.Thread?.Messages;
    ///     var threadId = context.ThreadId;
    /// }
    /// </code>
    /// </remarks>
    public Thread? Thread => Base.Thread;

    /// <summary>
    /// Convenience property for getting the session ID.
    /// </summary>
    public string? SessionId => Session?.Id;

    /// <summary>
    /// Convenience property for getting the thread ID.
    /// </summary>
    public string? ThreadId => Thread?.Id;

    /// <summary>The durable message-turn identity owning provider work from this hook.</summary>
    public string MessageTurnId => Base.State.MessageTurnId;

    /// <summary>
    /// Service provider for dependency injection (may be null if not configured).
    /// Use to access services like HttpClient, ILogger, IDistributedCache, etc.
    /// </summary>
    /// <remarks>
    /// <para><b>Example - HttpClient for Audio Provider:</b></para>
    /// <code>
    /// var httpClient = context.Services?.GetService(typeof(HttpClient)) as HttpClient;
    /// var ttsClient = new OpenAITextToSpeechClient(config, httpClient);
    /// </code>
    /// <para><b>Example - Logging:</b></para>
    /// <code>
    /// var logger = context.Services?.GetService(typeof(ILogger&lt;MyMiddleware&gt;)) as ILogger;
    /// logger?.LogInformation("Processing audio...");
    /// </code>
    /// </remarks>
    public IServiceProvider? Services => Base.Services;

    /// <summary>
    /// Runtime-scoped capabilities published by middleware.
    /// </summary>
    public IRuntimeCapabilityRegistry RuntimeCapabilities => Base.RuntimeCapabilities;

    /// <summary>What the agent was given of its environment; null when it has none.</summary>
    public HPD.Environment.Contracts.IAgentEnvironmentAccess? Environment => GivenEnvironment.Of(RuntimeCapabilities)?.Access;

    /// <summary>The name of the environment in the runtime; null when the agent has none.</summary>
    public string? EnvironmentName => GivenEnvironment.Of(RuntimeCapabilities)?.Name;

    /// <summary>The environment's open session, another one each time the environment is opened; null when the agent has none.</summary>
    public string? EnvironmentId => GivenEnvironment.Of(RuntimeCapabilities)?.Id;

    /// <summary>
    /// Current agent loop state. Reflects any updates from earlier middlewares.
    /// Internal access only - use <see cref="Analyze{T}"/> or read inside <see cref="UpdateState"/> for safe state access.
    /// </summary>
    /// <remarks>
    /// <para><b>Why is this internal?</b></para>
    /// <para>
    /// Direct state access was made internal in V2 to prevent the "stale state capture" footgun.
    /// Runtime detection of stale captures is fundamentally impossible in C# (see ThreadSafetyTests.cs),
    /// so we enforce safe patterns at compile-time instead.
    /// </para>
    ///
    /// <para><b>The Footgun (prevented by making this internal):</b></para>
    /// <code>
    /// //   NO LONGER COMPILES (State is internal)
    /// var errorState = context.State.MiddlewareState.ErrorTracking;
    /// await Work();  // State might change during this!
    /// context.UpdateState(s => s with {
    ///     MiddlewareState = s.MiddlewareState.WithErrorTracking(errorState)  // STALE!
    /// });
    /// </code>
    ///
    /// <para><b>Safe alternatives:</b></para>
    /// <code>
    /// //   Use Analyze() for conditionals
    /// var shouldStop = context.Analyze(s => s.ErrorCount >= 3);
    /// if (shouldStop) {
    ///     context.UpdateState(s => s with { IsTerminated = true });
    /// }
    ///
    /// //   Or read inside UpdateState for mutations
    /// context.UpdateState(s => {
    ///     var current = s.MiddlewareState.ErrorTracking ?? new();
    ///     return s with { /* ... */ };
    /// });
    /// </code>
    /// </remarks>
    internal AgentLoopState State => Base.State;

    /// <summary>
    /// Safely read state for conditional logic without risk of stale capture.
    /// </summary>
    /// <typeparam name="T">Return type of the analyzer function</typeparam>
    /// <param name="analyzer">Function that reads state and returns a value</param>
    /// <returns>The result of the analyzer function</returns>
    /// <remarks>
    /// <para><b>Use for conditionals:</b></para>
    /// <code>
    /// var shouldStop = context.Analyze(s =>
    ///     s.MiddlewareState.ErrorTracking?.ConsecutiveFailures >= 3
    /// );
    /// if (shouldStop) {
    ///     context.UpdateState(s => s with { IsTerminated = true });
    /// }
    /// </code>
    ///
    /// <para><b>Extract multiple values:</b></para>
    /// <code>
    /// var (errors, iteration) = context.Analyze(s => (
    ///     s.MiddlewareState.ErrorTracking?.ConsecutiveFailures ?? 0,
    ///     s.Iteration
    /// ));
    /// </code>
    ///
    /// <para><b>Why use Analyze()?</b></para>
    /// <para>
    /// The lambda pattern makes state reads explicit and prevents accidental stale
    /// captures. Even if you add 'await' later, the lambda executes at call time
    /// and gets fresh state.
    /// </para>
    ///
    /// <para><b>Performance:</b></para>
    /// <para>Zero overhead - the lambda is inlined by the JIT compiler.</para>
    ///
    /// <para><b>Best Practices:</b></para>
    /// <code>
    /// //   DO: Use Analyze() for extracting values before async operations
    /// var count = context.Analyze(s => s.ErrorCount);
    /// await LogAsync();
    /// if (count >= 3) { /* ... */ }
    ///
    /// //   DON'T: Extract values for later mutation (will be stale)
    /// var count = context.Analyze(s => s.ErrorCount);
    /// await Work();
    /// context.UpdateState(s => s with { ErrorCount = count + 1 });  // Uses old count!
    ///
    /// //   DO: Read inside UpdateState for mutations
    /// await Work();
    /// context.UpdateState(s => s with { ErrorCount = s.ErrorCount + 1 });  // Fresh read!
    /// </code>
    ///
    /// <para><b>TIP:</b> For simple middleware state reads, consider using
    /// <see cref="MiddlewareStateExtensions.GetMiddlewareState{TState}(HookContext)"/> instead.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if analyzer is null</exception>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public T Analyze<T>(Func<AgentLoopState, T> analyzer)
    {
        if (analyzer == null) throw new ArgumentNullException(nameof(analyzer));
        return analyzer(Base.State);
    }

    /// <summary>
    /// Updates agent state immutably.
    ///   CRITICAL: Updates are applied IMMEDIATELY - subsequent hooks see the updated state.
    /// </summary>
    /// <param name="transform">Function that transforms the current state to new state</param>
    /// <remarks>
    /// <para><b>TIP:</b> For simple middleware state updates, consider using
    /// <see cref="MiddlewareStateExtensions.UpdateMiddlewareState{TState}(HookContext, Func{TState, TState})"/> instead.</para>
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public void UpdateState(Func<AgentLoopState, AgentLoopState> transform)
        => Base.UpdateState(transform);

    public ValueTask<AgentEvent> PublishAsync(
        AgentEvent evt,
        CancellationToken cancellationToken = default)
        => Base.PublishAsync(evt, cancellationToken);

    /// <summary>
    /// Starts a request session and waits for its matching response.
    /// </summary>
    public Task<TResponse> RequestAsync<TRequest, TResponse>(
        TRequest request,
        TimeSpan? timeout = null)
        where TRequest : AgentEvent, IAgentRequestEvent<TResponse>
        where TResponse : AgentEvent, IAgentResponseEvent
        => Base.RequestAsync<TRequest, TResponse>(request, timeout);

    /// <summary>
    /// Tells the model something that happened outside the conversation, through the same notification path background
    /// operations use: it reaches the model as a labelled message, hidden and model-context-only.
    /// </summary>
    /// <param name="source">Where the notification comes from, such as <c>AgentNotificationSource.ForHarness("computer", "desktop")</c>.</param>
    /// <param name="result">What the model is given, whole.</param>
    /// <param name="delivery">The delivery rules; <see cref="AgentNotificationWhenIdle.StartTurn"/> with no limits when null.</param>
    /// <param name="summary">A short summary for UIs and events (cut at 4096 characters); never the model's copy.</param>
    /// <remarks>
    /// It is addressed to this context's session, thread and execution. Called while a turn of the thread runs and accepts
    /// input, it joins that turn and is read at its next iteration. Otherwise <see cref="AgentNotificationDelivery.WhenIdle"/>
    /// decides. Returns once the notification is delivered into a turn, queued, kept, or suppressed.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No agent runtime is running, or the context has no session and thread.</exception>
    public ValueTask NotifyAsync(
        AgentNotificationSource source,
        ToolResultPayload result,
        AgentNotificationDelivery? delivery = null,
        string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(result);
        if (!RuntimeCapabilities.TryGet<AgentNotificationDispatcher>(out var dispatcher))
            throw new InvalidOperationException("Notifications need a running agent runtime.");
        if (string.IsNullOrWhiteSpace(SessionId) || string.IsNullOrWhiteSpace(ThreadId))
            throw new InvalidOperationException("Notifications are addressed to a thread; this hook runs outside one.");

        return dispatcher.NotifyAsync(
            new AgentNotification
            {
                NotificationId = Guid.NewGuid().ToString("N"),
                Source = source,
                Summary = OperationSummary.Bound(summary),
                Result = result,
                Delivery = delivery ?? new AgentNotificationDelivery()
            },
            new AgentNotificationAddress(AgentId, SessionId, ThreadId, ThreadExecutionId),
            RunLimits.Of(CapturedRunConfig));
    }

    /// <summary>
    /// Adds <paramref name="text"/> as an assistant message to the running execution, without a model call. It is
    /// committed with the execution, before any model reply that follows. Returns when staged.
    /// </summary>
    /// <exception cref="InvalidOperationException">The hook runs outside an execution.</exception>
    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (Base.SaidOutput ?? ExecutionSaidOutput.CreateClosed()).Stage(text);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Submits runtime control input, such as an interruption request, to the active agent runtime.
    /// </summary>
    public ValueTask RunAsync(AgentInputEvent input, CancellationToken cancellationToken = default)
        => Base.RunAsync(input, cancellationToken);

    /// <summary>
    /// Stream registry for managing interruptible operations.
    /// May be null if event coordination is not configured with stream support.
    /// </summary>
    /// <remarks>
    /// Used by audio middleware for stream interruption and priority streaming.
    /// Forwarded from the base AgentContext for convenience.
    /// </remarks>
    public IEventFlowRegistry? EventFlows => Base.EventFlows;

    /// <summary>
    /// Gets the event coordinator for hierarchical event bubbling in nested workflows.
    /// Used by source-generated Workflow and SubAgent wrappers to propagate events to parent.
    /// </summary>
    /// <remarks>
    /// <para><b>For source-generated code only.</b></para>
    /// <para>
    /// External code should use <see cref="Emit"/> and <see cref="RequestAsync{TRequest,TResponse}"/> instead.
    /// This property is public (not internal) because source-generated code runs in consumer assemblies.
    /// </para>
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public HPD.Events.IEventCoordinator? GetParentEventCoordinator()
    {
        // The request-session coordinator implements HPD.Events.IEventCoordinator.
        return Base.EventCoordinator as HPD.Events.IEventCoordinator;
    }

    /// <summary>
    /// Gets the parent agent's chat client for SubAgent inheritance.
    /// Used by source-generated SubAgent wrappers when no provider is specified.
    /// </summary>
    /// <remarks>
    /// <para><b>For source-generated code only.</b></para>
    /// <para>
    /// This property is public (not internal) because source-generated code runs in consumer assemblies.
    /// </para>
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Microsoft.Extensions.AI.IChatClient? GetParentChatClient()
    {
        return Base.EffectiveChatClient?.Client;
    }

    /// <summary>
    /// Gets the parent agent's definition store for stored-agent subagent resolution.
    /// Used by source-generated SubAgent wrappers.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IAgentStore? GetParentAgentStore()
    {
        return Base.ParentAgentStore;
    }

    /// <summary>
    /// Gets the parent agent's metadata for hierarchical event attribution.
    /// Used by source-generated SubAgent and Workflow wrappers.
    /// </summary>
    /// <remarks>
    /// <para><b>For source-generated code only.</b></para>
    /// <para>
    /// Returns the metadata from RootAgent, which contains:
    /// - AgentName, AgentId, ParentAgentId
    /// - AgentChain (full hierarchy path)
    /// - Depth (nesting level)
    /// </para>
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public AgentMetadata? GetParentAgentMetadata()
    {
        return Base.ParentAgentMetadata ?? Agent.RootAgent?.AgentMetadata;
    }

    //
    // CONSTRUCTOR
    //

    /// <summary>
    /// Initializes a new hook context wrapping the base agent context.
    /// </summary>
    /// <param name="baseContext">The underlying agent context</param>
    protected HookContext(AgentContext baseContext)
    {
        Base = baseContext ?? throw new ArgumentNullException(nameof(baseContext));
    }
}
