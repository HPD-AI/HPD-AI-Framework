// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.StructuredOutput;

namespace HPD.Agent;

/// <summary>
/// Selects the model transport used for an agent run. A run uses the first one set: the run's
/// <see cref="ClientsSettings.Transport"/>, the agent's, the runtime default
/// (<see cref="AgentRuntimeBuilder.WithDefaultTransport"/>), then <see cref="Chat"/>. A configured realtime client
/// does not select <see cref="Realtime"/> by itself.
/// </summary>
/// <remarks>JSON writes the names <c>"chat"</c> and <c>"realtime"</c>; any other value, numbers included, is refused.</remarks>
[JsonConverter(typeof(AgentModelTransportModeJsonConverter))]
public enum AgentModelTransportMode
{
    /// <summary>
    /// Use the normal chat client model turn.
    /// </summary>
    Chat = 0,

    /// <summary>
    /// Use the native realtime client model turn.
    /// </summary>
    Realtime = 1
}

/// <summary>Reads and writes <see cref="AgentModelTransportMode"/> as its camel-case name and refuses numbers.</summary>
public sealed class AgentModelTransportModeJsonConverter : JsonStringEnumConverter<AgentModelTransportMode>
{
    /// <summary>Creates the closed string converter.</summary>
    public AgentModelTransportModeJsonConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Controls approval middleware for an agent run.</summary>
public enum AgentApprovalPolicy
{
    /// <summary>Request approval for operations classified as protected.</summary>
    ReviewProtectedActions = 0,

    /// <summary>Approve protected operations without prompting.</summary>
    AutoApprove = 1
}

/// <summary>Controls how a specialized client role obtains its family acquisition defaults.</summary>
public enum ClientFamilyInheritanceMode
{
    /// <summary>Layer role-specific values over the current run's resolved family.</summary>
    InheritResolved = 0,

    /// <summary>Use only role-owned selection and host fallback.</summary>
    UseOwn = 1,

    /// <summary>Use role-owned selection first and fall back to the resolved parent family.</summary>
    FallbackToParent = 2
}

/// <summary>Controls attempts to exceed the active sandbox grants.</summary>
public enum AgentSandboxEscapePolicy
{
    /// <summary>Request a user decision for a narrow additional capability.</summary>
    Ask = 0,

    /// <summary>Deny capabilities outside the active grants.</summary>
    Deny = 1
}

/// <summary>
/// The single C# options surface for one agent invocation.
/// </summary>
/// <remarks>
/// <para>
/// Portable properties form the serialized run document used by HTTP, generated
/// clients, durable subagents, and inference fingerprints. Runtime-only
/// properties carry executable host values for this invocation and are excluded
/// from that document. Internal snapshots capture those runtime values with
/// their applicable ownership and lifetime rules.
/// </para>
/// <para>
/// <b>Design Philosophy:</b>
/// AgentRunConfig provides per-invocation customization that doesn't require rebuilding the agent.
/// This enables scenarios like:
/// - Runtime provider switching (OpenAI → Claude → local)
/// - Per-request temperature/token adjustments
/// - Multi-tenant SaaS with different contexts per user
/// - A/B testing with different configurations
/// </para>
/// <para>
/// <b>Priority Rules:</b>
/// - Clients.Chat.Override > runtime Clients.Chat selection > agent Clients.Chat defaults
/// - SystemInstructions.Text > Config.SystemInstructions.Text (complete replacement)
/// - SystemInstructions.Append appends to resolved instructions
/// - ContextInstances > Builder-time contexts > Default context
/// </para>
/// </remarks>
public partial class AgentRunConfig
{
    /// <summary>Portable overrides for already registered harnesses.</summary>
    public List<HarnessRunOverride> Harnesses { get; set; } = [];

    /// <summary>Portable overrides for already registered global middleware, addressed by identity.</summary>
    public List<MiddlewareRunOverride> Middlewares { get; set; } = [];

    /// <summary>
    /// Gets or sets per-run native tool-output settings. A member left unset inherits the agent's value; a set member (including an
    /// explicit null) replaces it. <see cref="Resets"/> returns a member to the agent's value.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<ToolOutputSettings>))]
    public ToolOutputSettings? ToolOutputs { get; set; }

    /// <summary>
    /// Gets or sets how much of each tool's input schema the model is sent in this run. A tool this layer names takes the mode given here;
    /// the agent's entries for other tools are kept.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<ToolInputSettings>))]
    public ToolInputSettings? ToolInputs { get; set; }

