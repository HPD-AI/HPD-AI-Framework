#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 11.1 while adopting its experimental realtime and media contracts.
using System;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.MCP;

namespace HPD.Agent;

/// <summary>
/// The immutable definition of an agent. Change one with an object initializer or <c>with</c>; every builder
/// extension returns a new definition and leaves the one it was given unchanged.
/// </summary>
/// <remarks>
/// The definition is deeply immutable except for its process-local live parts, which belong to the code that
/// supplied them: <see cref="Functions"/>, <see cref="CapabilitySources"/>, the harness instances, metadata objects,
/// dependencies, middleware factories and skill sources of <see cref="ToolHarnesses"/>, the retry strategies of
/// <see cref="Resilience"/>, the PII detector of <see cref="Privacy"/>, the strategy of <see cref="ImageHandling"/>,
/// the MCP runtime policy, and the clients, wrappers and delegates of <see cref="Clients"/>. The collections that hold
/// them are immutable arrays; the objects in them are shared by every definition derived with <c>with</c>.
/// </remarks>
public sealed record AgentConfig
{
    /// <summary>
    /// Returns this definition when it can leave the process: be written to an agent store, a file, or an HTTP response.
    /// </summary>
    /// <exception cref="AgentRunConfigurationException">
    /// A member marked <see cref="ProcessLocalAttribute"/> is set. The exception's code is
    /// <c>RuntimeOnlyProviderConfiguration</c> and its path names the member.
    /// </exception>
    public AgentConfig ToPortable()
    {
        AgentConfigCopies.ThrowIfProcessLocal(this);
        return this;
    }

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Name = ").Append(Name);
        return true;
    }

    /// <summary>
    /// Code-supplied functions the agent exposes to the model in addition to its harnesses' functions.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public ImmutableArray<AIFunction> Functions
    {
        get => _functions;
        init => _functions = value.IsDefault ? [] : value;
    }
    private ImmutableArray<AIFunction> _functions = [];

    /// <summary>
    /// Code-supplied capability sources (for example MCP manifests and OpenAPI specifications registered in code).
    /// Every agent built from the definition creates its own source from each factory.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    public ImmutableArray<AgentCapabilitySourceRegistration> CapabilitySources
    {
        get => _capabilitySources;
        init => _capabilitySources = value.IsDefault ? [] : value;
    }
    private ImmutableArray<AgentCapabilitySourceRegistration> _capabilitySources = [];

    /// <summary>
    /// Code-supplied MCP runtime policy (the MCP package's options, including live process and HTTP providers) for
    /// the MCP sources this definition registers in code and the MCP servers it declares (<see cref="Mcp"/>). Set by
    /// the MCP package's <c>WithMcpOptions</c>.
    /// </summary>
    [ProcessLocal]
    [JsonIgnore]
    internal object? McpOptions { get; init; }

    /// <summary>Permission decisions that belong to this agent.</summary>
    public AgentPermissionsConfig? Permissions { get; init; }

    public string Name { get; init; } = "HPD-Agent";
    public string SystemInstructions { get; init; } = "You are a helpful assistant.";

    /// <summary>
    /// Maximum number of turns the agent can take to call functions before the turn ends.
    /// Each turn allows the LLM to analyze previous results and decide whether to call more functions or provide a final response.
    /// </summary>
    public int MaxAgenticIterations { get; init; } = 10;

    /// <summary>Maximum nested subagent depth. Root agents are depth zero.</summary>
    public int MaxSubAgentDepth { get; init; } = 4;

    /// <summary>Gets or sets bounded asynchronous shutdown behavior.</summary>
    public AgentShutdownOptions Shutdown { get; init; } = new();

    /// <summary>Gets or sets operation snapshot, tombstone, and replay-protection retention.</summary>
    public AgentOperationRetentionPolicy OperationRetention { get; init; } = new();

    /// <summary>
    /// What input to this agent does when its thread is busy, unless the call sets <see cref="AgentRunOptions.WhenBusy"/>.
    /// Defaults to <see cref="AgentBusyBehavior.Join"/>.
    /// </summary>
    public AgentBusyBehavior WhenBusy { get; init; } = AgentBusyBehavior.Join;

    /// <summary>
    /// Configuration for provider-created client families.
    /// </summary>
    public AgentClientsConfig Clients { get; init; } = new();

    /// <summary>Gets provider/backend family baselines serialized with explicit identities.</summary>
    public ImmutableArray<AgentProviderBackendProfile> ProviderProfiles
    {
        get => _providerProfiles;
        init => _providerProfiles = value.IsDefault ? [] : value;
    }
    private ImmutableArray<AgentProviderBackendProfile> _providerProfiles = [];

    /// <summary>Gets the explicit provider/backend default for each configured client family.</summary>
    public ImmutableArray<AgentProviderFamilyDefault> ProviderDefaults
    {
        get => _providerDefaults;
        init => _providerDefaults = value.IsDefault ? [] : value;
    }
    private ImmutableArray<AgentProviderFamilyDefault> _providerDefaults = [];

    /// <summary>Returns a definition whose agent-default configuration of one client family is <paramref name="config"/>.</summary>
    public AgentConfig WithClientConfig(HPD.Agent.Providers.ProviderClientFamily family, ProviderClientConfig? config) =>
        this with { Clients = (Clients ?? new AgentClientsConfig()).WithFamilyConfig(family, config) };

    /// <summary>Returns a definition whose agent-default Chat family configuration is <paramref name="config"/>.</summary>
    /// <param name="config">The new Chat configuration, or <see langword="null"/> to clear it.</param>
    public AgentConfig WithChatClientConfig(ChatClientConfig? config) =>
        WithClientConfig(HPD.Agent.Providers.ProviderClientFamily.Chat, config);

    /// <summary>
    /// Returns a definition whose agent-default Chat family configuration is <paramref name="update"/> applied to the
    /// current one (an empty configuration when there is none).
    /// </summary>
    /// <param name="update">Returns the new Chat configuration.</param>
    public AgentConfig WithChatClientConfig(Func<ChatClientConfig, ChatClientConfig> update) =>
        this with { Clients = (Clients ?? new AgentClientsConfig()).UpdateFamilyConfig(HPD.Agent.Providers.ProviderClientFamily.Chat, update) };

    /// <summary>Returns a definition whose agent-default configuration of one family is <paramref name="update"/> applied to the current one.</summary>
    /// <typeparam name="TConfig">The family configuration type.</typeparam>
    /// <param name="family">The family to update.</param>
    /// <param name="update">Returns the new family configuration.</param>
    public AgentConfig WithClientConfig<TConfig>(HPD.Agent.Providers.ProviderClientFamily family, Func<TConfig, TConfig> update)
        where TConfig : ProviderClientConfig, new() =>
        this with { Clients = (Clients ?? new AgentClientsConfig()).UpdateFamilyConfig(family, update) };

    /// <summary>
    /// Configuration for provider validation behavior during agent building.
    /// </summary>
    public ValidationConfig? Validation { get; init; }

    /// <summary>
    /// Configuration for error handling behavior.
    /// </summary>
    public ErrorHandlingConfig? ErrorHandling { get; init; }

    /// <summary>Retry, loop-protection, and function-timeout policies.</summary>
    public ResilienceConfig? Resilience { get; init; }

    /// <summary>Deterministic privacy handling for model and tool boundaries.</summary>
    public PrivacyConfig? Privacy { get; init; }

    /// <summary>
    /// Configuration for conversation compaction to manage context window size.
    /// </summary>
    public CompactionConfig? Compaction { get; init; }

    /// <summary>
    /// Configuration for ToolGraph plans. Null means the agent does not use ToolGraph.
    /// </summary>
    public ToolGraphConfig? ToolGraph { get; init; }

    /// <summary>Optional persistent Goal capability and default policies.</summary>
    public Goals.GoalConfig? Goals { get; init; }

    /// <summary>Optional plan mode: plan-tracking tools and plan instructions for this agent.</summary>
    public Planning.PlanModeConfig? PlanMode { get; init; }

    /// <summary>
    /// Gets or sets whether this agent can use the <c>Parent</c> communication tool when it
    /// runs as a controlled subagent. <see langword="null"/> uses the framework default:
    /// enabled automatically for materialized subagents and disabled for standalone agents.
    /// </summary>
    public bool? EnableParentCommunication { get; init; }

    /// <summary>
    /// Gets or sets whether this agent exposes the <c>AskUser</c> tool by default.
    /// The default is disabled. An <see cref="AgentRunConfig"/> value overrides this setting
    /// for one run, but this setting must be enabled when the agent is built so the harmless
    /// tool definition is available for that run-time policy decision.
    /// </summary>
    public bool AllowUserQuestions { get; init; }

    /// <summary>
    /// Configuration for agentic loop safety controls (timeouts, circuit breakers).
    /// </summary>
    public AgenticLoopConfig? AgenticLoop { get; init; }

    /// <summary>
    /// Configuration for agent system messages (termination messages, error messages, etc.).
    /// Allows customization for internationalization, branding, or context-specific needs.
    /// </summary>
    public AgentMessagesConfig Messages { get; init; } = new();

    /// <summary>
    /// Configuration for tool selection behavior (how the LLM chooses which tools to use).
    /// </summary>
    public ToolSelectionConfig? ToolSelection { get; init; }

    /// <summary>
    /// Configuration for harness collapsing, which organizes functions hierarchically to reduce token usage.
    /// Collapsing is enabled by default when this property is omitted from serialized configuration.
    /// Set <see cref="CollapsingConfig.Enabled"/> to <see langword="false"/> to expose functions directly.
    /// This property cannot be <see langword="null"/>.
    /// </summary>
    public CollapsingConfig Collapsing
    {
        get => _collapsing;
        init => _collapsing = value ?? throw new ArgumentNullException(nameof(value),
            "Agent collapsing configuration cannot be null. Omit the property to use the enabled default, or set enabled to false to opt out.");
    }

    private CollapsingConfig _collapsing = new();

    /// <summary>Gets or sets progressive skill runtime behavior.</summary>
    public SkillRuntimeOptions Skills { get; init; } = new();

    /// <summary>Gets or sets native tool-output offloading and retrieval behavior.</summary>
    public ToolOutputConfig ToolOutputs { get; init; } = new();

    /// <summary>
    /// ToolHarnesses to include, each named by its exact activation identity (<c>Assembly:Namespace:ClassName</c>).
    /// Supports both simple identity strings and rich references. Checked against the runtime's composition
    /// (<c>runtime.Composition.ToolHarnesses</c>) when the definition is registered or saved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Simple syntax:</b>
    /// <code>
    /// { "toolHarnesses": ["MyApp:MyApp.Tools:MathToolHarness", "MyApp:MyApp.Tools:SearchToolHarness"] }
    /// </code>
    /// </para>
    /// <para>
    /// <b>Rich syntax:</b>
    /// <code>
    /// {
    ///   "toolHarnesses": [
    ///     "MyApp:MyApp.Tools:MathToolHarness",
    ///     { "name": "MyApp:MyApp.Tools:FileToolHarness", "functions": ["ReadFile", "WriteFile"] },
    ///     { "name": "MyApp:MyApp.Tools:ApiToolHarness", "config": { "apiKey": "${API_KEY}" } }
    ///   ]
    /// }
    /// </code>
    /// </para>
    /// </remarks>
    [JsonPropertyName("toolHarnesses")]
    public ImmutableArray<ToolHarnessReference> ToolHarnesses
    {
        get => _toolHarnesses;
        init => _toolHarnesses = value.IsDefault ? [] : value;
    }
    private ImmutableArray<ToolHarnessReference> _toolHarnesses = [];

    /// <summary>
    /// Inline MCP servers and external MCP manifest references activated while the agent is built.
    /// </summary>
    public AgentMcpConfig? Mcp { get; init; }

    /// <summary>
    /// Middleware names to include (in order). Supports both simple string names and rich references.
    /// Resolved via source-generated registry at Build() time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Middlewares execute in the order listed. This list contains user-defined middleware only.
    /// Internal middleware (Container, Retry, Timeout, etc.) are controlled by their respective config sections.
    /// </para>
    /// <para>
    /// <b>Simple syntax:</b>
    /// <code>
    /// { "middlewares": ["LoggingMiddleware", "RetryMiddleware"] }
    /// </code>
    /// </para>
    /// <para>
    /// <b>Rich syntax:</b>
    /// <code>
    /// {
    ///   "middlewares": [
    ///     "LoggingMiddleware",
    ///     { "name": "RateLimitMiddleware", "config": { "requestsPerMinute": 60 } }
    ///   ]
    /// }
    /// </code>
    /// </para>
    /// </remarks>
    public ImmutableArray<MiddlewareReference> Middlewares
    {
        get => _middlewares;
        init => _middlewares = value.IsDefault ? [] : value;
    }
    private ImmutableArray<MiddlewareReference> _middlewares = [];

    /// <summary>
    /// Configuration for event observer sampling and performance optimization.
    /// Controls circuit breaker thresholds and event sampling rates for high-volume events.
    /// </summary>
    public ObservabilityConfig? Observability { get; init; }

    /// <summary>
    /// How the agent behaves by voice, on calls and when replies are read aloud: the <c>voice</c> section. Null means
    /// the defaults. Set it with <see cref="AgentConfigVoiceExtensions.WithVoice"/>; providers and the voice itself are
    /// in <see cref="Clients"/>.
    /// </summary>
    public VoiceConfig? Voice { get; init; }

    /// <summary>
    /// How the agent processes images in user input. The agent's image middleware is derived from it when the
    /// agent is built; without it, images pass through to the model unchanged.
    /// </summary>
    public Middleware.Image.ImageHandlingConfig? ImageHandling { get; init; }

    /// <summary>
    /// Whether reasoning content should be included when projecting thread history back into model input.
    /// Default: false (reasoning is recorded in thread events and shown during streaming, but excluded
    /// from model history to save tokens).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Trade-offs:</b>
    /// - false (default): Lower cost, smaller context - reasoning remains in thread events but not future prompts
    /// - true: Higher cost, larger context - reasoning is sent back to the model in future prompts
    /// </para>
    /// <para>
    /// <b>When to enable:</b>
    /// - Research/debugging where full reasoning trace is needed
    /// - Complex multi-turn reasoning where previous thoughts inform future responses
    /// - Scenarios where preserving the model's thought process is critical
    /// </para>
    /// <para>
    /// <b>Cost implications:</b>
    /// Reasoning models can produce significant reasoning content (often 10x-50x the output length).
    /// Including this in history means paying for those tokens on every subsequent request.
    /// </para>
    /// </remarks>
    public bool IncludeReasoningInModelHistory { get; init; } = false;

    public ProviderClientConfig? ResolveClientConfig(
        HPD.Agent.Providers.ProviderClientFamily family,
        AgentClientsConfigOverrides? runClients = null)
    {
        var agent = Clients.GetFamilyConfig(family);
        return runClients?.GetFamilyConfig(family) is { } layer
            ? HPD.Agent.Providers.ProviderClientConfigs.Apply(layer, agent, family, $"run.clients.{family}")
            : agent;
    }

    /// <summary>
    /// When true, coalesces streaming text and reasoning deltas into single complete events.
    /// - Without: Emits multiple TextDeltaEvent for each chunk ("Hello", " ", "world")
    /// - With: Emits single TextDeltaEvent with complete text ("Hello world")
    /// Reduces event count and simplifies processing at the cost of increased latency.
    /// Can be overridden per-run via AgentRunConfig.CoalesceDeltas.
    /// Default: false (immediate streaming for progressive rendering)
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Trade-offs:</b>
    /// - false (default): Lower latency, progressive rendering - events stream as they arrive
    /// - true: Higher latency, complete events - all deltas buffered until completion
    /// </para>
    /// <para>
    /// <b>When to enable:</b>
    /// - UIs that prefer complete responses over progressive rendering
    /// - Testing scenarios where complete text is easier to assert
    /// - Batch processing where event count matters more than latency
    /// - Logging/analytics where complete messages are cleaner
    /// </para>
    /// <para>
    /// <b>What gets coalesced:</b>
    /// - Text deltas: Multiple TextDeltaEvent → Single complete TextDeltaEvent
    /// - Reasoning deltas: Multiple ReasoningDeltaEvent → Single complete ReasoningDeltaEvent
    /// - Tool calls, message boundaries, and other events are unaffected
    /// </para>
    /// </remarks>
    public bool CoalesceDeltas { get; init; } = false;

}

