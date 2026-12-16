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
        return LayerInto(new AgentRunConfig(), composition: null, layerNames: null, layers);
    }

    /// <summary>
    /// Stacks run settings into <paramref name="result"/>, which may be a derived configuration (a subagent or workflow entry), so
    /// every member the layering handles reaches it by the same rules. <paramref name="layerNames"/> names the layers in errors
    /// (for example <c>workflowRunConfigs[0]</c>); a layer without a name is called "run layer N".
    /// </summary>
    internal static T LayerInto<T>(
        T result,
        Providers.ProviderComposition? composition,
        IReadOnlyList<string?>? layerNames,
        IReadOnlyList<AgentRunConfig?> layers) where T : AgentRunConfig
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(layers);
        string NameOf(int position) => layerNames is not null && position < layerNames.Count && layerNames[position] is { } name
            ? name
            : $"run layer {position + 1}";
        var earlier = new List<string>();
        for (var position = 0; position < layers.Count; position++)
        {
            if (layers[position] is not { } layer)
                continue;
            var lower = earlier.Count == 0
                ? "the first run layer"
                : layerNames is not null && earlier.Count == 1 ? earlier[0] : $"the run layers before {(layerNames is null ? $"layer {position + 1}" : NameOf(position))}";
            Apply(result, AgentRunConfigSnapshot.Capture(layer, composition)!, lower, NameOf(position));
            earlier.Add(NameOf(position));
        }

        return result;
    }

    private static void Apply(AgentRunConfig result, AgentRunConfig layer, string lowerName, string higherName)
    {
        // Settings concerns: the generated Layer of each type, so a rule is written once on its record.
        result.ToolOutputs = Both(layer.ResetsMember("toolOutputs") ? null : result.ToolOutputs, layer.ToolOutputs, (lower, higher) => ToolOutputConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(ToolOutputs)));
        result.Voice = Both(layer.ResetsMember("voice") ? null : result.Voice, layer.Voice, (lower, higher) => VoiceConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(Voice)));
        result.Compaction = Both(layer.ResetsMember("compaction") ? null : result.Compaction, layer.Compaction, (lower, higher) => CompactionConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(Compaction)));
        result.Collapsing = Both(layer.ResetsMember("collapsing") ? null : result.Collapsing, layer.Collapsing, (lower, higher) => CollapsingConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(Collapsing)));
        // Credentials a lower layer inherited from a parent cannot be moved by a higher layer that names no provider of its own.
        foreach (var family in Enum.GetValues<Providers.ProviderClientFamily>())
            if (result.Clients.GetFamilyConfig(family) is { } below && layer.Clients.GetFamilyConfig(family) is { } above)
                Providers.EffectiveProviderClientConfigResolver.EnsureInheritedDestinationKept(family, below, above);
        result.Clients = AgentClientsConfigOverrides.Layer(layer.ResetsMember("clients") ? new() : result.Clients, layer.Clients, lowerName, higherName, nameof(Clients));
        result.SystemInstructions = Both(layer.ResetsMember("systemInstructions") ? null : result.SystemInstructions, layer.SystemInstructions, (lower, higher) => SystemInstructionsSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(SystemInstructions)));
        result.Tools = Both(layer.ResetsMember("tools") ? null : result.Tools, layer.Tools, (lower, higher) => AgentToolsSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Tools)));
        result.Context = Both(layer.ResetsMember("context") ? null : result.Context, layer.Context, (lower, higher) => AgentContextSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Context)));
        result.Streaming = Both(layer.ResetsMember("streaming") ? null : result.Streaming, layer.Streaming, (lower, higher) => StreamingSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Streaming)));
        if (layer.ResetsMember("security") && result.Security?.HasValues() == true)
            ConfigOverrideSupport.RefuseReset(nameof(Security), lowerName, higherName);
        result.Security = Both(layer.ResetsMember("security") ? null : result.Security, layer.Security, (lower, higher) => AgentSecuritySettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Security)));
        result.Goals = Both(layer.ResetsMember("goals") ? null : result.Goals, layer.Goals, (lower, higher) => HPD.Agent.Goals.GoalRunSettingsOverrides.Layer(lower, higher, lowerName, higherName, nameof(Goals)));
        result.ToolGraph = Both(layer.ResetsMember("toolGraph") ? null : result.ToolGraph, layer.ToolGraph, (lower, higher) => ToolGraphConfigOverrides.Layer(lower, higher, lowerName, higherName, nameof(ToolGraph)));

        // Single-value settings: the last layer that gives one wins; an unset (null) member leaves the layer beneath.
        result.AllowUserQuestions = layer.ResetsMember("allowUserQuestions") ? layer.AllowUserQuestions : layer.AllowUserQuestions ?? result.AllowUserQuestions;
        result.EnableParentCommunication = layer.ResetsMember("enableParentCommunication") ? layer.EnableParentCommunication : layer.EnableParentCommunication ?? result.EnableParentCommunication;
        result.UploadStrategy = layer.ResetsMember("uploadStrategy") ? layer.UploadStrategy : layer.UploadStrategy ?? result.UploadStrategy;
        result.Workspace = layer.ResetsMember("workspace") ? layer.Workspace : layer.Workspace ?? result.Workspace;
        result.StructuredOutput = layer.ResetsMember("structuredOutput") ? layer.StructuredOutput : layer.StructuredOutput ?? result.StructuredOutput;
        result.Evaluations = layer.Evaluations ?? result.Evaluations;
        result.RuntimeToolMode = layer.RuntimeToolMode ?? result.RuntimeToolMode;
        result.HarnessConfiguration = layer.HarnessConfiguration ?? result.HarnessConfiguration;
        result.SubAgentCatalogPin = layer.SubAgentCatalogPin ?? result.SubAgentCatalogPin;

        // Resets are kept, so a layer stacked above this product still undoes what lies beneath it.
        result.Resets = ConfigOverrideSupport.MergeResets(result.Resets, layer.Resets);
        result.IsLayered = true;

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