    /// <summary>
    /// Gets or sets absolute RFC 6901 pointers that return run settings to the agent's value, for example
    /// <c>/toolOutputs/maxInlineResultBytes</c> or <c>/voice/turn/completeSilence</c>. The first segment names a setting section
    /// (<c>toolOutputs</c>, <c>toolInputs</c>, <c>voice</c>, <c>compaction</c>, <c>collapsing</c>, <c>clients</c>, <c>systemInstructions</c>, <c>tools</c>, <c>context</c>, <c>streaming</c>, <c>security</c>, <c>goals</c> or <c>toolGraph</c>) and the rest names a member, at any depth of nested groups, or a
    /// whole group. A reset undoes any value a lower run layer set for that member; a layer cannot both set and reset one.
    /// </summary>
    public List<string>? Resets { get; set; }

    /// <summary>Runtime-only portable layers applied before <see cref="Harnesses"/>.</summary>
    [JsonIgnore]
    internal List<List<HarnessRunOverride>>? HarnessOverrideLayers { get; set; }

    /// <summary>Runtime-only diagnostic root for portable harness overrides.</summary>
    [JsonIgnore]
    internal string HarnessOverridePath { get; set; } = "harnesses";

    [JsonIgnore]
    internal HarnessExecutionConfiguration? HarnessConfiguration { get; set; }

    /// <summary>
    /// Per-run override for exposing the <c>AskUser</c> tool. When omitted, the agent default
    /// from <see cref="AgentConfig.AllowUserQuestions"/> is used. The tool must be enabled on
    /// the built agent before a run can expose it.
    /// </summary>
    public bool? AllowUserQuestions { get; set; }

    /// <summary>
    /// Per-run override for exposing the <c>Parent</c> tool to a controlled subagent.
    /// When omitted, the agent default from <see cref="AgentConfig.EnableParentCommunication"/>
    /// is used. A root execution never receives <c>Parent</c>, regardless of this setting.
    /// </summary>
    public bool? EnableParentCommunication { get; set; }

    /// <summary>
    /// This run's security controls. A member left unset inherits the agent's <see cref="AgentConfig.Security"/>; a set member replaces it
    /// (<see cref="AgentSecuritySettings.Approval"/>) or may only narrow it (the sandbox escape policy and the permission decisions).
    /// Whether a run from outside the host may loosen security is decided where the run enters, by <see cref="IRunSecurityLooseningAuthorizer"/>.
    /// <see cref="Resets"/> returns a member (<c>/security/approval</c>) to the agent's value, except a member that only narrows.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<AgentSecuritySettings>))]
    public AgentSecuritySettings? Security { get; set; }

    /// <summary>
    /// This run's provider client-family settings. A member left unset inherits the agent's <see cref="AgentConfig.Clients"/>; a set member
    /// replaces it, and each family (<c>Chat</c>, <c>TextToSpeech</c>, ...) is layered member by member, so a run can change the temperature
    /// without naming a provider. A family that names a provider starts fresh: nothing of the agent's endpoint, headers or payloads is carried to
    /// it. The code-supplied wrappers (<c>Middleware</c>) cannot be set in a run. <see cref="Resets"/> returns a member
    /// (<c>/clients/chat/temperature</c>) or a family (<c>/clients/chat</c>) to the agent's value.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<ClientsSettings>))]
    public ClientsSettings Clients { get; set; } = new();

    [JsonIgnore]
    internal SubAgentDeclarationCatalogPin? SubAgentCatalogPin { get; set; }

    /// <summary>
    /// Gets or sets this run's system instructions. <see cref="SystemInstructionsSettings.Text"/> replaces the agent's
    /// <see cref="AgentConfig.SystemInstructions"/>; <see cref="SystemInstructionsSettings.Append"/> adds text after the effective ones.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<SystemInstructionsSettings>))]
    public SystemInstructionsSettings? SystemInstructions { get; set; }

    /// <summary>Gets or sets this run's tool settings (client tools, tool mode, additional functions); a member left unset inherits the agent's <see cref="AgentConfig.Tools"/>.</summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<AgentToolsSettings>))]
    public AgentToolsSettings? Tools { get; set; }

    /// <summary>Gets or sets this run's context values. A run-only setting: the agent definition has none.</summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<AgentContextSettings>))]
    public AgentContextSettings? Context { get; set; }