#region Supporting Configuration Classes

/// <summary>
/// The provider selection of one client family: which provider and model, where requests go, and the provider-owned
/// payloads. Every family configuration is an immutable record; change one with <c>with</c>.
/// </summary>
/// <remarks>
/// A run changes a family through <see cref="ChatClientConfigOverrides"/> and its siblings, which are generated from the
/// members marked <see cref="RunOverridableAttribute"/>. A run layer that names a different provider starts the family
/// fresh: the endpoint, headers and provider payloads of the lower layers are dropped, not carried to the new provider.
/// </remarks>
public abstract record ProviderClientConfig
{
    /// <summary>Gets the portable provider/backend/authentication reference.</summary>
    [RunOverridable, SelectsProvider]
    public ProviderReference? Provider { get; init; }

    /// <summary>Gets the portable model name selected for this client family.</summary>
    [RunOverridable]
    public string? ModelName { get; init; }

    /// <summary>Gets the optional provider endpoint override used for client construction.</summary>
    [RunOverridable, ProviderBound]
    public string? Endpoint { get; init; }

    /// <summary>
    /// Gets custom HTTP headers to include in all requests to this provider.
    /// Authentication headers are rejected; use static authentication registration instead.
    /// </summary>
    [RunOverridable, ProviderBound]
    public ImmutableDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>
    /// Gets the strongly typed provider-specific client configuration. A run replaces it as a whole, never member by member;
    /// it is bound out of band by the configuration serializer, so it is not part of the run document's own schema.
    /// </summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    public IProviderConfig? ProviderConfig { get; init; }

