using System.Text.Json.Serialization;
using HPD.Agent.Providers;

namespace HPD.Agent;

public partial class AgentRunConfig
{
    /// <summary>The setting sections declared by libraries outside core, by section name. See <see cref="AgentSettingsSections"/>.</summary>
    internal SettingsEntries ExtensionSettings { get; set; } = SettingsEntries.Empty;

    /// <summary>The JSON view of <see cref="ExtensionSettings"/>: a member no core property maps is read by the run section of that name.</summary>
    [JsonExtensionData, JsonInclude]
    internal ExtensionSettingsJson ExtensionSettingsWire
    {
        get => new(() => ExtensionSettings, entries => ExtensionSettings = entries, run: true);
        set { }
    }

    /// <summary>
    /// Stacks run settings into a new configuration. A later layer wins for everything it sets and leaves the rest to
    /// the layers before it. Every setting section (tool outputs, voice, clients, security, tools, ...) is combined member by
    /// member by its <see cref="Combine"/> rules, so a layer cannot widen what an earlier one narrowed. Harness and middleware entries for the
    /// same component are combined by the component's own settings rules. The layers are not changed.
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
        result.Harnesses = ComponentRunEntries.Compose(result.Harnesses, layer.Harnesses);
        result.Middlewares = ComponentRunEntries.Compose(result.Middlewares, layer.Middlewares);
        if (layer.HarnessOverrideLayers is { Count: > 0 } overrides)
            result.HarnessOverrideLayers = [.. result.HarnessOverrideLayers ?? [], .. overrides];
        result.HarnessConfiguration = layer.HarnessConfiguration ?? result.HarnessConfiguration;
        result.SubAgentCatalogPin = layer.SubAgentCatalogPin ?? result.SubAgentCatalogPin;
        RunSections.Compose(result, layer);
        result.AllowUserQuestions = layer.AllowUserQuestions ?? result.AllowUserQuestions;
        result.EnableParentCommunication = layer.EnableParentCommunication ?? result.EnableParentCommunication;
        result.Workspace = layer.Workspace ?? result.Workspace;
        if (layer.RuntimeMiddleware is { Count: > 0 } middleware)
            result.RuntimeMiddleware = [.. result.RuntimeMiddleware ?? [], .. middleware];
        if (layer.UploadStrategy != Middleware.UploadStrategy.Auto)
            result.UploadStrategy = layer.UploadStrategy;
        if (layer.FeatureRunConfigs is { Count: > 0 } features)
            result.FeatureRunConfigs = [.. result.FeatureRunConfigs ?? [], .. features];
        result.StructuredOutput = layer.StructuredOutput ?? result.StructuredOutput;
        if (layer.RuntimeTools is { Count: > 0 } tools)
            result.RuntimeTools = [.. result.RuntimeTools ?? [], .. tools];
        result.RuntimeToolMode = layer.RuntimeToolMode ?? result.RuntimeToolMode;
        result.Evaluations = layer.Evaluations ?? result.Evaluations;
    }
}
