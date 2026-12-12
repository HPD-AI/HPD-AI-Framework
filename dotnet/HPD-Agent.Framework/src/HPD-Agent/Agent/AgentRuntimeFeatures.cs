using Microsoft.Extensions.Logging;

namespace HPD.Agent;

/// <summary>
/// State a package adds to one runtime. Register it with <see cref="AgentRuntimeBuilder.GetOrAddFeature{TFeature}"/>
/// and reach it with <see cref="AgentRuntime.GetFeature{TFeature}"/>.
/// </summary>
/// <remarks>
/// The runtime disposes its features before the agents it built, in the reverse of the order they were added.
/// </remarks>
public interface IAgentRuntimeFeature : IAsyncDisposable
{
    /// <summary>
    /// Runs once inside <see cref="AgentRuntimeBuilder.BuildAsync"/>, after the code agents are registered and before
    /// shared middleware starts. A failure fails the build. The context stays usable for the runtime's lifetime.
    /// </summary>
    ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Runs once the runtime has started and can run agents, which is when a feature may begin work of its own. For a
    /// feature added to a running runtime it runs right after <see cref="OnBuildingAsync"/>.
    /// </summary>
    ValueTask OnStartedAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

/// <summary>
/// The runtime feature of the HPD-ToolGraph package, which the package adds through
/// <see cref="AgentRuntimeBuilder.GetOrAddFeature{TFeature}"/>. A runtime built with one can run agents whose definition
/// sets <see cref="AgentConfig.ToolGraph"/>.
/// </summary>
/// <remarks>
/// Add it on the builder: the runtime's composition is captured when it is built, so a feature added to a running
/// runtime does not change it.
/// </remarks>
public interface IToolGraphFeature : IAgentRuntimeFeature
{
}

/// <summary>What a runtime gives one of its features.</summary>
public sealed class AgentRuntimeFeatureContext
{
    private readonly AgentRuntime _runtime;
    private readonly string _owner;

    internal AgentRuntimeFeatureContext(AgentRuntime runtime, IAgentRuntimeFeature feature)
    {
        _runtime = runtime;
        _owner = "feature:" + feature.GetType().FullName;
    }

    public AgentRuntime Runtime => _runtime;

    public AgentRuntimeComposition Composition => _runtime.Composition;

    public IServiceProvider Services => _runtime.Services;

    public ILoggerFactory? LoggerFactory => _runtime.LoggerFactory;

    public ISessionStore SessionStore => _runtime.SessionStore;

    /// <summary>
    /// The runtime's content store, where runs keep attachments and artifacts: a feature stores what it produces outside
    /// runs there, such as a call recording, in the conversation's session scope.
    /// </summary>
    public IContentStore ContentStore => _runtime.ContentStore;

    /// <summary>
    /// Adds or replaces an agent definition this feature owns. It runs like any agent, is left out of
    /// <see cref="AgentRuntime.Agents"/>, and only this feature changes it. An id that a code agent, a stored agent,
    /// or another feature already uses is refused.
    /// </summary>
    public Task SetAgentAsync(
        string agentId,
        AgentConfig config,
        string? sourceDirectory = null,
        CancellationToken cancellationToken = default) =>
        _runtime.Catalog.SetFeatureDefinitionAsync(agentId, config, _owner, sourceDirectory, cancellationToken);

    /// <summary>
    /// Gets the provider clients of <paramref name="agentId"/> for work outside a run; see
    /// <see cref="AgentRuntime.AcquireClientsAsync"/>. The caller disposes the set to release them.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The runtime does not know the agent.</exception>
    public ValueTask<AgentClientSet> AcquireClientsAsync(
        string agentId,
        AgentRunConfig? run = null,
        CancellationToken cancellationToken = default) =>
        _runtime.AcquireClientsAsync(agentId, run, cancellationToken);

    /// <summary>
    /// Reads an agent definition written as JSON, binding its provider settings as the runtime's own files are.
    /// </summary>
    public AgentConfig ParseAgentConfig(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var config = _runtime.ProviderComposition is { } providers
            ? Serialization.HpdAgentConfigSerializer.Deserialize(json, providers)
            : Serialization.HpdAgentConfigSerializer.Deserialize(json);
        return config ?? throw new System.Text.Json.JsonException("An agent definition cannot be null.");
    }

    /// <summary>The providers the runtime binds provider settings with, when it has a composition.</summary>
    public Providers.ProviderComposition? Providers => _runtime.ProviderComposition;

    /// <summary>Reads a run configuration written as JSON, binding its provider settings as agents' are.</summary>
    public AgentRunConfig ParseRunConfig(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var config = _runtime.ProviderComposition is { } providers
            ? Serialization.HpdAgentConfigSerializer.DeserializeRunConfig(json, providers)
            : Serialization.HpdAgentConfigSerializer.DeserializeRunConfig(json);
        return config ?? throw new System.Text.Json.JsonException("A run configuration cannot be null.");
    }

    /// <summary>Reads an agent definition file, with the directory its relative paths start from.</summary>
    public Serialization.LoadedAgentConfig ReadAgentFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var loaded = _runtime.ProviderComposition is { } providers
            ? Serialization.HpdAgentConfigSerializer.ReadFileWithSource(path, providers)
            : Serialization.HpdAgentConfigSerializer.ReadFileWithSource(path);
        return loaded ?? throw new System.Text.Json.JsonException("An agent definition cannot be null.");
    }