    /// <summary>Identifies a trusted framework-inherited authentication reference.</summary>
    [RunOverridable, ProviderBound, JsonIgnore]
    internal bool AuthenticationIsInherited { get; init; }
}

/// <summary>
/// Provider-created client-family configuration for an agent or a single run.
/// Shared provider defaults live in <see cref="Providers"/> and are merged with
/// family-specific settings when a client family is resolved.
/// </summary>
public sealed record AgentClientsConfig
{
    /// <summary>
    /// Gets the model transport that drives the agent turn, or null to leave it to the next layer: a run's
    /// setting comes before the agent's, the agent's before the runtime default, and <see cref="AgentModelTransportMode.Chat"/>
    /// applies when none is set.
    /// </summary>
    [RunOverridable] public AgentModelTransportMode? Transport { get; init; }

    /// <summary>Gets Chat client selection and defaults.</summary>
    [RunOverridable] public ChatClientConfig? Chat { get; init; }
    /// <summary>Gets text-to-speech client selection and defaults.</summary>
    [RunOverridable] public TextToSpeechClientConfig? TextToSpeech { get; init; }
    /// <summary>Gets speech-to-text client selection and defaults.</summary>
    [RunOverridable] public SpeechToTextClientConfig? SpeechToText { get; init; }
    /// <summary>Gets realtime client selection and defaults.</summary>
    [RunOverridable] public RealtimeClientConfig? Realtime { get; init; }
    /// <summary>Gets image-generation client selection and defaults.</summary>
    [RunOverridable] public ImageGenerationClientConfig? ImageGeneration { get; init; }
    /// <summary>Gets embedding client selection and defaults.</summary>
    [RunOverridable] public EmbeddingsClientConfig? Embeddings { get; init; }
    /// <summary>Gets hosted-file client selection and defaults.</summary>
    [RunOverridable] public HostedFilesClientConfig? HostedFiles { get; init; }
    /// <summary>Gets voice-activity-detection component selection.</summary>
    [RunOverridable] public VoiceActivityClientConfig? VoiceActivity { get; init; }
    /// <summary>Gets semantic end-of-turn-detection component selection.</summary>
    [RunOverridable] public EndOfTurnClientConfig? EndOfTurn { get; init; }
    /// <summary>Gets decision client selection.</summary>
    [RunOverridable] public DecisionClientConfig? Decision { get; init; }
    /// <summary>Gets the model catalog the run falls back on for model details.</summary>
    [RunOverridable] public ModelCatalogClientConfig? ModelCatalog { get; init; }