    /// <summary>Gets or sets this run's streaming behavior; a member left unset inherits the agent's <see cref="AgentConfig.Streaming"/>.</summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<StreamingSettings>))]
    public StreamingSettings? Streaming { get; set; }

    /// <summary>
    /// Settings for packages whose tools run during this run. They stay in this process: a serialized run config does
    /// not carry them.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<IAgentFeatureRunConfig>? FeatureRunConfigs { get; set; }

    /// <summary>
    /// Runtime middleware to inject only for this run.
    /// Applied as outer middleware for this run: before configured middleware
    /// for Before* hooks and after configured middleware for After* hooks.
    /// Not JSON-serializable (for direct C# usage).
    /// Useful for temporary observability, monitoring, or custom logic.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<IAgentMiddleware>? RuntimeMiddleware { get; set; }

    /// <summary>
    /// Controls how DataContent attachments are uploaded: via provider-native HostedFileClient,
    /// framework IContentStore, or Auto (prefer hosted if available).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>UploadStrategy.Auto (default):</b>
    /// Intelligently routes uploads to HostedFileClient if the current provider supports it,
    /// otherwise falls back to IContentStore. Provides best-of-both-worlds behavior.
    /// </para>
    /// <para>
    /// <b>UploadStrategy.Hosted:</b>
    /// Forces upload through provider's HostedFileClient.
    /// Throws InvalidOperationException if provider doesn't support it.
    /// </para>
    /// <para>
    /// <b>UploadStrategy.Local:</b>
    /// Forces upload to IContentStore (local/framework-managed).
    /// Ignores provider capabilities.
    /// </para>
    /// <para>
    /// <b>Example:</b>
    /// <code>
    /// // Use Auto (default) — most flexible
    /// await agent.RunAsync("analyze this", attachments: images);
    ///
    /// // Force OpenAI's native Files API
    /// await agent.RunAsync("analyze", attachments: images,
    ///     runConfig: new AgentRunConfig { UploadStrategy = UploadStrategy.Hosted });
    ///
    /// // Force local storage for ephemeral sessions
    /// await agent.RunAsync("analyze", attachments: images,
    ///     runConfig: new AgentRunConfig { UploadStrategy = UploadStrategy.Local });
    /// </code>
    /// </para>
    /// </remarks>
    public UploadStrategy UploadStrategy { get; set; } = UploadStrategy.Auto;

    #region Voice

    /// <summary>
    /// This run's voice settings, such as reading one answer aloud. A member left unset inherits the agent's
    /// <see cref="AgentConfig.Voice"/>; a set member replaces it, and each nested group (<c>Turn</c>, <c>Output</c>, ...) is layered member by
    /// member. The greeting, its redial window and the approval time limit cannot be set in a run. <see cref="Resets"/> returns a member
    /// (<c>/voice/readAloud</c>, <c>/voice/turn/completeSilence</c>) or a group (<c>/voice/turn</c>) to the agent's value. Providers and the voice
    /// are overridden through <see cref="Clients"/>.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<VoiceSettings>))]
    public VoiceSettings? Voice { get; set; }

    #endregion

    #region Compaction

    /// <summary>
    /// Per-run compaction settings. Null, or <see cref="CompactionSettings.Automatic"/> left unset, means use the agent's configured automatic
    /// compaction; setting <see cref="CompactionSettings.Automatic"/> to a policy replaces it for the run, and to <see langword="null"/>
    /// turns automatic compaction off. <see cref="Resets"/> (<c>/compaction/automatic</c>) returns it to the agent's policy.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<CompactionSettings>))]
    public CompactionSettings? Compaction { get; set; }

    /// <summary>
    /// Optional Goal action restrictions and policy overrides for this execution. A member left unset inherits the agent's
    /// <see cref="AgentConfig.Goals"/>; only the tool access and the completion, blocker, continuation and accounting policy keys can be set in a run.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<Goals.GoalSettings>))]
    public Goals.GoalSettings? Goals { get; set; }

    #endregion

    #region Collapsing

    /// <summary>
    /// Gets or sets per-run settings for container recovery and model-visible history behavior. A member left unset inherits the
    /// agent's <see cref="AgentConfig.Collapsing"/> value; only the error-recovery, recovery-history, hide-interactions and
    /// never-collapse-functions members can be set in a run.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<CollapsingSettings>))]
    public CollapsingSettings? Collapsing { get; set; }

