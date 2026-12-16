#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent;

/// <summary>
/// Methods that write one agent definition: its identity, instructions, loop limits, chat defaults, client
/// instances and wrappers, functions, capability sources, and retry and detector strategies.
/// </summary>
/// <remarks>
/// Each method returns a new <see cref="AgentConfig"/> and leaves the one it is called on unchanged, so calls chain.
/// Methods that take a live object or delegate set a process-local member (<see cref="ProcessLocalAttribute"/>).
/// </remarks>
public static class AgentConfigExtensions
{
    /// <summary>Sets the system instructions (persona) of the agent.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="instructions">The system instructions.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithInstructions(this AgentConfig config, string instructions)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { SystemInstructions = instructions ?? throw new ArgumentNullException(nameof(instructions)) };
        return config;
    }

    /// <summary>Sets the agent name.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="name">The agent name.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithName(this AgentConfig config, string name)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { Name = name ?? throw new ArgumentNullException(nameof(name)) };
        return config;
    }

    /// <summary>
    /// Sets the maximum number of turns the agent can take to call functions before the turn ends.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="maxTurns">Maximum number of function-calling turns (default: 10).</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithMaxFunctionCallTurns(this AgentConfig config, int maxTurns)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (maxTurns <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTurns), "Maximum function call turns must be greater than 0");

        config = config with { MaxAgenticIterations = maxTurns };
        return config;
    }

    /// <summary>Sets a callback that adjusts <see cref="ChatOptions"/> before each model call.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configureOptions">Modifies the chat options of each request.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The callback is a process-local part of the definition (<see cref="ChatClientConfig.ConfigureOptions"/>).
    /// Typed provider options are the serializable way to set chat options.
    /// </remarks>
    public static AgentConfig WithOptionsConfiguration(this AgentConfig config, Action<ChatOptions> configureOptions)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(configureOptions);
        config = config.WithChatClientConfig(chat => chat with { ConfigureOptions = configureOptions });
        return config;
    }

    /// <summary>
    /// Sets the default reasoning options applied to every model call. A run overrides them through
    /// <see cref="AgentRunConfig.Chat"/>.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="effort">How much reasoning effort the model should apply.</param>
    /// <param name="output">Whether reasoning content is returned in the response.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithReasoning(
        this AgentConfig config,
        ReasoningEffort effort = ReasoningEffort.Medium,
        ReasoningOutput output = ReasoningOutput.Full)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config.WithChatClientConfig(chat => chat with
        {
            Reasoning = new ReasoningOptions { Effort = effort, Output = output }
        });
        return config;
    }

    /// <summary>
    /// Includes reasoning content when projecting conversation history back to the model, which Anthropic
    /// extended thinking requires across turns.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="include">Whether reasoning blocks are sent back to the provider.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithReasoningInModelHistory(this AgentConfig config, bool include = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { IncludeReasoningInModelHistory = include };
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's chat client on every request.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IChatClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The wrapper is a process-local part of the definition (<see cref="ChatClientConfig.Middleware"/>). Wrappers
    /// apply in the order added (first added is outermost), and a per-run provider switch is wrapped the same way.
    /// </remarks>
    public static AgentConfig UseChatClientMiddleware(
        this AgentConfig config,
        Func<IChatClient, IServiceProvider?, IChatClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithChatClientConfig(chat => chat with { Middleware = chat.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's text-to-speech client.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="ITextToSpeechClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseTextToSpeechClientMiddleware(
        this AgentConfig config,
        Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<TextToSpeechClientConfig>(ProviderClientFamily.TextToSpeech, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's speech-to-text client.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="ISpeechToTextClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseSpeechToTextClientMiddleware(
        this AgentConfig config,
        Func<ISpeechToTextClient, IServiceProvider?, ISpeechToTextClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<SpeechToTextClientConfig>(ProviderClientFamily.SpeechToText, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's realtime client.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IRealtimeClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseRealtimeClientMiddleware(
        this AgentConfig config,
        Func<IRealtimeClient, IServiceProvider?, IRealtimeClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<RealtimeClientConfig>(ProviderClientFamily.Realtime, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's image generator.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IImageGenerator"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseImageGeneratorMiddleware(
        this AgentConfig config,
        Func<IImageGenerator, IServiceProvider?, IImageGenerator> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<ImageGenerationClientConfig>(ProviderClientFamily.ImageGeneration, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's embedding generator.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IEmbeddingGenerator"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseEmbeddingGeneratorMiddleware(
        this AgentConfig config,
        Func<IEmbeddingGenerator, IServiceProvider?, IEmbeddingGenerator> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<EmbeddingsClientConfig>(ProviderClientFamily.Embeddings, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's hosted file client.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IHostedFileClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseHostedFileClientMiddleware(
        this AgentConfig config,
        Func<IHostedFileClient, IServiceProvider?, IHostedFileClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<HostedFilesClientConfig>(ProviderClientFamily.HostedFiles, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's decision client.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IDecisionClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseDecisionClientMiddleware(
        this AgentConfig config,
        Func<IDecisionClient, IServiceProvider?, IDecisionClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<DecisionClientConfig>(ProviderClientFamily.Decision, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Appends a wrapper applied to the agent's fallback model catalog client.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="middleware">Wraps an <see cref="IModelCatalogClient"/>.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig UseModelCatalogClientMiddleware(
        this AgentConfig config,
        Func<IModelCatalogClient, IServiceProvider?, IModelCatalogClient> middleware)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(middleware);
        config = config.WithClientConfig<ModelCatalogClientConfig>(ProviderClientFamily.ModelCatalog, family => family with { Middleware = family.Middleware.Add(middleware) });
        return config;
    }

    /// <summary>Sets an existing chat client to use instead of creating one from a provider.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="client">The chat client. The runtime takes ownership and disposes it once.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The client is a process-local part of the definition: a transferred <see cref="ChatClientConfig.Override"/>
    /// with the agent's lifetime. The provider configuration is still validated but is not used to create a client.
    /// </remarks>
    public static AgentConfig WithChatClient(this AgentConfig config, IChatClient client)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(client);
        config = config.WithChatClientConfig(chat => chat with
        {
            Override = ClientOverride<IChatClient>.TransferHostOwned(
                client,
                new ChatClientDisposalOwner(client),
                RuntimeOverrideLifetime.Agent)
        });
        return config;
    }

    /// <summary>
    /// Sets the model transport of the agent's runs. A run's own <see cref="AgentClientsConfig.Transport"/> comes
    /// first; without either, the runtime default (<see cref="AgentRuntimeBuilder.WithDefaultTransport"/>) applies,
    /// then <see cref="AgentModelTransportMode.Chat"/>.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="transport">The transport: <see cref="AgentModelTransportMode.Realtime"/> runs on the agent's
    /// realtime client, which a configured realtime client does not select by itself.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithTransport(this AgentConfig config, AgentModelTransportMode transport)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!Enum.IsDefined(transport))
            throw new ArgumentOutOfRangeException(nameof(transport), transport, "Choose Chat or Realtime.");
        config = config with { Clients = config.Clients with { Transport = transport } };
        return config;
    }

    /// <summary>Adds Microsoft's <see cref="DistributedCachingChatClient"/> to the agent's chat-client wrappers.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="storage">
    /// Optional distributed cache. When omitted, an <see cref="IDistributedCache"/> is resolved from the agent's
    /// services.
    /// </param>
    /// <param name="configure">Optional callback for cache-client behavior such as response coalescing.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// <para>
    /// Cache expiration and storage policy belong to the registered <see cref="IDistributedCache"/>. This wrapper
    /// caches model responses only; agent execution, tool execution, events, and thread journal writes run
    /// normally on cache hits.
    /// </para>
    /// <para>
    /// Stateful requests with <see cref="ChatOptions.ConversationId"/>, background responses, and continuation
    /// tokens bypass response caching because their provider-side state is external to the serialized request.
    /// </para>
    /// </remarks>
    public static AgentConfig WithDistributedCaching(
        this AgentConfig config,
        IDistributedCache? storage = null,
        Action<DistributedCachingChatClient>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.UseChatClientMiddleware((client, services) =>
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
    }

    /// <summary>Sets whether provider configuration is validated asynchronously (with network calls) when the agent is built.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="enableAsync">Whether to perform asynchronous validation.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithValidation(this AgentConfig config, bool enableAsync)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { Validation = new ValidationConfig
        {
            EnableAsyncValidation = enableAsync
        } };
        return config;
    }

    /// <summary>Adds a native function (supplied, for example, through the FFI layer) to the agent.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="function">The function.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>The function is a process-local part of the definition (<see cref="AgentConfig.Functions"/>).</remarks>
    public static AgentConfig WithNativeFunction(this AgentConfig config, HPDAIFunctionFactory.HPDAIFunction function)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(function);
        config = config with { Functions = config.Functions.Add(function) };
        return config;
    }

    /// <summary>Adds one protocol-neutral, asynchronously owned capability source.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="registration">The factory and explicit failure policies.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The registration is a process-local part of the definition (<see cref="AgentConfig.CapabilitySources"/>);
    /// every agent built from the definition creates its own source from the factory.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A source with the same id is already registered.</exception>
    public static AgentConfig AddCapabilitySource(this AgentConfig config, AgentCapabilitySourceRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(registration);
        if (config.CapabilitySources.Any(existing => existing.Factory.Id == registration.Factory.Id))
            throw new InvalidOperationException($"Capability source '{registration.Factory.Id}' is already registered.");
        config = config with { CapabilitySources = config.CapabilitySources.Add(registration) };
        return config;
    }

    /// <summary>
    /// Adds an OpenAPI source declared in code as a capability source. Called by the <c>WithOpenApi</c> methods in
    /// HPD-Agent.OpenApi.
    /// </summary>
    internal static AgentConfig AddOpenApiCapabilitySource(this AgentConfig config, OpenApiSourceRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(registration);
        var loader = AgentInstanceBuilder.OpenApiLoader ?? throw new InvalidOperationException(
            "OpenAPI sources were registered but HPD-Agent.OpenApi is not loaded. Add a reference to HPD-Agent.OpenApi.");
        var sourceId = CapabilitySourceId.Create($"openapi:{registration.ParentContainer ?? "standalone"}:{registration.Name}");
        // The source resolves its logger from the agent's services when it is created.
        return config.AddCapabilitySource(new AgentCapabilitySourceRegistration(
            new OpenApiCapabilitySourceFactory(sourceId, registration, loader, null),
            CapabilitySourceInitialLoadPolicy.Required,
            CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood));
    }

    /// <summary>
    /// Adds a harness reference, or replaces the reference with the same exact activation identity
    /// (<see cref="ToolHarnessReference.Name"/>).
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="reference">The harness reference.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithToolHarnessOverride(this AgentConfig config, ToolHarnessReference reference)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference.Name);
        var existingIndex = config.ToolHarnesses.FindIndex(candidate =>
            string.Equals(candidate.Name, reference.Name, StringComparison.Ordinal));
        if (existingIndex >= 0)
            config = config with { ToolHarnesses = config.ToolHarnesses.SetItem(existingIndex, reference) };
        else
            config = config with { ToolHarnesses = config.ToolHarnesses.Add(reference) };
        return config;
    }

    /// <summary>Sets the strategy that chooses the delay before retrying a failed function call.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="strategy">Returns the delay, or <see langword="null"/> to defer to provider-aware handling.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The strategy is a process-local part of the definition (<see cref="ResilienceConfig.FunctionRetryStrategy"/>).
    /// It applies when retry is enabled (<see cref="ResilienceConfig.Retry"/>).
    /// </remarks>
    public static AgentConfig WithFunctionRetryStrategy(
        this AgentConfig config,
        Func<Exception, int, CancellationToken, Task<TimeSpan?>> strategy)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(strategy);
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { FunctionRetryStrategy = strategy } };
        return config;
    }

    /// <summary>Sets the strategy that chooses the delay before retrying a failed model call.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="strategy">Returns the delay, or <see langword="null"/> to defer to provider-aware handling.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The strategy is a process-local part of the definition (<see cref="ResilienceConfig.ModelRetryStrategy"/>).
    /// It applies when retry is enabled (<see cref="ResilienceConfig.Retry"/>).
    /// </remarks>
    public static AgentConfig WithModelRetryStrategy(
        this AgentConfig config,
        Func<Exception, int, CancellationToken, Task<TimeSpan?>> strategy)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(strategy);
        config = config with { Resilience = (config.Resilience ?? new ResilienceConfig()) with { ModelRetryStrategy = strategy } };
        return config;
    }

    /// <summary>Sets a PII detector run in addition to the built-in and declarative detectors.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="detector">Finds PII in a text.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The detector is a process-local part of the definition (<see cref="PrivacyConfig.ExternalPIIDetector"/>).
    /// It applies when PII protection is enabled (<see cref="PrivacyConfig.PII"/>).
    /// </remarks>
    public static AgentConfig WithExternalPIIDetector(
        this AgentConfig config,
        Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>> detector)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(detector);
        config = config with { Privacy = (config.Privacy ?? new PrivacyConfig()) with { ExternalPIIDetector = detector } };
        return config;
    }

    /// <summary>Disposes a client handed to <see cref="WithChatClient"/> once, when the runtime is disposed.</summary>
    private sealed class ChatClientDisposalOwner(IChatClient client) : IAsyncDisposable
    {
        private IChatClient? _client = client;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _client, null)?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Methods that write an agent definition's thread compaction.</summary>