    /// <summary>Gets the configuration stored for one provider client family.</summary>
    /// <param name="family">The family to inspect.</param>
    /// <returns>The configured family value, or <see langword="null"/> when absent.</returns>
    public ProviderClientConfig? GetFamilyConfig(HPD.Agent.Providers.ProviderClientFamily family) =>
        family switch
        {
            HPD.Agent.Providers.ProviderClientFamily.Chat => Chat,
            HPD.Agent.Providers.ProviderClientFamily.TextToSpeech => TextToSpeech,
            HPD.Agent.Providers.ProviderClientFamily.SpeechToText => SpeechToText,
            HPD.Agent.Providers.ProviderClientFamily.Realtime => Realtime,
            HPD.Agent.Providers.ProviderClientFamily.ImageGeneration => ImageGeneration,
            HPD.Agent.Providers.ProviderClientFamily.Embeddings => Embeddings,
            HPD.Agent.Providers.ProviderClientFamily.HostedFiles => HostedFiles,
            HPD.Agent.Providers.ProviderClientFamily.VoiceActivityDetection => VoiceActivity,
            HPD.Agent.Providers.ProviderClientFamily.EndOfTurnDetection => EndOfTurn,
            HPD.Agent.Providers.ProviderClientFamily.Decision => Decision,
            HPD.Agent.Providers.ProviderClientFamily.ModelCatalog => ModelCatalog,
            _ => null
        };

