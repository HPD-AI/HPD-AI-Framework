using HPD.Agent.Providers;

namespace HPD.Agent;

public partial class AgentRunConfig
{
    /// <summary>
    /// Stacks run settings into a new configuration. A later layer wins for everything it sets and leaves the rest to
    /// the layers before it. Provider settings are combined field by field. Appended instructions, additional tools,
    /// middleware, and harness overrides accumulate. <see cref="Security"/> counts as set once assigned, even to its
    /// default, so a later layer can restore it. The layers are not changed.
    /// </summary>
    public static AgentRunConfig Layer(params AgentRunConfig?[] layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var result = new AgentRunConfig();
        foreach (var layer in layers)
        {
            if (layer is not null)
                Apply(result, AgentRunConfigSnapshot.Capture(layer, composition: null)!);
        }

        return result;
    }

    private static void Apply(AgentRunConfig result, AgentRunConfig layer)
    {
        result.Harnesses.AddRange(layer.Harnesses);
        result.Middlewares.AddRange(layer.Middlewares);
        if (layer.HarnessOverrideLayers is { Count: > 0 } overrides)
            result.HarnessOverrideLayers = [.. result.HarnessOverrideLayers ?? [], .. overrides];
        result.HarnessConfiguration = layer.HarnessConfiguration ?? result.HarnessConfiguration;
        result.SubAgentCatalogPin = layer.SubAgentCatalogPin ?? result.SubAgentCatalogPin;
        result.ToolOutputs = ToolOutputSettings.Layer(result.ToolOutputs, layer.ToolOutputs);
        result.AllowUserQuestions = layer.AllowUserQuestions ?? result.AllowUserQuestions;
        result.EnableParentCommunication = layer.EnableParentCommunication ?? result.EnableParentCommunication;
        if (layer.SecurityAssigned)
            result.Security = layer.Security;
        result.Clients = LayerClients(result.Clients, layer.Clients);
        result.SystemInstructions = LayerInstructions(result.SystemInstructions, layer.SystemInstructions);
        result.Tools = LayerTools(result.Tools, layer.Tools);
        result.Context = layer.Context ?? result.Context;
        result.Workspace = layer.Workspace ?? result.Workspace;
        result.Streaming = layer.Streaming ?? result.Streaming;
        if (layer.RuntimeMiddleware is { Count: > 0 } middleware)
            result.RuntimeMiddleware = [.. result.RuntimeMiddleware ?? [], .. middleware];
        if (layer.UploadStrategy != Middleware.UploadStrategy.Auto)
            result.UploadStrategy = layer.UploadStrategy;
        if (layer.FeatureRunConfigs is { Count: > 0 } features)
            result.FeatureRunConfigs = [.. result.FeatureRunConfigs ?? [], .. features];
        result.Voice = VoiceSettings.Layer(result.Voice, layer.Voice);
        result.Compaction = CompactionSettings.Layer(result.Compaction, layer.Compaction);
        result.Goals = layer.Goals ?? result.Goals;
        result.Collapsing = CollapsingSettings.Layer(result.Collapsing, layer.Collapsing);
        result.ToolGraph = layer.ToolGraph ?? result.ToolGraph;
        result.StructuredOutput = layer.StructuredOutput ?? result.StructuredOutput;
        if (layer.RuntimeTools is { Count: > 0 } tools)
            result.RuntimeTools = [.. result.RuntimeTools ?? [], .. tools];
        result.RuntimeToolMode = layer.RuntimeToolMode ?? result.RuntimeToolMode;
        result.Evaluations = layer.Evaluations ?? result.Evaluations;
    }

    private static AgentClientsConfig LayerClients(AgentClientsConfig lower, AgentClientsConfig higher)
    {
        lower.Transport = higher.Transport ?? lower.Transport;
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            if (higher.GetFamilyConfig(family) is not { } overlay)
                continue;
            var current = lower.GetFamilyConfig(family);
            if (current is null)
            {
                lower.SetFamilyConfig(family, overlay);
            }
            else if (current is ChatClientConfig && overlay is ChatClientConfig chat)
            {
                var combined = (ChatClientConfig)EffectiveProviderClientConfigResolver.OverlayResolvedInheritance(current, chat);
                if (chat.Override is not null)
                    combined.Override = chat.Override;
                lower.SetFamilyConfig(family, combined);
            }
            else
            {
                lower.SetFamilyConfig(family, SubAgentClientSelections.HasRuntimeOverride(overlay)
                    ? overlay
                    : EffectiveProviderClientConfigResolver.OverlayResolvedInheritance(current, overlay));
            }
        }

        return lower;
    }

    private static SystemInstructionsRunConfig? LayerInstructions(
        SystemInstructionsRunConfig? lower,
        SystemInstructionsRunConfig? higher)
    {
        if (lower is null || higher is null)
            return higher ?? lower;
        return new SystemInstructionsRunConfig
        {
            Override = higher.Override ?? lower.Override,
            Append = lower.Append is null || higher.Append is null
                ? higher.Append ?? lower.Append
                : lower.Append + "\n" + higher.Append
        };
    }

    private static AgentToolsRunConfig? LayerTools(AgentToolsRunConfig? lower, AgentToolsRunConfig? higher)
    {
        if (lower is null || higher is null)
            return higher ?? lower;
        return new AgentToolsRunConfig
        {
            Mode = higher.Mode ?? lower.Mode,
            Additional = lower.Additional is null || higher.Additional is null
                ? higher.Additional ?? lower.Additional
                : [.. lower.Additional, .. higher.Additional],
            ClientInput = higher.ClientInput ?? lower.ClientInput,
            ClientAppProviders = higher.ClientAppProviders ?? lower.ClientAppProviders
        };
    }
}