public static class AgentConfigMemoryExtensions
{
    /// <summary>Configures canonical thread compaction.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">
    /// Receives the current settings (the defaults when none are set) and returns the settings to use, typically
    /// <c>c =&gt; c with { Automatic = policy }</c>. Null keeps them as they are.
    /// </param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> returned null.</exception>
    public static AgentConfig WithCompaction(this AgentConfig config, Func<CompactionConfig, CompactionConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var compaction = config.Compaction ?? new CompactionConfig();
        config = config with { Compaction = configure is null
            ? compaction
            : configure(compaction) ?? throw new InvalidOperationException(
                "The WithCompaction callback returned null. Return the settings to use, such as c => c with { ... }.") };
        return config;
    }
}

/// <summary>Methods that write how an agent behaves by voice.</summary>
public static class AgentConfigVoiceExtensions
{
    /// <summary>
    /// Sets how the agent behaves by voice (<see cref="AgentConfig.Voice"/>): greeting, approvals, read-aloud, barge-in,
    /// end of turn, output chunking and recording. Providers and the voice itself are set with each provider's own
    /// <c>With&lt;Provider&gt;</c> methods.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">
    /// Receives the current settings (the defaults when none are set) and returns the settings to use, typically
    /// <c>v =&gt; v with { Greeting = "Hi, this is Acme support." }</c>. Null keeps them as they are.
    /// </param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> returned null.</exception>
    public static AgentConfig WithVoice(this AgentConfig config, Func<VoiceConfig, VoiceConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var voice = config.Voice ?? new VoiceConfig();
        config = config with { Voice = configure is null
            ? voice
            : configure(voice) ?? throw new InvalidOperationException(
                "The WithVoice callback returned null. Return the settings to use, such as v => v with { ... }.") };
        return config;
    }
}

