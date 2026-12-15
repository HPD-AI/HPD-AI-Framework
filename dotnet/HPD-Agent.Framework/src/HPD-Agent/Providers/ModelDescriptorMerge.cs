using System;
using System.Collections.Generic;
using System.Linq;

namespace HPD.Agent.Providers;

/// <summary>
/// Merges what several sources know about one model into one descriptor. The first non-null value wins per field:
/// <c>Declared &gt; Native &gt; Fallback catalog</c>, with observed limits between native and fallback for the
/// input limit.
/// </summary>
/// <remarks>
/// Pricing is merged as a whole value: prices from different sources are never combined. Lifecycle merges field by
/// field, so a source that states only a shutdown date keeps another source's family and open-weights flag. Every
/// resolved field keeps the source its winning descriptor named, or the source's own identity when it named none.
/// </remarks>
public static class ModelDescriptorMerge
{
    /// <summary>The source id given to fallback-catalog values that name no source of their own.</summary>
    public const string FallbackSourceId = "catalog";

    /// <summary>Merges the sources' descriptors of <paramref name="key"/>.</summary>
    /// <param name="key">The model.</param>
    /// <param name="declared">What the host declared, or null.</param>
    /// <param name="native">What the model's own provider reported, or null.</param>
    /// <param name="observed">The runtime's observed input limit, or null.</param>
    /// <param name="fallback">What the fallback catalog lists, or null.</param>
    /// <param name="diagnostics">Diagnostics already recorded, such as sources that failed.</param>
    public static ModelDescriptor Merge(
        ModelKey key,
        ModelDescriptor? declared,
        ModelDescriptor? native,
        ObservedModelLimit? observed,
        ModelDescriptor? fallback,
        IEnumerable<ModelCatalogDiagnostic>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var layers = new List<Layer>(3);
        if (declared is not null)
            layers.Add(new(declared, new(DeclaredModels.DeclaredSourceId, ModelFieldConfidence.Declared, null)));
        if (native is not null)
            layers.Add(new(native, new(key.ProviderKey, ModelFieldConfidence.Reported, null)));
        if (fallback is not null)
            layers.Add(new(fallback, new(FallbackSourceId, ModelFieldConfidence.Cataloged, null)));

        var sources = new Dictionary<string, ModelFieldSource>(StringComparer.Ordinal);
        var notes = diagnostics?.ToList() ?? [];

        var displayName = PickRef(ModelFieldPaths.DisplayName, static model => model.DisplayName);
        var contextWindow = PickValue(ModelFieldPaths.ContextWindow, static model => model.Limits?.ContextWindow);
        var inputTokens = PickValue(ModelFieldPaths.InputTokens, static model => model.Limits?.InputTokens);
        var outputTokens = PickValue(ModelFieldPaths.OutputTokens, static model => model.Limits?.OutputTokens);
        ApplyObserved();

        var capabilities = new ModelCapabilities
        {
            Tools = PickValue(ModelFieldPaths.Tools, static model => model.Capabilities?.Tools),
            Reasoning = PickValue(ModelFieldPaths.Reasoning, static model => model.Capabilities?.Reasoning),
            ReasoningEfforts = PickRef(ModelFieldPaths.ReasoningEfforts, static model => model.Capabilities?.ReasoningEfforts),
            DefaultReasoningEffort = PickRef(ModelFieldPaths.DefaultReasoningEffort, static model => model.Capabilities?.DefaultReasoningEffort),
            Temperature = PickValue(ModelFieldPaths.Temperature, static model => model.Capabilities?.Temperature),
            Attachments = PickValue(ModelFieldPaths.Attachments, static model => model.Capabilities?.Attachments),
            StructuredOutput = PickValue(ModelFieldPaths.StructuredOutput, static model => model.Capabilities?.StructuredOutput),
            InputModalities = PickRef(ModelFieldPaths.InputModalities, static model => model.Capabilities?.InputModalities),
            OutputModalities = PickRef(ModelFieldPaths.OutputModalities, static model => model.Capabilities?.OutputModalities)
        };
        var pricing = PickRef(ModelFieldPaths.Pricing, static model => model.Pricing);
        var lifecycle = new ModelLifecycle(
            PickRef(ModelFieldPaths.Family, static model => model.Lifecycle?.Family),
            PickRef(ModelFieldPaths.ReleaseDate, static model => model.Lifecycle?.ReleaseDate),
            PickRef(ModelFieldPaths.Status, static model => model.Lifecycle?.Status),
            PickValue(ModelFieldPaths.OpenWeights, static model => model.Lifecycle?.OpenWeights),
            PickRef(ModelFieldPaths.ShutdownDate, static model => model.Lifecycle?.ShutdownDate));

        return new ModelDescriptor
        {
            Key = key,
            DisplayName = displayName,
            Limits = contextWindow is null && inputTokens is null && outputTokens is null
                ? null
                : new ModelLimits(contextWindow, inputTokens, outputTokens),
            Capabilities = capabilities == new ModelCapabilities() ? null : capabilities,
            Pricing = pricing,
            Lifecycle = lifecycle == new ModelLifecycle(null, null, null, null) ? null : lifecycle,
            Sources = sources,
            Diagnostics = notes
        };

        T? PickRef<T>(string path, Func<ModelDescriptor, T?> read) where T : class
        {
            foreach (var layer in layers)
                if (read(layer.Model) is { } value)
                {
                    sources[path] = layer.SourceOf(path);
                    return value;
                }
            return null;
        }

        T? PickValue<T>(string path, Func<ModelDescriptor, T?> read) where T : struct
        {
            foreach (var layer in layers)
                if (read(layer.Model) is { } value)
                {
                    sources[path] = layer.SourceOf(path);
                    return value;
                }
            return null;
        }

        // Observed evidence corrects the input limit unless the host or the model's own provider stated it.
        void ApplyObserved()
        {
            if (observed is null)
                return;
            var effectivePath = inputTokens is not null ? ModelFieldPaths.InputTokens
                : contextWindow is not null ? ModelFieldPaths.ContextWindow
                : null;
            var effective = inputTokens ?? contextWindow;
            var authoritative = effectivePath is not null &&
                sources[effectivePath].Confidence is ModelFieldConfidence.Declared or ModelFieldConfidence.Reported;
            if (authoritative)
            {
                var stated = sources[effectivePath!];
                // A stated limit below a context window is expected: the window also holds the output.
                if (observed.Kind == ObservedLimitKind.LowerBound
                        ? observed.InputTokens > effective
                        : effectivePath == ModelFieldPaths.InputTokens && observed.InputTokens < effective)
                    notes.Add(new ModelCatalogDiagnostic(
                        observed.SourceId,
                        "model_catalog.observed_limit_contradicts",
                        $"The observed input limit {(observed.Kind == ObservedLimitKind.LowerBound ? "of at least " : "of ")}" +
                        $"{observed.InputTokens} tokens contradicts {effective} tokens from '{stated.SourceId}' " +
                        $"({stated.Confidence}), which is kept."));
                return;
            }
            if (observed.Kind == ObservedLimitKind.LowerBound && effective is not null && effective >= observed.InputTokens)
                return;
            inputTokens = observed.InputTokens;
            sources[ModelFieldPaths.InputTokens] = new ModelFieldSource(
                observed.SourceId, ModelFieldConfidence.Observed, observed.ObservedAt);
        }
    }

    private sealed record Layer(ModelDescriptor Model, ModelFieldSource DefaultSource)
    {
        public ModelFieldSource SourceOf(string path) =>
            Model.Sources.TryGetValue(path, out var source) ? source : DefaultSource;
    }
}