    /// <summary>Returns a copy with the configuration of one provider client family replaced.</summary>
    /// <param name="family">The family to update.</param>
    /// <param name="config">The new family value, or <see langword="null"/> to clear it.</param>
    /// <returns>The updated copy; this value is not changed.</returns>
    public AgentClientsConfig WithFamilyConfig(HPD.Agent.Providers.ProviderClientFamily family, ProviderClientConfig? config) =>
        family switch
        {
            HPD.Agent.Providers.ProviderClientFamily.Chat => this with { Chat = RequireFamilyType<ChatClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.TextToSpeech => this with { TextToSpeech = RequireFamilyType<TextToSpeechClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.SpeechToText => this with { SpeechToText = RequireFamilyType<SpeechToTextClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.Realtime => this with { Realtime = RequireFamilyType<RealtimeClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.ImageGeneration => this with { ImageGeneration = RequireFamilyType<ImageGenerationClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.Embeddings => this with { Embeddings = RequireFamilyType<EmbeddingsClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.HostedFiles => this with { HostedFiles = RequireFamilyType<HostedFilesClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.VoiceActivityDetection => this with { VoiceActivity = RequireFamilyType<VoiceActivityClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.EndOfTurnDetection => this with { EndOfTurn = RequireFamilyType<EndOfTurnClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.Decision => this with { Decision = RequireFamilyType<DecisionClientConfig>(config, family) },
            HPD.Agent.Providers.ProviderClientFamily.ModelCatalog => this with { ModelCatalog = RequireFamilyType<ModelCatalogClientConfig>(config, family) },
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown provider client family.")
        };

    /// <summary>
    /// Returns a copy with one family's configuration replaced by <paramref name="update"/> applied to the current value
    /// (a new, empty value when the family has none).
    /// </summary>
    /// <typeparam name="TConfig">The family configuration type.</typeparam>
    /// <param name="family">The family to update.</param>
    /// <param name="update">Returns the new family value.</param>
    /// <returns>The updated copy; this value is not changed.</returns>
    public AgentClientsConfig UpdateFamilyConfig<TConfig>(
        HPD.Agent.Providers.ProviderClientFamily family,
        Func<TConfig, TConfig> update)
        where TConfig : ProviderClientConfig, new()
    {
        ArgumentNullException.ThrowIfNull(update);
        return WithFamilyConfig(family, update(RequireFamilyType<TConfig>(GetFamilyConfig(family), family) ?? new TConfig()));
    }

    private static TConfig? RequireFamilyType<TConfig>(
        ProviderClientConfig? config,
        HPD.Agent.Providers.ProviderClientFamily family)
        where TConfig : ProviderClientConfig
        => config is null
            ? null
            : config as TConfig ?? throw new ArgumentException(
                $"{family} configuration must be {typeof(TConfig).Name}.", nameof(config));
}

/// <summary>
/// The run-time overrides of <see cref="AgentClientsConfig"/>; every member is generated from the record's <c>[RunOverridable]</c> settings.
/// This declaration exists only so the source-generated JSON contexts of this assembly can see the type; they cannot see generated code.
/// </summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<AgentClientsConfigOverrides>))]
public sealed partial record AgentClientsConfigOverrides
{
    /// <summary>Gets the overrides of one client family, or <see langword="null"/> when this layer gives none.</summary>
    /// <param name="family">The family to inspect.</param>
    public IProviderClientConfigOverrides? GetFamilyConfig(HPD.Agent.Providers.ProviderClientFamily family) =>
        family switch
        {
            HPD.Agent.Providers.ProviderClientFamily.Chat => Chat.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.TextToSpeech => TextToSpeech.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.SpeechToText => SpeechToText.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.Realtime => Realtime.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.ImageGeneration => ImageGeneration.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.Embeddings => Embeddings.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.HostedFiles => HostedFiles.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.VoiceActivityDetection => VoiceActivity.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.EndOfTurnDetection => EndOfTurn.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.Decision => Decision.GetValueOrDefault(),
            HPD.Agent.Providers.ProviderClientFamily.ModelCatalog => ModelCatalog.GetValueOrDefault(),
            _ => null
        };

    /// <summary>Returns a copy with the overrides of one client family replaced (or removed when <paramref name="overrides"/> is null).</summary>
    /// <param name="family">The family to update.</param>
    /// <param name="overrides">The new overrides, whose type must be the family's.</param>
    public AgentClientsConfigOverrides WithFamilyConfig(HPD.Agent.Providers.ProviderClientFamily family, IProviderClientConfigOverrides? overrides) =>
        family switch
        {
            HPD.Agent.Providers.ProviderClientFamily.Chat => this with { Chat = Typed<ChatClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.TextToSpeech => this with { TextToSpeech = Typed<TextToSpeechClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.SpeechToText => this with { SpeechToText = Typed<SpeechToTextClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.Realtime => this with { Realtime = Typed<RealtimeClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.ImageGeneration => this with { ImageGeneration = Typed<ImageGenerationClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.Embeddings => this with { Embeddings = Typed<EmbeddingsClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.HostedFiles => this with { HostedFiles = Typed<HostedFilesClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.VoiceActivityDetection => this with { VoiceActivity = Typed<VoiceActivityClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.EndOfTurnDetection => this with { EndOfTurn = Typed<EndOfTurnClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.Decision => this with { Decision = Typed<DecisionClientConfigOverrides>(overrides, family) },
            HPD.Agent.Providers.ProviderClientFamily.ModelCatalog => this with { ModelCatalog = Typed<ModelCatalogClientConfigOverrides>(overrides, family) },
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown provider client family.")
        };

    private static T? Typed<T>(IProviderClientConfigOverrides? value, HPD.Agent.Providers.ProviderClientFamily family) where T : class, IProviderClientConfigOverrides
        => value is null ? null : value as T ?? throw new ArgumentException($"{family} overrides must be {typeof(T).Name}.", nameof(value));
}

/// <summary>
/// What every client family's generated overrides type shares, so code that handles a family by its enum value can read a
/// layer without knowing the family's type.
/// </summary>
public interface IProviderClientConfigOverrides : IConfigOverrides
{
    /// <summary>Gets the layer's provider selection.</summary>
    OverrideValue<ProviderReference?> Provider { get; }
    /// <summary>Gets the layer's model name.</summary>
    OverrideValue<string?> ModelName { get; }
    /// <summary>Gets the layer's endpoint.</summary>
    OverrideValue<string?> Endpoint { get; }
    /// <summary>Gets the layer's custom headers.</summary>
    OverrideValue<System.Collections.Immutable.ImmutableDictionary<string, string>?> CustomHeaders { get; }
    /// <summary>Gets the layer's provider configuration payload.</summary>
    OverrideValue<IProviderConfig?> ProviderConfig { get; }
    /// <summary>Gets the names of the members this layer gives, for provenance.</summary>
    System.Collections.Generic.IEnumerable<string> SpecifiedMembers();
}

/// <summary>
/// Configuration for provider validation behavior during agent building.
/// </summary>
public sealed record ValidationConfig
{
    /// <summary>
    /// Whether to perform async validation (network calls) during agent building.
    ///
    /// ⚡ Performance Impact:
    /// - true: Validates API keys and credits via network calls (2-5+ seconds)
    /// - false: Skip network validation for instant builds (recommended for development)
    ///
    ///  Recommended Usage:
    /// - Development/Testing: false (fast iteration)
    /// - Production/CI: true (catch issues early)
    /// </summary>
    public bool EnableAsyncValidation { get; init; } = false;

    /// <summary>
    /// Timeout for async validation operations in milliseconds.
    /// Only applies when EnableAsyncValidation is true.
    /// </summary>
    public int TimeoutMs { get; init; } = 3000; // 3 seconds

    /// <summary>
    /// Whether to fail agent building if validation fails.
    /// When false, validation failures are logged but don't prevent building.
    /// </summary>
    public bool FailOnValidationError { get; init; } = false;
}

/// <summary>
/// Configuration for error handling behavior.
/// </summary>
public sealed record ErrorHandlingConfig
{
    /// <summary>
    /// Whether to normalize provider-specific errors into standard formats
    /// </summary>
    public bool NormalizeErrors { get; init; } = true;

    /// <summary>
    /// Whether to include provider-specific details in error messages
    /// </summary>
    public bool IncludeProviderDetails { get; init; } = false;

    /// <summary>
    /// Whether to include detailed exception messages in function results sent to the LLM.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Security Warning:</b> Setting this to <c>true</c> may expose sensitive information to the LLM and end users:
    /// - Database connection strings
    /// - File system paths
    /// - API keys or tokens
    /// - Internal implementation details
    /// </para>
    /// <para>
    /// When <c>true</c> (default), the exception message is included in function errors sent to
    /// the LLM so the model can use the failure details to self-correct.
    /// </para>
    /// <para>
    /// When <c>false</c>, function errors are reported to the LLM as generic messages like
    /// "Error: Function 'X' failed." Set this to <c>false</c> for production-facing agents when
    /// tool exceptions may contain secrets, filesystem paths, connection strings, or internal details.
    /// </para>
    /// <para>
    /// </remarks>
    public bool IncludeDetailedErrorsInChat { get; init; } = true;

}

/// <summary>Configures retry attempts and backoff for one execution scope.</summary>
public abstract record RetryPolicyConfig
{
    /// <summary>Gets or sets the number of retries after the initial attempt.</summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>
    /// Gets or sets the delay before retrying a failed call. The default is one second.
    /// </summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether to use provider-specific retry delays from Retry-After headers or error messages.
    /// Default is true (opinionated: respect provider guidance).
    /// </summary>
    public bool UseProviderRetryDelays { get; init; } = true;

    /// <summary>
    /// Maximum retry delay cap to prevent excessive waiting.
    /// Default is 30 seconds.
    /// </summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Exponential backoff multiplier for retry delays.
    /// Default is 2.0 (doubles the delay each attempt).
    /// </summary>
    public double BackoffMultiplier { get; init; } = 2.0;

    /// <summary>
    /// Optional per-category retry limits. If null, uses MaxRetries for all categories.
    /// Example: { ErrorCategory.RateLimitRetryable: 5, ErrorCategory.ServerError: 3 }
    /// </summary>
    public ImmutableDictionary<HPD.Agent.ErrorHandling.ErrorCategory, int>? MaxRetriesByCategory { get; init; }
}

/// <summary>Configures retry behavior for model calls.</summary>
public sealed record ModelRetryConfig : RetryPolicyConfig
{
    /// <summary>
    /// Gets or sets whether model retries attempt to refresh authentication after a 401.
    /// </summary>
    public bool AutoRefreshTokensOn401 { get; init; } = true;
}

/// <summary>Configures retry behavior and replay exclusions for function calls.</summary>
public sealed record FunctionRetryConfig : RetryPolicyConfig
{
    /// <summary>
    /// Gets or sets selectors that disable automatic replay for otherwise eligible calls.
    /// </summary>
    public RetryExclusionConfig Exclude { get; init; } = new();
}

/// <summary>Identifies exact function and action selectors excluded from automatic replay.</summary>
public sealed record RetryExclusionConfig
{
    /// <summary>Gets or sets exact ToolHarness owner names.</summary>
    public ImmutableArray<string> Harnesses { get; init; } = [];

    /// <summary>Gets or sets exact model-facing function names.</summary>
    public ImmutableArray<string> Functions { get; init; } = [];

    /// <summary>Gets or sets exact function action selectors.</summary>
    public ImmutableArray<ActionRetryExclusion> Actions { get; init; } = [];
}

/// <summary>Identifies one exact function action excluded from automatic replay.</summary>
public sealed record ActionRetryExclusion
{
    /// <summary>Gets or sets the exact model-facing function name.</summary>
    public string Function { get; init; } = string.Empty;

    /// <summary>Gets or sets the exact validated action discriminator.</summary>
    public string Action { get; init; } = string.Empty;
}

/// <summary>Configuration for canonical thread compaction.</summary>
public sealed record CompactionConfig
{
    /// <summary>
    /// Gets the automatic compaction policy. Null (the default) means no automatic compaction. A run may replace the policy
    /// as a whole, or give null to turn it off for that run.
    /// </summary>
    [RunOverridable] public AutomaticCompactionPolicy? Automatic { get; init; }

    /// <summary>Gets the compaction applied to a forked thread. Definition only: forks apply no run configuration.</summary>
    public CompactionSpecification? ForkCompaction { get; init; }
}

/// <summary>
/// The run-time overrides of <see cref="CompactionConfig"/>; every member is generated from the record's <c>[RunOverridable]</c> settings.
/// This declaration exists only so the source-generated JSON contexts of this assembly can see the type; they cannot see generated code.
/// </summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<CompactionConfigOverrides>))]
public sealed partial record CompactionConfigOverrides;

/// <summary>Combines an agent's compaction settings with a run's overrides.</summary>
internal static class CompactionSettings
{
    /// <summary>The effective settings: the run's overrides applied over the agent's value (library defaults when the agent has none).</summary>
    internal static CompactionConfig Resolve(CompactionConfigOverrides? run, CompactionConfig? agent, string path = "RunConfig.Compaction")
        => run is null ? agent ?? new CompactionConfig() : run.Apply(agent ?? new CompactionConfig(), path);

    /// <summary>The automatic policy a run layer gives, or null when it gives none or gives null.</summary>
    internal static AutomaticCompactionPolicy? Automatic(CompactionConfigOverrides? layer)
        => layer is { Automatic.IsSpecified: true } ? layer.Automatic.Value : null;

    /// <summary>Combines two run layers; <paramref name="higher"/> wins member by member, and either may be absent.</summary>
    internal static CompactionConfigOverrides? Layer(CompactionConfigOverrides? lower, CompactionConfigOverrides? higher,
        string lowerLayer = "the lower layer", string higherLayer = "the higher layer")
        => lower is null ? higher : higher is null ? lower
            : CompactionConfigOverrides.Layer(lower, higher, lowerLayer, higherLayer, "Compaction");
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(TurnCountCompactionTrigger), "turnCount")]
[JsonDerivedType(typeof(InputTokenCompactionTrigger), "inputTokens")]
[JsonDerivedType(typeof(ContextPercentageCompactionTrigger), "contextPercentage")]
public abstract record CompactionTrigger;

public sealed record TurnCountCompactionTrigger(int Turns) : CompactionTrigger;

public sealed record InputTokenCompactionTrigger(long InputTokens) : CompactionTrigger;

/// <summary>
/// Fires when the whole next request reaches <paramref name="Percentage"/> of the usable input budget of the model
/// the request is sent to. The policy holds no model limits: the budget is resolved per iteration from the model
/// catalog (proposal 038, Model budget), so one policy serves every model, run, and subagent.
/// </summary>
/// <param name="Percentage">The fraction of the usable input budget, greater than zero and less than one.</param>
/// <remarks>
/// When the model's limits are unknown the trigger cannot fire and
/// <see cref="AutomaticCompactionPolicy.WhenLimitsUnknown"/> applies instead.
/// </remarks>
public sealed record ContextPercentageCompactionTrigger(double Percentage) : CompactionTrigger;

/// <summary>Where automatic compaction stops reducing history once it has fired.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(ContextPercentageCompactionTarget), "contextPercentage")]
public abstract record CompactionTarget;

/// <summary>A target expressed as a fraction of the current request's usable input budget.</summary>
/// <param name="Percentage">The fraction of the usable input budget, greater than zero and less than one.</param>
public sealed record ContextPercentageCompactionTarget(double Percentage) : CompactionTarget;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(CompactAtCurrentHead), "currentHead")]
[JsonDerivedType(typeof(CompactAtMessage), "message")]
[JsonDerivedType(typeof(CompactAtTurn), "turn")]
public abstract record CompactionPoint;

public sealed record CompactAtCurrentHead : CompactionPoint;

public sealed record CompactAtMessage(string MessageId) : CompactionPoint;

public sealed record CompactAtTurn(string TurnId) : CompactionPoint;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(PreserveNoPreviousHistory), "none")]
[JsonDerivedType(typeof(PreservePreviousTurns), "previousTurns")]
[JsonDerivedType(typeof(PreservePreviousUserMessages), "previousUserMessages")]
public abstract record CompactionPreservation;

public sealed record PreserveNoPreviousHistory : CompactionPreservation;

/// <summary>
/// Keeps the last <paramref name="Count"/> complete turns untouched.
/// </summary>
/// <param name="Count">How many finished turns to keep.</param>
/// <param name="RecentToolCallGroups">
/// For a turn still in progress (the agent has not yet given its final answer): how many of its newest tool-call
/// groups are kept when its older groups are compacted. A group is a tool call with its result and is never split.
/// Default 4; 0 allows every tool-call group of the running turn to be compacted.
/// </param>
public sealed record PreservePreviousTurns(
    int Count,
    int RecentToolCallGroups = PreservePreviousTurns.DefaultRecentToolCallGroups) : CompactionPreservation
{
    /// <summary>The default number of newest tool-call groups of an in-progress turn that compaction keeps.</summary>
    public const int DefaultRecentToolCallGroups = 4;
}

public sealed record PreservePreviousUserMessages(
    PreviousHistoryLimit Limit) : CompactionPreservation;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(PreviousItemCountLimit), "count")]
[JsonDerivedType(typeof(PreviousTokenBudgetLimit), "tokenBudget")]
public abstract record PreviousHistoryLimit;

public sealed record PreviousItemCountLimit(int Count) : PreviousHistoryLimit;

public sealed record PreviousTokenBudgetLimit(long Tokens) : PreviousHistoryLimit;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(RemovalCompaction), "removal")]
[JsonDerivedType(typeof(SummarizingCompaction), "summarizing")]
public abstract record CompactionStrategy;

public sealed record RemovalCompaction : CompactionStrategy;

public sealed record SummarizingCompaction : CompactionStrategy
{
    /// <summary>
    /// Gets the optional Chat-family override used by the summarizer. When omitted,
    /// summarization leases the current run's resolved primary Chat client.
    /// </summary>
    public ChatClientConfig? Summarizer { get; init; }

    /// <summary>Gets optional instructions replacing the framework handoff prompt.</summary>
    public string? Instructions { get; init; }

    /// <summary>Gets the selection and size limits for inert summarizer evidence; stored history is unaffected.</summary>
    public CompactionEvidenceOptions Evidence { get; init; } = new();
}

/// <summary>Controls which tool evidence reaches the summarizer and bounds its textual request.</summary>
public sealed record CompactionEvidenceOptions
{
    /// <summary>Gets whether tool names and arguments are included as text. Defaults to true.</summary>
    public bool IncludeToolCalls { get; init; } = true;

    /// <summary>Gets whether tool result payloads are included as text. Defaults to true.</summary>
    public bool IncludeToolResults { get; init; } = true;

    /// <summary>Gets whether explicit error content and tool-result exception messages are included. Defaults to true.</summary>
    public bool IncludeErrors { get; init; } = true;

    /// <summary>Gets the maximum characters per content part, including truncation markers. Must be at least 256.</summary>
    public int MaxContentCharacters { get; init; } = 4_000;

    /// <summary>Gets the total evidence character budget. Must be at least 1,024; newer messages take priority.</summary>
    /// <remarks>This is not a token limit and excludes the separate summarization instruction.</remarks>
    public int MaxEvidenceCharacters { get; init; } = 128_000;
}

[WholeValue]
public sealed record CompactionSpecification
{
    public required CompactionPoint Point { get; init; }
    public CompactionPreservation Preservation { get; init; } = new PreserveNoPreviousHistory();

    /// <summary>Gets the optional deterministic tool-result stage that runs before the strategy (038 'Tool results').</summary>
    public ToolResultReduction? ToolResults { get; init; }

    public required CompactionStrategy Strategy { get; init; }
}

[WholeValue]
public sealed record AutomaticCompactionPolicy
{
    public required CompactionTrigger Trigger { get; init; }

    /// <summary>
    /// Gets the trigger that applies when the model's limits are unknown and <see cref="Trigger"/> is a percentage.
    /// It must be a turn-count or absolute-token trigger. Configuration validation requires it whenever a
    /// percentage trigger or target is configured (proposal 059).
    /// </summary>
    public CompactionTrigger? WhenLimitsUnknown { get; init; }

    /// <summary>
    /// Gets where compaction stops reducing history. Automatic compaction selects the oldest eligible groups until
    /// the projected request is at or below the target. With none, everything outside the protected tail is
    /// compacted. A percentage target is a fraction of the iteration model's usable input budget; when that is
    /// unknown the target does not apply.
    /// </summary>
    public CompactionTarget? Target { get; init; }

    public required CompactionSpecification Compaction { get; init; }
    public CompactionContinuation Continuation { get; init; } = CompactionContinuation.Continue;

    /// <summary>Gets how a failed automatic compaction affects the run. Defaults to continuing with the history unchanged.</summary>
    public CompactionFailurePolicy OnFailure { get; init; } = CompactionFailurePolicy.Continue;
}

/// <summary>Decides whether a failed automatic compaction aborts the run.</summary>
/// <remarks>Explicit and fork compaction always fail; this applies only to automatic compaction.</remarks>
public enum CompactionFailurePolicy
{
    /// <summary>History is left untouched, a Failed event is emitted, and the run proceeds uncompacted.</summary>
    Continue,

    /// <summary>The run fails with the compaction error after the Failed event is emitted.</summary>
    Fail
}

/// <summary>Options for an explicit thread compaction command.</summary>
public sealed record ThreadCompactionRequest
{
    public required CompactionSpecification Compaction { get; init; }
    public CompactionContinuation Continuation { get; init; } = CompactionContinuation.StopAfterCompaction;
}

/// <summary>
/// Behavior when compaction is triggered.
/// Controls whether the agent continues immediately or stops for user confirmation.
/// </summary>
public enum CompactionContinuation
{
    /// <summary>
    /// Continue immediately after compaction (default).
    /// Compaction happens transparently without interrupting the agent flow.
    /// Use when: Compaction is an implementation detail, users don't need to know.
    /// </summary>
    Continue,

    /// <summary>
    /// Stop execution after compaction without treating the stop as an error or user confirmation gate.
    /// Use for explicit compaction operations that should compact existing history and then end the run
    /// before a model call.
    /// </summary>
    StopAfterCompaction
}




/// <summary>
/// Configuration for agentic loop safety controls to prevent runaway execution.
/// </summary>
public sealed record AgenticLoopConfig
{
    /// <summary>
    /// Maximum duration for a single turn before timeout. Null means no deadline.
    /// </summary>
    public TimeSpan? MaxTurnDuration { get; init; }

    /// <summary>
    /// Maximum number of functions to execute in parallel (default: null = unlimited).
    /// Useful for limiting resource consumption when functions are CPU-intensive,
    /// respecting external API rate limits, or matching database connection pool sizes.
    /// </summary>
    public int? MaxParallelFunctions { get; init; } = null;

    /// <summary>
    /// Controls behavior when the LLM requests a function that isn't available.
    /// When false (default): Creates a "function not found" error message and continues the agentic loop.
    /// When true: Terminates the agentic loop immediately and returns control to the caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Setting this to false (default) allows the LLM to recover from hallucinated functions by seeing
    /// the error and trying different approaches. This is useful for normal single-agent scenarios.
    /// </para>
    /// <para>
    /// Setting this to true is useful for multi-agent handoff scenarios where an unknown function request
    /// might indicate that the current agent should transfer control to another agent that has that function.
    /// When the loop terminates, the caller receives the function call request and can route it appropriately.
    /// </para>
    /// <para>
    /// Note: Functions that are known (via ChatOptions.Tools or the runtime server-tool list) but aren't
    /// AIFunction instances (e.g., AIFunctionDeclaration only) will also cause termination regardless of
    /// this setting, as they cannot be invoked by the agent.
    /// </para>
    /// </remarks>
    public bool TerminateOnUnknownCalls { get; init; } = false;
}

/// <summary>
/// Configuration for tool selection behavior.
/// FFI-friendly: Uses primitives (strings) instead of complex types for cross-language compatibility.
/// </summary>
public sealed record ToolSelectionConfig
{
    /// <summary>
    /// Tool selection mode: "Auto" (LLM decides), "None" (no tools), "RequireAny" (must call at least one), or "RequireSpecific" (must call the named function).
    /// Default is "Auto".
    /// </summary>
    public string ToolMode { get; init; } = "Auto";

    /// <summary>
    /// Required function name when ToolMode = "RequireSpecific".
    /// Ignored for other modes.
    /// </summary>
    public string? RequiredFunctionName { get; init; }
}

/// <summary>
/// Controls how a recovered container interaction is represented in durable turn history.
/// </summary>
public enum ContainerRecoveryHistoryMode
{
    /// <summary>Preserves the recovered call and its post-recovery result exactly as recorded.</summary>
    Preserve,

    /// <summary>Rewrites the recovered interaction as the ideal container activation sequence.</summary>
    Rewrite
}

/// <summary>
/// Configuration for Collapsing feature.
/// Controls hierarchical organization of functions to reduce token usage.
/// </summary>
public sealed record CollapsingConfig
{
    /// <summary>
    /// Enable Collapsing for C# ToolHarnesses. When true, ToolHarness functions are hidden behind container functions.
    /// Default: true (enabled - ToolHarnesses with [Collapse] attribute are collapsed).
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Enable Collapsing for Client (AGUI) tools. When true, all Client tools are grouped in a ClientTools container.
    /// Client tools are human-in-the-loop tools executed by the UI.
    /// Default: false (Client tools always visible).
    /// </summary>
    public bool CollapseClientTools { get; init; } = false;

    /// <summary>
    /// Maximum number of function names to include in auto-generated container descriptions.
    /// For template descriptions like "MCP Server 'filesystem'. Contains 15 functions: ReadFile, WriteFile, ..."
    /// Default: 10.
    /// </summary>
    public int MaxFunctionNamesInDescription { get; init; } = 10;

    /// <summary>
    /// WhetherSystemPrompt injections persist across message turns.
    /// Default: false (instructions cleared at end of each message turn for clean prompts).
    ///
    /// Set to true if you need container instructions to remain in system prompt even after
    /// the message turn ends. WARNING: Can cause prompt bloat in long conversations.
    /// </summary>
    [RunOverridable] public bool PersistSystemPromptInjections { get; init; } = false;

    /// <summary>
    /// Enable automatic error recovery for [Collapse] containers (Container Transparency V2).
    /// When true, hidden child calls, qualified function names, and container activations with
    /// unexpected arguments can automatically expand the appropriate parent container.
    /// This allows smaller models to work seamlessly without understanding container mechanics.
    /// Default: true (enabled).
    /// </summary>
    [RunOverridable] public bool EnableErrorRecovery { get; init; } = true;

    /// <summary>
    /// Controls whether recovered calls and results are preserved or rewritten in durable turn history.
    /// Default: <see cref="ContainerRecoveryHistoryMode.Rewrite"/> for compatibility with the existing
    /// reinforcement behavior.
    /// </summary>
    [RunOverridable] public ContainerRecoveryHistoryMode RecoveryHistoryMode { get; init; }
        = ContainerRecoveryHistoryMode.Rewrite;

    /// <summary>
    /// Whether ToolHarness activation and recovered interactions are hidden from later model iterations
    /// in the same message turn. Disabling this together with
    /// <see cref="RecoveryHistoryMode"/> set to <see cref="ContainerRecoveryHistoryMode.Preserve"/>
    /// keeps conversation messages append-only for better prompt-prefix reuse. The complete model request
    /// can still change because tool visibility and injected instructions are dynamic. Default: true for
    /// compatibility with existing immediate-transparency behavior.
    /// </summary>
    [RunOverridable] public bool HideToolHarnessInteractionsWithinTurn { get; init; } = true;

    /// <summary>
    /// Optional post-expansion instructions for specific MCP servers.
    /// Key = MCP server name (e.g., "filesystem", "github")
    /// Value = Instructions shown to the agent after that server's container is expanded.
    /// Example: { "filesystem", "IMPORTANT: Always use absolute paths. Check FileExists before operations." }
    /// </summary>
    [RunOverridable] public ImmutableDictionary<string, string>? McpServerInstructions { get; init; }

    /// <summary>
    /// Optional post-expansion instructions for Client tools container.
    /// Shown to the agent after expanding the ClientTools container.
    /// Example: "These tools interact with the user. Use ConfirmAction for destructive operations."
    /// </summary>
    [RunOverridable] public string? ClientToolsInstructions { get; init; }

    /// <summary>
    /// List of toolharness names that should never be collapsed, even if they have containers.
    /// This is a runtime override that works even if the toolharness was compiled with collapse support.
    /// Use this to force specific toolHarnesses to always show their functions directly.
    /// Names are matched ignoring case. Definition only: the tool catalog is grouped once, when the agent is built.
    /// Example: <c>["MathToolHarness", "CoreTools"]</c>
    /// </summary>
    public ImmutableArray<string> NeverCollapse { get; init; } = [];

    /// <summary>
    /// Function declaration selectors that must remain directly visible when their
    /// parent containers are visible. Accepts OwnerHarnessIdentity-qualified
    /// selectors and collision-free ToolHarnessName.MemberName shorthand.
    /// Names are matched ignoring case. A run that gives a list replaces the agent's.
    /// </summary>
    [RunOverridable] public ImmutableArray<string> NeverCollapseFunctions { get; init; } = [];
}

/// <summary>
/// The run-time overrides of <see cref="CollapsingConfig"/>; every member is generated from the record's <c>[RunOverridable]</c> settings.
/// This declaration exists only so the source-generated JSON contexts of this assembly can see the type; they cannot see generated code.
/// </summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<CollapsingConfigOverrides>))]
public sealed partial record CollapsingConfigOverrides;

/// <summary>Combines an agent's collapsing settings with a run's overrides.</summary>
internal static class CollapsingSettings
{
    /// <summary>The effective settings: the run's overrides applied over the agent's value.</summary>
    internal static CollapsingConfig Resolve(CollapsingConfigOverrides? run, CollapsingConfig? agent, string path = "RunConfig.Collapsing")
        => run is null ? agent ?? new CollapsingConfig() : run.Apply(agent ?? new CollapsingConfig(), path);

    /// <summary>Combines two run layers; <paramref name="higher"/> wins member by member, and either may be absent.</summary>
    internal static CollapsingConfigOverrides? Layer(CollapsingConfigOverrides? lower, CollapsingConfigOverrides? higher,
        string lowerLayer = "the lower layer", string higherLayer = "the higher layer")
        => lower is null ? higher : higher is null ? lower
            : CollapsingConfigOverrides.Layer(lower, higher, lowerLayer, higherLayer, "Collapsing");
}

/// <summary>
/// Configuration for agent system messages.
/// Allows customization of messages for internationalization, branding, or context-specific needs.
/// </summary>
public sealed record AgentMessagesConfig
{
    /// <summary>
    /// Message shown when the maximum iteration limit is reached.
    /// Placeholders: {maxIterations}
    /// Default: "Maximum iteration limit reached ({maxIterations} iterations). The agent was unable to complete the task within the allowed number of turns."
    /// </summary>
    public string MaxIterationsReached { get; init; } =
        "Maximum iteration limit reached ({maxIterations} iterations). The agent was unable to complete the task within the allowed number of turns.";

    /// <summary>
    /// Message shown when circuit breaker triggers due to repeated identical tool calls.
    /// Placeholders: {toolName}, {count}
    /// Default: "Circuit breaker triggered: '{toolName}' called {count} times with the same arguments. This may indicate the agent is stuck in a loop."
    /// </summary>
    public string CircuitBreakerTriggered { get; init; } =
        "Circuit breaker triggered: '{toolName}' called {count} times with the same arguments. This may indicate the agent is stuck in a loop.";

    /// <summary>
    /// Message shown when maximum consecutive errors is exceeded.
    /// Placeholders: {maxErrors}
    /// Default: "Exceeded maximum consecutive errors ({maxErrors}). The agent is unable to proceed due to repeated failures."
    /// </summary>
    public string MaxConsecutiveErrors { get; init; } =
        "Exceeded maximum consecutive errors ({maxErrors}). The agent is unable to proceed due to repeated failures.";

    /// <summary>
    /// Default message sent to LLM when a tool execution is denied by permission filter without a custom reason.
    /// This is used when user denies permission but doesn't provide a specific denial reason.
    /// Set to empty string if you want no message sent to LLM.
    /// Default: "Permission denied by user."
    /// </summary>
    public string PermissionDeniedDefault { get; init; } =
        "Permission denied by user.";

    /// <summary>
    /// Formats the max iterations message with the actual value.
    /// </summary>
    public string FormatMaxIterationsReached(int maxIterations)
    {
        return MaxIterationsReached.Replace("{maxIterations}", maxIterations.ToString());
    }

    /// <summary>
    /// Formats the circuit breaker message with tool name and count.
    /// </summary>
    public string FormatCircuitBreakerTriggered(string toolName, int count)
    {
        return CircuitBreakerTriggered
            .Replace("{toolName}", toolName)
            .Replace("{count}", count.ToString());
    }

    /// <summary>
    /// Formats the max consecutive errors message with the actual value.
    /// </summary>
    public string FormatMaxConsecutiveErrors(int maxErrors)
    {
        return MaxConsecutiveErrors.Replace("{maxErrors}", maxErrors.ToString());
    }
}


#endregion