    #endregion

    #region Environment

    /// <summary>
    /// Gets or sets where this run works and the most it may use there. A <see cref="EnvironmentSettings.Name"/> or
    /// <see cref="EnvironmentSettings.Sandbox"/> wins over the agent's own <see cref="AgentConfig.Environment"/>, for this run and the work it
    /// starts; the session does not remember it, and files do not move. A subagent that names its own place keeps it; one that names none
    /// works where the run does, and <see cref="SubAgentRunConfig"/> can choose for either.
    /// </summary>
    /// <remarks>
    /// Only code can choose the place: a run configuration sent over the web API that names one is refused. Everything else here can only take
    /// away from what the agent's definition has, and is also gone for the subagents the run starts.
    /// </remarks>
    [JsonConverter(typeof(RunSettingsJsonConverter<EnvironmentSettings>))]
    public EnvironmentSettings? Environment { get; set; }

    /// <summary>Where the run works. The runtime sets it; before that it is where the run works that caused this one.</summary>
    [JsonIgnore]
    internal RunPlace? Place { get; set; }

    /// <summary>
    /// Whether the place in the agent's definition does not count: the run carries on for one that worked in <see cref="Place"/>, or its agent
    /// is a copy of the one that did, with that one's definition.
    /// </summary>
    [JsonIgnore]
    internal bool FollowsCaller { get; set; }

    #endregion

    #region Evaluation

    /// <summary>
    /// Whether the run is not evaluated live: its own <see cref="Evaluations"/> say so, or the run that caused it was not either. Everything the run
    /// causes keeps it, and nothing turns it on again.
    /// </summary>
    [JsonIgnore]
    internal bool EvaluationOff
    {
        get => field || Evaluations?.IsOff == true;
        set;
    }

    #endregion

    #region ToolGraph

    /// <summary>
    /// Gets or sets per-run overrides of the agent's ToolGraph limits. A member left unset inherits the agent's
    /// <see cref="AgentConfig.ToolGraph"/>; a run of an agent that does not use ToolGraph cannot set it.
    /// </summary>
    [JsonConverter(typeof(RunSettingsJsonConverter<ToolGraphSettings>))]
    public ToolGraphSettings? ToolGraph { get; set; }

    #endregion

    #region Structured Output

    /// <summary>
    /// Configuration for structured output mode.
    /// When set, enables RunStructuredAsync&lt;T&gt;() to emit typed response events.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Structured output allows agents to return strongly-typed responses instead of
    /// free-form text. Two modes are supported:
    /// </para>
    /// <list type="bullet">
    /// <item><b>native</b> (default): Uses provider's ResponseFormat with JSON schema. Supports streaming partials.</item>
    /// <item><b>tool</b>: Auto-generated output tool. Use when mixing structured output with regular tools.</item>
    /// </list>
    /// <para>
    /// <b>Example:</b>
    /// <code>
    /// var options = new AgentRunConfig
    /// {
    ///     StructuredOutput = new StructuredOutputOptions { Mode = "native" }
    /// };
    /// agent.On&lt;StructuredResultEvent&lt;Report&gt;&gt;(result =>
    /// {
    ///     Console.WriteLine(result.Value);
    /// });
    ///
    /// await agent.RunStructuredAsync&lt;Report&gt;("Generate the report.", runConfig: options);
    /// </code>
    /// </para>
    /// </remarks>
    public StructuredOutputOptions? StructuredOutput { get; set; }

    /// <summary>
    /// Runtime tools to add for this run only.
    /// Used internally by structured output tool mode.
    /// These are merged with the agent's configured tools during RunAsync.
    /// </summary>
    [JsonIgnore]
    internal List<AITool>? RuntimeTools { get; set; }

    /// <summary>
    /// Tool mode override for this run only.
    /// Used internally by structured output tool/union modes to force tool calling.
    /// When set, overrides the agent's configured ToolMode.
    /// </summary>
    [JsonIgnore]
    internal ChatToolMode? RuntimeToolMode { get; set; }

    #endregion

