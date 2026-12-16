using System.Text.Json.Serialization;
using HPD.Agent.Providers;

namespace HPD.Agent.Hosting.Data;

/// <summary>
/// Partial update for the portable fields of an <see cref="AgentConfig"/>.
/// </summary>
/// <remarks>
/// Omitted or null properties remain unchanged. Supplied collections replace the
/// complete previous collection. Use <see cref="Clear"/> to clear nullable sections.
/// </remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class AgentConfigUpdate
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Name { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string SystemInstructions { get; init; } = null!;
    public int? MaxAgenticIterations { get; init; }
    public int? MaxSubAgentDepth { get; init; }
    public AgentBusyBehavior? WhenBusy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentShutdownOptions Shutdown { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentOperationRetentionPolicy OperationRetention { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentClientsConfig Clients { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Immutable.ImmutableArray<AgentProviderBackendProfile>? ProviderProfiles { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Immutable.ImmutableArray<AgentProviderFamilyDefault>? ProviderDefaults { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ValidationConfig Validation { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ErrorHandlingConfig ErrorHandling { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResilienceConfig Resilience { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrivacyConfig Privacy { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactionConfig Compaction { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolGraphConfig ToolGraph { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Goals.GoalConfig Goals { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Planning.PlanModeConfig PlanMode { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentPermissionsConfig Permissions { get; init; } = null!;
    public bool? EnableParentCommunication { get; init; }
    public bool? AllowUserQuestions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgenticLoopConfig AgenticLoop { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentMessagesConfig Messages { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolSelectionConfig ToolSelection { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CollapsingConfig Collapsing { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SkillRuntimeOptions Skills { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolOutputConfig ToolOutputs { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Immutable.ImmutableArray<ToolHarnessReference>? ToolHarnesses { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HPD.Agent.MCP.AgentMcpConfig Mcp { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Immutable.ImmutableArray<MiddlewareReference>? Middlewares { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ObservabilityConfig Observability { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VoiceConfig Voice { get; init; } = null!;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Middleware.Image.ImageHandlingConfig ImageHandling { get; init; } = null!;
    public bool? IncludeReasoningInModelHistory { get; init; }
    public bool? CoalesceDeltas { get; init; }

    /// <summary>
    /// Clears nullable sections by JSON property name.
    /// Supported names are <c>validation</c>, <c>errorHandling</c>,
    /// <c>resilience</c>, <c>privacy</c>, <c>compaction</c>, <c>goals</c>, <c>planMode</c>,
    /// <c>permissions</c>, <c>enableParentCommunication</c>, <c>agenticLoop</c>, <c>toolSelection</c>,
    /// <c>mcp</c>, <c>observability</c>, <c>backgroundResponses</c>, <c>audio</c>, <c>voice</c>, and <c>imageHandling</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Clear { get; init; } = null!;

    /// <summary>Creates a patch that replaces every portable field.</summary>
    public static AgentConfigUpdate From(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var clear = new List<string>();
        AddClear(clear, "validation", config.Validation);
        AddClear(clear, "errorHandling", config.ErrorHandling);
        AddClear(clear, "resilience", config.Resilience);
        AddClear(clear, "privacy", config.Privacy);
        AddClear(clear, "compaction", config.Compaction);
        AddClear(clear, "toolGraph", config.ToolGraph);
        AddClear(clear, "goals", config.Goals);
        AddClear(clear, "planMode", config.PlanMode);
        AddClear(clear, "permissions", config.Permissions);
        if (config.EnableParentCommunication is null)
            clear.Add("enableParentCommunication");
        AddClear(clear, "agenticLoop", config.AgenticLoop);
        AddClear(clear, "toolSelection", config.ToolSelection);
        AddClear(clear, "mcp", config.Mcp);
        AddClear(clear, "observability", config.Observability);
        AddClear(clear, "voice", config.Voice);
        AddClear(clear, "imageHandling", config.ImageHandling);

        return new AgentConfigUpdate
        {
            Name = config.Name,
            SystemInstructions = config.SystemInstructions,
            MaxAgenticIterations = config.MaxAgenticIterations,
            MaxSubAgentDepth = config.MaxSubAgentDepth,
            WhenBusy = config.WhenBusy,
            Shutdown = config.Shutdown,
            OperationRetention = config.OperationRetention,
            Clients = config.Clients,
            ProviderProfiles = config.ProviderProfiles,
            ProviderDefaults = config.ProviderDefaults,
            Validation = config.Validation!,
            ErrorHandling = config.ErrorHandling!,
            Resilience = config.Resilience!,
            Privacy = config.Privacy!,
            Compaction = config.Compaction!,
            ToolGraph = config.ToolGraph!,
            Goals = config.Goals!,
            PlanMode = config.PlanMode!,
            Permissions = config.Permissions!,
            EnableParentCommunication = config.EnableParentCommunication,
            AllowUserQuestions = config.AllowUserQuestions,
            AgenticLoop = config.AgenticLoop!,
            Messages = config.Messages,
            ToolSelection = config.ToolSelection!,
            Collapsing = config.Collapsing,
            Skills = config.Skills,
            ToolOutputs = config.ToolOutputs,
            ToolHarnesses = config.ToolHarnesses,
            Mcp = config.Mcp!,
            Middlewares = config.Middlewares,
            Observability = config.Observability!,
            Voice = config.Voice!,
            ImageHandling = config.ImageHandling!,
            IncludeReasoningInModelHistory = config.IncludeReasoningInModelHistory,
            CoalesceDeltas = config.CoalesceDeltas,
            Clear = clear
        };
    }

    /// <summary>Applies the patch to <paramref name="config"/>, a detached definition snapshot it mutates and returns.</summary>
    internal AgentConfig ApplyTo(AgentConfig config, List<string> errors)
    {

        foreach (var field in Clear ?? [])
        {
            switch (field)
            {
                case "validation": config = config with { Validation = null }; break;
                case "errorHandling": config = config with { ErrorHandling = null }; break;
                case "resilience": config = config with { Resilience = null }; break;
                case "privacy": config = config with { Privacy = null }; break;
                case "compaction": config = config with { Compaction = null }; break;
                case "toolGraph": config = config with { ToolGraph = null }; break;
                case "goals": config = config with { Goals = null }; break;
                case "planMode": config = config with { PlanMode = null }; break;
                case "permissions": config = config with { Permissions = null }; break;
                case "enableParentCommunication": config = config with { EnableParentCommunication = null }; break;
                case "agenticLoop": config = config with { AgenticLoop = null }; break;
                case "toolSelection": config = config with { ToolSelection = null }; break;
                case "mcp": config = config with { Mcp = null }; break;
                case "observability": config = config with { Observability = null }; break;
                case "voice": config = config with { Voice = null }; break;
                case "imageHandling": config = config with { ImageHandling = null }; break;
                default:
                    errors.Add($"clear contains unsupported or non-nullable field '{field}'.");
                    break;
            }
        }

        if (Name is not null) config = config with { Name = Name };
        if (SystemInstructions is not null) config = config with { SystemInstructions = SystemInstructions };
        if (MaxAgenticIterations is { } maxAgenticIterations)
            config = config with { MaxAgenticIterations = maxAgenticIterations };
        if (MaxSubAgentDepth is { } maxSubAgentDepth)
            config = config with { MaxSubAgentDepth = maxSubAgentDepth };
        if (WhenBusy is { } whenBusy)
            config = config with { WhenBusy = whenBusy };
        if (Shutdown is not null) config = config with { Shutdown = Shutdown };
        if (OperationRetention is not null) config = config with { OperationRetention = OperationRetention };
        if (Clients is not null) config = config with { Clients = Clients };
        if (ProviderProfiles is { } providerprofiles) config = config with { ProviderProfiles = providerprofiles };
        if (ProviderDefaults is { } providerdefaults) config = config with { ProviderDefaults = providerdefaults };
        if (Validation is not null) config = config with { Validation = Validation };
        if (ErrorHandling is not null) config = config with { ErrorHandling = ErrorHandling };
        if (Resilience is not null) config = config with { Resilience = Resilience };
        if (Privacy is not null) config = config with { Privacy = Privacy };
        if (Compaction is not null) config = config with { Compaction = Compaction };
        if (ToolGraph is not null) config = config with { ToolGraph = ToolGraph };
        if (Goals is not null) config = config with { Goals = Goals };
        if (PlanMode is not null) config = config with { PlanMode = PlanMode };
        if (Permissions is not null) config = config with { Permissions = Permissions };
        if (EnableParentCommunication is { } enableParentCommunication)
            config = config with { EnableParentCommunication = enableParentCommunication };
        if (AllowUserQuestions is { } allowUserQuestions)
            config = config with { AllowUserQuestions = allowUserQuestions };
        if (AgenticLoop is not null) config = config with { AgenticLoop = AgenticLoop };
        if (Messages is not null) config = config with { Messages = Messages };
        if (ToolSelection is not null) config = config with { ToolSelection = ToolSelection };
        if (Collapsing is not null) config = config with { Collapsing = Collapsing };
        if (Skills is not null) config = config with { Skills = Skills };
        if (ToolOutputs is not null) config = config with { ToolOutputs = ToolOutputs };
        if (ToolHarnesses is { } toolharnesses) config = config with { ToolHarnesses = toolharnesses };
        if (Mcp is not null) config = config with { Mcp = Mcp };
        if (Middlewares is { } middlewares) config = config with { Middlewares = middlewares };
        if (Observability is not null) config = config with { Observability = Observability };
        if (Voice is not null) config = config with { Voice = Voice };
        if (ImageHandling is not null) config = config with { ImageHandling = ImageHandling };
        if (IncludeReasoningInModelHistory is { } includeReasoning)
            config = config with { IncludeReasoningInModelHistory = includeReasoning };
        if (CoalesceDeltas is { } coalesceDeltas)
            config = config with { CoalesceDeltas = coalesceDeltas };

        return config;
    }

    private static void AddClear(List<string> fields, string name, object? value)
    {
        if (value is null)
            fields.Add(name);
    }
}
