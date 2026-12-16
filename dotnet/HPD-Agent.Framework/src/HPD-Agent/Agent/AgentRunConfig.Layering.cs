namespace HPD.Agent;

public partial class AgentRunConfig
{
    /// <summary>
    /// Stacks run settings into a new configuration. Each concern is layered by its own generated <c>Layer</c>, so the rules are
    /// declared once on the settings records: a member a later layer gives is combined with the earlier one by its
    /// <see cref="Combine"/> rule (replace, append, narrow, subset) and a member it does not give keeps the earlier value; an
    /// explicit null clears a nullable member and a reset drops what lies beneath it. Provider settings are combined field by
    /// field, and a layer that changes a family's provider starts that family fresh. A layer that gives security replaces nothing
    /// by guessing: security is chosen by the layer that gives it. A <see cref="Combine.Narrow"/> or <see cref="Combine.Subset"/>
    /// member that a later layer would loosen is an error naming the member, the item and the layer. Harness and middleware
    /// overrides, feature run configurations, runtime middleware and runtime tools accumulate in layer order; the remaining
    /// runtime-only members and single-value settings (workspace, upload strategy, structured output, evaluations and the two
    /// bool settings) are taken from the last layer that gives them. The layers are not changed.
    /// </summary>
    /// <exception cref="AgentRunConfigurationException">A layer is invalid, or a later layer would loosen a narrowing member.</exception>
    public static AgentRunConfig Layer(params AgentRunConfig?[] layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var result = new AgentRunConfig();
        var index = 0;
        foreach (var layer in layers)
        {
            index++;
            if (layer is null)
                continue;
            Apply(result, AgentRunConfigSnapshot.Capture(layer, composition: null)!,
                index == 1 ? "the first run layer" : $"the run layers before layer {index}", $"run layer {index}");
        }

        return result;
    }

    private static void Apply(AgentRunConfig result, AgentRunConfig layer, string lowerName, string higherName)
    {
        // Settings concerns: the generated Layer of each type, so a rule is written once on its record.
        result.ToolOutputs = Both(result.ToolOutputs, layer.ToolOutputs, (lower, higher) => ToolOutputConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(ToolOutputs)));
        result.Voice = Both(result.Voice, layer.Voice, (lower, higher) => VoiceConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(Voice)));
        result.Compaction = Both(result.Compaction, layer.Compaction, (lower, higher) => CompactionConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(Compaction)));
        result.Collapsing = Both(result.Collapsing, layer.Collapsing, (lower, higher) => CollapsingConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(Collapsing)));
        // Credentials a lower layer inherited from a parent cannot be moved by a higher layer that names no provider of its own.
        foreach (var family in Enum.GetValues<Providers.ProviderClientFamily>())
            if (result.Clients.GetFamilyConfig(family) is { } below && layer.Clients.GetFamilyConfig(family) is { } above)
                Providers.EffectiveProviderClientConfigResolver.EnsureInheritedDestinationKept(family, below, above);
        result.Clients = AgentClientsConfigOverrides.Layer(result.Clients, layer.Clients, lowerName, higherName, nameof(Clients));
        result.SystemInstructions = Both(result.SystemInstructions, layer.SystemInstructions, (lower, higher) => SystemInstructionsSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(SystemInstructions)));
        result.Tools = Both(result.Tools, layer.Tools, (lower, higher) => AgentToolsSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Tools)));
        result.Context = Both(result.Context, layer.Context, (lower, higher) => AgentContextSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Context)));
        result.Streaming = Both(result.Streaming, layer.Streaming, (lower, higher) => StreamingSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Streaming)));
        result.Security = Both(result.Security, layer.Security, (lower, higher) => AgentSecuritySettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Security)));
        result.Goals = Both(result.Goals, layer.Goals, (lower, higher) => HPD.Agent.Goals.GoalRunSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Goals)));
        result.ToolGraph = Both(result.ToolGraph, layer.ToolGraph, (lower, higher) => ToolGraphConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(ToolGraph)));

        // Single-value settings: the last layer that gives one wins; an unset (null) member leaves the layer beneath.
        result.AllowUserQuestions = layer.AllowUserQuestions ?? result.AllowUserQuestions;
        result.EnableParentCommunication = layer.EnableParentCommunication ?? result.EnableParentCommunication;
        result.UploadStrategy = layer.UploadStrategy ?? result.UploadStrategy;
        result.Workspace = layer.Workspace ?? result.Workspace;
        result.StructuredOutput = layer.StructuredOutput ?? result.StructuredOutput;
        result.Evaluations = layer.Evaluations ?? result.Evaluations;
        result.RuntimeToolMode = layer.RuntimeToolMode ?? result.RuntimeToolMode;
        result.HarnessConfiguration = layer.HarnessConfiguration ?? result.HarnessConfiguration;
        result.SubAgentCatalogPin = layer.SubAgentCatalogPin ?? result.SubAgentCatalogPin;

        // Lists of independent entries accumulate in layer order.
        result.Harnesses.AddRange(layer.Harnesses);
        result.Middlewares.AddRange(layer.Middlewares);
        if (layer.HarnessOverrideLayers is { Count: > 0 } overrides)
            result.HarnessOverrideLayers = [.. result.HarnessOverrideLayers ?? [], .. overrides];
        if (layer.RuntimeMiddleware is { Count: > 0 } middleware)
            result.RuntimeMiddleware = [.. result.RuntimeMiddleware ?? [], .. middleware];
        if (layer.FeatureRunConfigs is { Count: > 0 } features)
            result.FeatureRunConfigs = [.. result.FeatureRunConfigs ?? [], .. features];
        if (layer.RuntimeTools is { Count: > 0 } tools)
            result.RuntimeTools = [.. result.RuntimeTools ?? [], .. tools];
    }

    /// <summary>The layer that is given when only one is, and the generated combination when both are.</summary>
    private static T? Both<T>(T? lower, T? higher, Func<T, T, T> layer) where T : class
        => lower is null ? higher : higher is null ? lower : layer(lower, higher);
}