    /// <summary>
    /// Removes a definition this feature added. Runs already using the agent finish with it. Returns false when the
    /// feature has no definition with that id.
    /// </summary>
    public ValueTask<bool> RemoveAgentAsync(string agentId) =>
        _runtime.Catalog.RemoveFeatureDefinitionAsync(agentId, _owner);

    /// <summary>
    /// Adds an input type this runtime's agents run with <paramref name="handler"/>. A work input runs as an
    /// execution on its thread, waiting or joining as any work does; an active control acts on the thread's running
    /// execution and starts none. Agents already built handle it too. A type the runtime already handles is refused.
    /// To submit it over the hosted API, the type also needs a public entry in the input composition.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="routingClass"/> is not work or active control.</exception>
    /// <exception cref="InvalidOperationException">The runtime already handles <typeparamref name="TInput"/>.</exception>
    public void AddInput<TInput>(AgentInputRoutingClass routingClass, IAgentInputHandler<TInput> handler)
        where TInput : AgentInputEvent =>
        _runtime.Inputs.Add(routingClass, handler);

    /// <summary>
    /// Adds a handler that runs a binding kind this feature's package defines, such as a workflow, when a channel
    /// sends an input to it. Channels ask handlers in the order they were added and use the first that can handle
    /// the binding.
    /// </summary>
    public void AddChannelBinding(Channels.IChannelBindingHandler handler) =>
        _runtime.ChannelRegistry.AddBindingHandler(handler);

    /// <summary>
    /// Adds a prompter that tells channels what to show for a package's request types and how to answer them. A
    /// prompter added later is asked first, so a package can describe a core request type its own way.
    /// </summary>
    public void AddRequestPrompt(Channels.IChannelRequestPrompter prompter) =>
        _runtime.ChannelRegistry.AddRequestPrompter(prompter);

    /// <summary>
    /// The runtime's shared middleware, added with <see cref="AgentRuntimeBuilder.WithMiddleware"/>, in the order added.
    /// A package finds here the middleware that implement its own hook interfaces, such as call hooks, and runs those
    /// hooks itself.
    /// </summary>
    public IReadOnlyList<Middleware.IAgentMiddleware> SharedMiddleware => _runtime.SharedMiddlewares;

    /// <summary>
    /// Gives a failure in one of the package's own hooks to the shared middleware's <c>OnErrorAsync</c>, with
    /// <paramref name="source"/>, as the runtime does for its own hooks. A failure of the report is logged; this never
    /// throws.
    /// </summary>
    /// <param name="failure">What failed.</param>
    /// <param name="source">Where it failed, such as <see cref="Middleware.ErrorSource.Channel"/> for a channel's hooks.</param>
    /// <param name="hook">The hook's name, such as <c>OnCallStartedAsync</c>, for the log.</param>
    public Task ReportErrorAsync(Exception failure, Middleware.ErrorSource source, string hook)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentException.ThrowIfNullOrWhiteSpace(hook);
        return _runtime.ReportSharedErrorAsync(failure, source, hook);
    }

    /// <summary>
    /// Waits until the shared middleware's <c>OnChannelOpenedAsync</c> for <paramref name="channel"/> has returned, or
    /// until the runtime's time limit for it (<see cref="AgentRuntimeBuilder.WithChannelOpenedTimeout"/>) passed: the
    /// moment the channel's input is released. Completes at once for a channel whose open did not store its key, and
    /// when the channel closes.
    /// </summary>
    /// <param name="channel">A channel of this runtime.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public Task WaitForChannelOpenedAsync(Channels.AgentChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return channel.WaitForOpenedAsync(cancellationToken);
    }

    /// <summary>
    /// The model transport a run of <paramref name="agent"/> uses, as agents resolve it: <paramref name="run"/>'s
    /// (<see cref="AgentClientsConfig.Transport"/>), then the agent's, then the runtime default
    /// (<see cref="AgentRuntimeBuilder.WithDefaultTransport"/>), then <see cref="AgentModelTransportMode.Chat"/>. A
    /// configured realtime client never selects realtime by itself.
    /// </summary>
    /// <param name="agent">The agent's configuration; null when none is known, so only the run and the default apply.</param>
    /// <param name="run">The run's configuration, when there is one.</param>
    public AgentModelTransportMode ResolveTransport(AgentConfig? agent, AgentRunConfig? run = null) =>
        run?.Clients.Transport
            ?? agent?.Clients.Transport
            ?? _runtime.DefaultTransport
            ?? AgentModelTransportMode.Chat;

    /// <summary>Publishes an event on a thread, committing it first when its type is durable.</summary>
    public ValueTask<AgentEvent> PublishAsync(
        ThreadKey thread,
        AgentEvent evt,
        CancellationToken cancellationToken = default) =>
        _runtime.PublishOnThreadAsync(thread, evt, cancellationToken);

    /// <summary>
    /// Asks a question the runtime owns. The request is published on the thread, appears in
    /// <see cref="AgentRuntime.GetPendingRequests"/>, and is answered by running a <see cref="RespondInputEvent"/>.
    /// </summary>
    /// <param name="thread">The thread the request belongs to.</param>
    /// <param name="request">The request; its id must be unique.</param>
    /// <param name="timeout">How long to wait; null waits until answered or cancelled.</param>
    /// <param name="cancellationToken">Withdraws the request.</param>
    public Task<TResponse> RequestAsync<TRequest, TResponse>(
        ThreadKey thread,
        TRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        where TRequest : AgentEvent, IAgentRequestEvent<TResponse>
        where TResponse : AgentEvent, IAgentResponseEvent =>
        _runtime.RequestOnThreadAsync<TRequest, TResponse>(thread, request, timeout, cancellationToken);
}