/// <summary>Methods that write how an agent runs ToolGraph plans.</summary>
public static class AgentConfigToolGraphExtensions
{
    /// <summary>
    /// Sets how the agent runs ToolGraph plans (<see cref="AgentConfig.ToolGraph"/>): the most steps of one plan, how
    /// many run at once, and how long one plan may run.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">
    /// Receives the current settings (the defaults when none are set) and returns the settings to use, typically
    /// <c>g =&gt; g with { MaxSteps = 32 }</c>. Null keeps them as they are.
    /// </param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> returned null.</exception>
    public static AgentConfig WithToolGraph(this AgentConfig config, Func<ToolGraphConfig, ToolGraphConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var toolGraph = config.ToolGraph ?? new ToolGraphConfig();
        config = config with { ToolGraph = configure is null
            ? toolGraph
            : configure(toolGraph) ?? throw new InvalidOperationException(
                "The WithToolGraph callback returned null. Return the settings to use, such as g => g with { ... }.") };
        return config;
    }
}

/// <summary>Methods that write an agent definition's optional framework communication capabilities.</summary>
public static class AgentConfigCommunicationExtensions
{
    /// <summary>
    /// Enables or disables the <c>Parent</c> capability. Runtime exposure still requires a controlled subagent
    /// execution bound to its invoking parent.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="enabled">Whether to include the capability.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithParentCommunication(this AgentConfig config, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { EnableParentCommunication = enabled };
        return config;
    }

    /// <summary>
    /// Enables or disables the <c>AskUser</c> capability. A run can further restrict exposure through
    /// <see cref="AgentRunConfig.AllowUserQuestions"/>.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="enabled">Whether to include and expose the capability by default.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithUserQuestions(this AgentConfig config, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(config);
        config = config with { AllowUserQuestions = enabled };
        return config;
    }
}

