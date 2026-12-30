using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Serialization;

namespace HPD.Agent;

/// <summary>
/// Explicit portable application defaults for every further descendant, independent of model propagation. A descendant receives
/// them as a run layer: the sections here are layered, reset and refused exactly as the same sections of a run are, and
/// <see cref="Resets"/> are absolute pointers (<c>/toolOutputs/maxInlineResultBytes</c>) with the same meaning as in a run.
/// </summary>
/// <remarks>
/// Every setting section of a run, and the harness and middleware entries, are carried here except <c>clients</c>, whose descendant reach is chosen by propagation scopes and
/// client inheritance. Process-local members (an additional tool, shared context keys) have no wire form and are refused.
/// </remarks>
public sealed record SubAgentRunDefaults
{
    public bool AllowUserQuestions { get; set; }
    public List<HarnessRunOverride> Harnesses { get; set; } = [];
    public List<MiddlewareRunOverride> Middlewares { get; set; } = [];
    [JsonConverter(typeof(RunSettingsJsonConverter<ToolOutputSettings>))]
    public ToolOutputSettings? ToolOutputs { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<ToolInputSettings>))]
    public ToolInputSettings? ToolInputs { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<AgentContextSettings>))]
    public AgentContextSettings? Context { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<CollapsingSettings>))]
    public CollapsingSettings? Collapsing { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<EnvironmentSettings>))]
    public EnvironmentSettings? Environment { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<ToolGraphSettings>))]
    public ToolGraphSettings? ToolGraph { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<CompactionSettings>))]
    public CompactionSettings? Compaction { get; set; }
    public CompactionSpecification? HandoffCompaction { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<AgentSecuritySettings>))]
    public AgentSecuritySettings? Security { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<VoiceSettings>))]
    public VoiceSettings? Voice { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<SystemInstructionsSettings>))]
    public SystemInstructionsSettings? SystemInstructions { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<AgentToolsSettings>))]
    public AgentToolsSettings? Tools { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<StreamingSettings>))]
    public StreamingSettings? Streaming { get; set; }
    [JsonConverter(typeof(RunSettingsJsonConverter<Goals.GoalSettings>))]
    public Goals.GoalSettings? Goals { get; set; }

    /// <summary>Gets or sets the absolute reset pointers of these defaults, as <see cref="AgentRunConfig.Resets"/> names them for a run.</summary>
    public List<string>? Resets { get; set; }

    /// <summary>The setting sections declared by libraries outside core, by section name. See <see cref="AgentSettingsSections"/>.</summary>
    internal SettingsEntries ExtensionSettings { get; set; } = SettingsEntries.Empty;

    /// <summary>The JSON view of <see cref="ExtensionSettings"/>: a member no core property maps is read by the run section of that name.</summary>
    [JsonExtensionData, JsonInclude]
    internal ExtensionSettingsJson ExtensionSettingsWire
    {
        get => new(() => ExtensionSettings, entries => ExtensionSettings = entries, run: true);
        set { }
    }

    internal SubAgentRunDefaults Snapshot()
    {
        SubAgentCompactionConfiguration.Validate(HandoffCompaction);
        SubAgentCompactionConfiguration.Validate(Compaction?.Automatic?.Compaction);
        RunSections.ValidateDefaults(this);
        return JsonSerializer.Deserialize(JsonSerializer.Serialize(this,
            AgentEventJsonContext.Default.SubAgentRunDefaults), AgentEventJsonContext.Default.SubAgentRunDefaults)!;
    }

    /// <summary>Layers <paramref name="higher"/> over these defaults: every section by its rules, the rest by what the higher one says.</summary>
    internal SubAgentRunDefaults Layer(SubAgentRunDefaults higher)
    {
        var lower = Snapshot();
        higher = higher.Snapshot();
        var layers = RunSections.FromDefaults(lower);
        RunSections.Compose(layers, RunSections.FromDefaults(higher));
        var result = new SubAgentRunDefaults
        {
            AllowUserQuestions = higher.AllowUserQuestions || lower.AllowUserQuestions,
            Harnesses = ComponentRunEntries.Compose(lower.Harnesses, higher.Harnesses),
            Middlewares = ComponentRunEntries.Compose(lower.Middlewares, higher.Middlewares),
            HandoffCompaction = higher.HandoffCompaction ?? lower.HandoffCompaction
        };
        RunSections.ToDefaults(layers, result);
        return result;
    }

    internal SubAgentRunConfig CreateRun()
    {
        var copy = Snapshot();
        var run = new SubAgentRunConfig
        {
            AllowUserQuestions = copy.AllowUserQuestions,
            Harnesses = copy.Harnesses.Select(static value => value.Capture()).ToList(),
            Middlewares = copy.Middlewares.Select(static value => value.Capture()).ToList(),
            HandoffCompaction = copy.HandoffCompaction,
            DescendantDefaults = copy
        };
        RunSections.CopyAll(RunSections.FromDefaults(copy), run);
        return run;
    }
}