    /// <summary>Gets or sets package-owned evaluation policy for this run.</summary>
    /// <remarks>
    /// The value is runtime-only because evaluator and judge objects are executable
    /// dependencies. Public run capture calls <see cref="IAgentRunEvaluationConfig.Snapshot"/>
    /// so package-owned mutable configuration is not shared accidentally.
    /// </remarks>
    [JsonIgnore]
    public IAgentRunEvaluationConfig? Evaluations { get; set; }
}

/// <summary>Defines the runtime-only snapshot boundary for package-owned evaluation policy.</summary>
public interface IAgentRunEvaluationConfig
{
    /// <summary>Creates an owned evaluation configuration snapshot for one run.</summary>
    /// <returns>An independent snapshot suitable for the captured invocation.</returns>
    IAgentRunEvaluationConfig Snapshot();

    /// <summary>Gets whether the run is not evaluated live. That holds for everything the run causes too, such as its subagents.</summary>
    bool IsOff { get; }
}


/// <summary>Applies typed provider-specific options to one Chat operation.</summary>
public interface IChatRequestOptions
{
    /// <summary>Applies the provider-owned values to the final MEAI operation options.</summary>
    /// <param name="options">The final operation options being compiled.</param>
    void ApplyTo(ChatOptions options);
}

/// <summary>
/// Specifies the level of reasoning effort that should be applied when generating chat responses.
/// </summary>
/// <remarks>
/// This value suggests how much computational effort the model should put into reasoning.
/// Higher values may result in more thoughtful responses but with increased latency and token usage.
/// The specific interpretation and support for each level may vary between providers or even between models from the same provider.
/// </remarks>
public enum ReasoningEffort
{
    /// <summary>
    /// No reasoning effort.
    /// </summary>
    None = 0,

    /// <summary>
    /// Low reasoning effort. Minimal reasoning for faster responses.
    /// </summary>
    Low = 1,

    /// <summary>
    /// Medium reasoning effort. Balanced reasoning for most use cases.
    /// </summary>
    Medium = 2,

    /// <summary>
    /// High reasoning effort. Extensive reasoning for complex tasks.
    /// </summary>
    High = 3,

    /// <summary>
    /// Extra high reasoning effort. Maximum reasoning for the most demanding tasks.
    /// </summary>
    ExtraHigh = 4,
}

/// <summary>
/// Specifies how reasoning content should be included in the response.
/// </summary>
/// <remarks>
/// Some providers support including reasoning or thinking traces in the response.
/// This setting controls whether and how that reasoning content is exposed.
/// </remarks>
public enum ReasoningOutput
{
    /// <summary>
    /// No reasoning output. Do not include reasoning content in the response.
    /// </summary>
    None = 0,

    /// <summary>
    /// Summary reasoning output. Include a summary of the reasoning process.
    /// </summary>
    Summary = 1,

    /// <summary>
    /// Full reasoning output. Include all reasoning content in the response.
    /// </summary>
    Full = 2,
}

/// <summary>
/// Represents options for configuring reasoning behavior in chat requests.
/// Wrapper around Microsoft.Extensions.AI.ReasoningOptions for FFI-friendly usage.
/// </summary>
[SettingsValue]
[JsonConverter(typeof(SettingsJsonConverter<ReasoningOptions>))]
public sealed partial record ReasoningOptions
{
    /// <summary>
    /// Gets the level of reasoning effort to apply.
    /// </summary>
    public ReasoningEffort? Effort { get; init; }

    /// <summary>
    /// Gets how reasoning content should be included in the response.
    /// </summary>
    public ReasoningOutput? Output { get; init; }

    /// <summary>
    /// Converts to Microsoft.Extensions.AI.ReasoningOptions for internal use.
    /// </summary>
    internal Microsoft.Extensions.AI.ReasoningOptions ToMicrosoftReasoningOptions()
    {
        return new Microsoft.Extensions.AI.ReasoningOptions
        {
            Effort = Effort.HasValue ? (Microsoft.Extensions.AI.ReasoningEffort)Effort.Value : null,
            Output = Output.HasValue ? (Microsoft.Extensions.AI.ReasoningOutput)Output.Value : null,
        };
    }

    /// <summary>
    /// Creates from Microsoft.Extensions.AI.ReasoningOptions.
    /// </summary>
    internal static ReasoningOptions? FromMicrosoftReasoningOptions(Microsoft.Extensions.AI.ReasoningOptions? options)
    {
        if (options == null)
            return null;

        return new ReasoningOptions
        {
            Effort = options.Effort.HasValue ? (ReasoningEffort)options.Effort.Value : null,
            Output = options.Output.HasValue ? (ReasoningOutput)options.Output.Value : null,
        };
    }
}