/// <summary>Methods that select an agent definition's chat provider.</summary>
public static class AgentConfigProviderExtensions
{
    /// <summary>Selects the chat provider and model, authenticating with the portable <c>{providerKey}:ApiKey</c> secret.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="modelName">The model.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithProvider(this AgentConfig config, string providerKey, string modelName)
        => config.WithProvider(
            providerKey,
            modelName,
            new ApiKeyProviderAuthentication { SecretKey = $"{providerKey}:ApiKey" });

    /// <summary>Selects the chat provider, model, and authentication.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="modelName">The model.</param>
    /// <param name="authentication">The provider authentication.</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    public static AgentConfig WithProvider(
        this AgentConfig config,
        string providerKey,
        string modelName,
        ProviderAuthentication authentication)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(authentication);

        config = config.WithChatClientConfig(new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = providerKey,
                Authentication = authentication
            },
            ModelName = modelName
        });
        return config;
    }

    /// <summary>Selects the chat provider and model with a literal API key.</summary>
    /// <param name="config">The definition.</param>
    /// <param name="providerKey">The provider key.</param>
    /// <param name="modelName">The model.</param>
    /// <param name="apiKey">The API key, copied immediately (<see cref="ExplicitApiKeyProviderAuthentication.FromLiteral"/>).</param>
    /// <returns>A new definition; the one this was called on is unchanged.</returns>
    /// <remarks>
    /// The key is a process-local part of the definition: the runtime registers it in its secret registry when it
    /// builds the agent, and the definition cannot be stored. Stored agents name secrets instead.
    /// </remarks>
    public static AgentConfig WithProvider(
        this AgentConfig config,
        string providerKey,
        string modelName,
        ReadOnlySpan<char> apiKey) =>
        config.WithProvider(providerKey, modelName, ExplicitApiKeyProviderAuthentication.FromLiteral(apiKey));
}
